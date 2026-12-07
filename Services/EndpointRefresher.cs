using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;

namespace MasselGUARD.Services
{
    /// <summary>Decides when a peer is stuck: it keeps sending, nothing comes back, and the handshake is
    /// old (WireGuard renews it about every two minutes while data is sent) or predates a network change.
    /// An idle tunnel sends nothing and is never "stuck". Pure.</summary>
    public sealed class StallDetector
    {
        public static readonly TimeSpan SendingFor    = TimeSpan.FromSeconds(30);
        public static readonly TimeSpan MaxPause      = TimeSpan.FromSeconds(60);   // a longer silence starts over
        public static readonly TimeSpan StaleAfter    = TimeSpan.FromSeconds(150);
        public static readonly TimeSpan NetworkWindow = TimeSpan.FromMinutes(3);

        private bool _seen;
        private long _tx, _rx;
        private DateTime? _handshake, _sendingSince, _lastSent;

        /// <summary>True when the last observation showed life (something received or a new handshake).</summary>
        public bool Progressed { get; private set; }

        public bool Observe(DateTime now, PeerState p, DateTime? networkChangedAt)
        {
            Progressed = _seen && (p.RxBytes > _rx || p.LastHandshakeUtc != _handshake);
            bool sent = _seen && p.TxBytes > _tx;
            _seen = true; _tx = p.TxBytes; _rx = p.RxBytes; _handshake = p.LastHandshakeUtc;

            if (Progressed) _sendingSince = null;
            else if (sent)
            {
                // Only an unbroken run of unanswered sends counts: one last packet and then
                // silence is normal, and so is the first packet after a long pause.
                if (_sendingSince == null || now - _lastSent > MaxPause) _sendingSince = now;
                _lastSent = now;
            }
            if (!sent || _sendingSince == null || now - _sendingSince < SendingFor) return false;

            bool stale = p.LastHandshakeUtc == null || now - p.LastHandshakeUtc >= StaleAfter;
            bool moved = networkChangedAt is { } n && now - n < NetworkWindow
                         && (p.LastHandshakeUtc == null || p.LastHandshakeUtc < n);
            return stale || moved;
        }

        /// <summary>Something was changed: give it a full period before judging again.</summary>
        public void Restart() => _sendingSince = null;
    }

    /// <summary>
    /// Keeps a connected tunnel's server address working without tearing the tunnel down. When a peer is
    /// stuck it tries the other addresses the name had at connect time, then looks the name up again (a
    /// full tunnel blocks that lookup while it is stuck), and asks for a reconnect as the last resort.
    /// Only peers whose endpoint is a host name are watched. WPF-free, CLI-shared, self-tested.
    /// </summary>
    public sealed class EndpointRefresher
    {
        /// <summary>After every option was tried, the round starts again this much later.</summary>
        public static readonly TimeSpan RetryRound = TimeSpan.FromMinutes(5);

        private sealed class Peer
        {
            public string PublicKey = "", Host = "";
            public int Port;
            public List<IPAddress> Saved = new();
            public readonly HashSet<string> Tried = new();
            public readonly StallDetector Detector = new();
            public DateTime? GaveUpAt;
        }

        private sealed class Tunnel
        {
            public string Mode = EndpointResolver.Default;
            public readonly List<Peer> Peers = new();
        }

        private readonly Dictionary<string, Tunnel> _tunnels = new(StringComparer.OrdinalIgnoreCase);
        private readonly ITunnelOps _ops;
        private readonly Func<string, IPAddress[]> _resolve;
        private readonly Func<IPAddress, bool> _routable;
        private readonly object _lock = new();
        private DateTime? _networkChangedAt;

        public EndpointRefresher(ITunnelOps ops, Func<string, IPAddress[]>? resolve = null, Func<IPAddress, bool>? routable = null)
        {
            _ops = ops;
            _resolve = resolve ?? Dns.GetHostAddresses;
            _routable = routable ?? EndpointResolver.HasRoute;
        }

        public bool IsWatching(string tunnelName) { lock (_lock) return _tunnels.ContainsKey(tunnelName); }

        public void NetworkChanged(DateTime now) { lock (_lock) _networkChangedAt = now; }

        public void Forget(string tunnelName) { lock (_lock) _tunnels.Remove(tunnelName); }

        /// <summary>Call before connecting, while name lookup is not yet affected by the tunnel.</summary>
        public void Watch(string tunnelName, string conf, string mode)
        {
            var t = new Tunnel { Mode = EndpointResolver.Normalize(mode) };
            foreach (var (key, host, port) in HostPeers(conf))
            {
                var peer = new Peer { PublicKey = key, Host = host, Port = port };
                try { peer.Saved = _resolve(host).ToList(); } catch { }
                t.Peers.Add(peer);
            }
            lock (_lock)
            {
                if (t.Peers.Count == 0) _tunnels.Remove(tunnelName);
                else _tunnels[tunnelName] = t;
            }
        }

        public enum Outcome { Fine, Unreadable, Switched, NeedsReconnect, Exhausted }

