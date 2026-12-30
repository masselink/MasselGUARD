using System;
using System.Collections.Generic;
using System.Linq;

namespace MasselGUARD.Services
{
    /// <summary>The part of Windows Firewall the kill switch uses, so the logic can be tested without it.</summary>
    public interface IFirewall
    {
        List<string> RuleNames();
        string? Description(string ruleName);
        void Add(string name, string? remoteAddr = null, string? iface = null, int protocol = 256, string? description = null);
        void Remove(string name);
        int GetDefaultOutbound(int profile);
        void SetDefaultOutbound(int profile, int action);
        /// <summary>True when a group policy overrides the local firewall settings, so what we set has no effect.</summary>
        bool GroupPolicyOverrides();
    }

    /// <summary>
    /// Manages a kill-switch via Windows Firewall: when active, all outbound traffic
    /// is blocked except through the WireGuard tunnel interface and the endpoint IP.
    ///
    /// The state lives in the firewall rules themselves, not in this object: the window, the
    /// service and each run of the CLI are separate processes, and any of them must be able
    /// to take away what another one set up. The global block policy is applied with the first
    /// tunnel and put back when no tunnel has rules any more; what it replaced is written in the
    /// loopback rule's description.
    ///
    /// Kill switch mode "Always" adds a standing block (issue #75): the hold rule keeps the global block in
    /// place while no tunnel is connected, so a failed connect, a switch between tunnels or the time before
    /// the first connect never leave traffic open. The block then goes only when the hold is released too.
    /// </summary>
    public class KillSwitchService : IKillSwitchOps
    {
        private readonly LogService  _log;
        private readonly IFirewall?  _testFirewall;
        private readonly Func<string, bool> _isRunning;
        private readonly object      _lock = new();

        // Saved per-profile outbound actions (1 = Allow, 0 = Block), for a loopback rule
        // without a description (written by an older version).
        private int[]? _saved;

        private const string Prefix   = "MasselGUARD_KS_";
        private const string Loopback = Prefix + "Allow_Loopback";
        private const string WgRule   = Prefix + "Allow_WG_";
        private const string EpRule   = Prefix + "Allow_EP_";
        private const string SplitRule = Prefix + "Allow_Split_";
        // The standing block of mode "Always". An allow rule for loopback like the one above (a rule must
        // allow something); its presence is what counts.
        private const string HoldRule = Prefix + "Hold";
        private const string SavedKey = "saved=";
        private const int    Allow    = 1;            // NET_FW_ACTION_ALLOW
        private const int    Block    = 0;            // NET_FW_ACTION_BLOCK
        private const int    UDP      = 17;
        // IPv4 only: Windows Firewall refuses ::1 in a rule (and does not filter loopback anyway).
        private const string LoopbackAddresses = "127.0.0.0/8";

        // NET_FW_PROFILE_TYPE2_ values: domain, private, public
        private static readonly int[] Profiles = { 1, 2, 4 };

        public KillSwitchService(LogService log) : this(log, null, null) { }

        internal KillSwitchService(LogService log, IFirewall? firewall, Func<string, bool>? isRunning)
        {
            _log = log;
            _testFirewall = firewall;
            _isRunning = isRunning ?? TunnelDll.IsRunning;
        }

        private IFirewall? Open() => _testFirewall ?? ComFirewall.Open();

        // ── Startup cleanup ───────────────────────────────────────────────────

        /// <summary>
        /// Removes what is left of the kill switch for tunnels that are no longer running
        /// (crash, reboot). Rules of a tunnel that is still up stay: it may have been
        /// connected by the CLI. The outbound default is put back when no tunnel keeps rules.
        /// </summary>
        public void CleanupStaleRules()
        {
            try
            {
                lock (_lock)
                {
                    var fw = Open();
                    if (fw == null) return;

                    var mine = OurRules(fw);
                    if (mine.Count == 0) return;   // never lower a block-outbound policy somebody else set

                    int removed = 0;
                    foreach (var tunnel in TunnelsWithRules(mine))
                        if (!_isRunning(tunnel)) removed += RemoveTunnelRules(fw, tunnel);

                    // A hold stays: whoever started us decides with Hold / ReleaseHold from the current settings.
                    var left = OurRules(fw);
                    if (TunnelsWithRules(left).Count == 0 && !HasHold(left)) removed += RemoveEverything(fw);
                    if (removed > 0)
                        _log.Debug($"[KillSwitch] Removed {removed} stale rule(s).");
                }
            }
            catch (Exception ex)
            {
                _log.Debug($"[KillSwitch] CleanupStaleRules: {ex.Message}");
            }
        }

