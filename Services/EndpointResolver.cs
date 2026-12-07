using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;

namespace MasselGUARD.Services
{
    /// <summary>
    /// Resolves the peer endpoints of a config before it reaches tunnel.dll. tunnel.dll always takes the
    /// IPv4 address of a dual-stack name; writing the chosen address into the temporary config is how a
    /// tunnel can prefer IPv6 (or the Windows order). The kill switch needs the same address: its firewall
    /// rule can only name IP addresses, and must name the one the tunnel really uses. WPF-free, CLI-shared.
    /// </summary>
    public static class EndpointResolver
    {
        public const string Default = "default";   // WireGuard: IPv4 first
        public const string PreferV6 = "ipv6";
        public const string Windows = "windows";   // the order Windows returns (RFC 6724)

        /// <summary>The most addresses a kill-switch rule is given (one per peer).</summary>
        public const int MaxAddresses = 16;

        public static string Normalize(string? mode) => mode?.Trim().ToLowerInvariant() switch
        {
            PreferV6 => PreferV6,
            Windows  => Windows,
            _        => Default,
        };

        /// <param name="Conf">the config to connect with</param>
        /// <param name="Addresses">the endpoint addresses that are known (literal or resolved here)</param>
        public sealed record Result(string Conf, IReadOnlyList<string> Addresses,
                                    IReadOnlyList<string> Notes, IReadOnlyList<string> Warnings)
        {
            /// <summary>The addresses in the form the firewall takes; null when none is known.</summary>
            public string? AddressList => Addresses.Count == 0 ? null : string.Join(",", Addresses);
        }

        /// <summary>A host name is replaced by an address when the tunnel has an IP version preference or
        /// <paramref name="needAddresses"/> (kill switch) is set; otherwise the config stays as it is.
        /// A name that cannot be resolved also stays, so tunnel.dll can still retry it.</summary>
        public static Result Prepare(string conf, string? mode, bool needAddresses,
                                     Func<string, IPAddress[]>? resolve = null, Func<IPAddress, bool>? routable = null)
        {
            mode = Normalize(mode);
            resolve ??= Dns.GetHostAddresses;
            routable ??= HasRoute;
            var addresses = new List<string>();
            var notes = new List<string>();
            var warnings = new List<string>();
            var lines = conf.Split('\n');
            bool inPeer = false, changed = false;

            for (int i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                bool cr = line.EndsWith('\r');
                if (cr) line = line[..^1];
                int hash = line.IndexOf('#');
                var code = (hash >= 0 ? line[..hash] : line).Trim();
                if (code.StartsWith('[')) { inPeer = code.Equals("[Peer]", StringComparison.OrdinalIgnoreCase); continue; }
                int eq = code.IndexOf('=');
                if (!inPeer || eq <= 0 || !code[..eq].Trim().Equals("Endpoint", StringComparison.OrdinalIgnoreCase)) continue;
                if (!TrySplit(code[(eq + 1)..].Trim(), out var host, out var port)) continue;

                if (IPAddress.TryParse(host, out var literal)) { Add(addresses, literal); continue; }
                if (mode == Default && !needAddresses) continue;

                IPAddress[] found;
                try { found = resolve(host); }
                catch (Exception ex) { warnings.Add($"Could not resolve endpoint {host}: {ex.Message}"); continue; }
                var pick = Choose(found, mode, routable);
                if (pick == null) { warnings.Add($"Endpoint {host} has no usable address."); continue; }

                var text = pick.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{pick}]:{port}" : $"{pick}:{port}";
                lines[i] = "Endpoint = " + text + (cr ? "\r" : "");
                changed = true;
                Add(addresses, pick);
                notes.Add($"Endpoint {host} -> {pick}");
                if (mode == PreferV6 && pick.AddressFamily != AddressFamily.InterNetworkV6)
                    notes.Add($"No reachable IPv6 address for {host}; using IPv4.");
            }
            return new Result(changed ? string.Join("\n", lines) : conf, addresses, notes, warnings);
        }

