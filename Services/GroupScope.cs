using System;
using System.Collections.Generic;
using System.Linq;
using MasselGUARD.Models;

namespace MasselGUARD.Services
{
    /// <summary>
    /// Which tunnels the schedule rules brought up, and what each minute's schedule decision means for them. PURE.
    /// With automation per group (#85) schedules of different groups overlap: a schedule of another group taking over says
    /// nothing about the earlier tunnel, so every tunnel is followed until its OWN window ends; then its group is
    /// disconnected, which also ends a retry of a failed connect. With the setting off there is one scope and one tunnel.
    /// </summary>
    public sealed class ScheduleTracker
    {
        private readonly List<string> _driven = new();   // brought up by a schedule, window not seen ending yet
        private string? _current;                        // tunnel of the last schedule decision

        /// <summary>The decisions to apply this minute, in order. <paramref name="r"/> is
        /// <see cref="RuleEngine.EvaluateSchedules"/> for <paramref name="now"/>.</summary>
        public List<RuleEngine.RuleResult> Decide(AppConfig cfg, DateTime now, RuleEngine.RuleResult r)
        {
            var todo = new List<RuleEngine.RuleResult>();
            bool none = r.Action == RuleEngine.ActionKind.None;

            // The decision itself deals with the tunnels in its own scope.
            if (r.Action == RuleEngine.ActionKind.Activate)
                _driven.RemoveAll(d => GroupScope.SameGroup(cfg, d, r.TunnelName));
            else if (r.Action == RuleEngine.ActionKind.Disconnect)
                _driven.RemoveAll(d => GroupScope.InDisconnectScope(cfg, r.DisconnectGroup, d));

            // The others: stop those whose own window is over (all of them when no schedule is open).
            if (!cfg.GroupAutomation)
            {
                if (none && _driven.Count > 0) todo.Add(Ended(cfg, null));
                _driven.Clear();
            }
            else
            {
                var over = _driven.Where(d => none || !WindowOpen(cfg, d, now)).ToList();
                _driven.RemoveAll(over.Contains);
                foreach (var g in over.Where(d => cfg.Tunnels.Any(t => Same(t.Name, d)))   // a deleted tunnel has no group to stop
                                      .Select(d => GroupScope.GroupOf(cfg, d)).Distinct(StringComparer.OrdinalIgnoreCase))
                    todo.Add(Ended(cfg, g));
            }

            if (r.Action == RuleEngine.ActionKind.Activate)
            {
                _driven.Add(r.TunnelName!);
                if (!Same(_current, r.TunnelName)) todo.Add(r);
                _current = r.TunnelName;
            }
            else
            {
                _current = null;
                if (!none) todo.Add(r);
            }
            return todo;
        }

        private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private static bool WindowOpen(AppConfig cfg, string tunnel, DateTime now) =>
            cfg.Rules.Any(x => x.Enabled && x.Kind == "schedule" && Same(x.Tunnel, tunnel) && RuleEngine.IsWithinSchedule(x, now));

        private static RuleEngine.RuleResult Ended(AppConfig cfg, string? scope) =>
            new(RuleEngine.ActionKind.Disconnect, null, "Schedule window ended" + GroupScope.ScopeSuffix(cfg, scope), null, scope);
    }

    /// <summary>
    /// Issue #85: automation per tunnel group. PURE (no I/O), CLI-shared and self-tested; used by the window
    /// (<c>MainViewModel.ApplyRuleResult</c>) and the service's headless planner, so both stop the same tunnels.
    ///
    /// With <see cref="AppConfig.GroupAutomation"/> OFF everything is as before: connecting a tunnel stops every other
    /// tunnel, a disconnect stops all of them. With it ON every group is its own scope:
    ///   - connecting a tunnel stops only the other tunnels of ITS group;
    ///   - a disconnect stops the group it names (<see cref="TunnelRule.DisconnectGroup"/>), or every automated group;
    ///   - tunnels of a group in <see cref="AppConfig.ManualGroups"/> are never connected or stopped by the automation.
    /// Tunnels without a group, or with a group name that no longer exists, form one group (key "").
    /// </summary>
    public static class GroupScope
    {
        /// <summary>The group key of a tunnel: its group name when that group exists, else "" (no group), the same
        /// rule the main window uses for its "Uncategorized" tab.</summary>
        public static string GroupOf(AppConfig cfg, string? tunnelName)
        {
            var t = cfg.Tunnels.FirstOrDefault(x => string.Equals(x.Name, tunnelName, StringComparison.OrdinalIgnoreCase));
            return GroupKey(cfg, t?.Group);
        }