        // ── Public API ────────────────────────────────────────────────────────

        /// <summary>Turns the kill switch on for a tunnel. Returns null when the block and every rule
        /// are in place, otherwise what is missing; that is logged as a warning, never as "Enabled".</summary>
        public string? Enable(string tunnelName, string? endpointIp,   // one address, or several comma-separated
                              IReadOnlyList<string>? bypassRanges = null)
        {
            string? problem;
            try
            {
                lock (_lock)
                {
                    var fw = Open();
                    if (fw == null)
                        problem = "Windows Firewall could not be opened";
                    else
                    {
                        var notBlocked = ApplyGlobalBlock(fw);
                        RemoveTunnelRules(fw, tunnelName);   // a reconnect may have another endpoint address
                        AddTunnelRules(fw, tunnelName, endpointIp, bypassRanges);
                        problem = BlockProblem(fw, notBlocked);
                    }
                }
            }
            catch (Exception ex)
            {
                bool blocking = false;
                try { var f = Open(); blocking = f != null && OurRules(f).Contains(Loopback, StringComparer.OrdinalIgnoreCase); }
                catch { }
                _log.Warn($"[KillSwitch] Enable failed ({tunnelName}): {ex.Message.TrimEnd('.')}. " +
                          (blocking ? "Traffic may be blocked until you disconnect." : "Traffic is NOT protected."));
                return ex.Message.TrimEnd('.');
            }

            if (problem == null)
                _log.Ok($"[KillSwitch] Enabled - {tunnelName}");
            else
                _log.Warn($"[KillSwitch] Not in place for {tunnelName}: {problem}. Traffic is NOT protected.");
            return problem;
        }

        /// <summary>Why the outbound block is not in force, or null when it is.</summary>
        private static string? BlockProblem(IFirewall fw, List<int> notBlocked)
        {
            bool gpo;
            try { gpo = fw.GroupPolicyOverrides(); } catch { gpo = false; }
            if (gpo)
                return "a group policy controls Windows Firewall, so the outbound block set here has no effect";
            if (notBlocked.Count > 0)
                return "Windows did not keep the outbound block on the " + string.Join(", ", notBlocked.Select(ProfileName)) +
                       " profile" + (notBlocked.Count > 1 ? "s" : "");
            return null;
        }

        private static string ProfileName(int profile) => profile switch { 1 => "domain", 2 => "private", 4 => "public", _ => profile.ToString() };

        public void Disable(string tunnelName)
        {
            bool held = false;
            try
            {
                lock (_lock)
                {
                    var fw = Open();
                    if (fw == null) return;
                    int removed = RemoveTunnelRules(fw, tunnelName);
                    var mine = OurRules(fw);
                    held = HasHold(mine);
                    // Nothing to do (and nothing to log) without rules of ours. A block with no
                    // tunnel rules at all (an Enable that failed halfway) is lifted here too,
                    // unless kill switch mode "Always" holds it.
                    if (removed == 0 && (mine.Count == 0 || TunnelsWithRules(mine).Count > 0 || held)) return;
                    if (TunnelsWithRules(mine).Count == 0 && !held) RemoveEverything(fw);
                }
                _log.Ok(held ? $"[KillSwitch] Disabled - {tunnelName}; traffic outside a tunnel stays blocked (kill switch mode Always)."
                             : $"[KillSwitch] Disabled - {tunnelName}");
            }
            catch (Exception ex)
            {
                _log.Warn($"[KillSwitch] Disable failed ({tunnelName}): {ex.Message}");
            }
        }

        public void DisableAll()
        {
            try
            {
                lock (_lock)
                {
                    var fw = Open();
                    if (fw == null || OurRules(fw).Count == 0) return;   // nothing of ours to undo
                    RemoveEverything(fw);
                }
            }
            catch (Exception ex)
            {
                _log.Debug($"[KillSwitch] DisableAll: {ex.Message}");
            }
        }

