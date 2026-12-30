using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using MasselGUARD.Models;

namespace MasselGUARD.Services
{
    /// <summary>
    /// PURE network-identity logic (docs/dev/NetworkIdentity-Design.md): matching a rule value against a
    /// <see cref="NetworkIdentity"/>, interpreting the trusted-networks list, rule selection (first match
    /// in the rules table, top-down) and primary-network selection. No WPF, no network access, so it is
    /// shared with the CLI and exercised headlessly by <c>MasselGUARDcli selftest</c>
    /// (<see cref="RunSelfTest"/>).
    /// </summary>
    public static class NetworkMatcher
    {
        // ── Normalisation ─────────────────────────────────────────────────────

        /// <summary>Any common MAC spelling (aa:bb.., aa-bb.., aabb.ccdd.eeff, aabbccddeeff) to
        /// "aa:bb:cc:dd:ee:ff". Null when it is not exactly 12 hex digits.</summary>
        public static string? NormalizeMac(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var hex = new StringBuilder(12);
            foreach (var c in s.Trim())
            {
                if (Uri.IsHexDigit(c)) hex.Append(char.ToLowerInvariant(c));
                else if (c is ':' or '-' or '.' or ' ') continue;
                else return null;
            }
            if (hex.Length != 12) return null;
            var h = hex.ToString();
            return string.Join(":", Enumerable.Range(0, 6).Select(i => h.Substring(i * 2, 2)));
        }

        /// <summary>The alternatives of a device condition: split on comma, semicolon or a new line (NOT on
        /// spaces, adapter names contain them), trimmed, empty ones dropped.</summary>
        public static List<string> SplitAlternatives(string? value) =>
            (value ?? "").Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                         .Select(s => s.Trim()).Where(s => s.Length > 0).ToList();

        /// <summary>Canonical alternatives list joined with ", ", each entry run through <paramref name="normalize"/>
        /// (null = keep trimmed). Null when empty or when an entry is invalid.</summary>
        public static string? NormalizeAlternatives(string? value, Func<string, string?>? normalize = null)
        {
            var parts = SplitAlternatives(value);
            if (parts.Count == 0) return null;
            var norm = new List<string>(parts.Count);
            foreach (var p in parts)
            {
                var n = normalize == null ? p : normalize(p);
                if (n == null) return null;
                if (!norm.Contains(n, StringComparer.OrdinalIgnoreCase)) norm.Add(n);
            }
            return string.Join(", ", norm);
        }

        /// <summary>"wifi" / "wi-fi" / "wireless" to "wifi"; "wired" / "ethernet" / "cable" / "lan" to "wired";
        /// "mobile" / "cellular" / "wwan" / "lte" / "5g" to "mobile"; anything else to null.</summary>
        public static string? NormalizeConnectionType(string? s)
        {
            var t = (s ?? "").Trim().ToLowerInvariant().Replace("-", "").Replace(" ", "");
            return t switch
            {
                "wifi" or "wireless" or "wlan"          => NetworkIdentity.KindWifi,
                "wired" or "ethernet" or "cable" or "lan" => NetworkIdentity.KindWired,
                "mobile" or "cellular" or "wwan" or "lte" or "5g" or "mobilebroadband" => NetworkIdentity.KindMobile,
                _                                        => null,
            };
        }