        /// <param name="beforeSwitch">receives every peer address that will be in use (for the kill switch)</param>
        public Outcome Check(string tunnelName, DateTime now, Action<IReadOnlyList<string>>? beforeSwitch, Action<string> log)
        {
            Tunnel? t;
            DateTime? moved;
            lock (_lock) { _tunnels.TryGetValue(tunnelName, out t); moved = _networkChangedAt; }
            if (t == null) return Outcome.Fine;
            var states = _ops.GetPeers(tunnelName);
            if (states == null) return Outcome.Unreadable;

            var result = Outcome.Fine;
            foreach (var peer in t.Peers)
            {
                var state = states.FirstOrDefault(s => s.PublicKey == peer.PublicKey);
                if (state == null) continue;
                bool stuck = peer.Detector.Observe(now, state, moved);
                if (peer.Detector.Progressed) { peer.Tried.Clear(); peer.GaveUpAt = null; }
                if (!stuck) continue;

                if (peer.GaveUpAt is { } gaveUp)
                {
                    if (now - gaveUp < RetryRound) continue;
                    peer.Tried.Clear(); peer.GaveUpAt = null;
                }
                if (state.Address != null) peer.Tried.Add(state.Address);

                var next = Pick(peer.Saved, t.Mode, peer.Tried);
                if (next == null)
                {
                    try
                    {
                        var fresh = _resolve(peer.Host).ToList();
                        if (fresh.Count > 0) peer.Saved = fresh;
                        next = Pick(peer.Saved, t.Mode, peer.Tried);
                    }
                    catch (Exception ex) { log($"Could not look up {peer.Host} again: {ex.Message}"); }
                }
                if (next == null)
                {
                    peer.GaveUpAt = now;
                    result = Outcome.NeedsReconnect;
                    continue;
                }

                peer.Tried.Add(next.ToString());
                peer.Detector.Restart();
                var inUse = states.Select(s => s.PublicKey == peer.PublicKey ? next.ToString() : s.Address)
                                  .Where(a => a != null).Select(a => a!).Distinct().ToList();
                beforeSwitch?.Invoke(inUse);
                if (_ops.SetPeerEndpoint(tunnelName, peer.PublicKey, next.ToString(), peer.Port, out var err))
                {
                    log($"No reply from {peer.Host} at {state.Address ?? "?"}; now trying {next}.");
                    if (result == Outcome.Fine) result = Outcome.Switched;
                }
                else log($"Could not change the endpoint of {peer.Host}: {err}");
            }
            return result;
        }