        public void Hold()
        {
            try
            {
                lock (_lock)
                {
                    var fw = Open();
                    if (fw == null) { _log.Warn("[KillSwitch] Windows Firewall is not available: traffic is NOT blocked."); return; }
                    if (HasHold(OurRules(fw))) return;   // already in place (this process or another one)
                    ApplyGlobalBlock(fw);
                    fw.Add(HoldRule, remoteAddr: LoopbackAddresses, description: "MasselGUARD kill switch mode Always");
                }
                _log.Ok("[KillSwitch] Kill switch mode Always: traffic outside a tunnel is blocked.");
            }
            catch (Exception ex)
            {
                _log.Warn($"[KillSwitch] Could not block traffic (kill switch mode Always): {ex.Message.TrimEnd('.')}.");
            }
        }

        public void ReleaseHold()
        {
            try
            {
                lock (_lock)
                {
                    var fw = Open();
                    if (fw == null || !HasHold(OurRules(fw))) return;
                    fw.Remove(HoldRule);
                    if (TunnelsWithRules(OurRules(fw)).Count == 0) RemoveEverything(fw);
                }
                _log.Ok("[KillSwitch] Kill switch mode Always ended: traffic outside a tunnel is no longer blocked.");
            }
            catch (Exception ex)
            {
                _log.Warn($"[KillSwitch] Could not end the standing block: {ex.Message}");
            }
        }

        /// <summary>Whether the settings ask for the standing block: kill switch mode "Always", tunnels switched on
        /// and at least one local tunnel to connect (without one there would be no way out of the block).</summary>
        public static bool WantsHold(Models.AppConfig cfg) =>
            cfg.EnableTunnels && cfg.KillSwitchMode == "always"
            && cfg.Tunnels.Any(t => string.IsNullOrEmpty(t.Source) || t.Source == "local");

        /// <summary>True while the standing block of mode "Always" is in the firewall.</summary>
        public bool IsHeld()
        {
            try { var fw = Open(); return fw != null && HasHold(OurRules(fw)); }
            catch { return false; }
        }

        public void AllowEndpoint(string tunnelName, string? endpointIp)
        {
            if (string.IsNullOrEmpty(endpointIp)) return;
            try
            {
                lock (_lock)
                {
                    var fw = Open();
                    // Without the block in place nothing is in the way, and a lone allow rule would
                    // only have to be cleaned up.
                    if (fw == null || !OurRules(fw).Contains(Loopback, StringComparer.OrdinalIgnoreCase)) return;
                    RemoveTunnelRules(fw, tunnelName);
                    fw.Add(EpRule + tunnelName, remoteAddr: endpointIp, protocol: UDP);
                }
            }
            catch (Exception ex)
            {
                _log.Debug($"[KillSwitch] AllowEndpoint ({tunnelName}): {ex.Message}");
            }
        }

        /// <summary>The tunnels that have kill-switch rules in the firewall right now.</summary>
        public IReadOnlyList<string> ProtectedTunnels()
        {
            try
            {
                var fw = Open();
                return fw == null ? new List<string>() : TunnelsWithRules(OurRules(fw));
            }
            catch { return new List<string>(); }
        }

        // ── Firewall policy helpers ────────────────────────────────────────────

        private static List<string> OurRules(IFirewall fw)
            => fw.RuleNames().Where(n => n.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)).ToList();

        private static bool HasHold(List<string> rules) => rules.Contains(HoldRule, StringComparer.OrdinalIgnoreCase);

