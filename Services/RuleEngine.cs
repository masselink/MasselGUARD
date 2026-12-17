using System;
using System.Collections.Generic;
using System.Linq;
using MasselGUARD.Models;

namespace MasselGUARD.Services
{
    /// <summary>
    /// Pure rule-evaluation logic.
    /// No UI references, no side-effects - returns the action to take.
    /// </summary>
    public class RuleEngine
    {
        public enum ActionKind { None, Disconnect, Activate }

        /// <param name="Details">Extra decision lines for the activity log (which rule won at which
        /// priority, which other rules also matched). Null when there is nothing to add.</param>
        public record RuleResult(ActionKind Action, string? TunnelName, string Reason,
                                 IReadOnlyList<string>? Details = null);

        private static readonly RuleResult DoNothing =
            new(ActionKind.None, null, "No matching rule");

        // ── Network evaluation ────────────────────────────────────────────────

        /// <summary>
        /// Compatibility entry point for callers that only know the SSID: bridges to
        /// <see cref="EvaluateNetwork"/> with a Wi-Fi identity. Same behaviour as before for SSID rules.
        /// </summary>
        public RuleResult EvaluateWifi(
            AppConfig cfg,
            string?   ssid,
            bool      isOpenNetwork)
            => EvaluateNetwork(cfg, NetworkMatcher.FromSsid(ssid, isOpenNetwork));

