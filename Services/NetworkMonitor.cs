using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using MasselGUARD.Models;

namespace MasselGUARD.Services
{
    /// <summary>
    /// Builds a <see cref="NetworkSnapshot"/> of the connected physical adapters (Wi-Fi, Ethernet, mobile broadband) from
    /// local adapter properties only: no outbound probe. WPF-free and shared with the CLI
    /// (docs/dev/NetworkIdentity-Design.md sections 2.1 and 2.2). The pure decisions (primary selection,
    /// matching) live in <see cref="NetworkMatcher"/>; this class only gathers the facts.
    /// </summary>
    public static class NetworkMonitor
    {
        // ── Gateway MAC (ARP) ─────────────────────────────────────────────────

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern int SendARP(uint destIp, uint srcIp, byte[] macAddr, ref uint macLen);

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern int GetIpForwardTable(IntPtr table, ref int size, bool order);

        private static readonly TimeSpan MacCacheTtl     = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan ArpTimeout      = TimeSpan.FromMilliseconds(1500);
        private static readonly GatewayMacCache _macCache = new(MacCacheTtl);

        /// <summary>Forgets every cached gateway MAC. Called on each network change (NetworkWatcher), so a
        /// new network can never borrow the MAC of the one before it (issue #74).</summary>
        public static void ForgetGatewayMacs() => _macCache.Clear();

        /// <summary>Resolves the MAC of an IPv4 gateway via ARP; null when it cannot be resolved (not on
        /// the local segment, ARP timeout, IPv6). Successes are cached for a minute per adapter + network
        /// (<see cref="GatewayMacCache.KeyFor"/>), never by gateway address alone: two networks very often
        /// share 192.168.1.1, and a trusted <c>mac:</c> entry must not carry over to the next one (#74).
        /// Failures are not cached, so the caller's retry (design section 6) really retries.</summary>
        public static string? ResolveGatewayMac(IPAddress? gateway, string? adapterId = null, string? networkHint = null)
        {
            if (gateway == null || gateway.AddressFamily != AddressFamily.InterNetwork) return null;
            var key = GatewayMacCache.KeyFor(adapterId, gateway.ToString(), networkHint);
            var hit = _macCache.Get(key, DateTime.UtcNow);
            if (hit != null) return hit;

            string? mac = null;
            try
            {
                var task = Task.Run(() =>
                {
                    var buf = new byte[6];
                    uint len = 6;
                    uint dest = BitConverter.ToUInt32(gateway.GetAddressBytes(), 0);
                    return SendARP(dest, 0, buf, ref len) == 0 && len == 6
                        ? NetworkMatcher.NormalizeMac(BitConverter.ToString(buf))
                        : null;
                });
                if (task.Wait(ArpTimeout)) mac = task.Result;
            }
            catch { /* unresolved */ }

            if (mac != null) _macCache.Put(key, mac, DateTime.UtcNow);
            return mac;
        }

        /// <summary>Short-lived cache of resolved gateway MACs. Pure (the clock is passed in) so it is selftested.</summary>
        public sealed class GatewayMacCache
        {
            private readonly TimeSpan _ttl;
            private readonly ConcurrentDictionary<string, (string mac, DateTime at)> _items = new();
            public GatewayMacCache(TimeSpan ttl) => _ttl = ttl;

            /// <summary>Adapter + gateway address + what is known about the network on it (SSID, DNS suffix,
            /// subnets). The same router address on another adapter or another network is another entry.</summary>
            public static string KeyFor(string? adapterId, string gateway, string? networkHint) =>
                $"{(adapterId ?? "").ToUpperInvariant()}|{gateway}|{networkHint ?? ""}";

            public string? Get(string key, DateTime nowUtc) =>
                _items.TryGetValue(key, out var hit) && nowUtc - hit.at < _ttl ? hit.mac : null;

            public void Put(string key, string mac, DateTime nowUtc) => _items[key] = (mac, nowUtc);

            public void Clear() => _items.Clear();

            public int Count => _items.Count;
        }

        // ── Default-route metric ──────────────────────────────────────────────