        public static IPAddress? Choose(IReadOnlyList<IPAddress> found, string mode, Func<IPAddress, bool> routable)
        {
            var usable = found.Where(a => a.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6).ToList();
            var wireGuard = usable.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? usable.FirstOrDefault();
            return Normalize(mode) switch
            {
                PreferV6 => usable.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetworkV6 && routable(a)) ?? wireGuard,
                Windows  => usable.FirstOrDefault(),
                _        => wireGuard,
            };
        }

        // "host:port" or "[v6]:port".
        private static bool TrySplit(string value, out string host, out int port)
        {
            host = ""; port = 0;
            int colon = value.LastIndexOf(':');
            if (colon <= 0 || !int.TryParse(value[(colon + 1)..], out port) || port is < 1 or > 65535) return false;
            host = value[..colon];
            if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
            return host.Length > 0;
        }

        private static void Add(List<string> list, IPAddress address)
        {
            var text = address.ToString();
            int zone = text.IndexOf('%');   // the firewall takes no zone id
            if (zone >= 0) text = text[..zone];
            if (list.Count < MaxAddresses && !list.Contains(text)) list.Add(text);
        }

        /// <summary>True when Windows has a route to the address (connecting a UDP socket sends nothing).</summary>
        private static bool HasRoute(IPAddress address)
        {
            try
            {
                using var s = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                s.Connect(address, 51820);
                return true;
            }
            catch { return false; }
        }

        public static (int pass, int fail, List<string> failures) RunSelfTest()
        {
            int pass = 0; var fails = new List<string>();
            void Check(bool ok, string what) { if (ok) pass++; else fails.Add(what); }

            var v4 = IPAddress.Parse("203.0.113.5");
            var v6 = IPAddress.Parse("2001:db8::5");
            IPAddress[] Dual(string _) => new[] { v6, v4 };
            bool Yes(IPAddress _) => true;
            string Conf(string ep) => "[Interface]\r\nPrivateKey = a=\r\n\r\n[Peer]\r\nPublicKey = b=\r\nEndpoint = " + ep + "\r\nAllowedIPs = 0.0.0.0/0\r\n";
            var named = Conf("vpn.example.com:51820");

            var r = Prepare(named, Default, false, _ => throw new Exception("must not be called"), Yes);
            Check(r.Conf == named && r.AddressList == null && r.Warnings.Count == 0, "default without kill switch: untouched, no lookup");
            r = Prepare(named, Default, true, Dual, Yes);
            Check(r.Conf == Conf("203.0.113.5:51820") && r.AddressList == "203.0.113.5", "default with kill switch: IPv4 first, written into the config");
            r = Prepare(named, PreferV6, false, Dual, Yes);
            Check(r.Conf == Conf("[2001:db8::5]:51820") && r.AddressList == "2001:db8::5", "ipv6: bracketed IPv6 address");
            r = Prepare(named, PreferV6, false, Dual, a => a.AddressFamily == AddressFamily.InterNetwork);
            Check(r.AddressList == "203.0.113.5" && r.Notes.Count == 2, "ipv6 without an IPv6 route: IPv4, and says so");
            r = Prepare(named, PreferV6, false, _ => new[] { v6 }, _ => false);
            Check(r.AddressList == "2001:db8::5", "an IPv6-only name is used even without a route check passing");
            Check(Prepare(named, Windows, false, Dual, Yes).AddressList == "2001:db8::5", "windows: first address as returned");
            Check(Prepare(named, Windows, false, _ => new[] { v4, v6 }, Yes).AddressList == "203.0.113.5", "windows: keeps the Windows order");
            r = Prepare(named, PreferV6, true, _ => throw new Exception("no such host"), Yes);
            Check(r.Conf == named && r.AddressList == null && r.Warnings.Count == 1, "lookup failure: host name stays, warning");
            r = Prepare(named, Default, true, _ => Array.Empty<IPAddress>(), Yes);
            Check(r.Conf == named && r.Warnings.Count == 1, "no address: host name stays, warning");
            var lit = Conf("[2001:db8::9]:51820");
            r = Prepare(lit, PreferV6, true, _ => throw new Exception("must not be called"), Yes);
            Check(r.Conf == lit && r.AddressList == "2001:db8::9", "literal IPv6: kept, address reported");
            Check(Prepare(Conf("198.51.100.1:51820"), Default, false).AddressList == "198.51.100.1", "literal IPv4: address reported");
            r = Prepare(Conf("de.example.com:51820 # office"), Default, true, Dual, Yes);
            Check(r.AddressList == "203.0.113.5", "hex-looking name with a trailing comment");
            var two = Conf("a.example:1") + "[Peer]\r\nPublicKey = c=\r\nEndpoint = 198.51.100.7:2\r\n";
            Check(Prepare(two, Default, true, Dual, Yes).AddressList == "203.0.113.5,198.51.100.7", "every peer's address is reported");
            Check(Prepare("[Interface]\nEndpoint = x.example:1\n", PreferV6, true, Dual, Yes).AddressList == null, "Endpoint outside [Peer] is ignored");
            Check(Normalize(null) == Default && Normalize(" IPv6 ") == PreferV6 && Normalize("banana") == Default, "normalize");

            return (pass, fails.Count, fails);
        }
    }
}