        /// <summary>The next address worth trying under the IP version setting; null when none is left.</summary>
        private IPAddress? Pick(IReadOnlyList<IPAddress> found, string mode, HashSet<string> tried)
        {
            var open = found.Where(a => a.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                            .Where(a => !tried.Contains(a.ToString()) && _routable(a)).ToList();
            return EndpointResolver.Choose(open, mode, _routable);
        }

        /// <summary>The peers of a config whose endpoint is a host name.</summary>
        internal static List<(string key, string host, int port)> HostPeers(string conf)
        {
            var list = new List<(string, string, int)>();
            string? key = null, host = null;
            int port = 0;
            bool inPeer = false;
            void Flush()
            {
                if (inPeer && key != null && host != null) list.Add((key, host, port));
                key = null; host = null;
            }
            foreach (var raw in conf.Split('\n'))
            {
                int hash = raw.IndexOf('#');
                var line = (hash >= 0 ? raw[..hash] : raw).Trim();
                if (line.StartsWith('[')) { Flush(); inPeer = line.Equals("[Peer]", StringComparison.OrdinalIgnoreCase); continue; }
                int eq = line.IndexOf('=');
                if (!inPeer || eq <= 0) continue;
                var name = line[..eq].Trim();
                var value = line[(eq + 1)..].Trim();
                if (name.Equals("PublicKey", StringComparison.OrdinalIgnoreCase)) key = value;
                else if (name.Equals("Endpoint", StringComparison.OrdinalIgnoreCase))
                {
                    int colon = value.LastIndexOf(':');
                    if (colon <= 0 || !int.TryParse(value[(colon + 1)..], out port) || port is < 1 or > 65535) continue;
                    var h = value[..colon].Trim('[', ']');
                    if (h.Length > 0 && !IPAddress.TryParse(h, out _)) host = h;
                }
            }
            Flush();
            return list;
        }

        public static (int pass, int fail, List<string> failures) RunSelfTest()
        {
            int pass = 0; var fails = new List<string>();
            void Check(bool ok, string what) { if (ok) pass++; else fails.Add(what); }

            var t0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            DateTime At(int s) => t0.AddSeconds(s);
            var key = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
            PeerState State(long tx, long rx, DateTime? hs, string addr = "203.0.113.5") => new(key, addr, 51820, tx, rx, hs);

            var d = new StallDetector();
            d.Observe(At(0), State(10, 10, At(0)), null);
            Check(!d.Observe(At(600), State(10, 10, At(0)), null), "idle with an old handshake is not stuck");
            Check(!d.Observe(At(605), State(20, 10, At(0)), null), "sending only just started");
            Check(d.Observe(At(640), State(30, 10, At(0)), null), "sending for 30 s, nothing back, old handshake: stuck");
            Check(!d.Observe(At(645), State(40, 11, At(0)), null) && d.Progressed, "something received: fine again");
            d = new StallDetector();
            d.Observe(At(0), State(10, 10, At(0)), null);
            d.Observe(At(10), State(20, 10, At(0)), null);
            Check(!d.Observe(At(50), State(30, 10, At(0)), null), "fresh handshake: not stuck");
            Check(d.Observe(At(55), State(40, 10, At(0)), At(8)), "fresh handshake from before a network change: stuck");
            d = new StallDetector();
            d.Observe(At(0), State(10, 10, At(0)), null);
            d.Observe(At(5), State(20, 10, At(0)), null);
            Check(!d.Observe(At(400), State(20, 10, At(0)), null), "one unanswered packet, then silence: not stuck");
            Check(!d.Observe(At(405), State(30, 10, At(0)), null), "first packet after a long pause starts over");

            // The wire format.
            var update = WireGuardApi.BuildEndpointUpdate(Convert.FromBase64String(key), IPAddress.Parse("203.0.113.9"), 51820);
            var back = WireGuardApi.Parse(update, update.Length);
            Check(update.Length == 216 && back is { Count: 1 } && back[0].PublicKey == key && back[0].Address == "203.0.113.9" && back[0].Port == 51820, "v4 endpoint update reads back");
            Check(update[80] == (1 | 8 | 128) && update[0] == 0, "flags: update this peer's endpoint only, nothing on the interface");
            update = WireGuardApi.BuildEndpointUpdate(Convert.FromBase64String(key), IPAddress.Parse("2001:db8::9"), 443);
            back = WireGuardApi.Parse(update, update.Length);
            Check(back is { Count: 1 } && back[0].Address == "2001:db8::9" && back[0].Port == 443, "v6 endpoint update reads back");
            Check(WireGuardApi.Parse(update, 100) == null, "a short buffer is refused");

            var conf = "[Interface]\nPrivateKey = a\n[Peer]\nPublicKey = " + key + "\nEndpoint = vpn.example.com:51820\n[Peer]\nPublicKey = b\nEndpoint = 198.51.100.1:1\n";
            var hp = HostPeers(conf);
            Check(hp.Count == 1 && hp[0].host == "vpn.example.com" && hp[0].port == 51820 && hp[0].key == key, "only host-name peers are watched");

            var v4 = IPAddress.Parse("203.0.113.5");
            var v6 = IPAddress.Parse("2001:db8::5");
            var moved4 = IPAddress.Parse("203.0.113.77");
            var answers = new[] { v6, v4 };
            bool lookupFails = false;
            var ops = new FakeOps();
            var logs = new List<string>();
            var allowed = new List<string>();
            EndpointRefresher New(string mode)
            {
                var r = new EndpointRefresher(ops, _ => lookupFails ? throw new Exception("blocked") : answers, _ => true);
                r.Watch("t", conf, mode);
                return r;
            }
            Outcome Stuck(EndpointRefresher r, int from, string current)
            {
                long tx = from + 100;
                Outcome o = Outcome.Fine;
                foreach (var s in new[] { 0, 5, 40 })
                {
                    ops.Peers = new List<PeerState> { new(key, current, 51820, tx += 10, 1, At(-1000)) };
                    o = r.Check("t", At(from + s), a => { allowed.Clear(); allowed.AddRange(a); }, logs.Add);
                }
                return o;
            }

            var rf = New("ipv6");
            Check(Stuck(rf, 0, "2001:db8::5") == Outcome.Switched && ops.Calls.Contains($"tunnel.setendpoint t {v4}:51820"), "stuck on IPv6: switches to the saved IPv4 address");
            Check(allowed.SequenceEqual(new[] { v4.ToString() }), "the kill switch is told the new address first");

            answers = new[] { v4 };
            rf = New("default");
            answers = new[] { moved4 };
            ops.Calls.Clear();
            Check(Stuck(rf, 0, v4.ToString()) == Outcome.Switched && ops.Calls.Contains($"tunnel.setendpoint t {moved4}:51820"), "server moved: looks the name up again");

            answers = new[] { v6, v4 };
            rf = New("ipv6only");
            lookupFails = true;
            ops.Calls.Clear();
            Check(Stuck(rf, 0, v6.ToString()) == Outcome.NeedsReconnect && ops.Calls.Count == 0, "ipv6only never switches to IPv4; lookup blocked: asks for a reconnect");
            Check(Stuck(rf, 100, v6.ToString()) == Outcome.Fine, "after giving up it waits before the next round");
            lookupFails = false;
            Check(new EndpointRefresher(new FakeOps(), _ => answers, _ => true).Check("none", t0, null, logs.Add) == Outcome.Fine, "an unwatched tunnel is left alone");
            rf = New("default");
            ops.Peers = null;
            Check(rf.Check("t", t0, null, logs.Add) == Outcome.Unreadable, "unreadable peers are reported");

            return (pass, fails.Count, fails);
        }
    }
}