        /// <summary>
        /// Evaluate what should happen for the PRIMARY network (docs/NetworkIdentity-Design.md 2.3: the
        /// tunnel is one global decision, so it follows one network; DNS is evaluated per adapter).
        /// Precedence (first match wins):
        ///   1. Manual mode / tunnels off → do nothing (all automation off).
        ///   2. Open-network protection (open/passwordless Wi-Fi + OpenWifiTunnel set).
        ///   3. Network rules - enabled "network" (or legacy "wifi") rules whose match (SSID, DNS suffix,
        ///      gateway MAC, subnet) fits the network. Several may fit: the FIRST one in the rules table
        ///      (top-down, arranged by drag and drop) wins. DNS-only rules (no tunnel, a DNS profile)
        ///      take no part in the tunnel decision and never disconnect (issue #76).
        ///   4. Trusted-network rules - enabled "trusted" rules, each firing only on its
        ///      side of the trusted list (TrustedWhen "trusted" = on the list, "untrusted"
        ///      = not on it); first match activates its tunnel / disconnects. Non-matching
        ///      side falls through. The list holds SSIDs and identity entries (suffix:/mac:/subnet:).
        ///   5. Default action - activate DefaultTunnel / disconnect / none.
        /// Schedule ("time") rules are evaluated separately on a timer (see EvaluateSchedules).
        /// A null <paramref name="primary"/> means no connected network.
        /// </summary>
        public RuleResult EvaluateNetwork(AppConfig cfg, NetworkIdentity? primary)
        {
            // The tunnel axis is inert when the tunnel feature is disabled (DNS-only install) -
            // a stored rule's tunnel must never activate. The DNS axis (DnsPolicy) is separate.
            if (cfg.ManualMode || !cfg.EnableTunnels)
                return DoNothing;

            // 1. Open network protection
            if (primary != null && primary.IsOpen && !string.IsNullOrEmpty(cfg.OpenWifiTunnel))
                return new(ActionKind.Activate, cfg.OpenWifiTunnel,
                    "Open network protection");

            if (primary == null)
                return DoNothing;

            string net = NetworkMatcher.NetName(primary);

            // 2. Network rules. ("schedule" is handled by EvaluateSchedules; "trusted" is the broad
            //    policy in step 3 below.) A DNS-only rule (empty Tunnel + a DNS profile,
            //    DnsPolicy.IsDnsOnly) has no tunnel action: it is skipped here, so it never
            //    disconnects a tunnel and the next matching rule, the trusted rules or the default
            //    action decide the tunnel (its DNS applies in parallel via DnsPolicy). An empty
            //    Tunnel WITHOUT a DNS profile is an explicit "disconnect" rule.
            var matches = NetworkMatcher.MatchingRules(cfg.Rules, primary,    // table order: first hit wins
                r => !DnsPolicy.IsDnsOnly(r) && NetworkMatcher.IsRuleUsed(cfg, r));

            // A rule above the first match that cannot be decided (its "nearby Wi-Fi" condition has no scan) might be
            // the one that should win: change nothing rather than fall through (issue #86).
            var undecided = NetworkMatcher.FirstUndecided(cfg.Rules, primary, matches.FirstOrDefault(),
                r => !DnsPolicy.IsDnsOnly(r) && NetworkMatcher.IsRuleUsed(cfg, r));
            if (undecided != null)
                return new(ActionKind.None, null, $"Rule \"{undecided.RuleName}\": nearby Wi-Fi unknown → no change",
                    new List<string> { $"Rule \"{undecided.RuleName}\" ({undecided.ConditionsPlain}) cannot be checked: " +
                                       "the list of nearby Wi-Fi networks is not available, so nothing changes" });

            if (matches.Count > 0)
            {
                var match = matches[0];
                match.ExecutionCount++;

                var mc = match.EffectiveConditions;
                string what = mc.Count == 1 && !mc[0].Not && mc[0].By == NetworkMatchBy.Ssid
                    ? net                                   // the classic "Rule: <SSID> → <tunnel>"
                    : match.ConditionsPlain;                // e.g. "DNS suffix corp.example.com AND NOT subnet 10.0.0.0/8"

                // The rules table is the only ordering: the first matching rule, top-down, wins.
                var details = new List<string>
                {
                    $"Matched rule \"{match.RuleName}\" ({match.ConditionsPlain}): " +
                    $"first match in the rules table (position {cfg.Rules.IndexOf(match) + 1})",
                };
                foreach (var other in matches.Skip(1))
                    details.Add($"Rule \"{other.RuleName}\" ({other.ConditionsPlain}) also " +
                                $"matched but is lower in the table (position {cfg.Rules.IndexOf(other) + 1})");

                if (string.IsNullOrEmpty(match.Tunnel))
                    return new(ActionKind.Disconnect, null, $"Rule: {what} → disconnect", details);
                return new(ActionKind.Activate, match.Tunnel, $"Rule: {what} → {match.Tunnel}", details);
            }

            // 3. Trusted-network rules - each fires only on its matching side of the
            //    shared TrustedNetworks list; the other side falls through to the next
            //    rule and finally the Default. This lets one rule bring a tunnel up on
            //    known networks (TrustedWhen="trusted", e.g. a split tunnel) and another
            //    protect on public ones (TrustedWhen="untrusted", a full tunnel).
            //    Explicit network rules above still win. An empty Tunnel = disconnect, except
            //    for a DNS-only rule, which has no tunnel action and is skipped.
            bool? isTrusted = null;
            foreach (var r in cfg.Rules)
            {
                if (!r.Enabled || r.Kind != "trusted" || DnsPolicy.IsDnsOnly(r)) continue;
                if (isTrusted == null)
                {
                    isTrusted = NetworkMatcher.TrustState(cfg.TrustedNetworks, primary, cfg.NearbyWifiEnabled);
                    // A nearby: entry could not be checked and nothing else on the list matched: the network may or may
                    // not be trusted, so neither side fires and nothing changes (issue #86).
                    if (isTrusted == null)
                        return new(ActionKind.None, null, "Trusted networks: nearby Wi-Fi unknown → no change");
                }

                bool sideMatches = r.TrustedWhenOnList ? isTrusted.Value : !isTrusted.Value;
                if (!sideMatches) continue;

                r.ExecutionCount++;
                string side = isTrusted.Value ? "Trusted network" : "Untrusted network";
                return string.IsNullOrEmpty(r.Tunnel)
                    ? new(ActionKind.Disconnect, null, $"{side}: {net} → disconnect")
                    : new(ActionKind.Activate, r.Tunnel, $"{side}: {net} → {r.Tunnel}");
            }

            // 4. Default action
            return cfg.DefaultAction switch
            {
                "disconnect" => new(ActionKind.Disconnect, null, "Default action: disconnect"),
                "activate" when !string.IsNullOrEmpty(cfg.DefaultTunnel)
                             => new(ActionKind.Activate, cfg.DefaultTunnel,
                                   $"Default action: activate {cfg.DefaultTunnel}"),
                _            => DoNothing,
            };
        }

        // ── DNS evaluation (Model C - parallel axis) ──────────────────────────

        /// <summary>
        /// Evaluate the DNS action for the current network, independently of the tunnel
        /// action. Thin wrapper over the pure, self-tested <see cref="DnsPolicy.Evaluate"/>
        /// (CLI-visible); uses the current local time for schedule rules.
        /// </summary>
        public DnsPolicy.DnsResult EvaluateDns(AppConfig cfg, string? ssid, bool isOpenNetwork)
            => DnsPolicy.Evaluate(cfg, ssid, isOpenNetwork, DateTime.Now);