        private static List<string> TunnelsWithRules(List<string> rules)
            => rules.SelectMany(n => new[] { WgRule, EpRule }
                        .Where(p => n.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                        .Select(p => n[p.Length..]))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        /// <summary>Blocks outbound traffic on every profile. Returns the profiles whose outbound
        /// default does not read back as Block afterwards (empty = the block is in place).</summary>
        private List<int> ApplyGlobalBlock(IFirewall fw)
        {
            // Already in place (this process or another one): what it replaced is already recorded.
            // Reading the policy now would only record our own "Block".
            if (!OurRules(fw).Contains(Loopback, StringComparer.OrdinalIgnoreCase))
                SetGlobalBlock(fw);

            var notBlocked = new List<int>();
            foreach (var profile in Profiles)
            {
                bool blocked;
                try { blocked = fw.GetDefaultOutbound(profile) == Block; } catch { blocked = false; }
                if (!blocked) notBlocked.Add(profile);
            }
            return notBlocked;
        }

        private void SetGlobalBlock(IFirewall fw)
        {
            var saved = new int[Profiles.Length];
            for (int i = 0; i < Profiles.Length; i++)
                try { saved[i] = fw.GetDefaultOutbound(Profiles[i]); } catch { saved[i] = Allow; }
            _saved = saved;

            // Allow loopback so local services keep working. Added before the block so the
            // record of the old policy exists as soon as the policy changes.
            fw.Add(Loopback, remoteAddr: LoopbackAddresses, description: SavedKey + string.Join(",", saved));

            foreach (var profile in Profiles)
                try { fw.SetDefaultOutbound(profile, Block); } catch { }
        }

        /// <summary>Puts the outbound default back and removes every rule of ours. Returns how many.</summary>
        private int RemoveEverything(IFirewall fw)
        {
            var saved = ReadSaved(fw.Description(Loopback)) ?? _saved;
            for (int i = 0; i < Profiles.Length; i++)
                try { fw.SetDefaultOutbound(Profiles[i], saved?[i] ?? Allow); } catch { }

            var rules = OurRules(fw);
            foreach (var n in rules)
                try { fw.Remove(n); } catch { }
            _saved = null;
            return rules.Count;
        }

        private static int[]? ReadSaved(string? description)
        {
            if (description == null || !description.StartsWith(SavedKey, StringComparison.Ordinal)) return null;
            var parts = description[SavedKey.Length..].Split(',');
            if (parts.Length != Profiles.Length || !parts.All(p => p is "0" or "1")) return null;
            return parts.Select(int.Parse).ToArray();
        }

        private static void AddTunnelRules(IFirewall fw, string tunnelName, string? endpointIp,
                                           IReadOnlyList<string>? bypassRanges)
        {
            // Allow UDP to the server endpoint IP (WireGuard handshake channel)
            if (!string.IsNullOrEmpty(endpointIp))
                fw.Add(EpRule + tunnelName, remoteAddr: endpointIp, protocol: UDP);

            // Allow all traffic through the WireGuard adapter (identified by adapter friendly name)
            fw.Add(WgRule + tunnelName, iface: Models.TunnelName.Wire(tunnelName));   // the adapter's name has no spaces

            // Split exclude-mode: let the excluded destination ranges out past the global
            // block so they reach the physical NIC instead of being dropped (docs/Reference.md section 43).
            for (int i = 0; i < (bypassRanges?.Count ?? 0); i++)
            {
                var range = bypassRanges![i]?.Trim();
                if (!string.IsNullOrEmpty(range))
                    fw.Add(SplitRule + tunnelName + "_" + i, remoteAddr: range);
            }
        }

        private static int RemoveTunnelRules(IFirewall fw, string tunnelName)
        {
            int removed = 0;
            foreach (var n in OurRules(fw))
            {
                // Exact names only: tunnel names can be prefixes of one another ("a" and "a_1").
                bool mine = n.Equals(WgRule + tunnelName, StringComparison.OrdinalIgnoreCase)
                         || n.Equals(EpRule + tunnelName, StringComparison.OrdinalIgnoreCase)
                         || IsSplitRuleOf(n, tunnelName);
                if (!mine) continue;
                try { fw.Remove(n); removed++; } catch { }
            }
            return removed;
        }

        private static bool IsSplitRuleOf(string rule, string tunnelName)
        {
            var prefix = SplitRule + tunnelName + "_";
            return rule.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && rule.Length > prefix.Length && rule[prefix.Length..].All(char.IsAsciiDigit);
        }

        // ── Windows Firewall (COM) ────────────────────────────────────────────

        /// <summary>The value for a rule's Interfaces property. It must be object[]: Windows
        /// rejects a string[] ("Value does not fall within the expected range").</summary>
        private static object InterfaceList(string iface) => new object[] { iface };

        /// <summary>The Windows Firewall COM API (HNetCfg.FwPolicy2 / HNetCfg.FwRule) via late
        /// binding - no COM reference needed in the project.</summary>
        private sealed class ComFirewall : IFirewall
        {
            private const int AllProf = 2147483647;  // NET_FW_PROFILE2_ALL
            private const int DirOut  = 2;           // NET_FW_RULE_DIR_OUT
            private readonly dynamic _policy;

            private ComFirewall(object policy) { _policy = policy; }

            public static ComFirewall? Open()
            {
                try
                {
                    var type = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
                    var policy = type == null ? null : Activator.CreateInstance(type);
                    return policy == null ? null : new ComFirewall(policy);
                }
                catch { return null; }
            }

            public List<string> RuleNames()
            {
                var names = new List<string>();
                foreach (dynamic rule in _policy.Rules)
                {
                    try { string n = rule.Name; if (n != null) names.Add(n); }
                    catch { }
                }
                return names;
            }

            public string? Description(string ruleName)
            {
                try { return (string?)_policy.Rules.Item(ruleName).Description; }
                catch { return null; }
            }

            public void Add(string name, string? remoteAddr = null, string? iface = null, int protocol = 256, string? description = null)
            {
                // Errors go to the caller: a missing allow rule must never pass unnoticed.
                var ruleType = Type.GetTypeFromProgID("HNetCfg.FwRule")
                    ?? throw new InvalidOperationException("Windows Firewall is not available");
                dynamic rule   = Activator.CreateInstance(ruleType)!;
                rule.Name      = name;
                rule.Direction = DirOut;
                rule.Action    = Allow;
                rule.Enabled   = true;
                rule.Profiles  = AllProf;
                if (description != null) rule.Description     = description;
                if (protocol    != 256)  rule.Protocol        = protocol;
                if (remoteAddr  != null) rule.RemoteAddresses = remoteAddr;
                if (iface       != null) SetInterface(rule, iface);
                _policy.Rules.Add(rule);
            }

            private static void SetInterface(dynamic rule, string iface)
            {
                // Windows refuses a name it does not know yet ("Element not found"), so give a
                // just-created adapter a moment.
                for (int attempt = 1; ; attempt++)
                {
                    try { rule.Interfaces = InterfaceList(iface); return; }
                    catch when (attempt < 10) { System.Threading.Thread.Sleep(300); }
                }
            }

            public void Remove(string name) => _policy.Rules.Remove(name);

            public int GetDefaultOutbound(int profile) => (int)_policy.DefaultOutboundAction[profile];

            public void SetDefaultOutbound(int profile, int action) => _policy.DefaultOutboundAction[profile] = action;

            // NET_FW_MODIFY_STATE_GP_OVERRIDE = 1: group policy settings override the local ones.
            public bool GroupPolicyOverrides() => (int)_policy.LocalPolicyModifyState == 1;
        }

        // ── Self-test ─────────────────────────────────────────────────────────

        private sealed class FakeFirewall : IFirewall
        {
            public readonly List<(string name, string? remote, string? description)> Rules = new();
            public readonly Dictionary<int, int> Outbound = new() { [1] = Allow, [2] = Allow, [4] = Allow };
            public List<string> RuleNames() => Rules.Select(r => r.name).ToList();
            public string? Description(string ruleName) => Rules.FirstOrDefault(r => r.name == ruleName).description;
            public bool RejectInterface;
            public void Add(string name, string? remoteAddr = null, string? iface = null, int protocol = 256, string? description = null)
            {
                if (iface != null && RejectInterface) throw new InvalidOperationException("rejected");
                Rules.Add((name, remoteAddr, description));
            }
            public void Remove(string name) { int i = Rules.FindIndex(r => r.name == name); if (i >= 0) Rules.RemoveAt(i); }
            public int GetDefaultOutbound(int profile) => Outbound[profile];
            public bool IgnoreOutbound, GroupPolicy;
            public void SetDefaultOutbound(int profile, int action) { if (!IgnoreOutbound) Outbound[profile] = action; }
            public bool GroupPolicyOverrides() => GroupPolicy;
            public bool Blocked => Outbound.Values.All(v => v == Block);
            public bool Open => Outbound.Values.All(v => v == Allow);
        }

        public static (int pass, int fail, List<string> failures) RunSelfTest()
        {
            int pass = 0; var fails = new List<string>();
            void Check(bool ok, string what) { if (ok) pass++; else fails.Add(what); }
            var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var fw = new FakeFirewall();
            // Every call below is "another process": a new object that knows nothing but the firewall.
            KillSwitchService New() => new(new LogService(), fw, running.Contains);

            Check(New().Enable("a", "203.0.113.5", new[] { "10.0.0.0/8" }) == null, "enable: reports the kill switch in place");
            Check(fw.Blocked && fw.Rules.Count == 4, "enable: blocks outbound, adds loopback, adapter, endpoint and split rules");
            New().Enable("a_1", "203.0.113.6");
            New().Disable("a");
            Check(fw.Blocked && New().ProtectedTunnels().SequenceEqual(new[] { "a_1" }), "disable from another process: only that tunnel's rules go");
            Check(!fw.Rules.Any(r => r.name.Contains("Split_a_")), "disable: split rules removed");
            New().Disable("a_1");
            Check(fw.Open && fw.Rules.Count == 0, "last tunnel: outbound default restored, nothing left");

            New().Enable("a_1", null, new[] { "10.0.0.0/8" });
            New().Enable("a", null);
            New().Disable("a");
            Check(fw.Rules.Any(r => r.name == SplitRule + "a_1_0"), "a name that is a prefix of another leaves its split rules alone");
            New().DisableAll();
            Check(fw.Open && fw.Rules.Count == 0, "disable all from another process");

            fw.Outbound[4] = Block;   // an administrator's own policy on the public profile
            New().Enable("a", null);
            New().Enable("b", null);
            New().Disable("a");
            New().Disable("b");
            Check(fw.Outbound[1] == Allow && fw.Outbound[2] == Allow && fw.Outbound[4] == Block, "the policy from before the first tunnel comes back");
            New().DisableAll();
            New().CleanupStaleRules();
            New().Disable("a");
            Check(fw.Outbound[4] == Block, "without rules of ours the policy is left alone");
            fw.Outbound[4] = Allow;

            New().Enable("a", "203.0.113.5");
            New().Enable("a", "203.0.113.7");
            Check(fw.Rules.Count(r => r.name == EpRule + "a") == 1 && fw.Rules.Single(r => r.name == EpRule + "a").remote == "203.0.113.7", "enable again: the endpoint rule is replaced");
            New().Enable("Home VPN", null);
            running.Add("Home VPN");
            New().CleanupStaleRules();
            Check(fw.Blocked && New().ProtectedTunnels().SequenceEqual(new[] { "Home VPN" }), "cleanup: keeps a running tunnel, removes the others");
            running.Clear();
            New().CleanupStaleRules();
            Check(fw.Open && fw.Rules.Count == 0, "cleanup: nothing running, everything restored");

            fw.Rules.Add((Loopback, null, null));   // left by an older version: no record
            foreach (var p in Profiles) fw.Outbound[p] = Block;
            New().CleanupStaleRules();
            Check(fw.Open && fw.Rules.Count == 0, "a loopback rule without a record falls back to Allow");

            Check(InterfaceList("a") is object[] and not string[], "the interface list is an object array");
            fw.RejectInterface = true;
            New().Enable("a", "203.0.113.5");
            Check(New().ProtectedTunnels().SequenceEqual(new[] { "a" }), "adapter rule refused: the tunnel is still known");
            New().Disable("a");
            Check(fw.Open && fw.Rules.Count == 0, "adapter rule refused: disconnect lifts the block");
            New().Enable("a", null);
            New().Disable("a");
            Check(fw.Open && fw.Rules.Count == 0, "adapter rule refused without endpoint: disconnect lifts the block");
            Check(New().Enable("a", "203.0.113.5") is { } refused && refused.Contains("rejected"), "adapter rule refused: Enable reports it");
            New().Disable("a");
            fw.RejectInterface = false;

            // The block itself must read back, or Enable says so instead of "Enabled".
            fw.IgnoreOutbound = true;
            var notKept = New().Enable("a", "203.0.113.5");
            Check(notKept != null && notKept.Contains("domain, private, public profiles"), "outbound block not kept: reported per profile");
            fw.IgnoreOutbound = false;
            New().Disable("a");
            Check(fw.Open && fw.Rules.Count == 0, "outbound block not kept: disconnect cleans up");
            fw.GroupPolicy = true;
            Check(New().Enable("a", null) is { } gp && gp.Contains("group policy"), "group policy override: reported");
            fw.GroupPolicy = false;
            Check(New().Enable("b", null) == null, "second tunnel with the block already in place: reported in place");
            New().DisableAll();
            Check(fw.Open && fw.Rules.Count == 0, "group policy case: disable all cleans up");

            // Kill switch mode "Always" (issue #75): a standing block without any tunnel.
            var wc = new Models.AppConfig { EnableTunnels = true, KillSwitchMode = "always",
                                            Tunnels = new List<Models.StoredTunnel> { new() { Name = "a", Source = "local" } } };
            Check(WantsHold(wc), "wants hold: mode Always with a local tunnel");
            wc.KillSwitchMode = "per-tunnel";
            Check(!WantsHold(wc), "wants hold: not in mode per tunnel");
            wc.KillSwitchMode = "always"; wc.EnableTunnels = false;
            Check(!WantsHold(wc), "wants hold: not with tunnels switched off");
            wc.EnableTunnels = true; wc.Tunnels[0].Source = "companion";
            Check(!WantsHold(wc), "wants hold: not without a local tunnel to connect");
            New().Hold();
            Check(fw.Blocked && New().IsHeld() && New().ProtectedTunnels().Count == 0, "hold: blocks outbound with no tunnel");
            New().Hold();
            Check(fw.Rules.Count(r => r.name == HoldRule) == 1, "hold twice: one hold rule");
            New().AllowEndpoint("a", "203.0.113.5");
            Check(fw.Rules.Any(r => r.name == EpRule + "a" && r.remote == "203.0.113.5") && fw.Blocked, "hold: the endpoint is let out before the connect");
            New().Disable("a");   // the connect failed
            Check(fw.Blocked && !fw.Rules.Any(r => r.name == EpRule + "a") && New().IsHeld(), "hold: a failed connect keeps the block");
            New().Enable("a", "203.0.113.5");
            New().Enable("b", "203.0.113.6");
            New().Disable("a");   // switching tunnels: no gap
            New().Disable("b");
            Check(fw.Blocked && New().IsHeld(), "hold: the last tunnel going does not lift the block");
            running.Clear();
            New().CleanupStaleRules();
            Check(fw.Blocked && New().IsHeld(), "hold: startup cleanup keeps it");
            New().Enable("a", null);
            New().ReleaseHold();
            Check(fw.Blocked && !New().IsHeld() && New().ProtectedTunnels().SequenceEqual(new[] { "a" }), "release: a tunnel's own kill switch stays");
            New().Disable("a");
            Check(fw.Open && fw.Rules.Count == 0, "release then disconnect: everything restored");
            New().Hold();
            New().ReleaseHold();
            Check(fw.Open && fw.Rules.Count == 0, "release with no tunnel: everything restored");
            New().AllowEndpoint("a", "203.0.113.5");
            Check(fw.Open && fw.Rules.Count == 0, "allow endpoint without a block does nothing");
            fw.Outbound[4] = Block;
            New().Hold();
            New().ReleaseHold();
            Check(fw.Outbound[1] == Allow && fw.Outbound[4] == Block, "release: the policy from before the hold comes back");
            fw.Outbound[4] = Allow;
            New().Hold();
            New().DisableAll();
            Check(fw.Open && fw.Rules.Count == 0, "disable all removes the hold too");

            // The values themselves against the real Windows Firewall. The rule object is only
            // filled in, never added: no administrator rights and nothing changes.
            var comType = Type.GetTypeFromProgID("HNetCfg.FwRule");
            var adapter = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .FirstOrDefault(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up
                    && n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback)?.Name;
            if (comType != null)
            {
                void Accepts(Action<dynamic> set, string what)
                {
                    try { set(Activator.CreateInstance(comType)!); pass++; }
                    catch (Exception ex) { fails.Add($"Windows Firewall refuses {what}: {ex.Message}"); }
                }
                Accepts(r => r.RemoteAddresses = LoopbackAddresses, "the loopback addresses");
                Accepts(r => { r.Protocol = UDP; r.RemoteAddresses = "203.0.113.5,2001:db8::5"; }, "an endpoint address list");
                if (adapter != null) Accepts(r => r.Interfaces = InterfaceList(adapter), "the interface list");
            }

            return (pass, fails.Count, fails);
        }
    }
}