        /// <summary>The individual subnets of a rule value: one or several CIDRs separated by comma,
        /// semicolon or whitespace ("10.20.0.0/16, fd00:1::/64").</summary>
        public static List<string> SplitCidrs(string? value) =>
            (value ?? "").Split(new[] { ',', ';', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                         .Select(s => s.Trim()).Where(s => s.Length > 0).ToList();

        /// <summary>Canonical form of a subnet list: every entry in network form, joined with ", ".
        /// Null when the list is empty or any entry is not a valid CIDR.</summary>
        public static string? NormalizeCidrList(string? value)
        {
            var parts = SplitCidrs(value);
            if (parts.Count == 0) return null;
            var norm = new List<string>(parts.Count);
            foreach (var p in parts)
            {
                var n = CidrMath.NormalizeCidr(p);
                if (n == null) return null;
                if (!norm.Contains(n)) norm.Add(n);
            }
            return string.Join(", ", norm);
        }

        /// <summary>Lower-cased, no leading/trailing dots or spaces. Null when empty.</summary>
        public static string? NormalizeSuffix(string? s)
        {
            if (s == null) return null;
            var t = s.Trim().Trim('.').ToLowerInvariant();
            return t.Length == 0 ? null : t;
        }

        // ── Matching ──────────────────────────────────────────────────────────

        /// <summary>Does a rule of <paramref name="matchBy"/> + <paramref name="value"/> match this network?
        /// Unknown match types, empty values and a null identity never match.</summary>
        public static bool Matches(string? matchBy, string? value, NetworkIdentity? id)
        {
            if (id == null || string.IsNullOrWhiteSpace(value)) return false;
            switch (matchBy)
            {
                case NetworkMatchBy.Ssid:
                    return !string.IsNullOrEmpty(id.Ssid)
                        && string.Equals(id.Ssid, value.Trim(), StringComparison.OrdinalIgnoreCase);

                case NetworkMatchBy.DnsSuffix:
                {
                    var want = NormalizeSuffix(value);
                    var have = NormalizeSuffix(id.DnsSuffix);
                    if (want == null || have == null) return false;
                    return have == want || have.EndsWith("." + want, StringComparison.Ordinal);
                }

                case NetworkMatchBy.GatewayMac:
                {
                    var want = NormalizeMac(value);
                    var have = NormalizeMac(id.GatewayMac);
                    return want != null && have != null && want == have;
                }

                // The device conditions accept a comma-separated list: ANY of the alternatives matches
                // ("Ethernet, Ethernet 2" = either adapter).
                case NetworkMatchBy.AdapterName:
                    return !string.IsNullOrEmpty(id.AdapterName)
                        && SplitAlternatives(value).Any(v => string.Equals(id.AdapterName, v, StringComparison.OrdinalIgnoreCase));

                case NetworkMatchBy.AdapterDesc:
                    return !string.IsNullOrEmpty(id.AdapterDescription)
                        && SplitAlternatives(value).Any(v => id.AdapterDescription.Contains(v, StringComparison.OrdinalIgnoreCase));

                case NetworkMatchBy.AdapterMac:
                {
                    var have = NormalizeMac(id.AdapterMac);
                    return have != null && SplitAlternatives(value).Any(v => NormalizeMac(v) == have);
                }

                case NetworkMatchBy.ConnectionType:
                {
                    var want = NormalizeConnectionType(value);
                    return want != null && string.Equals(id.Kind, want, StringComparison.OrdinalIgnoreCase);
                }

                case NetworkMatchBy.NearbySsid:
                    // Unknown (no scan) never matches; ConditionState tells "unknown" apart from "not nearby".
                    return id.NearbySsids != null
                        && id.NearbySsids.Any(n => string.Equals(n, value.Trim(), StringComparison.OrdinalIgnoreCase));

                case NetworkMatchBy.PublicIp:
                    // Unknown never matches; ConditionState tells "unknown" apart from "another address" (#87).
                    return id.PublicIp != null && SplitCidrs(value).Any(r => CidrMath.ContainsCidr(r, id.PublicIp));

                case NetworkMatchBy.Subnet:
                    // The rule may list several subnets (e.g. an IPv4 and an IPv6 one): any of them fits.
                    return SplitCidrs(value).Any(rule => id.Subnets.Any(s => CidrMath.ContainsCidr(rule, s)));

                default:
                    return false;
            }
        }

        // ── Conditions (AND, with NOT) ────────────────────────────────────────

        /// <summary>Does one condition hold on this network? "is not" is the negation of the positive
        /// match, EXCEPT when the fact it needs is not known yet: a negated gateway-MAC condition while the
        /// MAC is still unresolved is false (we cannot assert "not this router" without knowing the router).</summary>
        public static bool ConditionHolds(RuleCondition c, NetworkIdentity? id) => ConditionState(c, id) == true;

        /// <summary>Three-valued form of <see cref="ConditionHolds"/>: true / false, or NULL when the condition cannot be
        /// decided because the fact it needs is unknown. Only "nearby Wi-Fi" is ever unknown (the scan could not run, see
        /// <see cref="NetworkIdentity.NearbySsids"/>): then neither "is nearby" nor "is not nearby" holds. An unresolved
        /// gateway MAC keeps its older behaviour (a positive condition is false, a negated one is false too).</summary>
        public static bool? ConditionState(RuleCondition c, NetworkIdentity? id)
        {
            if (id == null) return false;
            if (c.By == NetworkMatchBy.NearbySsid && id.NearbySsids == null) return null;
            if (c.By == NetworkMatchBy.PublicIp   && id.PublicIp    == null) return null;   // #87: lookup not made / failed
            bool positive = Matches(c.By, c.Value, id);
            if (!c.Not) return positive;
            if (c.By == NetworkMatchBy.GatewayMac && string.IsNullOrEmpty(id.GatewayMac)) return false;
            return !positive;
        }

        /// <summary>A rule's conditions ALL hold on this network (AND). A rule with no conditions never matches.</summary>
        public static bool RuleMatches(TunnelRule rule, NetworkIdentity? id) => RuleState(rule, id) == true;

        /// <summary>Three-valued AND of a rule's conditions: false as soon as one condition is false, else NULL when one
        /// is unknown (a "nearby Wi-Fi" condition without a scan), else true.</summary>
        public static bool? RuleState(TunnelRule rule, NetworkIdentity? id)
        {
            var conds = rule.EffectiveConditions;
            if (conds.Count == 0 || id == null) return false;
            bool unknown = false;
            foreach (var c in conds)
            {
                var st = ConditionState(c, id);
                if (st == false) return false;
                if (st == null) unknown = true;
            }
            return unknown ? null : true;
        }

        // ── Trusted-networks list ─────────────────────────────────────────────

        /// <summary>A trusted-list entry as (matchBy, value). A bare string is an SSID (the original
        /// behaviour); <c>suffix:</c> / <c>mac:</c> / <c>subnet:</c> / <c>nearby:</c> prefixes select the other types.</summary>
        public static (string matchBy, string value) ParseTrustedEntry(string entry)
        {
            var e = (entry ?? "").Trim();
            if (e.StartsWith("nearby:", StringComparison.OrdinalIgnoreCase)) return (NetworkMatchBy.NearbySsid, e[7..].Trim());
            if (e.StartsWith("publicip:", StringComparison.OrdinalIgnoreCase)) return (NetworkMatchBy.PublicIp, e[9..].Trim());
            if (e.StartsWith("suffix:", StringComparison.OrdinalIgnoreCase)) return (NetworkMatchBy.DnsSuffix,  e[7..].Trim());
            if (e.StartsWith("mac:",    StringComparison.OrdinalIgnoreCase)) return (NetworkMatchBy.GatewayMac, e[4..].Trim());
            if (e.StartsWith("subnet:", StringComparison.OrdinalIgnoreCase)) return (NetworkMatchBy.Subnet,     e[7..].Trim());
            return (NetworkMatchBy.Ssid, e);
        }

        /// <summary>Inverse of <see cref="ParseTrustedEntry"/>: the string stored in the list.</summary>
        public static string FormatTrustedEntry(string matchBy, string value) => matchBy switch
        {
            NetworkMatchBy.DnsSuffix  => "suffix:" + value.Trim(),
            NetworkMatchBy.GatewayMac => "mac:"    + (NormalizeMac(value) ?? value.Trim()),
            NetworkMatchBy.Subnet     => "subnet:" + (NormalizeCidrList(value) ?? value.Trim()),
            NetworkMatchBy.NearbySsid => "nearby:" + value.Trim(),
            NetworkMatchBy.PublicIp   => "publicip:" + (NormalizeCidrList(value) ?? value.Trim()),
            _                         => value.Trim(),
        };

        /// <summary>True when any entry of the trusted list matches this network. <c>nearby:</c> entries never count:
        /// anyone can broadcast a Wi-Fi name, so a network in range is no proof of a place, and trusting on it would let
        /// a hotspot named after the user's home turn the "untrusted network" protection off (security review of #86).</summary>
        public static bool IsTrusted(IEnumerable<string>? trustedList, NetworkIdentity? id) =>
            TrustState(trustedList, id);

        /// <summary>Is this network on the trusted list? Always decided (never "unknown"): <c>nearby:</c> entries are
        /// ignored, see <see cref="IsTrusted"/>.</summary>
        public static bool TrustState(IEnumerable<string>? trustedList, NetworkIdentity? id)
        {
            if (trustedList == null || id == null) return false;
            foreach (var entry in trustedList)
            {
                var (by, value) = ParseTrustedEntry(entry);
                if (string.IsNullOrWhiteSpace(value) || by == NetworkMatchBy.NearbySsid) continue;
                if (Matches(by, value, id)) return true;
            }
            return false;
        }

        /// <summary>The trusted list has <c>nearby:</c> entries, which are not used (see <see cref="IsTrusted"/>).</summary>
        public static bool HasNearbyTrustedEntries(IEnumerable<string>? trustedList) =>
            trustedList != null && trustedList.Any(e => ParseTrustedEntry(e).matchBy == NetworkMatchBy.NearbySsid);

        /// <summary>The nearby SSIDs that the enabled network rules and the trusted list ask about (issue #86). Empty =
        /// nothing uses the condition, so no scan is needed. Only these are kept on the identity.</summary>
        public static HashSet<string> NearbySsidsInUse(AppConfig cfg)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in cfg.Rules)
                if (r.Enabled && r.IsNetworkKind && IsRuleUsed(cfg, r))
                    foreach (var c in r.EffectiveConditions)
                        if (c.By == NetworkMatchBy.NearbySsid && !string.IsNullOrWhiteSpace(c.Value)) set.Add(c.Value.Trim());
            return set;   // nearby: entries in the trusted list are not used, so they need no scan
        }

        /// <summary>The scanned SSIDs narrowed to the ones in use, sorted (a stable list for the fingerprint).
        /// A null scan (unknown) stays null.</summary>
        public static IReadOnlyList<string>? FilterNearby(IEnumerable<string>? scanned, ISet<string> inUse)
        {
            if (scanned == null) return null;
            return scanned.Where(s => !string.IsNullOrEmpty(s) && inUse.Contains(s))
                          .Distinct(StringComparer.OrdinalIgnoreCase)
                          .OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
        }

        // ── Fetch (read a match value from a connected network) ───────────────

        /// <summary>The value(s) of <paramref name="matchBy"/> this network has: what the Fetch buttons
        /// offer. Subnets list IPv4 first (the /24 people mean), then IPv6 prefixes.</summary>
        public static List<string> ValuesFor(NetworkIdentity a, string matchBy)
        {
            switch (matchBy)
            {
                case NetworkMatchBy.Ssid:       return string.IsNullOrEmpty(a.Ssid) ? new() : new() { a.Ssid! };
                case NetworkMatchBy.DnsSuffix:  return string.IsNullOrEmpty(a.DnsSuffix) ? new() : new() { a.DnsSuffix! };
                case NetworkMatchBy.GatewayMac: return string.IsNullOrEmpty(a.GatewayMac) ? new() : new() { a.GatewayMac! };
                case NetworkMatchBy.ConnectionType: return new() { a.Kind };
                case NetworkMatchBy.AdapterName:    return string.IsNullOrEmpty(a.AdapterName) ? new() : new() { a.AdapterName };
                case NetworkMatchBy.AdapterDesc:    return string.IsNullOrEmpty(a.AdapterDescription) ? new() : new() { a.AdapterDescription! };
                case NetworkMatchBy.AdapterMac:     return string.IsNullOrEmpty(a.AdapterMac) ? new() : new() { a.AdapterMac! };
                case NetworkMatchBy.NearbySsid:     return a.NearbySsids?.ToList() ?? new();
                case NetworkMatchBy.PublicIp:       return string.IsNullOrEmpty(a.PublicIp) ? new() : new() { a.PublicIp! };
                case NetworkMatchBy.Subnet:
                    return a.Subnets.OrderBy(s => s.Contains(':') ? 1 : 0).ToList();
                default: return new();
            }
        }

        // ── Rule selection ────────────────────────────────────────────────────

        /// <summary>Is this network rule used under the current settings? Always, except in Simple Wi-Fi mode, where
        /// only plain "SSID is X" rules are (the others stay in the list, dimmed, but never fire).</summary>
        public static bool IsRuleUsed(AppConfig cfg, TunnelRule rule) =>
            (!cfg.SimpleWifiMode || !rule.IsNetworkKind || rule.IsSimpleSsidRule)   // only NETWORK rules are restricted:
                                                                                   // trusted-network and schedule rules always work
            && (cfg.NearbyWifiEnabled || !UsesNearby(rule))                        // "nearby Wi-Fi" is off in Settings (#86)
            && !NearbyUnsafe(rule)                                                 // see NearbyUnsafe
            && (cfg.PublicIpEnabled || !UsesPublicIp(rule))                        // "public IP" is off in Settings (#87)
            && !PublicIpUnsafe(rule);                                              // see PublicIpUnsafe