        /// <summary>Lowest IPv4 default-route metric per interface index, as Windows reports it
        /// (the value <c>route print</c> shows, i.e. what decides which adapter carries traffic).
        /// Interfaces without a default route are absent.</summary>
        private static Dictionary<int, int> ReadDefaultRouteMetrics()
        {
            var result = new Dictionary<int, int>();
            IntPtr buf = IntPtr.Zero;
            try
            {
                int size = 0;
                GetIpForwardTable(IntPtr.Zero, ref size, false);          // ask for the size
                if (size <= 0) return result;
                buf = Marshal.AllocHGlobal(size);
                if (GetIpForwardTable(buf, ref size, false) != 0) return result;

                // MIB_IPFORWARDTABLE: DWORD count, then MIB_IPFORWARDROW[count], 56 bytes each:
                //   +0 dest, +4 mask, +16 ifIndex, +36 metric1
                int count = Marshal.ReadInt32(buf, 0);
                for (int i = 0; i < count; i++)
                {
                    IntPtr row = buf + 4 + i * 56;
                    if (Marshal.ReadInt32(row, 0) != 0 || Marshal.ReadInt32(row, 4) != 0) continue;   // default route only
                    int ifIndex = Marshal.ReadInt32(row, 16);
                    int metric  = Marshal.ReadInt32(row, 36);
                    if (!result.TryGetValue(ifIndex, out var cur) || metric < cur) result[ifIndex] = metric;
                }
            }
            catch { /* no metrics: primary falls back to kind order */ }
            finally { if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf); }
            return result;
        }

        // ── Adapter filtering ─────────────────────────────────────────────────

        /// <summary>Physical Wi-Fi / Ethernet only. Excludes WireGuard and other tunnel adapters, so our own
        /// connect can never look like a network change (design 2.2), plus common virtual adapters.</summary>
        private static bool IsCandidate(NetworkInterface n, out string kind)
        {
            kind = "";
            if (n.OperationalStatus != OperationalStatus.Up) return false;
            if (!IsPhysicalKind(n, out kind)) return false;

            try { return n.GetIPProperties().UnicastAddresses.Any(a => IsUsableAddr(a.Address)); }
            catch { return false; }
        }

