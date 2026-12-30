using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using MasselGUARD.Models;

namespace MasselGUARD.Services
{
    /// <summary>
    /// Abstraction over the two split-tunneling mechanisms (docs/Reference.md section 43):
    /// <list type="bullet">
    ///   <item><see cref="RouteBasedBackend"/> - 4.0.0. Rewrites the peer's <c>AllowedIPs</c>
    ///         so wireguard-NT programs the routes; no packet steering.</item>
    ///   <item><c>WinDivertBackend</c> - later 4.x. Steers per-app flows in user mode;
    ///         leaves <c>AllowedIPs</c> alone. Not implemented in 4.0.0.</item>
    /// </list>
    /// WPF-free and CLI-shared (listed in <c>MasselGUARDcli.csproj</c>).
    /// </summary>
    public interface ISplitTunnelBackend
    {
        /// <summary>Rewrites the plaintext <c>.conf</c> to reflect <paramref name="split"/>.
        /// Route-based backend rewrites <c>AllowedIPs</c>; a per-app backend returns it unchanged.</summary>
        string ApplyToConfig(string plaintextConf, SplitConfig split);

        /// <summary>Ranges that must stay reachable off-tunnel while a kill switch is active
        /// (the excluded set in exclude-mode). Empty for include/off. See docs/Reference.md section 43.</summary>
        IReadOnlyList<string> KillSwitchBypassRanges(SplitConfig split);

        /// <summary>Per-app steering hooks - no-ops for the route-based backend, implemented by
        /// the future WinDivert backend.</summary>
        void OnConnected(string tunnelName, SplitConfig split);
        void OnDisconnected(string tunnelName);
    }