        /// <summary>The rule has a "public IP" condition (issue #87).</summary>
        public static bool UsesPublicIp(TunnelRule rule) =>
            rule.IsNetworkKind && rule.EffectiveConditions.Any(c => c.By == NetworkMatchBy.PublicIp);

        /// <summary>An "is not public IP" condition (issue #87). The lookup can be blocked by whoever runs the local
        /// network (or simply fail, or a tunnel is already up), and unknown is "no match", so a protecting rule such as
        /// "public IP is not the office → connect" would silently stop firing. Such a rule is never used; write it the
        /// other way round ("public IP is the office → no tunnel") and let the default action protect.</summary>
        public static bool PublicIpUnsafe(TunnelRule rule) =>
            UsesPublicIp(rule) && rule.EffectiveConditions.Any(c => c.By == NetworkMatchBy.PublicIp && c.Not);

        /// <summary>Issue #87: some enabled rule or trusted entry asks about the public IP, so the window should look it up.</summary>
        public static bool PublicIpInUse(AppConfig cfg) =>
            cfg.PublicIpEnabled
            && (cfg.Rules.Any(r => r.Enabled && UsesPublicIp(r) && IsRuleUsed(cfg, r))
                || (cfg.Rules.Any(r => r.Enabled && r.Kind == "trusted")
                    && cfg.TrustedNetworks.Any(t => ParseTrustedEntry(t).matchBy == NetworkMatchBy.PublicIp)));

        /// <summary>Issue #87: the key the public-IP answer is kept under: the primary network's adapter, name and
        /// addresses (not the gateway MAC, which resolves later, and not nearby Wi-Fi). A new key = a new lookup.</summary>
        public static string PublicIpKey(NetworkIdentity? p) => p == null ? "" : string.Join("|",
            p.AdapterId, p.Kind, p.Ssid ?? "", p.DnsSuffix ?? "", p.Gateway ?? "", string.Join(",", p.Subnets));

        /// <summary>The snapshot with <paramref name="publicIp"/> on its primary network (the other adapters stay unknown).</summary>
        public static NetworkSnapshot WithPublicIp(NetworkSnapshot snap, string? publicIp) =>
            publicIp == null || snap.Primary == null ? snap
            : new NetworkSnapshot(snap.Adapters.Select(a => a.IsPrimary ? a with { PublicIp = publicIp } : a).ToList());

        /// <summary>A nearby-Wi-Fi rule that someone else could steer by broadcasting a Wi-Fi name (security review of
        /// #86): an "is not nearby" condition (a hotspot with that name makes it false, so a protecting rule stops
        /// firing) or a rule that disconnects (a hotspot with that name drops the tunnel). Such a rule is never used. A
        /// rule with only "is nearby" conditions that connects a tunnel or sets DNS is used: the worst a fake name does
        /// is bring up one of the user's own tunnels.</summary>
        public static bool NearbyUnsafe(TunnelRule rule)
        {
            if (!UsesNearby(rule)) return false;
            if (rule.EffectiveConditions.Any(c => c.By == NetworkMatchBy.NearbySsid && c.Not)) return true;
            return string.IsNullOrEmpty(rule.Tunnel) && string.IsNullOrEmpty(rule.DnsProfileId);
        }

        /// <summary>The rule has a "nearby Wi-Fi" condition (issue #86).</summary>
        public static bool UsesNearby(TunnelRule rule) =>
            rule.IsNetworkKind && rule.EffectiveConditions.Any(c => c.By == NetworkMatchBy.NearbySsid);

        /// <summary>Enabled network rules (<see cref="TunnelRule.IsNetworkKind"/>) that match this network,
        /// in the order of the rules table (top-down): the FIRST entry is the one that wins. There is no
        /// second ordering: the user arranges the table (drag and drop) and that order decides.
        /// <paramref name="filter"/> narrows the candidates (e.g. "has a DNS profile").
        /// Pure: does not touch execution counters.</summary>
        public static List<TunnelRule> MatchingRules(
            IEnumerable<TunnelRule> rules, NetworkIdentity? id, Func<TunnelRule, bool>? filter = null)
        {
            if (id == null) return new List<TunnelRule>();
            return rules
                .Where(r => r.Enabled && r.IsNetworkKind && (filter == null || filter(r))
                            && RuleMatches(r, id))
                .ToList();
        }

        /// <summary>Compatibility bridge for callers that still only know an SSID: a Wi-Fi identity with
        /// just the SSID and open flag. Null when there is neither (no network).</summary>
        public static NetworkIdentity? FromSsid(string? ssid, bool isOpen)
        {
            if (string.IsNullOrEmpty(ssid) && !isOpen) return null;
            return new NetworkIdentity("wlan", "Wi-Fi", NetworkIdentity.KindWifi,
                string.IsNullOrEmpty(ssid) ? null : ssid, isOpen, null, null, null,
                Array.Empty<string>(), null, 0, true);
        }

        /// <summary>Label a network gets in the history/chart: the SSID for Wi-Fi, the DNS suffix for a
        /// wired or mobile network, and the adapter name when neither exists.</summary>
        public static string HistoryLabel(NetworkIdentity id)
        {
            if (id.IsWifi && !string.IsNullOrEmpty(id.Ssid)) return id.Ssid!;
            if (!id.IsWifi && !string.IsNullOrEmpty(id.DnsSuffix)) return id.DnsSuffix!;
            return id.AdapterName;
        }

        /// <summary>The conditions a new rule should start with for this network ("Create a rule from this network").
        /// Deliberately ONE condition, the least brittle identifier: the SSID on Wi-Fi; on a cable the DNS suffix, else
        /// the gateway MAC, else the first IPv4 subnet (then any subnet). Never an adapter MAC or a rotating address.
        /// In Simple Wi-Fi mode only the plain SSID rule exists, so a wired network (or a Wi-Fi without a name)
        /// suggests nothing. Pure.</summary>
        public static List<RuleCondition> SuggestConditions(NetworkIdentity? id, bool simpleMode)
        {
            var list = new List<RuleCondition>();
            if (id == null) return list;
            if (id.IsWifi && !string.IsNullOrEmpty(id.Ssid))
            { list.Add(new RuleCondition { By = NetworkMatchBy.Ssid, Value = id.Ssid! }); return list; }
            if (simpleMode) return list;

            // Mobile broadband: the carrier's addresses and suffix change, so the connection type is the
            // one stable thing to match on (#82).
            if (id.IsMobile)
            { list.Add(new RuleCondition { By = NetworkMatchBy.ConnectionType, Value = NetworkIdentity.KindMobile }); return list; }

            if (!string.IsNullOrEmpty(id.DnsSuffix))
                list.Add(new RuleCondition { By = NetworkMatchBy.DnsSuffix, Value = id.DnsSuffix! });
            else if (!string.IsNullOrEmpty(NormalizeMac(id.GatewayMac)))
                list.Add(new RuleCondition { By = NetworkMatchBy.GatewayMac, Value = NormalizeMac(id.GatewayMac)! });
            else
            {
                var subnet = id.Subnets.FirstOrDefault(s => !s.Contains(':')) ?? id.Subnets.FirstOrDefault();
                if (!string.IsNullOrEmpty(subnet))
                    list.Add(new RuleCondition { By = NetworkMatchBy.Subnet, Value = subnet });
            }
            return list;
        }

        /// <summary>Identity of "the network the history is following": changes when the primary network
        /// really changes (kind, label or open flag), not when a MAC resolves or a lease renews.</summary>
        public static string HistoryKey(NetworkIdentity? id) =>
            id == null ? "" : $"{id.Kind}|{HistoryLabel(id)}|{(id.IsOpen ? 1 : 0)}";

        /// <summary>Name used in decision reasons: the SSID for Wi-Fi, the adapter name for wired.</summary>
        public static string NetName(NetworkIdentity id) =>
            id.IsWifi && !string.IsNullOrEmpty(id.Ssid) ? id.Ssid! : id.AdapterName;

        // ── Primary network ───────────────────────────────────────────────────