        /// <summary>DNS action for ONE adapter's network identity (DNS is evaluated per adapter).</summary>
        public DnsPolicy.DnsResult EvaluateDns(AppConfig cfg, NetworkIdentity? network)
            => DnsPolicy.Evaluate(cfg, network, DateTime.Now);

        /// <summary>
        /// Evaluate what should happen when the WiFi disconnects entirely.
        /// </summary>
        public RuleResult EvaluateWifiDisconnected(AppConfig cfg)
        {
            if (cfg.ManualMode || !cfg.EnableTunnels) return DoNothing;

            return cfg.DefaultAction switch
            {
                "disconnect" => new(ActionKind.Disconnect, null,
                    "Default action on WiFi disconnect"),
                _ => DoNothing,
            };
        }

        // ── Schedule evaluation ───────────────────────────────────────────────

        /// <summary>
        /// Evaluate schedule ("time-triggered") rules for the given moment.
        /// Returns Activate/Disconnect when a schedule window is currently open,
        /// otherwise None. The first matching schedule rule (in list order) wins.
        /// </summary>
        public RuleResult EvaluateSchedules(AppConfig cfg, DateTime now)
        {
            if (cfg.ManualMode || !cfg.EnableTunnels) return DoNothing;

            foreach (var r in cfg.Rules)
            {
                // A DNS-only schedule rule has no tunnel action (its DNS is handled by DnsPolicy).
                if (!r.Enabled || r.Kind != "schedule" || DnsPolicy.IsDnsOnly(r)) continue;
                if (!IsWithinSchedule(r, now)) continue;

                return string.IsNullOrEmpty(r.Tunnel)
                    ? new(ActionKind.Disconnect, null, $"Schedule: {r.RuleName}")
                    : new(ActionKind.Activate, r.Tunnel, $"Schedule: {r.RuleName}");
            }
            return DoNothing;
        }

        /// <summary>True when <paramref name="now"/> falls inside the rule's day + time window.
        /// Delegates to <see cref="DnsPolicy.IsWithinSchedule"/> (the single implementation,
        /// shared with the CLI-visible DNS precedence).</summary>
        public static bool IsWithinSchedule(TunnelRule r, DateTime now)
            => DnsPolicy.IsWithinSchedule(r, now);

        // ── Self-test (run via `MasselGUARDcli selftest`) ─────────────────────

