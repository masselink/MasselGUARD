using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using MasselGUARD.Models;

namespace MasselGUARD.Services
{
    /// <summary>What the wireguard-NT driver reports about one peer of a running tunnel.</summary>
    public sealed record PeerState(string PublicKey, string? Address, int Port,
                                   long TxBytes, long RxBytes, DateTime? LastHandshakeUtc);

    /// <summary>
    /// Reads the peers of a RUNNING wireguard-NT adapter and changes one peer's endpoint, without
    /// touching the tunnel. The structures are handled as bytes at the offsets of wireguard.h (all
    /// three are 8-byte aligned), so building and parsing can be self-tested without a driver.
    /// Needs administrator rights. WPF-free, CLI-shared.
    /// </summary>
    public static class WireGuardApi
    {
        private const int InterfaceSize = 80;    // WIREGUARD_INTERFACE
        private const int PeerSize      = 136;   // WIREGUARD_PEER
        private const int AllowedIpSize = 24;    // WIREGUARD_ALLOWED_IP
        private const int KeyLength     = 32;

        private const int InterfacePeersCount = 72;
        private const int PeerFlags = 0, PeerPublicKey = 8, PeerEndpoint = 76, PeerTx = 104, PeerRx = 112,
                          PeerHandshake = 120, PeerAllowedIps = 128;

        private const uint HasPublicKey = 1, HasEndpoint = 8, UpdateOnly = 128;   // WIREGUARD_PEER_FLAG
        private const int ErrorMoreData = 234;

        [DllImport("wireguard.dll", EntryPoint = "WireGuardOpenAdapter", CallingConvention = CallingConvention.StdCall,
                   CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenAdapter([MarshalAs(UnmanagedType.LPWStr)] string name);

        // Closing a handle that was OPENED (not created) only releases it; the adapter stays.
        [DllImport("wireguard.dll", EntryPoint = "WireGuardCloseAdapter", CallingConvention = CallingConvention.StdCall)]
        private static extern void CloseAdapter(IntPtr adapter);

        [DllImport("wireguard.dll", EntryPoint = "WireGuardGetConfiguration", CallingConvention = CallingConvention.StdCall, SetLastError = true)]
        private static extern bool GetConfiguration(IntPtr adapter, byte[] config, ref uint bytes);

        [DllImport("wireguard.dll", EntryPoint = "WireGuardSetConfiguration", CallingConvention = CallingConvention.StdCall, SetLastError = true)]
        private static extern bool SetConfiguration(IntPtr adapter, byte[] config, uint bytes);

        /// <summary>The peers of the running tunnel; null when it cannot be read.</summary>
        public static List<PeerState>? GetPeers(string tunnelName)
        {
            IntPtr adapter = IntPtr.Zero;
            try
            {
                adapter = OpenAdapter(TunnelName.Wire(tunnelName));
                if (adapter == IntPtr.Zero) return null;
                var buffer = new byte[4096];
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    uint bytes = (uint)buffer.Length;
                    if (GetConfiguration(adapter, buffer, ref bytes)) return Parse(buffer, (int)bytes);
                    if (Marshal.GetLastWin32Error() != ErrorMoreData || bytes > 4 * 1024 * 1024) return null;
                    buffer = new byte[bytes];
                }
                return null;
            }
            catch { return null; }   // no wireguard.dll, or an unexpected layout
            finally { if (adapter != IntPtr.Zero) CloseAdapter(adapter); }
        }

        /// <summary>Gives one existing peer a new endpoint. Keys, allowed IPs and the other peers stay.</summary>
        public static bool SetEndpoint(string tunnelName, string publicKey, IPAddress address, int port, out string error)
        {
            error = "";
            IntPtr adapter = IntPtr.Zero;
            try
            {
                var key = Convert.FromBase64String(publicKey);
                var update = BuildEndpointUpdate(key, address, port);
                adapter = OpenAdapter(TunnelName.Wire(tunnelName));
                if (adapter == IntPtr.Zero) { error = $"adapter not found (error {Marshal.GetLastWin32Error()})"; return false; }
                if (SetConfiguration(adapter, update, (uint)update.Length)) return true;
                error = $"WireGuard refused the new endpoint (error {Marshal.GetLastWin32Error()})";
                return false;
            }
            catch (Exception ex) { error = ex.Message; return false; }
            finally { if (adapter != IntPtr.Zero) CloseAdapter(adapter); }
        }

        internal static byte[] BuildEndpointUpdate(byte[] publicKey, IPAddress address, int port)
        {
            if (publicKey.Length != KeyLength) throw new ArgumentException("invalid public key");
            if (port is < 1 or > 65535) throw new ArgumentException("invalid port");
            var b = new byte[InterfaceSize + PeerSize];          // interface flags 0: nothing else changes
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(InterfacePeersCount), 1);
            var peer = b.AsSpan(InterfaceSize);
            BinaryPrimitives.WriteUInt32LittleEndian(peer[PeerFlags..], HasPublicKey | HasEndpoint | UpdateOnly);
            publicKey.CopyTo(peer[PeerPublicKey..]);
            WriteSockAddr(peer[PeerEndpoint..], address, port);
            return b;
        }

        // SOCKADDR_INET: family (2), port in network order (2), then v4: address; v6: flow (4), address, scope (4).
        private static void WriteSockAddr(Span<byte> s, IPAddress address, int port)
        {
            bool v6 = address.AddressFamily == AddressFamily.InterNetworkV6;
            BinaryPrimitives.WriteUInt16LittleEndian(s, (ushort)(v6 ? 23 : 2));
            BinaryPrimitives.WriteUInt16BigEndian(s[2..], (ushort)port);
            address.GetAddressBytes().CopyTo(s[(v6 ? 8 : 4)..]);
        }

        internal static List<PeerState>? Parse(byte[] b, int length)
        {
            if (length < InterfaceSize || length > b.Length) return null;
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(InterfacePeersCount));
            var peers = new List<PeerState>();
            long at = InterfaceSize;
            for (uint i = 0; i < count; i++)
            {
                if (at + PeerSize > length) return null;
                var p = b.AsSpan((int)at, PeerSize);
                ushort family = BinaryPrimitives.ReadUInt16LittleEndian(p[PeerEndpoint..]);
                string? address = family == 2 ? new IPAddress(p.Slice(PeerEndpoint + 4, 4)).ToString()
                                : family == 23 ? new IPAddress(p.Slice(PeerEndpoint + 8, 16)).ToString() : null;
                int port = address == null ? 0 : BinaryPrimitives.ReadUInt16BigEndian(p[(PeerEndpoint + 2)..]);
                long handshake = BinaryPrimitives.ReadInt64LittleEndian(p[PeerHandshake..]);
                peers.Add(new PeerState(
                    Convert.ToBase64String(p.Slice(PeerPublicKey, KeyLength)), address, port,
                    BinaryPrimitives.ReadInt64LittleEndian(p[PeerTx..]),
                    BinaryPrimitives.ReadInt64LittleEndian(p[PeerRx..]),
                    handshake > 0 && handshake < DateTime.MaxValue.ToFileTimeUtc() ? DateTime.FromFileTimeUtc(handshake) : null));
                at += PeerSize + (long)BinaryPrimitives.ReadUInt32LittleEndian(p[PeerAllowedIps..]) * AllowedIpSize;
            }
            return peers;
        }
    }
}