        /// <summary>Every physical Wi-Fi / Ethernet / mobile broadband adapter on this PC, connected or not (a docking-station card
        /// that is unplugged still counts). Lightweight identities with only the device facts (name, description,
        /// adapter MAC, kind): what the Fetch menu offers for the adapter conditions.</summary>
        public static IReadOnlyList<NetworkIdentity> ListPhysicalAdapters()
        {
            var list = new List<NetworkIdentity>();
            try
            {
                foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (!IsPhysicalKind(n, out var kind)) continue;
                    list.Add(new NetworkIdentity(n.Id, n.Name, kind, null, false, null, null, null,
                        Array.Empty<string>(), null, int.MaxValue, false)
                    {
                        AdapterDescription = string.IsNullOrWhiteSpace(n.Description) ? null : n.Description.Trim(),
                        AdapterMac         = NetworkMatcher.NormalizeMac(n.GetPhysicalAddress()?.ToString()),
                    });
                }
            }
            catch { /* nothing to list */ }
            return list.OrderBy(a => a.AdapterName, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Wi-Fi, Ethernet or mobile broadband hardware (no tunnel / virtual adapters), up or down.</summary>
        private static bool IsPhysicalKind(NetworkInterface n, out string kind)
        {
            var k = KindFor(n.NetworkInterfaceType, n.Name, n.Description);
            kind = k ?? "";
            return k != null;
        }

        /// <summary>The network kind of an adapter, or null when it is not one we follow. Pure (selftested).
        /// Mobile broadband (<c>Wwanpp</c>/<c>Wwanpp2</c>, the built-in LTE/5G modem) is its own kind (#82): it
        /// has no SSID or gateway MAC, so only kind, adapter, suffix and subnet conditions can match it and it
        /// falls through to the untrusted side and the default action. <c>Ppp</c> stays excluded on purpose:
        /// Windows' own VPN connections (PPTP, L2TP, SSTP, IKEv2) are PPP adapters, and a VPN coming up must
        /// never look like a network change (design 2.2).</summary>
        public static string? KindFor(NetworkInterfaceType type, string? name, string? description)
        {
            string kind;
            switch (type)
            {
                case NetworkInterfaceType.Wireless80211:
                    kind = NetworkIdentity.KindWifi; break;
                case NetworkInterfaceType.Ethernet:
                case NetworkInterfaceType.FastEthernetT:
                case NetworkInterfaceType.FastEthernetFx:
                case NetworkInterfaceType.GigabitEthernet:
                    kind = NetworkIdentity.KindWired; break;
                case NetworkInterfaceType.Wwanpp:
                case NetworkInterfaceType.Wwanpp2:
                    kind = NetworkIdentity.KindMobile; break;
                default:
                    return null;
            }

            var text = (name ?? "") + " " + (description ?? "");
            string[] virtualMarkers =
                { "WireGuard", "Hyper-V", "vEthernet", "VMware", "VirtualBox", "TAP-", "Bluetooth", "Virtual", "Loopback" };
            return virtualMarkers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase)) ? null : kind;
        }

        private static bool IsUsableAddr(IPAddress a)
        {
            if (IPAddress.IsLoopback(a)) return false;
            if (a.AddressFamily == AddressFamily.InterNetwork)
            {
                var b = a.GetAddressBytes();
                return !(b[0] == 169 && b[1] == 254);          // drop APIPA
            }
            if (a.AddressFamily == AddressFamily.InterNetworkV6)
                return !a.IsIPv6LinkLocal;                      // drop fe80::, keep global + ULA
            return false;
        }

        // ── Snapshot ──────────────────────────────────────────────────────────

        /// <summary>Captures the connected adapters with the primary one flagged.</summary>
        /// <param name="primaryMode"><see cref="PrimaryNetworkModes"/> value (null = windows).</param>
        /// <param name="wifiLookup">Optional: adapter GUID to (SSID, isOpen). The GUI passes its
        /// <c>WiFiService</c>; without it Wi-Fi adapters have no SSID (the CLI has no WLAN handle).</param>
        /// <param name="resolveGatewayMac">Set false to skip the ARP lookup (faster, MAC stays null).</param>
        /// <param name="wifiOnly">Simple Wi-Fi mode: only Wi-Fi adapters are considered, so a docked cable can never
        /// become the primary network.</param>
        /// <param name="nearbySsids">Wi-Fi networks in range (issue #86), put on every adapter; null = unknown.</param>
        public static NetworkSnapshot Capture(
            string? primaryMode = null,
            Func<Guid, (string? ssid, bool isOpen)>? wifiLookup = null,
            bool resolveGatewayMac = true,
            bool wifiOnly = false,
            IReadOnlyList<string>? nearbySsids = null)
        {
            NetworkInterface[] all;
            try { all = NetworkInterface.GetAllNetworkInterfaces(); }
            catch { return NetworkSnapshot.Empty; }

            var metrics = ReadDefaultRouteMetrics();
            var list    = new List<NetworkIdentity>();

            foreach (var n in all)
            {
                if (!IsCandidate(n, out var kind)) continue;
                if (wifiOnly && kind != NetworkIdentity.KindWifi) continue;
                try { list.Add(Describe(n, kind, metrics, wifiLookup, resolveGatewayMac) with { NearbySsids = nearbySsids }); }
                catch { /* skip an adapter that vanished mid-read */ }
            }

            return new NetworkSnapshot(NetworkMatcher.SelectPrimary(list, primaryMode));
        }

        /// <summary>What identifies the network on an adapter for the gateway-MAC cache: SSID, DNS suffix and
        /// IPv4 subnets. Not the MAC itself (that is what is being looked up).</summary>
        private static string MacNetworkHint(string? ssid, string? suffix, IEnumerable<string> subnets) =>
            $"{ssid ?? ""}|{(suffix ?? "").ToLowerInvariant()}|{string.Join(",", subnets.Where(c => !c.Contains(':')))}";

        private static NetworkIdentity Describe(NetworkInterface n, string kind,
            Dictionary<int, int> metrics, Func<Guid, (string? ssid, bool isOpen)>? wifiLookup, bool resolveMac)
        {
            var ip = n.GetIPProperties();

            string? ssid = null;
            bool    open = false;
            if (kind == NetworkIdentity.KindWifi && wifiLookup != null && Guid.TryParse(n.Id, out var guid))
                (ssid, open) = wifiLookup(guid);

            var gateway = ip.GatewayAddresses
                .Select(g => g.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));

            var subnets = new List<string>();
            foreach (var u in ip.UnicastAddresses)
            {
                if (!IsUsableAddr(u.Address)) continue;
                // Skip IPv6 host entries (/128 - SLAAC "temporary" privacy addresses rotate daily) so a
                // rotating address never looks like a network change; the stable /64 prefix stays.
                if (u.Address.AddressFamily == AddressFamily.InterNetworkV6 && u.PrefixLength >= 128) continue;
                var cidr = CidrMath.NormalizeCidr($"{u.Address}/{u.PrefixLength}");
                if (cidr != null && !subnets.Contains(cidr)) subnets.Add(cidr);
            }

            int metric = int.MaxValue;
            try
            {
                int idx = ip.GetIPv4Properties().Index;
                if (metrics.TryGetValue(idx, out var m)) metric = m;
            }
            catch { /* IPv6-only adapter: no IPv4 index */ }

            return new NetworkIdentity(
                AdapterId:  n.Id,
                AdapterName: n.Name,
                Kind:       kind,
                Ssid:       string.IsNullOrEmpty(ssid) ? null : ssid,
                IsOpen:     open,
                DnsSuffix:  NetworkMatcher.NormalizeSuffix(ip.DnsSuffix),
                GatewayMac: resolveMac ? ResolveGatewayMac(gateway, n.Id, MacNetworkHint(ssid, ip.DnsSuffix, subnets)) : null,
                Gateway:    gateway?.ToString(),
                Subnets:    subnets,
                DhcpServer: ip.DhcpServerAddresses.FirstOrDefault()?.ToString(),
                RouteMetric: metric,
                IsPrimary:  false)
            {
                AdapterDescription = string.IsNullOrWhiteSpace(n.Description) ? null : n.Description.Trim(),
                AdapterMac         = NetworkMatcher.NormalizeMac(n.GetPhysicalAddress()?.ToString()),
            };
        }

        // ── Self-test (run via `MasselGUARDcli selftest`) ─────────────────────

        /// <summary>The pure parts: which adapter types count as a network (#82) and the gateway-MAC cache (#74).
        /// Returns (passed, failed, failure messages).</summary>
        public static (int passed, int failed, List<string> failures) RunSelfTest()
        {
            int passed = 0, failed = 0;
            var failures = new List<string>();
            void Eq<T>(string label, T got, T want)
            {
                if (EqualityComparer<T>.Default.Equals(got, want)) passed++;
                else { failed++; failures.Add($"{label}: got '{got}' want '{want}'"); }
            }

            // Adapter kinds.
            Eq("kind-wifi",       KindFor(NetworkInterfaceType.Wireless80211, "Wi-Fi", "Intel(R) Wi-Fi 6 AX201"), NetworkIdentity.KindWifi);
            Eq("kind-ethernet",   KindFor(NetworkInterfaceType.Ethernet, "Ethernet", "Intel(R) Ethernet I219-V"), NetworkIdentity.KindWired);
            Eq("kind-gigabit",    KindFor(NetworkInterfaceType.GigabitEthernet, "Ethernet 2", "Realtek USB GbE"), NetworkIdentity.KindWired);
            Eq("kind-wwan",       KindFor(NetworkInterfaceType.Wwanpp, "Cellular", "Qualcomm Snapdragon X55 5G"), NetworkIdentity.KindMobile);
            Eq("kind-wwan2",      KindFor(NetworkInterfaceType.Wwanpp2, "Cellular", "Intel XMM 7360 LTE"), NetworkIdentity.KindMobile);
            Eq("kind-ppp-vpn",    KindFor(NetworkInterfaceType.Ppp, "Office VPN", "WAN Miniport (IKEv2)"), (string?)null);
            Eq("kind-tunnel",     KindFor(NetworkInterfaceType.Tunnel, "Teredo", "Teredo Tunneling Pseudo-Interface"), (string?)null);
            Eq("kind-loopback",   KindFor(NetworkInterfaceType.Loopback, "Loopback", "Software Loopback Interface 1"), (string?)null);
            Eq("kind-wireguard",  KindFor(NetworkInterfaceType.Ethernet, "Home", "WireGuard Tunnel"), (string?)null);
            Eq("kind-hyperv",     KindFor(NetworkInterfaceType.Ethernet, "vEthernet (Default Switch)", "Hyper-V Virtual Ethernet Adapter"), (string?)null);
            Eq("kind-wwan-virtual", KindFor(NetworkInterfaceType.Wwanpp, "Cellular", "Virtual WWAN"), (string?)null);

            // Gateway-MAC cache: never shared across adapters or networks, expires, cleared on change.
            var t0    = new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
            var cache = new GatewayMacCache(TimeSpan.FromSeconds(60));
            var home  = GatewayMacCache.KeyFor("{A}", "192.168.1.1", "Home|lan|192.168.1.0/24");
            cache.Put(home, "aa:aa:aa:aa:aa:aa", t0);
            Eq("cache-hit",             cache.Get(home, t0.AddSeconds(30)), "aa:aa:aa:aa:aa:aa");
            Eq("cache-adapter-case",    cache.Get(GatewayMacCache.KeyFor("{a}", "192.168.1.1", "Home|lan|192.168.1.0/24"), t0), "aa:aa:aa:aa:aa:aa");
            Eq("cache-other-network",   cache.Get(GatewayMacCache.KeyFor("{A}", "192.168.1.1", "Cafe||192.168.1.0/24"), t0.AddSeconds(5)), (string?)null);
            Eq("cache-other-adapter",   cache.Get(GatewayMacCache.KeyFor("{B}", "192.168.1.1", "Home|lan|192.168.1.0/24"), t0.AddSeconds(5)), (string?)null);
            Eq("cache-other-gateway",   cache.Get(GatewayMacCache.KeyFor("{A}", "192.168.1.254", "Home|lan|192.168.1.0/24"), t0), (string?)null);
            Eq("cache-expired",         cache.Get(home, t0.AddSeconds(61)), (string?)null);
            cache.Put(home, "aa:aa:aa:aa:aa:aa", t0);
            cache.Clear();
            Eq("cache-cleared",         cache.Get(home, t0), (string?)null);
            Eq("cache-cleared-count",   cache.Count, 0);

            return (passed, failed, failures);
        }
    }
}