        /// <summary>Table-driven checks for the network-identity precedence (tunnel from the primary
        /// network, DNS per adapter, first match in the rules table wins). Pure: throwaway configs, no I/O.</summary>
        public static (int passed, int failed, List<string> failures) RunSelfTest()
        {
            int pass = 0, fail = 0;
            var failures = new List<string>();
            void Check(string name, bool ok) { if (ok) pass++; else { fail++; failures.Add(name); } }
            void Eq<T>(string name, T got, T want)
            {
                if (EqualityComparer<T>.Default.Equals(got, want)) pass++;
                else { fail++; failures.Add($"{name}: got '{got}' want '{want}'"); }
            }

            var engine = new RuleEngine();
            var now    = new DateTime(2026, 9, 14, 12, 0, 0);
            const string Mac = "aa:bb:cc:00:11:22";

            NetworkIdentity Id(string kind, string id, string? ssid = null, string? suffix = null,
                               string? mac = null, string[]? subnets = null, bool open = false, bool primary = true) =>
                new(id, id, kind, ssid, open, suffix, mac, null, subnets ?? Array.Empty<string>(), null, 25, primary);

            AppConfig Cfg() => new()
            {
                EnableTunnels = true, EnableDns = true, DnsAutomationEnabled = true,
                DnsProfiles = new()
                {
                    new DnsProfile { Id = "corp",  Name = "Corp",  V4Primary = "10.0.0.53" },
                    new DnsProfile { Id = "quad9", Name = "Quad9", V4Primary = "9.9.9.9" },
                },
            };

            // 1. Legacy SSID entry point keeps its exact behaviour.
            var legacy = Cfg();
            legacy.Rules.Add(new TunnelRule { Kind = "wifi", Ssid = "Home", Tunnel = "T" });
            var r1 = engine.EvaluateWifi(legacy, "home", false);
            Check("legacy-activate", r1.Action == ActionKind.Activate && r1.TunnelName == "T");
            Eq("legacy-reason", r1.Reason, "Rule: home → T");
            Check("legacy-no-ssid", engine.EvaluateWifi(legacy, null, false).Action == ActionKind.None);
            var openCfg = Cfg(); openCfg.OpenWifiTunnel = "Full";
            Check("legacy-open", engine.EvaluateWifi(openCfg, "Cafe", true).TunnelName == "Full");
            Check("kind-network-alias", new TunnelRule { Kind = "network" }.IsNetworkKind && new TunnelRule { Kind = "wifi" }.IsNetworkKind
                                        && !new TunnelRule { Kind = "trusted" }.IsNetworkKind);

            // 2. Office example: the rules TABLE decides - the first matching rule, top-down, wins; the
            //    other matches are reported with their position; only the winner's counter moves.
            var office = Cfg();
            var rSuffix = new TunnelRule { Kind = "network", MatchBy = "dnssuffix", MatchValue = "corp.example.com", Tunnel = "", DnsProfileId = "corp", Name = "Suffix" };
            var rSub    = new TunnelRule { Kind = "network", MatchBy = "subnet",    MatchValue = "10.0.0.0/8",        Tunnel = "Split-Corp", Name = "Subnet" };
            office.Rules.Add(rSub);        // broader rule first: it wins
            office.Rules.Add(rSuffix);
            var eth = Id("wired", "eth", suffix: "corp.example.com", mac: Mac, subnets: new[] { "10.20.4.0/24" });
            var rOffice = engine.EvaluateNetwork(office, eth);
            Check("office-first-row-wins", rOffice.Action == ActionKind.Activate && rOffice.TunnelName == "Split-Corp");
            // The suffix row is DNS-only, so it is not a tunnel candidate and not listed as "also matched".
            Check("office-details-winner", rOffice.Details is { Count: 1 } && rOffice.Details[0].Contains("first match in the rules table (position 1)"));
            Check("office-counts-winner-only", rSub.ExecutionCount == 1 && rSuffix.ExecutionCount == 0);
            office.Rules.Reverse();        // the user drags the suffix row to the top
            // The suffix row is DNS-only (no tunnel, a DNS profile): it has no tunnel action, so it never
            // disconnects and the next matching row still decides the tunnel (issue #76).
            var rReordered = engine.EvaluateNetwork(office, eth);
            Check("office-reordered-dns-only-skipped", rReordered.Action == ActionKind.Activate && rReordered.TunnelName == "Split-Corp");
            Check("office-reordered-dns-only-not-counted", rSuffix.ExecutionCount == 0);
            Check("office-reordered-dns-only-not-in-details", rReordered.Details is { Count: 1 });

            // 2a. DNS-only rules (issue #76): skipped on the tunnel axis, never a disconnect.
            var dOnly = Cfg(); dOnly.DefaultAction = "activate"; dOnly.DefaultTunnel = "Def";
            dOnly.Rules.Add(new TunnelRule { Kind = "network", Ssid = "Home", Tunnel = "", DnsProfileId = "corp" });
            var home = Id("wifi", "wlan", ssid: "Home");
            Eq("dns-only-falls-to-default", engine.EvaluateNetwork(dOnly, home).TunnelName, "Def");
            dOnly.DefaultAction = "none";
            Check("dns-only-alone-no-action", engine.EvaluateNetwork(dOnly, home).Action == ActionKind.None);
            dOnly.TrustedNetworks.Add("Home");
            dOnly.Rules.Add(new TunnelRule { Kind = "trusted", TrustedWhen = "trusted", Tunnel = "Split" });
            Eq("dns-only-falls-to-trusted", engine.EvaluateNetwork(dOnly, home).TunnelName, "Split");
            Check("dns-only-dns-still-applies", DnsPolicy.Evaluate(dOnly, home, now) is { Action: DnsPolicy.DnsActionKind.Apply, ProfileId: "corp" });
            var explicitDisc = Cfg();
            explicitDisc.Rules.Add(new TunnelRule { Kind = "network", Ssid = "Home", Tunnel = "", DnsProfileId = "" });
            Check("empty-tunnel-no-dns-disconnects", engine.EvaluateNetwork(explicitDisc, home).Action == ActionKind.Disconnect);
            var autoDns = Cfg();                                          // "automatic DNS" is still a DNS profile
            autoDns.Rules.Add(new TunnelRule { Kind = "network", Ssid = "Home", Tunnel = "", DnsProfileId = DnsProfile.AutomaticId });
            Check("dns-only-automatic-no-action", engine.EvaluateNetwork(autoDns, home).Action == ActionKind.None);
            var trOnly = Cfg(); trOnly.DefaultAction = "activate"; trOnly.DefaultTunnel = "Def";
            trOnly.Rules.Add(new TunnelRule { Kind = "trusted", TrustedWhen = "untrusted", Tunnel = "", DnsProfileId = "quad9" });
            Eq("dns-only-trusted-skipped", engine.EvaluateNetwork(trOnly, Id("wifi", "wlan", ssid: "Cafe")).TunnelName, "Def");
            var trDisc = Cfg();
            trDisc.Rules.Add(new TunnelRule { Kind = "trusted", TrustedWhen = "untrusted", Tunnel = "" });
            Check("trusted-empty-tunnel-disconnects", engine.EvaluateNetwork(trDisc, Id("wifi", "wlan", ssid: "Cafe")).Action == ActionKind.Disconnect);
            var sch = Cfg();
            sch.Rules.Add(new TunnelRule { Kind = "schedule", Tunnel = "", DnsProfileId = "corp" });   // default Mon-Fri 09:00-17:00, now = Monday 12:00
            Check("dns-only-schedule-skipped", engine.EvaluateSchedules(sch, now).Action == ActionKind.None);
            sch.Rules.Add(new TunnelRule { Kind = "schedule", Tunnel = "Work" });
            Eq("dns-only-schedule-next-wins", engine.EvaluateSchedules(sch, now).TunnelName, "Work");

            // 2b. Simple Wi-Fi mode: only plain "SSID is X" rules are used; advanced ones stay but never fire.
            var sw = Cfg(); sw.SimpleWifiMode = true;
            var swAdv   = new TunnelRule { Kind = "network", MatchBy = "dnssuffix", MatchValue = "corp.example.com", Tunnel = "Advanced" };
            var swPlain = new TunnelRule { Kind = "network", Ssid = "Home", Tunnel = "Plain" };
            sw.Rules.Add(swAdv); sw.Rules.Add(swPlain);
            var swWifi = Id("wifi", "wlan", ssid: "Home", suffix: "corp.example.com");
            Eq("simple-mode-plain-rule-used", engine.EvaluateNetwork(sw, swWifi).TunnelName, "Plain");
            sw.SimpleWifiMode = false;
            Eq("normal-mode-first-row-wins", engine.EvaluateNetwork(sw, swWifi).TunnelName, "Advanced");
            Check("simple-mode-rule-flags", swPlain.IsSimpleSsidRule && !swAdv.IsSimpleSsidRule
                  && NetworkMatcher.IsRuleUsed(new AppConfig { SimpleWifiMode = true }, swPlain)
                  && !NetworkMatcher.IsRuleUsed(new AppConfig { SimpleWifiMode = true }, swAdv)
                  && NetworkMatcher.IsRuleUsed(new AppConfig(), swAdv));
            // trusted-network and schedule rules are NOT restricted by Simple Wi-Fi mode
            var simpleOn = new AppConfig { SimpleWifiMode = true };
            Check("simple-mode-trusted-rule-used",  NetworkMatcher.IsRuleUsed(simpleOn, new TunnelRule { Kind = "trusted" }));
            Check("simple-mode-schedule-rule-used", NetworkMatcher.IsRuleUsed(simpleOn, new TunnelRule { Kind = "schedule" }));
            var swTrusted = Cfg(); swTrusted.SimpleWifiMode = true;
            swTrusted.TrustedNetworks.Add("Home");
            swTrusted.Rules.Add(new TunnelRule { Kind = "trusted", TrustedWhen = "untrusted", Tunnel = "Full" });
            Eq("simple-mode-trusted-rule-fires", engine.EvaluateNetwork(swTrusted, Id("wifi", "wlan", ssid: "Cafe")).TunnelName, "Full");
            var swNeg = new TunnelRule { Kind = "network" }; swNeg.SetConditions(new[] { new RuleCondition { By = "ssid", Value = "Home", Not = true } });
            Check("simple-mode-negated-ssid-is-advanced", !swNeg.IsSimpleSsidRule);
            var sw2 = Cfg(); sw2.SimpleWifiMode = true; sw2.Rules.Add(swAdv);
            Check("simple-mode-dns-skips-advanced", DnsPolicy.Evaluate(new AppConfig { DnsAutomationEnabled = true, SimpleWifiMode = true,
                Rules = { new TunnelRule { Kind = "network", MatchBy = "dnssuffix", MatchValue = "corp.example.com", DnsProfileId = "x" } } }, swWifi, now).Action == DnsPolicy.DnsActionKind.None);

            // 2c. Mobile broadband (#82) is a network: untrusted, so the "untrusted -> VPN" rule and the
            //     default action apply to it, and a connection-type rule can name it.
            var lte = Id("mobile", "wwan", subnets: new[] { "100.64.12.0/24" });
            var mob = Cfg();
            mob.TrustedNetworks.Add("Home");
            mob.Rules.Add(new TunnelRule { Kind = "trusted", TrustedWhen = "untrusted", Tunnel = "Full" });
            Eq("mobile-untrusted-rule-fires", engine.EvaluateNetwork(mob, lte).TunnelName, "Full");
            var mobDef = Cfg(); mobDef.DefaultAction = "activate"; mobDef.DefaultTunnel = "Def";
            Eq("mobile-default-action", engine.EvaluateNetwork(mobDef, lte).TunnelName, "Def");
            var mobType = Cfg();
            var rMob = new TunnelRule { Kind = "network", Tunnel = "Cell" };
            rMob.SetConditions(new[] { new RuleCondition { By = NetworkMatchBy.ConnectionType, Value = "mobile" } });
            mobType.Rules.Add(rMob);
            Eq("mobile-conntype-rule", engine.EvaluateNetwork(mobType, lte).TunnelName, "Cell");
            Check("mobile-conntype-not-wired", engine.EvaluateNetwork(mobType, eth).TunnelName != "Cell");

            // 3. Gateway MAC vs SSID: no match-type ranking - whichever row is higher wins.
            var prio = Cfg();
            var ruleSsid = new TunnelRule { Kind = "network", Ssid = "Guest", Tunnel = "Full-VPN" };
            var ruleMac  = new TunnelRule { Kind = "network", MatchBy = "gatewaymac", MatchValue = "AA-BB-CC-00-11-22", Tunnel = "" };
            prio.Rules.Add(ruleSsid); prio.Rules.Add(ruleMac);          // SSID row first
            var guest = Id("wifi", "wlan", ssid: "Guest", mac: Mac);
            Check("order-ssid-row-first-wins", engine.EvaluateNetwork(prio, guest).TunnelName == "Full-VPN");
            prio.Rules.Reverse();                                        // MAC row first
            Check("order-mac-row-first-wins", engine.EvaluateNetwork(prio, guest).Action == ActionKind.Disconnect);
            var guestNoMac = Id("wifi", "wlan", ssid: "Guest");
            Check("order-mac-unresolved-falls-to-ssid", engine.EvaluateNetwork(prio, guestNoMac).TunnelName == "Full-VPN");

            // 4. Same match type follows the table too (no longest-prefix rule any more).
            var tie = Cfg();
            tie.Rules.Add(new TunnelRule { Kind = "network", MatchBy = "subnet", MatchValue = "10.0.0.0/8",  Tunnel = "Wide" });
            tie.Rules.Add(new TunnelRule { Kind = "network", MatchBy = "subnet", MatchValue = "10.20.4.0/24", Tunnel = "Narrow" });
            var rTie = engine.EvaluateNetwork(tie, eth);
            Eq("tie-table-order-wide-first", rTie.TunnelName, "Wide");
            Check("tie-details-loser", rTie.Details is { Count: 2 } && rTie.Details[1].Contains("also matched") && rTie.Details[1].Contains("position 2"));
            tie.Rules.Reverse();
            Eq("tie-table-order-narrow-first", engine.EvaluateNetwork(tie, eth).TunnelName, "Narrow");
            var tie2 = Cfg();
            tie2.Rules.Add(new TunnelRule { Kind = "network", Ssid = "Home", Tunnel = "First" });
            tie2.Rules.Add(new TunnelRule { Kind = "network", Ssid = "Home", Tunnel = "Second" });
            Eq("tie-list-order", engine.EvaluateNetwork(tie2, Id("wifi", "wlan", ssid: "Home")).TunnelName, "First");

            // 5. Trusted list with identities, wired network.
            var tr = Cfg();
            tr.TrustedNetworks.Add("suffix:corp.example.com");
            tr.Rules.Add(new TunnelRule { Kind = "trusted", TrustedWhen = "trusted",   Tunnel = "Split" });
            tr.Rules.Add(new TunnelRule { Kind = "trusted", TrustedWhen = "untrusted", Tunnel = "Full-VPN" });
            Eq("trusted-wired-office", engine.EvaluateNetwork(tr, eth).TunnelName, "Split");
            var hotel = Id("wired", "eth", suffix: "hotel.example", subnets: new[] { "192.168.1.0/24" });
            Eq("untrusted-wired-hotel", engine.EvaluateNetwork(tr, hotel).TunnelName, "Full-VPN");
            Check("trusted-reason-names-adapter", engine.EvaluateNetwork(tr, hotel).Reason.StartsWith("Untrusted network: eth"));

            // 6. Open network, no network, disabled rule, manual mode, tunnels off.
            var op = Cfg(); op.OpenWifiTunnel = "Full";
            Check("open-primary-wifi", engine.EvaluateNetwork(op, Id("wifi", "wlan", ssid: "Cafe", open: true)).TunnelName == "Full");
            Check("no-network-none", engine.EvaluateNetwork(office, null).Action == ActionKind.None);
            var dis = Cfg(); dis.Rules.Add(new TunnelRule { Kind = "network", Ssid = "Home", Tunnel = "T", Enabled = false });
            Check("disabled-ignored", engine.EvaluateNetwork(dis, Id("wifi", "wlan", ssid: "Home")).Action == ActionKind.None);
            var man = Cfg(); man.ManualMode = true; man.Rules.Add(new TunnelRule { Kind = "network", Ssid = "Home", Tunnel = "T" });
            Check("manual-none", engine.EvaluateNetwork(man, Id("wifi", "wlan", ssid: "Home")).Action == ActionKind.None);
            var off = Cfg(); off.EnableTunnels = false; off.Rules.Add(new TunnelRule { Kind = "network", Ssid = "Home", Tunnel = "T" });
            Check("tunnels-off-none", engine.EvaluateNetwork(off, Id("wifi", "wlan", ssid: "Home")).Action == ActionKind.None);

            // 7. DNS is evaluated per adapter: docked office with Wi-Fi Guest also on.
            var dns = Cfg();
            dns.Rules.Add(new TunnelRule { Kind = "network", MatchBy = "dnssuffix", MatchValue = "corp.example.com", DnsProfileId = "corp" });
            dns.Rules.Add(new TunnelRule { Kind = "network", MatchBy = "gatewaymac", MatchValue = Mac, DnsProfileId = "quad9" });
            var wifiGuest = Id("wifi", "wlan", ssid: "Guest", primary: false);
            var dEth = DnsPolicy.Evaluate(dns, eth, now);
            Check("dns-eth-first-row-wins", dEth.Action == DnsPolicy.DnsActionKind.Apply && dEth.ProfileId == "corp");   // suffix row is first
            var dWifi = DnsPolicy.Evaluate(dns, wifiGuest, now);
            Check("dns-wifi-guest-none", dWifi.Action == DnsPolicy.DnsActionKind.None);
            dns.Rules.Reverse();
            Eq("dns-reordered-mac-first", DnsPolicy.Evaluate(dns, eth, now).ProfileId, "quad9");
            var dnsSkip = Cfg();
            dnsSkip.Rules.Add(new TunnelRule { Kind = "network", MatchBy = "gatewaymac", MatchValue = Mac, Tunnel = "T" });                 // no DNS profile
            dnsSkip.Rules.Add(new TunnelRule { Kind = "network", MatchBy = "dnssuffix", MatchValue = "corp.example.com", DnsProfileId = "corp" });
            Eq("dns-skips-rule-without-profile", DnsPolicy.Evaluate(dnsSkip, eth, now).ProfileId, "corp");
            Check("dns-null-identity-default",
                DnsPolicy.Evaluate(new AppConfig { DnsAutomationEnabled = true, DefaultDnsProfileId = DnsProfile.AutomaticId }, (NetworkIdentity?)null, now).Action == DnsPolicy.DnsActionKind.Automatic);

            // 8. Nearby Wi-Fi (#86): on a cable at the desk with the office Wi-Fi in range. Unknown = no change.
            var deskSeen    = eth with { NearbySsids = new[] { "OfficeWiFi" } };
            var deskNone    = eth with { NearbySsids = Array.Empty<string>() };
            var deskUnknown = eth;                                         // no scan (Location off)
            TunnelRule NearbyRule(string tunnel, string? dns = null)
            {
                var r = new TunnelRule { Kind = "network", Tunnel = tunnel, DnsProfileId = dns ?? "" };
                r.SetConditions(new[] { new RuleCondition { By = "conntype", Value = "wired" }, new RuleCondition { By = "nearby", Value = "OfficeWiFi" } });
                return r;
            }
            var near = Cfg(); near.NearbyWifiEnabled = true; near.DefaultAction = "activate"; near.DefaultTunnel = "Full";
            var rDesk = NearbyRule("");   // at the desk: no tunnel (an explicit disconnect rule, no DNS profile)
            near.Rules.Add(rDesk);
            Check("nearby-seen-rule-fires",      engine.EvaluateNetwork(near, deskSeen).Action == ActionKind.Disconnect);
            Eq("nearby-none-default",            engine.EvaluateNetwork(near, deskNone).TunnelName, "Full");
            var nu = engine.EvaluateNetwork(near, deskUnknown);
            Check("nearby-unknown-no-change",    nu.Action == ActionKind.None && nu.Reason.Contains("nearby Wi-Fi unknown"));
            Check("nearby-unknown-not-counted",  rDesk.ExecutionCount == 1);
            // A DNS-only nearby rule (#76) takes no part in the tunnel decision, also when it cannot be checked.
            var nDns = Cfg(); nDns.NearbyWifiEnabled = true; nDns.DefaultAction = "activate"; nDns.DefaultTunnel = "Full";
            nDns.Rules.Add(NearbyRule("", "corp"));
            Eq("nearby-dns-only-seen-keeps-tunnel",    engine.EvaluateNetwork(nDns, deskSeen).TunnelName, "Full");
            Eq("nearby-dns-only-unknown-not-blocking", engine.EvaluateNetwork(nDns, deskUnknown).TunnelName, "Full");
            // A rule ABOVE that matches still decides; an undecidable rule BELOW the match does not block it.
            var near2 = Cfg(); near2.NearbyWifiEnabled = true;
            near2.Rules.Add(new TunnelRule { Kind = "network", MatchBy = "dnssuffix", MatchValue = "corp.example.com", Tunnel = "Corp" });
            near2.Rules.Add(NearbyRule("X"));
            Eq("nearby-unknown-below-match", engine.EvaluateNetwork(near2, deskUnknown).TunnelName, "Corp");
            // Setting off: the rule is not used at all, so the default applies instead of "no change".
            near.NearbyWifiEnabled = false;
            Eq("nearby-off-rule-unused", engine.EvaluateNetwork(near, deskUnknown).TunnelName, "Full");
            // Trusted list with a nearby: entry.
            var ntr = Cfg(); ntr.NearbyWifiEnabled = true;
            ntr.TrustedNetworks.Add("nearby:OfficeWiFi");
            ntr.Rules.Add(new TunnelRule { Kind = "trusted", TrustedWhen = "untrusted", Tunnel = "Full" });
            ntr.Rules.Add(new TunnelRule { Kind = "trusted", TrustedWhen = "trusted",   Tunnel = "" });
            Check("nearby-trusted-seen",   engine.EvaluateNetwork(ntr, deskSeen).Action == ActionKind.Disconnect);
            Eq("nearby-trusted-none",      engine.EvaluateNetwork(ntr, deskNone).TunnelName, "Full");
            var tu = engine.EvaluateNetwork(ntr, deskUnknown);
            Check("nearby-trusted-unknown-no-change", tu.Action == ActionKind.None && tu.Reason.Contains("unknown"));
            ntr.TrustedNetworks.Add("suffix:corp.example.com");             // another entry matches: trusted regardless
            Check("nearby-trusted-other-entry", engine.EvaluateNetwork(ntr, deskUnknown).Action == ActionKind.Disconnect);
            ntr.TrustedNetworks.RemoveAt(1); ntr.NearbyWifiEnabled = false;  // setting off: entry ignored, so untrusted
            Eq("nearby-trusted-off-ignored", engine.EvaluateNetwork(ntr, deskUnknown).TunnelName, "Full");
            // DNS axis follows the same rules.
            var nd = Cfg(); nd.NearbyWifiEnabled = true; nd.DefaultDnsProfileId = "quad9";
            nd.Rules.Add(NearbyRule("", "corp"));
            Eq("nearby-dns-seen",    DnsPolicy.Evaluate(nd, deskSeen, now).ProfileId, "corp");
            Eq("nearby-dns-none",    DnsPolicy.Evaluate(nd, deskNone, now).ProfileId, "quad9");
            Check("nearby-dns-unknown-no-change", DnsPolicy.Evaluate(nd, deskUnknown, now).Action == DnsPolicy.DnsActionKind.None);
            var ndt = Cfg(); ndt.NearbyWifiEnabled = true; ndt.DefaultDnsProfileId = "quad9"; ndt.TrustedNetworks.Add("nearby:OfficeWiFi");
            ndt.Rules.Add(new TunnelRule { Kind = "trusted", TrustedWhen = "trusted", DnsProfileId = "corp" });
            Eq("nearby-dns-trusted-seen", DnsPolicy.Evaluate(ndt, deskSeen, now).ProfileId, "corp");
            Check("nearby-dns-trusted-unknown", DnsPolicy.Evaluate(ndt, deskUnknown, now).Action == DnsPolicy.DnsActionKind.None);

            return (pass, fail, failures);
        }
    }
}