        /// <summary>Marks exactly one adapter as primary (none when the list is empty). Modes:
        /// <c>windows</c> = adapters that have a default route first, then lowest route metric, wired before
        /// Wi-Fi before mobile broadband on a tie; <c>wired</c> / <c>wifi</c> = that kind first, then the same rules.
        /// Unknown modes behave as <c>windows</c>.</summary>
        public static IReadOnlyList<NetworkIdentity> SelectPrimary(
            IReadOnlyList<NetworkIdentity> adapters, string? mode)
        {
            if (adapters.Count == 0) return adapters;

            int KindPref(NetworkIdentity a) => mode switch
            {
                PrimaryNetworkModes.Wired => a.IsWired ? 0 : 1,
                PrimaryNetworkModes.Wifi  => a.IsWifi  ? 0 : 1,
                _                         => 0,
            };

            var best = adapters
                .OrderBy(KindPref)
                .ThenBy(a => a.RouteMetric == int.MaxValue ? 1 : 0)   // has a default route
                .ThenBy(a => a.RouteMetric)
                .ThenBy(a => a.IsWired ? 0 : a.IsWifi ? 1 : 2)        // wired, then Wi-Fi, then mobile on a tie
                .ThenBy(a => a.AdapterId, StringComparer.Ordinal)     // deterministic
                .First();

            return adapters.Select(a => a with { IsPrimary = a.AdapterId == best.AdapterId }).ToList();
        }

        // ── Self-test (run via `MasselGUARDcli selftest`) ─────────────────────