    /// <summary>
    /// 4.0.0 route/IP-based split. Computes an effective <c>AllowedIPs</c> from the config's base
    /// list + the split ranges (<see cref="CidrMath"/>) and writes it back into EVERY <c>[Peer]</c>
    /// section, each peer from its own ranges (issue #83). wireguard-NT does all route programming.
    /// </summary>
    public sealed class RouteBasedBackend : ISplitTunnelBackend
    {
        private static readonly Regex AllowedIpsLine =
            new(@"^\s*AllowedIPs\s*=\s*([^#\r\n]*?)\s*(?:#.*)?$",   // an inline "# comment" is not part of the value (#80)
                RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public string ApplyToConfig(string plaintextConf, SplitConfig split)
        {
            if (plaintextConf == null) return plaintextConf!;
            if (split == null || !split.HasRouteSplit) return plaintextConf;

            // No AllowedIPs line anywhere: compute from an empty base (CidrMath treats that as a
            // full tunnel in exclude mode) and let Patch add the line to the [Peer] section.
            if (!AllowedIpsLine.IsMatch(plaintextConf))
            {
                var fromEmpty = CidrMath.ComputeEffectiveAllowedIPs("", split.Mode, split.Ranges);
                if (string.IsNullOrEmpty(fromEmpty)) return plaintextConf;
                return Cli.WireGuardConf.Patch(plaintextConf,
                    new Dictionary<string, string> { ["AllowedIPs"] = fromEmpty });
            }

            return RewritePerPeer(plaintextConf, split);
        }

        /// <summary>Applies the split to EVERY [Peer] section on its own (issue #83): each peer's
        /// AllowedIPs (all its AllowedIPs lines together, since WireGuard adds them up) is run through
        /// <see cref="CidrMath.ComputeEffectiveAllowedIPs"/> and written back on that peer's first
        /// AllowedIPs line; its further AllowedIPs lines are dropped. A peer without an AllowedIPs line
        /// routes nothing and is left alone. Line endings are kept.</summary>
        private static string RewritePerPeer(string conf, SplitConfig split)
        {
            var lines = new List<string>(conf.Split('\n'));

            // Group the AllowedIPs line indexes by section: a new group starts at every [Peer] header.
            var groups  = new List<List<int>>();
            List<int>? current = null;
            for (int i = 0; i < lines.Count; i++)
            {
                var t = lines[i].Trim();
                if (t.StartsWith("[", StringComparison.Ordinal))
                {
                    current = t.Equals("[Peer]", StringComparison.OrdinalIgnoreCase) ? new List<int>() : null;
                    if (current != null) groups.Add(current);
                    continue;
                }
                if (current != null && AllowedIpsLine.IsMatch(lines[i])) current.Add(i);
            }

            var drop = new HashSet<int>();
            foreach (var idx in groups)
            {
                if (idx.Count == 0) continue;
                var values = new List<string>();
                foreach (var i in idx)
                {
                    var v = AllowedIpsLine.Match(lines[i]).Groups[1].Value.Trim();
                    if (v.Length > 0) values.Add(v);
                }
                var effective = CidrMath.ComputeEffectiveAllowedIPs(string.Join(", ", values), split.Mode, split.Ranges);
                var eol = lines[idx[0]].EndsWith("\r", StringComparison.Ordinal) ? "\r" : "";
                lines[idx[0]] = $"AllowedIPs = {effective}{eol}";
                for (int k = 1; k < idx.Count; k++) drop.Add(idx[k]);
            }

            var outLines = new List<string>(lines.Count);
            for (int i = 0; i < lines.Count; i++) if (!drop.Contains(i)) outLines.Add(lines[i]);
            return string.Join("\n", outLines);
        }

        public IReadOnlyList<string> KillSwitchBypassRanges(SplitConfig split)
        {
            if (split != null &&
                string.Equals(split.Mode, "exclude", StringComparison.OrdinalIgnoreCase))
                return new List<string>(split.Ranges);
            return Array.Empty<string>();
        }

        // Route-based split needs no packet steering - wireguard-NT owns the routes.
        public void OnConnected(string tunnelName, SplitConfig split) { }
        public void OnDisconnected(string tunnelName) { }

        // ── Self-test (run via `MasselGUARDcli selftest`) ───

        /// <summary>Verifies the conf-rewrite integration end to end. Returns (passed, failed, msgs).</summary>
        public static (int passed, int failed, List<string> failures) SelfTest()
        {
            int passed = 0, failed = 0;
            var failures = new List<string>();
            var backend  = new RouteBasedBackend();

            const string conf =
                "[Interface]\n" +
                "PrivateKey = ABC\n" +
                "Address = 10.9.0.2/32\n" +
                "DNS = 1.1.1.1\n\n" +
                "[Peer]\n" +
                "PublicKey = DEF\n" +
                "Endpoint = vpn.example.com:51820\n" +
                "AllowedIPs = 0.0.0.0/0, ::/0\n" +
                "PersistentKeepalive = 25\n";

            string AllowedOf(string c)
            {
                var m = AllowedIpsLine.Match(c);
                return m.Success ? m.Groups[1].Value.Trim() : "(none)";
            }

            void Check(string label, bool ok, string? detail = null)
            {
                if (ok) passed++;
                else { failed++; failures.Add($"{label}{(detail != null ? ": " + detail : "")}"); }
            }

            // off → conf untouched
            var offCfg = new SplitConfig { Mode = "off", Ranges = new[] { "10.0.0.0/8" } };
            Check("backend-off-unchanged", backend.ApplyToConfig(conf, offCfg) == conf);

            // no ranges → conf untouched (HasRouteSplit false)
            var emptyCfg = new SplitConfig { Mode = "exclude", Ranges = new string[0] };
            Check("backend-noranges-unchanged", backend.ApplyToConfig(conf, emptyCfg) == conf);

            // include → AllowedIPs becomes just the includes; other lines survive
            var incCfg  = new SplitConfig { Mode = "include", Ranges = new[] { "10.0.0.0/8" } };
            var incOut  = backend.ApplyToConfig(conf, incCfg);
            Check("backend-include-allowedips", AllowedOf(incOut) == "10.0.0.0/8", AllowedOf(incOut));
            Check("backend-include-keeps-endpoint", incOut.Contains("Endpoint = vpn.example.com:51820"));
            Check("backend-include-keeps-privkey",  incOut.Contains("PrivateKey = ABC"));
            Check("backend-include-keeps-keepalive",incOut.Contains("PersistentKeepalive = 25"));

            // exclude → AllowedIPs no longer routes the excluded block, v6 preserved
            var excCfg = new SplitConfig { Mode = "exclude", Ranges = new[] { "10.0.0.0/8" } };
            var excOut = backend.ApplyToConfig(conf, excCfg);
            var excAllowed = AllowedOf(excOut);
            Check("backend-exclude-drops-10", !excAllowed.Contains("10.0.0.0/8") && excAllowed.Contains("11.0.0.0/8"),
                  excAllowed);
            Check("backend-exclude-keeps-v6", excAllowed.Contains("::/0"));

            // an inline comment after AllowedIPs is not read as a range (issue #80)
            var commented = conf.Replace("AllowedIPs = 0.0.0.0/0, ::/0\n", "AllowedIPs = 0.0.0.0/0, ::/0 # full tunnel\n");
            Check("backend-inline-comment-base", AllowedOf(commented) == "0.0.0.0/0, ::/0", AllowedOf(commented));
            var comOut = backend.ApplyToConfig(commented, excCfg);
            Check("backend-inline-comment-exclude", AllowedOf(comOut).Contains("11.0.0.0/8") && AllowedOf(comOut).Contains("::/0"),
                  AllowedOf(comOut));

            // Multi-peer (#83): every peer gets the split, each from its own AllowedIPs.
            const string multi =
                "[Interface]\n" +
                "PrivateKey = ABC\n" +
                "Address = 10.9.0.2/32\n\n" +
                "[Peer]\n" +
                "PublicKey = P1\n" +
                "AllowedIPs = 0.0.0.0/0\n\n" +
                "[Peer]\n" +
                "PublicKey = P2\n" +
                "AllowedIPs = 10.0.0.0/8, 192.168.50.0/24\n";
            List<string> AllAllowed(string c)
            {
                var list = new List<string>();
                foreach (Match mm in AllowedIpsLine.Matches(c)) list.Add(mm.Groups[1].Value.Trim());
                return list;
            }
            var mExc = AllAllowed(backend.ApplyToConfig(multi,
                new SplitConfig { Mode = "exclude", Ranges = new[] { "10.20.0.0/16" } }));
            Check("multi-exclude-two-lines", mExc.Count == 2, string.Join(" | ", mExc));
            Check("multi-exclude-peer1", mExc.Count == 2 && !mExc[0].Contains("10.0.0.0/8") && mExc[0].Contains("11.0.0.0/8")
                  && !mExc[0].Contains("10.20.0.0"), mExc.Count > 0 ? mExc[0] : null);
            Check("multi-exclude-peer2", mExc.Count == 2 && !mExc[1].Contains("10.0.0.0/8") && mExc[1].Contains("10.0.0.0/12")
                  && mExc[1].Contains("192.168.50.0/24") && !mExc[1].Contains("0.0.0.0/0"), mExc.Count > 1 ? mExc[1] : null);
            var mInc = AllAllowed(backend.ApplyToConfig(multi,
                new SplitConfig { Mode = "include", Ranges = new[] { "192.168.50.0/24" } }));
            Check("multi-include-peer1", mInc.Count == 2 && mInc[0] == "192.168.50.0/24", mInc.Count > 0 ? mInc[0] : null);
            Check("multi-include-peer2", mInc.Count == 2 && mInc[1] == "192.168.50.0/24", mInc.Count > 1 ? mInc[1] : null);

            // One peer with two AllowedIPs lines: WireGuard adds them up, so they are merged into the first line.
            const string twoLines =
                "[Interface]\r\nPrivateKey = ABC\r\n\r\n[Peer]\r\nPublicKey = P1\r\n" +
                "AllowedIPs = 10.0.0.0/8\r\nAllowedIPs = 172.16.0.0/12\r\nEndpoint = 1.2.3.4:51820\r\n";
            var tlOut = backend.ApplyToConfig(twoLines,
                new SplitConfig { Mode = "exclude", Ranges = new[] { "10.0.0.0/9" } });
            var tl = AllAllowed(tlOut);
            Check("twolines-merged", tl.Count == 1 && tl[0].Contains("10.128.0.0/9") && tl[0].Contains("172.16.0.0/12"),
                  string.Join(" | ", tl));
            Check("twolines-keeps-crlf", tlOut.Contains("AllowedIPs = 10.128.0.0/9, 172.16.0.0/12\r\nEndpoint = 1.2.3.4:51820\r\n"), tlOut);

            // No AllowedIPs line at all: exclude carves from a full tunnel and the line is added.
            const string noLine = "[Interface]\nPrivateKey = ABC\n\n[Peer]\nPublicKey = P1\n";
            var nl = AllAllowed(backend.ApplyToConfig(noLine,
                new SplitConfig { Mode = "exclude", Ranges = new[] { "10.0.0.0/8" } }));
            Check("noline-added", nl.Count == 1 && nl[0].Contains("11.0.0.0/8") && nl[0].Contains("::/0"),
                  string.Join(" | ", nl));

            // bypass ranges: excludes only in exclude mode
            Check("backend-bypass-exclude", backend.KillSwitchBypassRanges(excCfg).Count == 1);
            Check("backend-bypass-include", backend.KillSwitchBypassRanges(incCfg).Count == 0);
            Check("backend-bypass-off",     backend.KillSwitchBypassRanges(offCfg).Count == 0);

            return (passed, failed, failures);
        }
    }
}