        /// <summary>A stored group name as a key: "" when empty or when no such group exists.</summary>
        public static string GroupKey(AppConfig cfg, string? group)
        {
            var g = (group ?? "").Trim();
            if (g.Length == 0) return "";
            var hit = cfg.TunnelGroups.FirstOrDefault(x => string.Equals(x.Name?.Trim(), g, StringComparison.OrdinalIgnoreCase));
            return hit == null ? "" : hit.Name.Trim();
        }

        /// <summary>The automation may act on this group (always true while the setting is off).</summary>
        public static bool IsAutomated(AppConfig cfg, string groupKey) =>
            !cfg.GroupAutomation || !cfg.ManualGroups.Any(m => ManualKey(cfg, m) is string k
                                                              && string.Equals(k, groupKey, StringComparison.OrdinalIgnoreCase));

        /// <summary>The key a ManualGroups entry stands for: "" for the empty entry (no group), the group's key when it
        /// exists, null for a stale name (a group that was deleted marks nothing, least of all "no group").</summary>
        private static string? ManualKey(AppConfig cfg, string? entry)
        {
            var m = (entry ?? "").Trim();
            if (m.Length == 0) return "";
            var k = GroupKey(cfg, m);
            return k.Length == 0 ? null : k;
        }

        /// <summary>The automation may connect or stop this tunnel.</summary>
        public static bool TunnelAutomated(AppConfig cfg, string? tunnelName) => IsAutomated(cfg, GroupOf(cfg, tunnelName));

        /// <summary>Same group? Always true while the setting is off (then every tunnel shares one scope).</summary>
        public static bool SameGroup(AppConfig cfg, string? a, string? b) =>
            !cfg.GroupAutomation || string.Equals(GroupOf(cfg, a), GroupOf(cfg, b), StringComparison.OrdinalIgnoreCase);