        /// <summary>Table-driven checks for the pure logic. Returns (passed, failed, failure messages).</summary>
        public static (int passed, int failed, List<string> failures) RunSelfTest()
        {
            int pass = 0, fail = 0;
            var failures = new List<string>();

            void Check(string name, bool ok)
            {
                if (ok) pass++;
                else { fail++; failures.Add(name); }
            }
            void Eq<T>(string name, T got, T want)
            {
                bool ok = EqualityComparer<T>.Default.Equals(got, want);
                if (ok) pass++;
                else { fail++; failures.Add($"{name}: got '{got}' want '{want}'"); }
            }

            NetworkIdentity Id(string kind, string id, string? ssid = null, string? suffix = null,
                               string? mac = null, string[]? subnets = null, int metric = int.MaxValue,
                               bool open = false, bool primary = false) =>
                new(id, id, kind, ssid, open, suffix, mac, null,
                    subnets ?? Array.Empty<string>(), null, metric, primary);

            var office = Id("wired", "eth", suffix: "corp.example.com", mac: "aa:bb:cc:00:11:22",
                            subnets: new[] { "10.20.4.0/24" }, metric: 25);
            var cafe   = Id("wifi", "wlan", ssid: "Cafe-Free", open: true, subnets: new[] { "192.168.1.0/24" }, metric: 50);

            // 1. MAC normalisation: every spelling to one canonical form; junk and short/long to null.
            Eq("mac-colon",  NormalizeMac("AA:BB:CC:00:11:22"), "aa:bb:cc:00:11:22");
            Eq("mac-dash",   NormalizeMac("aa-bb-cc-00-11-22"), "aa:bb:cc:00:11:22");
            Eq("mac-cisco",  NormalizeMac("aabb.cc00.1122"),    "aa:bb:cc:00:11:22");
            Eq("mac-plain",  NormalizeMac("AABBCC001122"),      "aa:bb:cc:00:11:22");
            Eq("mac-short",  NormalizeMac("aa:bb:cc"),          (string?)null);
            Eq("mac-junk",   NormalizeMac("zz:bb:cc:00:11:22"), (string?)null);
            Eq("mac-null",   NormalizeMac(null),                (string?)null);

            // 2. Each match type.
            Check("ssid-match",        Matches(NetworkMatchBy.Ssid, "cafe-free", cafe));
            Check("ssid-no-match",     !Matches(NetworkMatchBy.Ssid, "Home", cafe));
            Check("ssid-wired-never",  !Matches(NetworkMatchBy.Ssid, "Cafe-Free", office));
            Check("suffix-exact",      Matches(NetworkMatchBy.DnsSuffix, "corp.example.com", office));
            Check("suffix-dot-case",   Matches(NetworkMatchBy.DnsSuffix, ".Corp.Example.COM.", office));
            Check("suffix-subdomain",  Matches(NetworkMatchBy.DnsSuffix, "example.com", office));
            Check("suffix-not-partial", !Matches(NetworkMatchBy.DnsSuffix, "ample.com", office));
            Check("suffix-none",       !Matches(NetworkMatchBy.DnsSuffix, "corp.example.com", cafe));
            Check("mac-match",         Matches(NetworkMatchBy.GatewayMac, "AA-BB-CC-00-11-22", office));
            Check("mac-no-match",      !Matches(NetworkMatchBy.GatewayMac, "aa:bb:cc:00:11:23", office));
            Check("mac-null-never",    !Matches(NetworkMatchBy.GatewayMac, "aa:bb:cc:00:11:22", cafe));
            Check("subnet-inside",     Matches(NetworkMatchBy.Subnet, "10.0.0.0/8", office));
            Check("subnet-equal",      Matches(NetworkMatchBy.Subnet, "10.20.4.0/24", office));
            Check("subnet-outside",    !Matches(NetworkMatchBy.Subnet, "172.16.0.0/12", office));
            Check("subnet-smaller",    !Matches(NetworkMatchBy.Subnet, "10.20.4.128/25", office));
            Check("unknown-by",        !Matches("bogus", "x", office));
            Check("empty-value",       !Matches(NetworkMatchBy.Ssid, "  ", cafe));
            Check("null-identity",     !Matches(NetworkMatchBy.Ssid, "Cafe-Free", null));

            // 2b. Several subnets in one rule (IPv4 + IPv6): any of them fits.
            var dual = Id("wired", "eth", subnets: new[] { "10.20.4.0/24", "fd00:1::/64" });
            Check("subnet-list-v4",      Matches(NetworkMatchBy.Subnet, "192.168.0.0/16, 10.20.0.0/16", dual));
            Check("subnet-list-v6",      Matches(NetworkMatchBy.Subnet, "192.168.0.0/16; fd00::/16", dual));
            Check("subnet-list-none",    !Matches(NetworkMatchBy.Subnet, "192.168.0.0/16, fd01::/16", dual));
            Check("subnet-list-spaces",  Matches(NetworkMatchBy.Subnet, "192.168.0.0/16 10.0.0.0/8", dual));
            Eq("subnet-normalize-list",  NormalizeCidrList("10.20.4.17/24,fd00:1::5/64 ; 10.20.4.0/24"), "10.20.4.0/24, fd00:1::/64");
            Eq("subnet-normalize-bad",   NormalizeCidrList("10.20.4.0/24, nope"), (string?)null);
            Eq("subnet-normalize-empty", NormalizeCidrList("  "), (string?)null);
            Check("trusted-subnet-list", IsTrusted(new[] { "subnet:192.168.0.0/16, fd00::/16" }, dual));
            Eq("trusted-format-list",    FormatTrustedEntry(NetworkMatchBy.Subnet, "10.20.4.9/24,fd00:1::9/64"), "subnet:10.20.4.0/24, fd00:1::/64");

            // 3. Trusted list: bare SSID + prefixed identities + mixed.
            Check("trusted-bare-ssid", IsTrusted(new[] { "Cafe-Free" }, cafe));
            Check("trusted-suffix",    IsTrusted(new[] { "suffix:corp.example.com" }, office));
            Check("trusted-mac",       IsTrusted(new[] { "mac:aa:bb:cc:00:11:22" }, office));
            Check("trusted-subnet",    IsTrusted(new[] { "subnet:10.20.0.0/16" }, office));
            Check("trusted-mixed",     IsTrusted(new[] { "Home", "suffix:nope.local", "mac:aa:bb:cc:00:11:22" }, office));
            Check("trusted-none",      !IsTrusted(new[] { "Home", "suffix:nope.local" }, office));
            Check("trusted-empty",     !IsTrusted(Array.Empty<string>(), office));
            Check("trusted-null",      !IsTrusted(null, office));
            Eq("trusted-parse-bare",   ParseTrustedEntry("Cafe-Free").matchBy, NetworkMatchBy.Ssid);
            Eq("trusted-parse-mac",    ParseTrustedEntry("mac:aa:bb:cc:00:11:22").value, "aa:bb:cc:00:11:22");
            Eq("trusted-format-mac",   FormatTrustedEntry(NetworkMatchBy.GatewayMac, "AA-BB-CC-00-11-22"), "mac:aa:bb:cc:00:11:22");
            Eq("trusted-format-ssid",  FormatTrustedEntry(NetworkMatchBy.Ssid, " Home "), "Home");
            Eq("trusted-format-cidr",  FormatTrustedEntry(NetworkMatchBy.Subnet, "10.20.4.17/16"), "subnet:10.20.0.0/16");

            // 3a. Connection type (Wi-Fi vs wired), with normalisation and negation.
            Check("conntype-wifi-matches",     Matches(NetworkMatchBy.ConnectionType, "wifi", cafe));
            Check("conntype-wifi-not-wired",   !Matches(NetworkMatchBy.ConnectionType, "wifi", office));
            Check("conntype-wired-matches",    Matches(NetworkMatchBy.ConnectionType, "Wired", office));
            Check("conntype-aliases",          Matches(NetworkMatchBy.ConnectionType, "Wi-Fi", cafe) && Matches(NetworkMatchBy.ConnectionType, "ethernet", office));
            Check("conntype-garbage-never",    !Matches(NetworkMatchBy.ConnectionType, "satellite", office));
            Eq("conntype-normalize",           NormalizeConnectionType(" Wi-Fi "), "wifi");
            Eq("conntype-normalize-cable",     NormalizeConnectionType("Cable"), "wired");
            Eq("conntype-normalize-bad",       NormalizeConnectionType("x"), (string?)null);
            Eq("conntype-values",              string.Join(",", ValuesFor(office, NetworkMatchBy.ConnectionType)), "wired");
            Check("conntype-known",            NetworkMatchBy.IsKnown("conntype"));

            // 3a'. Mobile broadband (#82): its own kind, matched by connection type only.
            var lte = Id("mobile", "wwan", subnets: new[] { "100.64.12.0/24" }, metric: 40);
            Check("conntype-mobile-matches",    Matches(NetworkMatchBy.ConnectionType, "mobile", lte));
            Check("conntype-mobile-not-wifi",   !Matches(NetworkMatchBy.ConnectionType, "mobile", cafe) && !Matches(NetworkMatchBy.ConnectionType, "wired", lte));
            Eq("conntype-normalize-lte",        NormalizeConnectionType("LTE"), "mobile");
            Eq("conntype-normalize-cellular",   NormalizeConnectionType("Cellular"), "mobile");
            Check("mobile-not-trusted-by-ssid", !IsTrusted(new[] { "Cafe-Free", "Home" }, lte));
            Eq("mobile-history-label",          HistoryLabel(lte), "wwan");
            Eq("mobile-history-label-suffix",   HistoryLabel(Id("mobile", "wwan", suffix: "carrier.net")), "carrier.net");
            var sugLte = SuggestConditions(lte, false);
            Check("sug-mobile-conntype",        sugLte.Count == 1 && sugLte[0].By == NetworkMatchBy.ConnectionType && sugLte[0].Value == "mobile");
            Check("sug-mobile-simple-none",     SuggestConditions(lte, true).Count == 0);
            // Primary: on a metric tie wired, then Wi-Fi, then mobile; "windows" mode follows the metric.
            var tieWifi = Id("wifi", "wlan2", ssid: "X", metric: 40);
            Eq("primary-tie-wifi-over-mobile",  SelectPrimary(new[] { lte, tieWifi }, PrimaryNetworkModes.Windows).Single(a => a.IsPrimary).AdapterId, "wlan2");
            Eq("primary-mobile-lower-metric",   SelectPrimary(new[] { lte, cafe }, PrimaryNetworkModes.Windows).Single(a => a.IsPrimary).AdapterId, "wwan");
            Eq("primary-wifi-mode-over-mobile", SelectPrimary(new[] { lte, cafe }, PrimaryNetworkModes.Wifi).Single(a => a.IsPrimary).AdapterId, "wlan");
            Check("mobile-kind-helpers",        lte.IsMobile && !lte.IsWired && !lte.IsWifi
                                                && NetworkIdentity.KindIcon("mobile") == "📱" && NetworkIdentity.KindLangKey("mobile") == "DiagKindMobile");

            // 3a'. The device itself: adapter name (exact), description (contains), own MAC (exact).
            var dock = office with { AdapterDescription = "Realtek USB GbE Family Controller", AdapterMac = "00:e0:4c:68:01:2a" };
            Check("adapter-name-exact",        Matches(NetworkMatchBy.AdapterName, "ETH", dock));
            Check("adapter-name-not-partial",  !Matches(NetworkMatchBy.AdapterName, "et", dock));
            Check("adapter-desc-contains",     Matches(NetworkMatchBy.AdapterDesc, "realtek", dock) && Matches(NetworkMatchBy.AdapterDesc, "USB GbE", dock));
            Check("adapter-desc-other",        !Matches(NetworkMatchBy.AdapterDesc, "intel", dock));
            Check("adapter-desc-null-never",   !Matches(NetworkMatchBy.AdapterDesc, "realtek", office));
            Check("adapter-mac-normalised",    Matches(NetworkMatchBy.AdapterMac, "00-E0-4C-68-01-2A", dock));
            Check("adapter-mac-other",         !Matches(NetworkMatchBy.AdapterMac, "00:e0:4c:68:01:2b", dock));
            Check("adapter-mac-null-never",    !Matches(NetworkMatchBy.AdapterMac, "00:e0:4c:68:01:2a", office));
            Check("adapter-own-mac-not-gateway-mac", !Matches(NetworkMatchBy.GatewayMac, "00:e0:4c:68:01:2a", dock));
            Eq("adapter-values-name",          string.Join(",", ValuesFor(dock, NetworkMatchBy.AdapterName)), "eth");
            Eq("adapter-values-desc",          string.Join(",", ValuesFor(dock, NetworkMatchBy.AdapterDesc)), "Realtek USB GbE Family Controller");
            Eq("adapter-values-mac",           string.Join(",", ValuesFor(dock, NetworkMatchBy.AdapterMac)), "00:e0:4c:68:01:2a");
            Check("adapter-known-types",       NetworkMatchBy.IsKnown("adaptername") && NetworkMatchBy.IsKnown("adapterdesc") && NetworkMatchBy.IsKnown("adaptermac"));
            Check("adapter-fingerprint-differs", office.Fingerprint() != dock.Fingerprint());
            // comma-separated alternatives: any of them matches
            Check("adapter-name-list",         Matches(NetworkMatchBy.AdapterName, "Ethernet, eth", dock) && !Matches(NetworkMatchBy.AdapterName, "Ethernet, Ethernet 2", dock));
            Check("adapter-desc-list",         Matches(NetworkMatchBy.AdapterDesc, "Intel; Realtek", dock) && !Matches(NetworkMatchBy.AdapterDesc, "Intel, Broadcom", dock));
            Check("adapter-mac-list",          Matches(NetworkMatchBy.AdapterMac, "00:11:22:33:44:55, 00-E0-4C-68-01-2A", dock));
            Check("adapter-name-with-space",   Matches(NetworkMatchBy.AdapterName, "Wi-Fi 2, Ethernet 2", dock with { AdapterName = "Ethernet 2" }));
            Eq("alt-normalize",                NormalizeAlternatives(" Ethernet ,Ethernet 2;ethernet"), "Ethernet, Ethernet 2");
            Eq("alt-normalize-mac",            NormalizeAlternatives("00-E0-4C-68-01-2A, 00:11:22:33:44:55", NormalizeMac), "00:e0:4c:68:01:2a, 00:11:22:33:44:55");
            Eq("alt-normalize-mac-bad",        NormalizeAlternatives("00-E0-4C-68-01-2A, nope", NormalizeMac), (string?)null);
            Eq("alt-normalize-empty",          NormalizeAlternatives("  , ;"), (string?)null);

            // 3b. Conditions: AND, NOT, unresolved-MAC negation, legacy single match.
            RuleCondition Cnd(string by, string v, bool not = false) => new() { By = by, Value = v, Not = not };
            TunnelRule Multi(params RuleCondition[] cs) { var r = new TunnelRule { Kind = "network" }; r.SetConditions(cs); return r; }
            var officeMacLess = office with { GatewayMac = null };
            Check("cond-and-both",        RuleMatches(Multi(Cnd("dnssuffix", "corp.example.com"), Cnd("subnet", "10.0.0.0/8")), office));
            Check("cond-and-one-fails",   !RuleMatches(Multi(Cnd("dnssuffix", "corp.example.com"), Cnd("subnet", "172.16.0.0/12")), office));
            Check("cond-not-true",        RuleMatches(Multi(Cnd("dnssuffix", "corp.example.com"), Cnd("subnet", "172.16.0.0/12", true)), office));
            Check("cond-not-false",       !RuleMatches(Multi(Cnd("dnssuffix", "corp.example.com"), Cnd("subnet", "10.0.0.0/8", true)), office));
            Check("cond-only-not",        RuleMatches(Multi(Cnd("ssid", "Guest", true)), cafe));
            Check("cond-not-mac-known",   RuleMatches(Multi(Cnd("gatewaymac", "aa:bb:cc:99:99:99", true)), office));
            Check("cond-not-mac-own",     !RuleMatches(Multi(Cnd("gatewaymac", "aa:bb:cc:00:11:22", true)), office));
            Check("cond-not-mac-unresolved-false", !RuleMatches(Multi(Cnd("gatewaymac", "aa:bb:cc:99:99:99", true)), officeMacLess));
            Check("cond-not-ssid-on-wired", RuleMatches(Multi(Cnd("ssid", "Home", true)), office));
            Check("cond-router-over-wifi-only", RuleMatches(Multi(Cnd("gatewaymac", "aa:bb:cc:00:11:22"), Cnd("conntype", "wired")), office)
                                                && !RuleMatches(Multi(Cnd("gatewaymac", "aa:bb:cc:00:11:22"), Cnd("conntype", "wifi")), office));
            Check("cond-any-wifi-except-home", RuleMatches(Multi(Cnd("conntype", "wifi"), Cnd("ssid", "Home", true)), cafe)
                                               && !RuleMatches(Multi(Cnd("conntype", "wifi"), Cnd("ssid", "Cafe-Free", true)), cafe)
                                               && !RuleMatches(Multi(Cnd("conntype", "wifi"), Cnd("ssid", "Home", true)), office));
            Check("cond-dock-nic-and-subnet", RuleMatches(Multi(Cnd("adapterdesc", "Realtek"), Cnd("subnet", "10.0.0.0/8")), dock)
                                              && !RuleMatches(Multi(Cnd("adapterdesc", "Realtek"), Cnd("subnet", "10.0.0.0/8")), office));
            Check("cond-not-this-adapter", RuleMatches(Multi(Cnd("adaptername", "Wi-Fi", true), Cnd("dnssuffix", "corp.example.com")), office));
            Check("cond-none-never",      !RuleMatches(new TunnelRule { Kind = "network" }, office));
            Check("cond-null-identity",   !RuleMatches(Multi(Cnd("ssid", "x")), null));
            // legacy single match still works (rule saved before conditions existed)
            Check("cond-legacy-ssid",     RuleMatches(new TunnelRule { Kind = "wifi", Ssid = "Cafe-Free" }, cafe));
            Check("cond-legacy-suffix",   RuleMatches(new TunnelRule { Kind = "network", MatchBy = "dnssuffix", MatchValue = "corp.example.com" }, office));
            // SetConditions mirrors a single positive condition into the legacy fields, anything richer clears them
            var one = Multi(Cnd("ssid", "Home"));
            Check("cond-set-single-mirrors", one.Conditions == null && one.Ssid == "Home" && one.EffectiveConditions.Count == 1);
            var oneSuf = Multi(Cnd("dnssuffix", "corp.example.com"));
            Check("cond-set-single-suffix", oneSuf.MatchBy == "dnssuffix" && oneSuf.MatchValue == "corp.example.com" && oneSuf.Ssid == "");
            var two = Multi(Cnd("ssid", "Home"), Cnd("subnet", "10.0.0.0/8", true));
            Check("cond-set-multi-clears-legacy", two.Conditions is { Count: 2 } && two.Ssid == "" && two.MatchValue == "");
            var oneNot = Multi(Cnd("ssid", "Home", true));
            Check("cond-set-single-not-keeps-list", oneNot.Conditions is { Count: 1 } && oneNot.Ssid == "");
            Eq("cond-plain", two.ConditionsPlain, "SSID Home AND NOT subnet 10.0.0.0/8");
            Eq("cond-name", two.RuleName, "Home + NOT 10.0.0.0/8 → disconnect");
            Check("cond-display-not", two.SsidDisplay.Contains("NOT") && two.SsidDisplay.Contains("AND"));
            Eq("cond-display-single-ssid", one.SsidDisplay, "📶 Home");
            // JSON round trip keeps conditions (config.json / presets)
            var cfgRt = new AppConfig(); cfgRt.Rules.Add(two); cfgRt.Rules.Add(one);
            var back = cfgRt.DeepClone();
            Check("cond-json-roundtrip", back.Rules[0].Conditions is { Count: 2 } && back.Rules[0].Conditions![1].Not
                                         && back.Rules[1].Conditions == null && back.Rules[1].Ssid == "Home");

            // 4. Rule selection: the order of the rules table decides (first match wins), whatever the match type.
            TunnelRule R(string by, string value, string name, bool enabled = true) =>
                new() { Kind = "network", MatchBy = by, MatchValue = value, Ssid = by == NetworkMatchBy.Ssid ? value : "", Name = name, Enabled = enabled };
            var rBroad = R(NetworkMatchBy.Subnet, "10.0.0.0/8", "broad");
            var rMac   = R(NetworkMatchBy.GatewayMac, "aa:bb:cc:00:11:22", "mac");
            var rSuf   = R(NetworkMatchBy.DnsSuffix, "corp.example.com", "suffix");
            string Order(params TunnelRule[] rules) =>
                string.Join(",", MatchingRules(rules, office).Select(r => r.Name));
            Eq("order-table-first",    Order(rBroad, rMac, rSuf), "broad,mac,suffix");
            Eq("order-follows-table",  Order(rMac, rSuf, rBroad), "mac,suffix,broad");
            Eq("order-reversed",       Order(rSuf, rBroad, rMac), "suffix,broad,mac");
            Eq("order-skips-disabled", MatchingRules(new[] { R(NetworkMatchBy.Subnet, "10.0.0.0/8", "off", false), rMac }, office).First().Name, "mac");
            Eq("order-skips-nonmatch", Order(R(NetworkMatchBy.Ssid, "Home", "home"), rMac), "mac");
            Eq("order-skips-trusted-kind", MatchingRules(new[] { new TunnelRule { Kind = "trusted", Name = "t" }, rMac }, office).First().Name, "mac");
            Eq("order-filter", string.Join(",", MatchingRules(new[] { rBroad, rMac }, office, r => r.Name == "mac").Select(r => r.Name)), "mac");
            Eq("order-null-identity", MatchingRules(new[] { rMac }, null).Count, 0);

            // 5. Primary selection.
            var eth  = Id("wired", "eth",  metric: 25);
            var wifi = Id("wifi",  "wlan", metric: 50);
            string PrimaryId(IReadOnlyList<NetworkIdentity> l, string? mode) =>
                SelectPrimary(l, mode).FirstOrDefault(a => a.IsPrimary)?.AdapterId ?? "none";

            Eq("primary-windows-metric", PrimaryId(new[] { wifi, eth }, "windows"), "eth");
            Eq("primary-windows-wifi-lower", PrimaryId(new[] { Id("wired", "eth", metric: 80), wifi }, "windows"), "wlan");
            Eq("primary-windows-tie-wired", PrimaryId(new[] { Id("wifi", "wlan", metric: 25), Id("wired", "eth", metric: 25) }, "windows"), "eth");
            Eq("primary-wired-override", PrimaryId(new[] { Id("wired", "eth", metric: 80), wifi }, "wired"), "eth");
            Eq("primary-wifi-override", PrimaryId(new[] { eth, wifi }, "wifi"), "wlan");
            Eq("primary-wifi-mode-no-wifi", PrimaryId(new[] { eth }, "wifi"), "eth");
            Eq("primary-no-route-last", PrimaryId(new[] { Id("wired", "eth"), Id("wifi", "wlan", metric: 60) }, "windows"), "wlan");
            Eq("primary-single", PrimaryId(new[] { wifi }, null), "wlan");
            Eq("primary-empty", PrimaryId(Array.Empty<NetworkIdentity>(), "windows"), "none");
            Eq("primary-exactly-one", SelectPrimary(new[] { eth, wifi }, "windows").Count(a => a.IsPrimary), 1);
            Eq("primary-unknown-mode", PrimaryId(new[] { wifi, eth }, "bogus"), "eth");

            // 5b. History label / key: SSID, else DNS suffix (wired), else adapter name; MAC/lease churn keeps the key.
            Eq("hist-wifi",           HistoryLabel(cafe), "Cafe-Free");
            Eq("hist-wired-suffix",   HistoryLabel(office), "corp.example.com");
            Eq("hist-wired-adapter",  HistoryLabel(Id("wired", "eth")), "eth");
            Eq("hist-wifi-no-ssid",   HistoryLabel(Id("wifi", "wlan")), "wlan");
            Eq("hist-key-none",       HistoryKey(null), "");
            Check("hist-key-stable-mac", HistoryKey(office) == HistoryKey(office with { GatewayMac = null, Subnets = new[] { "10.9.9.0/24" } }));
            Check("hist-key-differs-label", HistoryKey(office) != HistoryKey(Id("wired", "eth", suffix: "hotel.example")));
            Check("hist-key-differs-kind",  HistoryKey(Id("wired", "x", ssid: "A")) != HistoryKey(Id("wifi", "x", ssid: "A")));

            // 5c. Suggested conditions for "Create a rule from this network".
            var sugWifi = SuggestConditions(cafe, false);
            Check("sug-wifi-one-ssid",  sugWifi.Count == 1 && sugWifi[0].By == NetworkMatchBy.Ssid && sugWifi[0].Value == "Cafe-Free" && !sugWifi[0].Not);
            Check("sug-wifi-simple",    SuggestConditions(cafe, true) is { Count: 1 } sw && sw[0].By == NetworkMatchBy.Ssid);
            var sugOffice = SuggestConditions(office, false);
            Check("sug-wired-suffix",   sugOffice.Count == 1 && sugOffice[0].By == NetworkMatchBy.DnsSuffix && sugOffice[0].Value == "corp.example.com");
            var sugMac = SuggestConditions(Id("wired", "eth", mac: "AA-BB-CC-00-11-22", subnets: new[] { "10.20.4.0/24" }), false);
            Check("sug-wired-mac",      sugMac.Count == 1 && sugMac[0].By == NetworkMatchBy.GatewayMac && sugMac[0].Value == "aa:bb:cc:00:11:22");
            var sugSub = SuggestConditions(Id("wired", "eth", subnets: new[] { "fd00:1::/64", "10.20.4.0/24" }), false);
            Check("sug-wired-subnet-v4-first", sugSub.Count == 1 && sugSub[0].By == NetworkMatchBy.Subnet && sugSub[0].Value == "10.20.4.0/24");
            var sugV6 = SuggestConditions(Id("wired", "eth", subnets: new[] { "fd00:1::/64" }), false);
            Check("sug-wired-subnet-v6-fallback", sugV6.Count == 1 && sugV6[0].Value == "fd00:1::/64");
            Check("sug-wired-simple-none", SuggestConditions(office, true).Count == 0);
            Check("sug-wired-bare-none",   SuggestConditions(Id("wired", "eth"), false).Count == 0);
            Check("sug-wifi-no-ssid-simple-none", SuggestConditions(Id("wifi", "wlan", subnets: new[] { "192.168.1.0/24" }), true).Count == 0);
            Check("sug-null-none",      SuggestConditions(null, false).Count == 0);
            // The suggestion must match the network it came from (and not an unrelated one).
            var ruleFromOffice = new TunnelRule { Kind = "network", Tunnel = "T" }; ruleFromOffice.SetConditions(sugOffice);
            Check("sug-matches-source", RuleMatches(ruleFromOffice, office));
            Check("sug-not-other",      !RuleMatches(ruleFromOffice, cafe));
            var ruleFromWifi = new TunnelRule { Kind = "network", Tunnel = "T" }; ruleFromWifi.SetConditions(sugWifi);
            Check("sug-wifi-matches-source", RuleMatches(ruleFromWifi, cafe));

            // 6. Snapshot fingerprint: identical = same, any identity change = different.
            var s1 = new NetworkSnapshot(SelectPrimary(new[] { eth, wifi }, "windows"));
            var s2 = new NetworkSnapshot(SelectPrimary(new[] { wifi, eth }, "windows"));   // order must not matter
            Check("snapshot-same-any-order", s1.SameAs(s2));
            var s3 = new NetworkSnapshot(SelectPrimary(new[] { eth with { GatewayMac = "aa:bb:cc:00:11:22" }, wifi }, "windows"));
            Check("snapshot-mac-differs", !s1.SameAs(s3));
            var s4 = new NetworkSnapshot(SelectPrimary(new[] { eth, wifi }, "wifi"));
            Check("snapshot-primary-differs", !s1.SameAs(s4));
            Check("snapshot-empty-same", NetworkSnapshot.Empty.SameAs(new NetworkSnapshot(Array.Empty<NetworkIdentity>())));
            Eq("snapshot-primary", s1.Primary?.AdapterId, (string?)"eth");

            // 7. Nearby Wi-Fi (#86): a fact about the surroundings, with a third "unknown" state.
            var deskSeen    = office with { NearbySsids = new[] { "OfficeWiFi" } };
            var deskNone    = office with { NearbySsids = Array.Empty<string>() };
            var deskUnknown = office;                                              // NearbySsids null = no scan
            Check("nearby-match-case",        Matches(NetworkMatchBy.NearbySsid, "officewifi", deskSeen));
            Check("nearby-no-match",          !Matches(NetworkMatchBy.NearbySsid, "Home", deskSeen));
            Check("nearby-unknown-no-match",  !Matches(NetworkMatchBy.NearbySsid, "OfficeWiFi", deskUnknown));
            Check("nearby-not-connected-ssid", !Matches(NetworkMatchBy.Ssid, "OfficeWiFi", deskSeen));   // in range is not connected
            var cNear    = new RuleCondition { By = NetworkMatchBy.NearbySsid, Value = "OfficeWiFi" };
            var cNotNear = new RuleCondition { By = NetworkMatchBy.NearbySsid, Value = "OfficeWiFi", Not = true };
            Eq("nearby-state-seen",       ConditionState(cNear, deskSeen),       (bool?)true);
            Eq("nearby-state-none",       ConditionState(cNear, deskNone),       (bool?)false);
            Eq("nearby-state-unknown",    ConditionState(cNear, deskUnknown),    (bool?)null);
            Eq("nearby-not-state-none",   ConditionState(cNotNear, deskNone),    (bool?)true);
            Eq("nearby-not-state-seen",   ConditionState(cNotNear, deskSeen),    (bool?)false);
            Eq("nearby-not-state-unknown", ConditionState(cNotNear, deskUnknown), (bool?)null);
            Check("nearby-holds-unknown-false", !ConditionHolds(cNear, deskUnknown) && !ConditionHolds(cNotNear, deskUnknown));
            var rDesk = Multi(Cnd("conntype", "wired"), Cnd("nearby", "OfficeWiFi"));
            Eq("nearby-rule-true",            RuleState(rDesk, deskSeen),    (bool?)true);
            Eq("nearby-rule-unknown",         RuleState(rDesk, deskUnknown), (bool?)null);
            Eq("nearby-rule-false-wins",      RuleState(Multi(Cnd("conntype", "wifi"), Cnd("nearby", "OfficeWiFi")), deskUnknown), (bool?)false);
            Check("nearby-rule-unknown-no-match", !RuleMatches(rDesk, deskUnknown));
            // An unknown nearby rule above another one does not hold it up: the lower rule wins (security review of #86).
            rDesk.Enabled = true; rDesk.Tunnel = "Office";
            var rBelow = Multi(Cnd("conntype", "wired")); rBelow.Enabled = true; rBelow.Tunnel = "Full";
            Check("nearby-unknown-falls-through", MatchingRules(new[] { rDesk, rBelow }, deskUnknown).FirstOrDefault() == rBelow);
            Check("nearby-seen-wins",             MatchingRules(new[] { rDesk, rBelow }, deskSeen).FirstOrDefault() == rDesk);
            // Trusted list: nearby: entries are parsed (kept in the list) but never trust anything.
            Eq("nearby-trusted-parse",   ParseTrustedEntry(" Nearby: OfficeWiFi ").matchBy, NetworkMatchBy.NearbySsid);
            Eq("nearby-trusted-value",   ParseTrustedEntry("nearby:OfficeWiFi").value, "OfficeWiFi");
            Eq("nearby-trusted-format",  FormatTrustedEntry(NetworkMatchBy.NearbySsid, " OfficeWiFi "), "nearby:OfficeWiFi");
            Check("nearby-trust-seen-ignored",    !TrustState(new[] { "nearby:OfficeWiFi" }, deskSeen));      // a fake hotspot cannot make a place trusted
            Check("nearby-trust-none",            !TrustState(new[] { "nearby:OfficeWiFi" }, deskNone));
            Check("nearby-trust-unknown-decided", !TrustState(new[] { "nearby:OfficeWiFi" }, deskUnknown));   // decided: untrusted, protection applies
            Check("nearby-trust-other-wins",      TrustState(new[] { "nearby:OfficeWiFi", "suffix:corp.example.com" }, deskUnknown));
            Check("nearby-trusted-entries-seen",  HasNearbyTrustedEntries(new[] { "Home", "nearby:OfficeWiFi" }) && !HasNearbyTrustedEntries(new[] { "Home" }));
            // Rules someone could steer with a fake Wi-Fi name are never used.
            var nUse = new AppConfig { NearbyWifiEnabled = true };
            TunnelRule NR(string tunnel, string dns, params RuleCondition[] cs)
            { var r = new TunnelRule { Kind = "network", Enabled = true, Tunnel = tunnel, DnsProfileId = dns }; r.SetConditions(cs.ToList()); return r; }
            Check("nearby-connect-used",      IsRuleUsed(nUse, NR("Office", "", cNear)));
            Check("nearby-dns-only-used",     IsRuleUsed(nUse, NR("", "corp", cNear)));
            Check("nearby-disconnect-unused", !IsRuleUsed(nUse, NR("", "", cNear)) && NearbyUnsafe(NR("", "", cNear)));
            Check("nearby-not-unused",        !IsRuleUsed(nUse, NR("Full", "", cNotNear)));
            Check("nearby-not-dns-unused",    !IsRuleUsed(nUse, NR("", "corp", cNotNear)));
            Check("no-nearby-disconnect-used", IsRuleUsed(nUse, NR("", "", new RuleCondition { By = "ssid", Value = "Home" })));
            // Only the SSIDs in use are scanned/kept; the setting gates the rules.
            var nCfg = new AppConfig { NearbyWifiEnabled = true };
            var nRule = Multi(Cnd("nearby", "OfficeWiFi")); nRule.Enabled = true; nCfg.Rules.Add(nRule);
            nCfg.TrustedNetworks.Add("nearby:HomeWiFi"); nCfg.TrustedNetworks.Add("Cafe");
            nRule.Tunnel = "Office";
            Check("nearby-inuse-rule-only", NearbySsidsInUse(nCfg).SetEquals(new[] { "OfficeWiFi" }));
            nCfg.Rules.Add(new TunnelRule { Kind = "trusted", TrustedWhen = "trusted" });
            Check("nearby-inuse-no-trusted-entries", NearbySsidsInUse(nCfg).SetEquals(new[] { "OfficeWiFi" }));   // nearby: entries are not scanned for
            Check("nearby-rule-used-on",  IsRuleUsed(nCfg, nRule) && UsesNearby(nRule));
            nCfg.NearbyWifiEnabled = false;
            Check("nearby-inuse-off-empty", NearbySsidsInUse(nCfg).Count == 0);
            Check("nearby-rule-unused-off", !IsRuleUsed(nCfg, nRule));
            Check("nearby-filter",        FilterNearby(new[] { "Street1", "officewifi", "OfficeWiFi", "" }, NearbySsidsInUse(new AppConfig { NearbyWifiEnabled = true, Rules = { nRule } }))!
                                              .SequenceEqual(new[] { "officewifi" }));
            Check("nearby-filter-null",   FilterNearby(null, new HashSet<string> { "x" }) == null);
            // Fingerprint: unknown, none and a seen network are three different states; noise outside the filter is not.
            Check("nearby-fp-unknown-vs-none", deskUnknown.Fingerprint() != deskNone.Fingerprint());
            Check("nearby-fp-none-vs-seen",    deskNone.Fingerprint() != deskSeen.Fingerprint());
            Check("nearby-known-type", NetworkMatchBy.IsKnown("nearby"));

            // 8. Public IP (#87): known only on the primary network after a lookup; unknown is neither "is" nor "is not".
            var lineSeen = office with { PublicIp = "203.0.113.9" };
            var lineV6   = office with { PublicIp = "2001:db8:5::7" };
            var lineUnk  = office;
            var cIp    = new RuleCondition { By = NetworkMatchBy.PublicIp, Value = "203.0.113.0/24, 2001:db8:5::/48" };
            var cIpNot = new RuleCondition { By = NetworkMatchBy.PublicIp, Value = "203.0.113.0/24", Not = true };
            Check("publicip-range",          Matches(NetworkMatchBy.PublicIp, "203.0.113.0/24", lineSeen));
            Check("publicip-host",           Matches(NetworkMatchBy.PublicIp, "203.0.113.9", lineSeen) && !Matches(NetworkMatchBy.PublicIp, "203.0.113.8", lineSeen));
            Check("publicip-v6-list",        Matches(NetworkMatchBy.PublicIp, cIp.Value, lineV6));
            Check("publicip-unknown",        !Matches(NetworkMatchBy.PublicIp, "203.0.113.0/24", lineUnk));
            Eq("publicip-state-seen",        ConditionState(cIp, lineSeen), (bool?)true);
            Eq("publicip-state-unknown",     ConditionState(cIp, lineUnk), (bool?)null);
            Eq("publicip-not-state-unknown", ConditionState(cIpNot, lineUnk), (bool?)null);
            Eq("publicip-not-state-other",   ConditionState(cIpNot, office with { PublicIp = "198.51.100.1" }), (bool?)true);
            Check("publicip-fp",             lineUnk.Fingerprint() != lineSeen.Fingerprint());
            Check("publicip-key-ignores-ip", PublicIpKey(lineUnk) == PublicIpKey(lineSeen) && PublicIpKey(lineSeen) != PublicIpKey(cafe) && PublicIpKey(null) == "");
            Check("publicip-key-ignores-mac", PublicIpKey(office) == PublicIpKey(office with { GatewayMac = null }));
            // Trusted entries: publicip: counts when known, never when unknown (so the protecting side applies).
            Eq("publicip-trusted-parse",     ParseTrustedEntry("PublicIP: 203.0.113.0/24").matchBy, NetworkMatchBy.PublicIp);
            Eq("publicip-trusted-format",    FormatTrustedEntry(NetworkMatchBy.PublicIp, "203.0.113.9"), "publicip:203.0.113.9/32");
            Check("publicip-trust-seen",     TrustState(new[] { "publicip:203.0.113.0/24" }, lineSeen));
            Check("publicip-trust-unknown",  !TrustState(new[] { "publicip:203.0.113.0/24" }, lineUnk));
            // The setting gates the rules; "is not" is never used; in-use needs a used rule or a trusted entry + trusted rule.
            var ipCfg = new AppConfig { PublicIpEnabled = true };
            TunnelRule IR(string tunnel, params RuleCondition[] cs)
            { var r = new TunnelRule { Kind = "network", Enabled = true, Tunnel = tunnel }; r.SetConditions(cs.ToList()); return r; }
            var ipRule = IR("", cIp);
            Check("publicip-rule-used",      IsRuleUsed(ipCfg, ipRule) && UsesPublicIp(ipRule));
            Check("publicip-not-unused",     !IsRuleUsed(ipCfg, IR("Full", cIpNot)) && PublicIpUnsafe(IR("Full", cIpNot)));
            Check("publicip-off-unused",     !IsRuleUsed(new AppConfig(), ipRule));
            Check("publicip-inuse-none",     !PublicIpInUse(ipCfg));
            ipCfg.Rules.Add(ipRule);
            Check("publicip-inuse-rule",     PublicIpInUse(ipCfg) && !PublicIpInUse(new AppConfig { Rules = { ipRule } }));
            var trCfg = new AppConfig { PublicIpEnabled = true, TrustedNetworks = { "publicip:203.0.113.9" } };
            Check("publicip-inuse-entry-needs-rule", !PublicIpInUse(trCfg));
            trCfg.Rules.Add(new TunnelRule { Kind = "trusted", TrustedWhen = "untrusted", Tunnel = "Full" });
            Check("publicip-inuse-entry",    PublicIpInUse(trCfg));
            var snapIp = WithPublicIp(new NetworkSnapshot(new[] { office with { IsPrimary = true }, cafe }), "203.0.113.9");
            Check("publicip-primary-only",   snapIp.Primary!.PublicIp == "203.0.113.9" && snapIp.Adapters.Count(a => a.PublicIp != null) == 1);
            Check("publicip-known-type",     NetworkMatchBy.IsKnown("publicip"));

            return (pass, fail, failures);
        }
    }
}