        /// <summary>Is <paramref name="tunnelName"/> inside the scope of a Disconnect for <paramref name="disconnectGroup"/>
        /// (null = every group)? With the setting off every tunnel is.</summary>
        public static bool InDisconnectScope(AppConfig cfg, string? disconnectGroup, string? tunnelName)
        {
            if (!cfg.GroupAutomation) return true;
            var g = GroupOf(cfg, tunnelName);
            if (!IsAutomated(cfg, g)) return false;
            return disconnectGroup == null || string.Equals(GroupKey(cfg, disconnectGroup), g, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Which of the <paramref name="active"/> tunnels the decision stops. For Activate: the other active
        /// tunnels of the target's group (all others with the setting off); nothing when the target's group is not
        /// automated. For Disconnect: every active tunnel in scope. None: nothing.</summary>
        public static List<string> TunnelsToStop(AppConfig cfg, RuleEngine.RuleResult r, IEnumerable<string> active)
        {
            var list = new List<string>();
            switch (r.Action)
            {
                case RuleEngine.ActionKind.Disconnect:
                    list.AddRange(active.Where(n => InDisconnectScope(cfg, r.DisconnectGroup, n)));
                    break;
                case RuleEngine.ActionKind.Activate:
                    if (!TunnelAutomated(cfg, r.TunnelName)) break;
                    list.AddRange(active.Where(n => !string.Equals(n, r.TunnelName, StringComparison.OrdinalIgnoreCase)
                                                    && SameGroup(cfg, n, r.TunnelName)
                                                    && TunnelAutomated(cfg, n)));
                    break;
            }
            return list;
        }

        /// <summary>May the automation connect the target of an Activate? False only for a tunnel of a group that is
        /// not automated (setting on).</summary>
        public static bool MayActivate(AppConfig cfg, RuleEngine.RuleResult r) =>
            r.Action == RuleEngine.ActionKind.Activate && TunnelAutomated(cfg, r.TunnelName);

        /// <summary>Text for the activity log after "→ disconnect": empty with the setting off or for every group.</summary>
        public static string ScopeSuffix(AppConfig cfg, string? disconnectGroup) =>
            !cfg.GroupAutomation || disconnectGroup == null ? ""
            : GroupKey(cfg, disconnectGroup).Length == 0 ? " (tunnels without a group)"
            : $" (group {GroupKey(cfg, disconnectGroup)})";

        /// <summary>Plain label of a group key for the log ("" = "no group").</summary>
        public static string Label(string groupKey) => groupKey.Length == 0 ? "no group" : groupKey;

        /// <summary>After renaming a group from <paramref name="oldName"/> to <paramref name="newName"/>: move its tunnels,
        /// the not-automated mark, the rules' disconnect scope and the startup group along, so the tunnels stay in it.
        /// Returns how many tunnels moved.</summary>
        public static int RenameGroup(AppConfig cfg, string oldName, string newName)
        {
            oldName = (oldName ?? "").Trim(); newName = (newName ?? "").Trim();
            if (oldName.Length == 0 || newName.Length == 0 || oldName == newName) return 0;
            int moved = 0;
            foreach (var t in cfg.Tunnels)
                if (string.Equals((t.Group ?? "").Trim(), oldName, StringComparison.OrdinalIgnoreCase)) { t.Group = newName; moved++; }
            for (int i = 0; i < cfg.ManualGroups.Count; i++)
                if (string.Equals(cfg.ManualGroups[i]?.Trim(), oldName, StringComparison.OrdinalIgnoreCase)) cfg.ManualGroups[i] = newName;
            foreach (var r in cfg.Rules)
                if (r.DisconnectGroup != null && string.Equals(r.DisconnectGroup.Trim(), oldName, StringComparison.OrdinalIgnoreCase))
                    r.DisconnectGroup = newName;
            if (string.Equals(cfg.DefaultGroup, oldName, StringComparison.OrdinalIgnoreCase)) cfg.DefaultGroup = newName;
            return moved;
        }

        // ── Self-test (run via `MasselGUARDcli selftest`) ─────────────────────

        public static (int passed, int failed, List<string> failures) RunSelfTest()
        {
            int pass = 0, fail = 0;
            var failures = new List<string>();
            void Check(string name, bool ok) { if (ok) pass++; else { fail++; failures.Add(name); } }
            static string J(IEnumerable<string> l) => string.Join(",", l.OrderBy(x => x, StringComparer.Ordinal));

            AppConfig Cfg(bool on) => new()
            {
                EnableTunnels = true, GroupAutomation = on,
                TunnelGroups = new() { new TunnelGroup("Work"), new TunnelGroup("Home") },
                Tunnels = new()
                {
                    new StoredTunnel { Name = "Office", Group = "Work" },
                    new StoredTunnel { Name = "Lab",    Group = "work" },     // case does not matter
                    new StoredTunnel { Name = "NAS",    Group = "Home" },
                    new StoredTunnel { Name = "Free",   Group = "" },
                    new StoredTunnel { Name = "Old",    Group = "Deleted" },  // a group that no longer exists = no group
                },
            };
            var all = new[] { "Office", "Lab", "NAS", "Free", "Old" };
            RuleEngine.RuleResult Act(string t) => new(RuleEngine.ActionKind.Activate, t, "test");
            RuleEngine.RuleResult Dis(string? g) => new(RuleEngine.ActionKind.Disconnect, null, "test", null, g);

            // Off: the classic single-scope behaviour, whatever is stored for groups.
            var off = Cfg(false); off.ManualGroups.Add("Home");
            Check("off-activate-stops-all-others", J(TunnelsToStop(off, Act("Office"), all)) == "Free,Lab,NAS,Old");
            Check("off-disconnect-stops-all",      J(TunnelsToStop(off, Dis("Work"), all)) == J(all));
            Check("off-manual-ignored",            MayActivate(off, Act("NAS")));
            Check("off-same-group",                SameGroup(off, "Office", "NAS"));
            Check("off-suffix-empty",              ScopeSuffix(off, "Work") == "");

            // On: per-group scope.
            var on = Cfg(true);
            Check("group-of",            GroupOf(on, "Lab") == "Work" && GroupOf(on, "Free") == "" && GroupOf(on, "Old") == "" && GroupOf(on, "nope") == "");
            Check("on-activate-own-group", J(TunnelsToStop(on, Act("Office"), all)) == "Lab");
            Check("on-activate-ungrouped", J(TunnelsToStop(on, Act("Free"), all)) == "Old");   // a deleted group counts as no group
            Check("on-activate-alone",     TunnelsToStop(on, Act("NAS"), all).Count == 0);
            Check("on-disconnect-all",     J(TunnelsToStop(on, Dis(null), all)) == J(all));
            Check("on-disconnect-group",   J(TunnelsToStop(on, Dis("work"), all)) == "Lab,Office");
            Check("on-disconnect-nogroup", J(TunnelsToStop(on, Dis(""), all)) == "Free,Old");
            Check("on-disconnect-missing-group-is-nogroup", J(TunnelsToStop(on, Dis("Deleted"), all)) == "Free,Old");
            Check("on-none",               TunnelsToStop(on, new RuleEngine.RuleResult(RuleEngine.ActionKind.None, null, "x"), all).Count == 0);
            Check("on-suffix",             ScopeSuffix(on, "Work") == " (group Work)" && ScopeSuffix(on, "") == " (tunnels without a group)" && ScopeSuffix(on, null) == "");

            // Not-automated groups: never connected, never stopped.
            var man = Cfg(true); man.ManualGroups.Add("home");
            Check("manual-no-activate",     !MayActivate(man, Act("NAS")) && TunnelsToStop(man, Act("NAS"), all).Count == 0);
            Check("manual-not-stopped-all", J(TunnelsToStop(man, Dis(null), all)) == "Free,Lab,Office,Old");
            Check("manual-not-stopped-named", TunnelsToStop(man, Dis("Home"), all).Count == 0);
            Check("manual-other-activates", MayActivate(man, Act("Office")));
            var manNone = Cfg(true); manNone.ManualGroups.Add("");
            Check("manual-nogroup",         !MayActivate(manNone, Act("Free")) && !MayActivate(manNone, Act("Old")) && MayActivate(manNone, Act("Lab")));
            Check("manual-nogroup-kept",    J(TunnelsToStop(manNone, Dis(null), all)) == "Lab,NAS,Office");
            var manGone = Cfg(true); manGone.ManualGroups.Add("Deleted");      // a stale name does not make "no group" manual
            Check("manual-stale-name",      MayActivate(manGone, Act("Free")));

            // Renaming a group keeps its tunnels, mark, rule scope and startup tab.
            var ren = Cfg(true); ren.ManualGroups.Add("Work"); ren.DefaultGroup = "Work";
            var rr = new TunnelRule { Kind = "network", Tunnel = "", DisconnectGroup = "Work" };
            var rAll = new TunnelRule { Kind = "network", Tunnel = "" };
            ren.Rules.Add(rr); ren.Rules.Add(rAll);
            ren.TunnelGroups[0].Name = "Job";
            int moved = RenameGroup(ren, "Work", "Job");
            Check("rename-moves-tunnels", moved == 2 && GroupOf(ren, "Office") == "Job" && GroupOf(ren, "Lab") == "Job");
            Check("rename-moves-marks",   ren.ManualGroups[0] == "Job" && rr.DisconnectGroup == "Job" && rAll.DisconnectGroup == null && ren.DefaultGroup == "Job");
            Check("rename-noop",          RenameGroup(ren, "Job", "Job") == 0 && RenameGroup(ren, "", "X") == 0);

            // Schedules of different groups that overlap: each tunnel is stopped when its own window ends.
            string Run(bool perGroup, params (string tunnel, int from, int to)[] windows)
            {
                var c = Cfg(perGroup); var engine = new RuleEngine(); var tracker = new ScheduleTracker(); var steps = new List<string>();
                foreach (var (tunnel, from, to) in windows)
                    c.Rules.Add(new TunnelRule { Kind = "schedule", Tunnel = tunnel, Days = new(), StartTime = $"10:{from:00}", EndTime = $"10:{to:00}" });
                for (int m = 0; m <= 9; m++)
                {
                    var at = new DateTime(2026, 12, 29, 10, m, 0);
                    foreach (var d in tracker.Decide(c, at, engine.EvaluateSchedules(c, at)))
                        steps.Add(m + (d.Action == RuleEngine.ActionKind.Activate ? "+" + d.TunnelName
                                     : d.TunnelName == null && d.Reason.StartsWith("Schedule window ended") ? "-" + (d.DisconnectGroup ?? "all") : "x"));
                }
                return string.Join(" ", steps);
            }
            Check("schedule-single",            Run(true, ("NAS", 2, 4)) == "2+NAS 4-Home");
            Check("schedule-single-off",        Run(false, ("NAS", 2, 4)) == "2+NAS 4-all");
            Check("schedule-other-group-takes-over", Run(true, ("NAS", 2, 3), ("Office", 1, 5)) == "1+Office 2+NAS 3-Home 3+Office 5-Work");
            Check("schedule-ends-behind-another",    Run(true, ("NAS", 2, 6), ("Office", 1, 4)) == "1+Office 2+NAS 4-Work 6-Home");
            Check("schedule-same-group",        Run(true, ("Lab", 2, 3), ("Office", 1, 5)) == "1+Office 2+Lab 3+Office 5-Work");
            Check("schedule-overlap-off",       Run(false, ("NAS", 2, 3), ("Office", 1, 5)) == "1+Office 2+NAS 3+Office 5-all");
            Check("schedule-both-end-together", Run(true, ("NAS", 2, 5), ("Office", 1, 5)) == "1+Office 2+NAS 5-Work 5-Home");

            // The engine carries a rule's disconnect scope into the result.
            var eng = Cfg(true);
            var rule = new TunnelRule { Kind = "network", Tunnel = "", DisconnectGroup = "Home" };
            rule.SetConditions(new[] { new RuleCondition { By = NetworkMatchBy.Ssid, Value = "Cafe" } });
            eng.Rules.Add(rule);
            var res = new RuleEngine().EvaluateWifi(eng, "Cafe", false);
            Check("engine-scope", res.Action == RuleEngine.ActionKind.Disconnect && res.DisconnectGroup == "Home"
                                  && res.Reason.EndsWith("(group Home)") && J(TunnelsToStop(eng, res, all)) == "NAS");

            return (pass, fail, failures);
        }
    }
}
