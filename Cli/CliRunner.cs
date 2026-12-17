using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using MasselGUARD.Models;
using MasselGUARD.Services;

namespace MasselGUARD.Cli
{
    /// <summary>
    /// CLI entry point. Invoked from Program.Main when command-line args are present.
    ///
    /// Runs entirely without WPF - no App, no MainWindow.
    /// Coexists safely with a running GUI instance: both talk to the same WireGuard
    /// kernel driver; the GUI picks up state changes within ~1 second via its poll timer.
    ///
    /// Commands
    ///   list   / --list              All tunnels + connected/idle status
    ///   status / --status            Active tunnel count and names
    ///   connect  &lt;name&gt;              Connect a tunnel by name
    ///   connect  --default           Connect the configured default action tunnel
    ///   connect  --all               Connect all tunnels (optionally filtered by --group)
    ///   disconnect &lt;name&gt;            Disconnect a tunnel by name
    ///   disconnect-all               Disconnect all active tunnels
    ///   info &lt;name&gt;                  Detailed status for one tunnel
    ///   log [n]                      Recent connections (default 20)
    ///   tunnel-history [n]           Connection history (default 20)
    ///   wifi-history [n]             WiFi SSID history (default 20)
    ///   import &lt;file&gt;               Import a .conf, .mgconf or .conf.dpapi tunnel
    ///   delete &lt;name&gt;               Remove a tunnel from config
    ///   rawconnect                   Connect a tunnel built from inline parameters
    ///   check-update                 Check GitHub for a newer version
    ///   version / --version / -v     Version, build, author + update status
    ///   help    / --help    / -h     Command reference
    ///
    /// Flags (any command)
    ///   --json                       Machine-readable JSON output
    ///   --quiet / -q                 No output - exit code only
    ///   --group &lt;name&gt;               Scope list / connect --all / disconnect-all to one group
    ///   --active                     Filter list to connected tunnels only
    ///   --logtype normal|extended    Log detail level (default: normal)
    ///
    /// Exit codes
    ///   0  success
    ///   1  error (tunnel not found, connect failed, not elevated, etc.)
    ///   2  already in desired state
    /// </summary>
    internal static class CliRunner
    {
        // ── Exe name (used in usage/help strings) ─────────────────────────────
        private static readonly string ExeName =
            System.IO.Path.GetFileNameWithoutExtension(
                Environment.ProcessPath ?? "MasselGUARDcli");

        // ── Public API ────────────────────────────────────────────────────────

        public static bool IsCliInvocation(string[] args)
        {
            if (args.Length == 0) return false;
            return !string.Equals(args[0], "/service", StringComparison.OrdinalIgnoreCase);
        }

        public static int Run(string[] args)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;

            // ── Global flags ──────────────────────────────────────────────────
            bool json   = args.Any(a => string.Equals(a, "--json",   StringComparison.OrdinalIgnoreCase));
            bool quiet  = args.Any(a => string.Equals(a, "--quiet",  StringComparison.OrdinalIgnoreCase)
                                     || string.Equals(a, "-q",       StringComparison.OrdinalIgnoreCase));
            bool active = args.Any(a => string.Equals(a, "--active", StringComparison.OrdinalIgnoreCase));

            string? group = ParseFlagValue(args, "--group");

            string logType = ParseFlagValue(args, "--logtype") ?? "normal";

            string cmd = args[0].ToLowerInvariant();

            // ── Commands needing no config ─────────────────────────────────────
            if (cmd is "help" or "--help" or "-h" or "-?")
                return CmdHelp();

            // Hidden developer command: run built-in self-tests (currently CIDR split math).
            if (cmd == "selftest")
                return CmdSelfTest(args);

            // ── Load config ───────────────────────────────────────────────────
            var configSvc = new ConfigService();
            configSvc.Load();
            if (configSvc.LoadError != null)
            {
                // Issue #79: never run on defaults over a damaged config.json.
                CliOutput.Error($"config.json could not be read: {configSvc.LoadError}");
                CliOutput.Error(configSvc.DamagedCopyPath != null
                    ? $"A copy was kept as {configSvc.DamagedCopyPath}. Fix config.json, or start MasselGUARD to choose what to do. Nothing was changed."
                    : "Fix config.json, or start MasselGUARD to choose what to do. Nothing was changed.");
                return 1;
            }
            var cfg = configSvc.Config;

            int exitCode;
            try
            {
                exitCode = cmd switch
                {
                    "list"          or "--list"        => CmdList(cfg, json, group, active),
                    "status"        or "--status"       => CmdStatus(cfg, json),
                    "connect"                           => CmdConnect(args, cfg, json, quiet, group),
                    "disconnect"                        => CmdDisconnect(args, cfg, json, quiet),
                    "disconnect-all"                    => CmdDisconnectAll(cfg, json, quiet, group),
                    "info"                              => CmdInfo(args, cfg, json),
                    "dns"                               => CmdDns(args, cfg, json),
                    "network"                           => CmdNetwork(args, cfg, json),
                    "service"                           => CmdService(args, json),
                    "log"                               => CmdLog(args, json, logType),
                    "tunnel-history"                => CmdTunnelHistory(args, json),
                    "wifi-history" or "network-history" => CmdWifiHistory(args, json),
                    "import"                            => CmdImport(args, cfg, configSvc, json, quiet),
                    "delete"        or "remove"         => CmdDelete(args, cfg, configSvc, json, quiet),
                    "rawconnect"                        => CmdRawConnect(args, cfg, configSvc, json, quiet),
                    "check-update"  or "--check-update" => CmdCheckUpdate(cfg, () => configSvc.Save(), json, quiet),
                    "version"       or "--version"
                                    or "-v"             => CmdVersion(cfg, json),
                    _ => UnknownCmd(cmd),
                };
            }
            catch (Exception ex)
            {
                CliOutput.Error($"Unexpected error: {ex.Message}");
                exitCode = 1;
            }

            Console.Out.Flush();
            return exitCode;
        }

        // ── service (install / uninstall / status of the privileged back-end) ───

        /// <summary>`service install [--user DOMAIN\name] | uninstall | status`. Needs administrator rights.</summary>
        private static int CmdService(string[] args, bool json)
        {
            var sub = args.Length > 1 ? args[1].ToLowerInvariant() : "status";
            var exe = Path.Combine(AppContext.BaseDirectory, "MasselGUARD.exe");
            switch (sub)
            {
                case "install":
                {
                    var extra = new List<string>();
                    for (int i = 2; i < args.Length - 1; i++)
                        if (args[i] == "--user")
                        {
                            var sid = Services.ServiceInstaller.ResolveSid(args[i + 1]);
                            if (sid == null) { CliOutput.Error($"Unknown user: {args[i + 1]}"); return 1; }
                            extra.Add(sid);
                        }
                    var (ok, msg) = Services.ServiceInstaller.Install(exe, extra);
                    if (ok) CliOutput.Ok(msg); else CliOutput.Error(msg);
                    return ok ? 0 : 1;
                }
                case "allow":
                case "deny":
                {
                    string? who = null;
                    for (int i = 2; i < args.Length - 1; i++) if (args[i] == "--user") who = args[i + 1];
                    var sid = who == null ? null : Services.ServiceInstaller.ResolveSid(who);
                    if (sid == null) { CliOutput.Error($"Usage: {ExeName} service {sub} --user DOMAIN\\name   (unknown or missing user)"); return 1; }
                    var err = sub == "allow" ? Services.ServiceInstaller.AllowUser(sid) : Services.ServiceInstaller.DenyUser(sid);
                    if (err != null) { CliOutput.Error(err); return 1; }
                    CliOutput.Ok(sub == "allow" ? $"{who} may now use the MasselGUARD service." : $"{who} may no longer use the MasselGUARD service.");
                    return 0;
                }
                case "users":
                {
                    foreach (var s in Services.RpcAuth.LoadAllowed())
                    {
                        string name;
                        try { name = new System.Security.Principal.SecurityIdentifier(s).Translate(typeof(System.Security.Principal.NTAccount)).Value; }
                        catch { name = "(unknown account)"; }
                        CliOutput.Info($"{name}  {s}");
                    }
                    CliOutput.Info("Administrators may always use the service.");
                    return 0;
                }
                case "uninstall":
                {
                    var (ok, msg) = Services.ServiceInstaller.Uninstall();
                    if (ok) CliOutput.Ok(msg); else CliOutput.Error(msg);
                    return ok ? 0 : 1;
                }
                case "status":
                {
                    var st = Services.ServiceInstaller.Status();
                    bool reachable = st != null && new Services.RpcOps().IsAvailable();
                    if (json) CliOutput.PrintJson(new { installed = st != null, state = st?.ToString(), reachable });
                    else
                    {
                        CliOutput.Info(st == null ? "Service: not installed (direct mode)" : $"Service: {st}");
                        if (st != null) CliOutput.Info($"Pipe:    {(reachable ? "answering" : "not answering")}");
                    }
                    return 0;
                }
                default:
                    CliOutput.Error($"Unknown service subcommand: '{sub}'. Use: service install [--user name] | uninstall | status | allow --user name | deny --user name | users");
                    return 1;
            }
        }

        // ── dns (read-only status) ──────────────────────────────────────────────

        /// <summary>`dns status` - shows the DNS-automation config (enabled, default/open
        /// profiles, families, profiles) plus each active interface's current resolvers.
        /// Read-only; needs no elevation. Applying DNS is GUI-only in this release.</summary>
        /// <summary>dns bypass [seconds|stop|toggle]: asks the RUNNING MasselGUARD window to switch to the bypass
        /// profile for a short time (the window owns the timer and the DNS change). Needs no elevation, which is
        /// what lets the Windows right-click menu call it without a UAC prompt.</summary>
        private static int CmdDnsBypass(string[] args, AppConfig cfg, bool json)
        {
            string arg = args.Length > 2 ? args[2] : "";
            var req = Services.CommandPipe.ParseBypass("bypass " + arg);
            if (req.Action == "invalid")
            {
                CliOutput.Error($"Usage: {ExeName} dns bypass [seconds|stop|toggle]   (seconds {Services.CommandPipe.MinSeconds}-{Services.CommandPipe.MaxSeconds})");
                return 1;
            }
            var result = Services.BypassClient.Run(req, arg, cfg);   // the running window first, else the service
            if (result == null)
            {
                CliOutput.Error("MasselGUARD is not running and the MasselGUARD service is not available, so there is nothing to switch DNS.");
                return 1;
            }
            var reply = result.Value.message;
            bool ok = reply.StartsWith("ok", StringComparison.OrdinalIgnoreCase);
            if (json) CliOutput.PrintJson(new { ok, message = reply });
            else if (ok) CliOutput.Ok(reply);
            else CliOutput.Error(reply);
            return ok ? 0 : 1;
        }

        /// <summary>Validates a checkout of the DNS list repository (index.json + servers/*.json) with the same parser the app uses, so a
        /// maintainer sees which entries the app would skip. Exit 1 when anything is skipped, missing or invalid.</summary>
        private static int CmdDnsCheckList(string[] args, bool json)
        {
            if (args.Length < 3) { CliOutput.Error($"Usage: {ExeName} dns check-list <folder of the MasselGUARD-dnslist checkout>"); return 1; }
            var dir = args[2];
            var indexPath = System.IO.Path.Combine(dir, "index.json");
            if (!System.IO.File.Exists(indexPath)) { CliOutput.Error($"No index.json in {dir}"); return 1; }
            var names = Models.DnsServerList.ParseIndex(System.IO.File.ReadAllText(indexPath), out var version, out var ierr);
            if (names == null) { CliOutput.Error($"index.json: {ierr}"); return 1; }

            bool bad = false;
            var texts = new Dictionary<string, string>();
            var report = new List<object>();
            foreach (var n in names)
            {
                var path = System.IO.Path.Combine(dir, "servers", n + ".json");
                if (!System.IO.File.Exists(path)) { CliOutput.Error($"{n}: servers\\{n}.json is listed in index.json but does not exist"); bad = true; continue; }
                var text = System.IO.File.ReadAllText(path);
                texts[n] = text;
                var list = Models.DnsServerList.ParseProvider(text, out var skipped, out var perr);
                if (list == null) { CliOutput.Error($"{n}: {perr}"); bad = true; continue; }
                if (skipped > 0) bad = true;
                report.Add(new { file = n, servers = list.Count, skipped });
                if (!json) (skipped > 0 ? (Action<string>)CliOutput.Error : CliOutput.Ok)($"{n}: {list.Count} server(s)" + (skipped > 0 ? $", {skipped} SKIPPED (invalid or duplicate)" : ""));
            }
            // files in servers/ that the index does not list are never read by the app
            var folder = System.IO.Path.Combine(dir, "servers");
            if (System.IO.Directory.Exists(folder))
                foreach (var f in System.IO.Directory.GetFiles(folder, "*.json"))
                {
                    var n = System.IO.Path.GetFileNameWithoutExtension(f);
                    if (!names.Contains(n)) { CliOutput.Error($"{n}.json is not listed in index.json, so the app ignores it"); bad = true; }
                }
            var data = Models.DnsServerList.Assemble(names, version, n => texts.TryGetValue(n, out var t) ? t : null, out var problem);
            if (data == null) { CliOutput.Error("Whole list: " + problem); return 1; }
            if (json) CliOutput.PrintJson(new { version, servers = data.Servers.Count, skipped = data.Skipped, files = report, ok = !bad });
            else if (!bad) CliOutput.Ok($"List OK: {data.Servers.Count} server(s) from {names.Count} file(s), version {version}.");
            else CliOutput.Error($"List has problems: {data.Servers.Count} usable server(s) from {names.Count} file(s).");
            return bad ? 1 : 0;
        }

        private static int CmdDns(string[] args, AppConfig cfg, bool json)
        {
            string sub = args.Length > 1 ? args[1].ToLowerInvariant() : "status";
            if (sub == "bypass") return CmdDnsBypass(args, cfg, json);
            if (sub == "check-list") return CmdDnsCheckList(args, json);
            if (sub != "status")
            {
                CliOutput.Error($"Unknown dns subcommand: '{sub}'. Use: dns status | dns bypass [seconds|stop|toggle] | dns check-list <folder>");
                return 1;
            }

            string ProfileName(string? id) =>
                string.IsNullOrEmpty(id)                     ? "(none)"
              : id == Models.DnsProfile.AutomaticId          ? "Automatic (DHCP)"
              : cfg.DnsProfiles.FirstOrDefault(p => p.Id == id)?.Name ?? $"(unknown: {id})";

            // Current per-interface resolvers - managed read, no admin required.
            var live = new List<(string name, string dns)>();
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                var addrs = ni.GetIPProperties().DnsAddresses.Select(a => a.ToString()).ToList();
                if (addrs.Count == 0) continue;
                live.Add((ni.Name, string.Join(", ", addrs)));
            }

            if (json)
            {
                CliOutput.PrintJson(new
                {
                    automation_enabled   = cfg.DnsAutomationEnabled,
                    default_profile      = ProfileName(cfg.DefaultDnsProfileId),
                    open_network_profile = ProfileName(cfg.OpenWifiDnsProfileId),
                    address_families     = cfg.DnsAddressFamilies,
                    profiles   = cfg.DnsProfiles.Select(p => new { name = p.Name, servers = p.ServersDisplay, encryption = p.EncryptionDisplay }),
                    interfaces = live.Select(l => new { name = l.name, dns = l.dns }),
                });
                return 0;
            }

            CliOutput.Info($"DNS automation: {(cfg.DnsAutomationEnabled ? "enabled" : "disabled")}");
            CliOutput.Info($"Default DNS:     {ProfileName(cfg.DefaultDnsProfileId)}");
            CliOutput.Info($"Open-network:    {ProfileName(cfg.OpenWifiDnsProfileId)}");
            CliOutput.Info($"Families:        {cfg.DnsAddressFamilies}");
            if (cfg.DnsProfiles.Count > 0)
            {
                CliOutput.Info("Profiles:");
                foreach (var p in cfg.DnsProfiles)
                    CliOutput.Info($"  • {p.Name} - {p.ServersDisplay} [{p.EncryptionDisplay}]");
            }
            if (live.Count > 0)
            {
                CliOutput.Info("Active interface resolvers:");
                foreach (var l in live)
                    CliOutput.Info($"  • {l.name}: {l.dns}");
            }
            return 0;
        }

        // ── network (read-only status) ──────────────────────────────────────────

        /// <summary>`network status` - the connected networks (Wi-Fi, wired, mobile broadband) with their identity
        /// (SSID, DNS suffix, gateway MAC, subnets, route metric), which one is primary, and what the
        /// current rules would do for the tunnel and per adapter for DNS, plus each rule's requirement.
        /// Read-only; needs no elevation and changes nothing (execution counters are in-memory only).</summary>
        private static int CmdNetwork(string[] args, AppConfig cfg, bool json)
        {
            string sub = args.Length > 1 ? args[1].ToLowerInvariant() : "status";
            if (sub != "status")
            {
                CliOutput.Error($"Unknown network subcommand: '{sub}'. Use: network status");
                return 1;
            }

            // SSID comes from the WLAN service; without a handle (no Wi-Fi hardware) Wi-Fi shows no name.
            using var wifi = new Services.WiFiService();
            wifi.Start();
            wifi.QueryCurrentSsid();
            // Nearby Wi-Fi (#86): only scanned when the setting is on and a rule or trusted entry uses it.
            var nearbyInUse = Services.NetworkMatcher.NearbySsidsInUse(cfg);
            Services.WiFiService.NearbyScan? nearbyScan = cfg.NearbyWifiEnabled && nearbyInUse.Count > 0 ? wifi.ScanNearby() : null;
            var snap = Services.NetworkMonitor.Capture(cfg.PrimaryNetworkMode,
                guid => guid == wifi.CurrentInterfaceGuid ? (wifi.CurrentSsid, wifi.IsOpenNetwork) : (null, false),
                wifiOnly: cfg.SimpleWifiMode,
                nearbySsids: Services.NetworkMatcher.FilterNearby(nearbyScan?.Ssids, nearbyInUse));

            // Public IP (#87): asked (once, at the address the user entered) only when the setting is on, a rule or trusted
            // entry uses it and no tunnel is up - the same conditions as the window.
            bool ipInUse = Services.NetworkMatcher.PublicIpInUse(cfg);
            bool tunnelUp = cfg.Tunnels.Any(t => IsActive(t));
            Services.PublicIpProbe.Result? ip = null;
            if (ipInUse && snap.Primary != null && !tunnelUp)
            {
                ip = Services.PublicIpProbe.RunAsync(cfg.PublicIpLookupUrl).GetAwaiter().GetResult();
                snap = Services.NetworkMatcher.WithPublicIp(snap, ip.Ip);
            }

            var now    = DateTime.Now;
            var engine = new Services.RuleEngine();
            var tunnel = engine.EvaluateNetwork(cfg, snap.Primary);
            var dns    = snap.Adapters.Select(a => (a, r: Services.DnsPolicy.Evaluate(cfg, a, now))).ToList();
            var rules  = cfg.Rules.Select(r => (r, t: Services.RuleTester.Test(r, cfg, snap, now))).ToList();

            string DnsName(Services.DnsPolicy.DnsResult r) => r.Action switch
            {
                Services.DnsPolicy.DnsActionKind.Apply     => cfg.DnsProfiles.FirstOrDefault(p => p.Id == r.ProfileId)?.Name ?? r.ProfileId ?? "?",
                Services.DnsPolicy.DnsActionKind.Automatic => "Automatic (DHCP)",
                _                                          => "no change",
            };

            if (json)
            {
                CliOutput.PrintJson(new
                {
                    primary_mode   = cfg.PrimaryNetworkMode,
                    nearby_wifi    = new
                    {
                        enabled = cfg.NearbyWifiEnabled, in_use = nearbyInUse.OrderBy(x => x).ToList(),
                        nearby = Services.NetworkMatcher.FilterNearby(nearbyScan?.Ssids, nearbyInUse),
                        problem = nearbyScan?.Problem,
                    },
                    public_ip = new
                    {
                        enabled = cfg.PublicIpEnabled, in_use = ipInUse, address = ip?.Ip,
                        problem = ip?.Problem ?? (ipInUse && tunnelUp ? "a tunnel is up, not asked" : null),
                    },
                    networks = snap.Adapters.Select(a => new
                    {
                        adapter = a.AdapterName, adapter_description = a.AdapterDescription, adapter_mac = a.AdapterMac,
                        kind = a.Kind, primary = a.IsPrimary, ssid = a.Ssid, open = a.IsOpen,
                        dns_suffix = a.DnsSuffix, gateway = a.Gateway, gateway_mac = a.GatewayMac,
                        subnets = a.Subnets, dhcp_server = a.DhcpServer,
                        route_metric = a.RouteMetric == int.MaxValue ? (int?)null : a.RouteMetric,
                    }),
                    tunnel_decision = new { action = tunnel.Action.ToString(), tunnel = tunnel.TunnelName, reason = tunnel.Reason, details = tunnel.Details },
                    dns_decisions   = dns.Select(d => new { adapter = d.a.AdapterName, action = d.r.Action.ToString(), profile = DnsName(d.r), reason = d.r.Reason }),
                    rules = rules.Select(x => new { rule = x.r.RuleName, kind = x.r.Kind, enabled = x.r.Enabled, met = x.t.Met, detail = x.t.Summary, notes = x.t.Notes }),
                });
                return 0;
            }

            CliOutput.Info($"Primary mode:   {cfg.PrimaryNetworkMode}");
            CliOutput.Info($"Simple Wi-Fi:   {(cfg.SimpleWifiMode ? "ON - only Wi-Fi networks and plain SSID rules are used" : "off")}");
            CliOutput.Info("Rule order:     first matching rule in the rules table, top-down");
            if (!cfg.NearbyWifiEnabled)
                CliOutput.Info("Nearby Wi-Fi:   off" + (nearbyInUse.Count > 0 || cfg.Rules.Any(Services.NetworkMatcher.UsesNearby) ? " (rules that use it are not used)" : ""));
            else if (nearbyInUse.Count == 0)
                CliOutput.Info("Nearby Wi-Fi:   on, not used by any rule or trusted entry");
            else if (nearbyScan?.Ssids == null)
                CliOutput.Info($"Nearby Wi-Fi:   UNKNOWN - {nearbyScan?.Problem}; conditions that use it change nothing");
            else
            {
                var seen = Services.NetworkMatcher.FilterNearby(nearbyScan.Ssids, nearbyInUse)!;
                CliOutput.Info($"Nearby Wi-Fi:   in range: {(seen.Count == 0 ? "none" : string.Join(", ", seen))} " +
                               $"(of {string.Join(", ", nearbyInUse.OrderBy(x => x))})");
            }
            if (!cfg.PublicIpEnabled)
                CliOutput.Info("Public IP:      off" + (cfg.Rules.Any(Services.NetworkMatcher.UsesPublicIp) ? " (rules that use it are not used)" : ""));
            else if (!ipInUse)
                CliOutput.Info("Public IP:      on, not used by any rule or trusted entry");
            else if (tunnelUp)
                CliOutput.Info("Public IP:      UNKNOWN - a tunnel is up, so it is not asked; conditions that use it do not match");
            else if (ip?.Ip == null)
                CliOutput.Info($"Public IP:      UNKNOWN - {ip?.Problem ?? "no network"}; conditions that use it do not match");
            else
                CliOutput.Info($"Public IP:      {ip.Ip} (asked at {cfg.PublicIpLookupUrl.Trim()})");
            if (snap.IsEmpty) CliOutput.Info("Networks:       none connected");
            else
            {
                CliOutput.Info("Networks:");
                foreach (var a in snap.Adapters.OrderByDescending(x => x.IsPrimary))
                {
                    CliOutput.Info($"  {(a.IsPrimary ? "*" : "-")} {a.AdapterName} ({a.Kind}{(a.IsPrimary ? ", primary" : "")})");
                    CliOutput.Info($"      Device:       {a.AdapterDescription ?? "-"}  (adapter MAC {a.AdapterMac ?? "-"})");
                    if (a.IsWifi)          CliOutput.Info($"      SSID:         {a.Ssid ?? "(unknown)"}{(a.IsOpen ? " (open)" : "")}");
                    CliOutput.Info($"      DNS suffix:   {a.DnsSuffix ?? "-"}");
                    CliOutput.Info($"      Gateway:      {a.Gateway ?? "-"}{(a.GatewayMac != null ? $"  ({a.GatewayMac})" : "")}");
                    CliOutput.Info($"      Subnets:      {(a.Subnets.Count == 0 ? "-" : string.Join(", ", a.Subnets))}");
                    CliOutput.Info($"      Route metric: {(a.RouteMetric == int.MaxValue ? "no default route" : a.RouteMetric.ToString())}");
                }
            }

            CliOutput.Info($"Tunnel (primary network): {tunnel.Action}{(tunnel.TunnelName != null ? " " + tunnel.TunnelName : "")} - {tunnel.Reason}");
            if (tunnel.Details != null) foreach (var d in tunnel.Details) CliOutput.Info($"      {d}");
            if (dns.Count > 0)
            {
                CliOutput.Info("DNS (per adapter):");
                foreach (var d in dns) CliOutput.Info($"  {d.a.AdapterName}: {DnsName(d.r)} - {d.r.Reason}");
            }
            if (rules.Count > 0)
            {
                CliOutput.Info("Rules (requirement now):");
                foreach (var x in rules)
                    CliOutput.Info($"  [{(x.t.Met ? "met    " : "not met")}] {x.r.RuleName}{(x.r.Enabled ? "" : " (disabled)")} - {x.t.Summary}");
            }
            return 0;
        }

        // ── selftest (hidden) ───────────────────────────────────────────────────

        /// <summary>Runs built-in self-tests. Currently the CIDR split-tunnel math
        /// (<see cref="Services.CidrMath.RunSelfTest"/>). Exit 0 = all passed, 1 = failures.</summary>
        private static int CmdSelfTest(string[] args)
        {
            var (cidrPass, cidrFail, cidrFailures) = Services.CidrMath.RunSelfTest();
            var (erPass,   erFail,   erFailures)   = Services.EndpointResolver.RunSelfTest();
            var (efPass,   efFail,   efFailures)   = Services.EndpointRefresher.RunSelfTest();
            var (ksPass,   ksFail,   ksFailures)   = Services.KillSwitchService.RunSelfTest();
            var (backPass, backFail, backFailures) = Services.RouteBasedBackend.SelfTest();
            var (expPass,  expFail,  expFailures)  = Services.TunnelExportService.SelfTest();
            var (dnsPass,  dnsFail,  dnsFailures)  = Services.DnsPolicy.RunSelfTest();
            var (netPass,  netFail,  netFailures)  = Services.NetworkMatcher.RunSelfTest();
            var (rtPass,   rtFail,   rtFailures)   = Services.RuleTester.RunSelfTest();
            var (rePass,   reFail,   reFailures)   = Services.RuleEngine.RunSelfTest();
            var (smPass,   smFail,   smFailures)   = Services.RuleSimulator.RunSelfTest();
            var (toPass,   toFail,   toFailures)   = Models.TempOverride.RunSelfTest();
            var (cpPass,   cpFail,   cpFailures)   = Services.CommandPipe.RunSelfTest();
            var (scPass,   scFail,   scFailures)   = Models.Shortcut.RunSelfTest();
            var (opPass,   opFail,   opFailures)   = Services.FakeOps.RunSelfTest();
            var (rpPass,   rpFail,   rpFailures)   = Services.PrivilegedRpcTests.RunSelfTest();
            var (hkPass,   hkFail,   hkFailures)   = Services.DnsHoldKeeper.RunSelfTest();
            var (tsPass,   tsFail,   tsFailures)   = Services.FileTunnelStore.RunSelfTest();
            var (arPass,   arFail,   arFailures)   = Services.AutostartRunKey.RunSelfTest();
            var (bpPass,   bpFail,   bpFailures)   = Services.BypassPlan.RunSelfTest();
            var (ifPass,   ifFail,   ifFailures)   = Services.InstallFiles.RunSelfTest();
            var (haPass,   haFail,   haFailures)   = Services.HeadlessPlanner.RunSelfTest();
            var (crPass,   crFail,   crFailures)   = Services.ConnectRetry.RunSelfTest();
            var (sfPass,   sfFail,   sfFailures)   = Services.SecureFolders.RunSelfTest();
            var (ucPass,   ucFail,   ucFailures)   = UpdateChecker.RunSelfTest();
            var (bcPass,   bcFail,   bcFailures)   = Services.BypassClient.RunSelfTest();
            var (dlPass,   dlFail,   dlFailures)   = Models.DnsServerList.RunSelfTest();
            var (dpPass,   dpFail,   dpFailures)   = Services.DnsProbe.RunSelfTest();
            var (saPass,   saFail,   saFailures)   = Services.ScriptApproval.RunSelfTest();
            var (svPass,   svFail,   svFailures)   = Services.SvgPathReader.RunSelfTest();
            var (cfPass,   cfFail,   cfFailures)   = ConfigService.RunSelfTest();
            var (wcPass,   wcFail,   wcFailures)   = WireGuardConf.RunSelfTest();
            var (nmPass,   nmFail,   nmFailures)   = Services.NetworkMonitor.RunSelfTest();
            var (dsPass,   dsFail,   dsFailures)   = Services.DnsService.RunSelfTest();
            var (pcPass,   pcFail,   pcFailures)   = Services.ProcessCapture.RunSelfTest();
            var (gsPass,   gsFail,   gsFailures)   = Services.GroupScope.RunSelfTest();
            var (piPass,   piFail,   piFailures)   = Services.PublicIpProbe.RunSelfTest();

            foreach (var f in cidrFailures) CliOutput.Error($"FAIL CidrMath {f}");
            foreach (var f in erFailures)   CliOutput.Error($"FAIL EndpointResolver {f}");
            foreach (var f in efFailures)   CliOutput.Error($"FAIL EndpointRefresher {f}");
            foreach (var f in ksFailures)   CliOutput.Error($"FAIL KillSwitch {f}");
            foreach (var f in backFailures) CliOutput.Error($"FAIL Backend {f}");
            foreach (var f in expFailures)  CliOutput.Error($"FAIL Export {f}");
            foreach (var f in dnsFailures)  CliOutput.Error($"FAIL DnsPolicy {f}");
            foreach (var f in netFailures)  CliOutput.Error($"FAIL NetworkMatcher {f}");
            foreach (var f in rtFailures)   CliOutput.Error($"FAIL RuleTester {f}");
            foreach (var f in reFailures)   CliOutput.Error($"FAIL RuleEngine {f}");
            foreach (var f in smFailures)   CliOutput.Error($"FAIL RuleSimulator {f}");
            foreach (var f in toFailures)   CliOutput.Error($"FAIL TempOverride {f}");
            foreach (var f in cpFailures)   CliOutput.Error($"FAIL CommandPipe {f}");
            foreach (var f in scFailures)   CliOutput.Error($"FAIL Shortcut {f}");
            foreach (var f in opFailures)   CliOutput.Error($"FAIL PrivilegedOps {f}");
            foreach (var f in rpFailures)   CliOutput.Error($"FAIL PrivilegedRpc {f}");
            foreach (var f in hkFailures)   CliOutput.Error($"FAIL DnsHoldKeeper {f}");
            foreach (var f in tsFailures)   CliOutput.Error($"FAIL TunnelStore {f}");
            foreach (var f in arFailures)   CliOutput.Error($"FAIL AutostartRunKey {f}");
            foreach (var f in bpFailures)   CliOutput.Error($"FAIL BypassPlan {f}");
            foreach (var f in ifFailures)   CliOutput.Error($"FAIL InstallFiles {f}");
            foreach (var f in haFailures)   CliOutput.Error($"FAIL HeadlessPlanner {f}");
            foreach (var f in crFailures)   CliOutput.Error($"FAIL ConnectRetry {f}");
            foreach (var f in sfFailures)   CliOutput.Error($"FAIL SecureFolders {f}");
            foreach (var f in ucFailures)   CliOutput.Error($"FAIL UpdateChecker {f}");
            foreach (var f in bcFailures)   CliOutput.Error($"FAIL BypassClient {f}");
            foreach (var f in dlFailures)   CliOutput.Error($"FAIL DnsServerList {f}");
            foreach (var f in dpFailures)   CliOutput.Error($"FAIL DnsProbe {f}");
            foreach (var f in saFailures)   CliOutput.Error($"FAIL ScriptApproval {f}");
            foreach (var f in svFailures)   CliOutput.Error($"FAIL SvgPathReader {f}");
            foreach (var f in cfFailures)   CliOutput.Error($"FAIL ConfigService {f}");
            foreach (var f in wcFailures)   CliOutput.Error($"FAIL WireGuardConf {f}");
            foreach (var f in nmFailures)   CliOutput.Error($"FAIL NetworkMonitor {f}");
            foreach (var f in dsFailures)   CliOutput.Error($"FAIL DnsService {f}");
            foreach (var f in pcFailures)   CliOutput.Error($"FAIL ProcessCapture {f}");
            foreach (var f in gsFailures)   CliOutput.Error($"FAIL GroupScope {f}");
            foreach (var f in piFailures)   CliOutput.Error($"FAIL PublicIpProbe {f}");

            int pass = cidrPass + erPass + efPass + ksPass + backPass + expPass + dnsPass + netPass + rtPass + rePass + smPass + toPass + cpPass + scPass + opPass + rpPass + hkPass + tsPass + arPass + bpPass + ifPass + haPass + crPass + sfPass + ucPass + bcPass + dlPass + dpPass + saPass + svPass + cfPass + wcPass + nmPass + dsPass + pcPass + gsPass + piPass;
            int fail = cidrFail + erFail + efFail + ksFail + backFail + expFail + dnsFail + netFail + rtFail + reFail + smFail + toFail + cpFail + scFail + opFail + rpFail + hkFail + tsFail + arFail + bpFail + ifFail + haFail + crFail + sfFail + ucFail + bcFail + dlFail + dpFail + saFail + svFail + cfFail + wcFail + nmFail + dsFail + pcFail + gsFail + piFail;
            if (fail == 0) CliOutput.Ok($"Self-test: {pass} passed (CidrMath {cidrPass}, EndpointResolver {erPass}, EndpointRefresher {efPass}, KillSwitch {ksPass}, Backend {backPass}, Export {expPass}, DnsPolicy {dnsPass}, NetworkMatcher {netPass}, RuleTester {rtPass}, RuleEngine {rePass}, RuleSimulator {smPass}, TempOverride {toPass}, CommandPipe {cpPass}, Shortcut {scPass}, PrivilegedOps {opPass}, PrivilegedRpc {rpPass}, DnsHoldKeeper {hkPass}, TunnelStore {tsPass}, AutostartRunKey {arPass}, BypassPlan {bpPass}, InstallFiles {ifPass}, HeadlessPlanner {haPass}, ConnectRetry {crPass}, SecureFolders {sfPass}, UpdateChecker {ucPass}, BypassClient {bcPass}, DnsServerList {dlPass}, DnsProbe {dpPass}, ScriptApproval {saPass}, SvgPathReader {svPass}, ConfigService {cfPass}, WireGuardConf {wcPass}, NetworkMonitor {nmPass}, DnsService {dsPass}, ProcessCapture {pcPass}, GroupScope {gsPass}, PublicIpProbe {piPass}).");
            else           CliOutput.Error($"Self-test: {pass} passed, {fail} failed.");
            return fail == 0 ? 0 : 1;
        }

        // ── list ──────────────────────────────────────────────────────────────

        private static int CmdList(AppConfig cfg, bool json, string? group, bool activeOnly)
        {
            var tunnels = cfg.Tunnels.AsEnumerable();

            if (!string.IsNullOrEmpty(group))
                tunnels = tunnels.Where(t =>
                    string.Equals(t.Group, group, StringComparison.OrdinalIgnoreCase));

            var rows = tunnels
                .Select(t => (t.Name, Active: IsActive(t), t.Source, t.Group))
                .ToList();

            if (activeOnly)
                rows = rows.Where(r => r.Active).ToList();

            if (json)
            {
                CliOutput.PrintJson(rows.Select(t => new
                {
                    name   = t.Name,
                    status = t.Active ? "connected" : "idle",
                    source = t.Source,
                    group  = string.IsNullOrEmpty(t.Group) ? null : (string?)t.Group,
                }));
            }
            else if (rows.Count == 0)
                CliOutput.Info(activeOnly ? "No active tunnels." : "No tunnels found.");
            else
                CliOutput.PrintTunnelTable(rows);

            return 0;
        }

        // ── status ────────────────────────────────────────────────────────────

        private static int CmdStatus(AppConfig cfg, bool json)
        {
            var active = cfg.Tunnels.Where(t => IsActive(t)).ToList();

            if (json)
            {
                CliOutput.PrintJson(new
                {
                    active_count = active.Count,
                    tunnels      = active.Select(t => t.Name).ToArray(),
                });
            }
            else if (active.Count == 0)
                CliOutput.Info("No active tunnels.");
            else
            {
                CliOutput.Info($"Active: {active.Count}");
                foreach (var t in active)
                    CliOutput.Info($"  • {t.Name}");
            }
            return 0;
        }

        // ── connect ───────────────────────────────────────────────────────────

        private static int CmdConnect(string[] args, AppConfig cfg, bool json, bool quiet, string? group)
        {
            bool useDefault = args.Any(a => string.Equals(a, "--default", StringComparison.OrdinalIgnoreCase));
            bool useAll     = args.Any(a => string.Equals(a, "--all",     StringComparison.OrdinalIgnoreCase));

            if (useAll) return CmdConnectAll(cfg, json, quiet, group);

            StoredTunnel? tunnel;

            if (useDefault)
            {
                if (string.IsNullOrEmpty(cfg.DefaultTunnel))
                {
                    PrintResult(quiet, json, "error", "No default tunnel is configured.");
                    return 1;
                }
                tunnel = FindTunnel(cfg, cfg.DefaultTunnel);
                if (tunnel == null)
                {
                    PrintResult(quiet, json, "error",
                        $"Default tunnel '{cfg.DefaultTunnel}' not found in config.");
                    return 1;
                }
            }
            else
            {
                var name = args.Skip(1).FirstOrDefault(a =>
                    !a.StartsWith("--", StringComparison.Ordinal));
                if (name == null)
                {
                    CliOutput.Error($"Usage: {ExeName} connect <name>    [options]");
                    CliOutput.Error($"       {ExeName} connect --default  [options]");
                    CliOutput.Error($"       {ExeName} connect --all      [--group <name>] [options]");
                    return 1;
                }
                tunnel = FindTunnel(cfg, name);
                if (tunnel == null)
                {
                    PrintResult(quiet, json, "error", $"Tunnel '{name}' not found.");
                    return 1;
                }
            }

            // ── Override fields (Case B) ──────────────────────────────────────
            var overrides = ParseOverrides(args);
            if (overrides.Count > 0)
            {
                var plain = TunnelService.DecryptConfig(tunnel);
                if (string.IsNullOrEmpty(plain))
                {
                    PrintResult(quiet, json, "error",
                        $"Cannot read config for '{tunnel.Name}' - override not possible.");
                    return 1;
                }
                var patched = WireGuardConf.Patch(plain, overrides);
                // Work on a shallow clone so we don't mutate the stored tunnel
                tunnel = new StoredTunnel
                {
                    Name                = tunnel.Name,
                    Source              = tunnel.Source,
                    Group               = tunnel.Group,
                    Notes               = tunnel.Notes,
                    Config              = TunnelService.EncryptConfig(patched),
                    Path                = null,   // use inline config
                    KillSwitch          = tunnel.KillSwitch,
                    SplitMode           = tunnel.SplitMode,
                    SplitRanges         = tunnel.SplitRanges,
                    SplitApps           = tunnel.SplitApps,
                    EndpointIpVersion   = tunnel.EndpointIpVersion,
                    PreConnectScript    = tunnel.PreConnectScript,
                    PostConnectScript   = tunnel.PostConnectScript,
                    PreDisconnectScript = tunnel.PreDisconnectScript,
                    PostDisconnectScript= tunnel.PostDisconnectScript,
                };
            }

            if (IsActive(tunnel))
            {
                PrintResult(quiet, json, "already_connected",
                    $"Tunnel '{tunnel.Name}' is already connected.");
                return 2;
            }

            bool ok = MakeTunnelService().Connect(tunnel, cfg, "CLI");
            if (ok)
                PrintResult(quiet, json, "connected", $"Tunnel '{tunnel.Name}' connected.{KillSwitchNote(tunnel.Name)}");
            else
                PrintResult(quiet, json, "error", $"Failed to connect tunnel '{tunnel.Name}'.");

            return ok ? 0 : 1;
        }

        // ── connect --all ─────────────────────────────────────────────────────

        private static int CmdConnectAll(AppConfig cfg, bool json, bool quiet, string? group)
        {
            var tunnels = cfg.Tunnels.AsEnumerable();
            if (!string.IsNullOrEmpty(group))
                tunnels = tunnels.Where(t =>
                    string.Equals(t.Group, group, StringComparison.OrdinalIgnoreCase));

            var toConnect = tunnels.Where(t => !IsActive(t)).ToList();

            if (toConnect.Count == 0)
            {
                PrintResult(quiet, json, "already_connected",
                    group == null ? "All tunnels are already connected."
                                  : $"All tunnels in group '{group}' are already connected.");
                return 2;
            }

            var svc       = MakeTunnelService();
            var connected = new List<string>();
            var failed    = new List<string>();

            foreach (var t in toConnect)
                (svc.Connect(t, cfg, "CLI") ? connected : failed).Add(t.Name);

            if (json)
                CliOutput.PrintJson(new { connected = connected.ToArray(), failed = failed.ToArray() });
            else if (!quiet)
            {
                if (connected.Count > 0)
                    CliOutput.Ok($"Connected {connected.Count} tunnel(s): {string.Join(", ", connected)}");
                if (failed.Count > 0)
                    CliOutput.Error($"Failed: {string.Join(", ", failed)}");
            }

            return failed.Count == 0 ? 0 : 1;
        }

        // ── disconnect ────────────────────────────────────────────────────────

        private static int CmdDisconnect(string[] args, AppConfig cfg, bool json, bool quiet)
        {
            var name = args.Skip(1).FirstOrDefault(a =>
                !a.StartsWith("--", StringComparison.Ordinal));
            if (name == null)
            {
                CliOutput.Error($"Usage: {ExeName} disconnect <name> [--json] [--quiet]");
                return 1;
            }

            var tunnel = FindTunnel(cfg, name);
            if (tunnel == null)
            {
                // A rawconnect without --save is not in the config, but its kill switch can outlive it.
                if (ReleaseLeftover(name))
                {
                    PrintResult(quiet, json, "disconnected", $"Kill switch of '{name}' removed.");
                    return 0;
                }
                PrintResult(quiet, json, "error", $"Tunnel '{name}' not found.");
                return 1;
            }

            if (!IsActive(tunnel))
            {
                if (ReleaseLeftover(tunnel.Name))
                {
                    PrintResult(quiet, json, "disconnected",
                        $"Tunnel '{tunnel.Name}' was already disconnected; its kill switch is removed.");
                    return 0;
                }
                PrintResult(quiet, json, "already_disconnected",
                    $"Tunnel '{tunnel.Name}' is already disconnected.");
                return 2;
            }

            if (!MakeTunnelService().Disconnect(tunnel))
            {
                PrintResult(quiet, json, "error", $"Failed to disconnect tunnel '{tunnel.Name}'.");
                return 1;
            }
            PrintResult(quiet, json, "disconnected", $"Tunnel '{tunnel.Name}' disconnected.");
            return 0;
        }

        // ── disconnect-all ────────────────────────────────────────────────────

        private static int CmdDisconnectAll(AppConfig cfg, bool json, bool quiet, string? group)
        {
            var tunnels = cfg.Tunnels.AsEnumerable();
            if (!string.IsNullOrEmpty(group))
                tunnels = tunnels.Where(t =>
                    string.Equals(t.Group, group, StringComparison.OrdinalIgnoreCase));

            var active = tunnels.Where(t => IsActive(t)).ToList();

            var svc = MakeTunnelService();
            int done = active.Count(t => svc.Disconnect(t));

            // Without --group this is also the way out when a kill switch outlived its tunnel.
            int released = group == null ? LeftoverKillSwitches().Count(ReleaseLeftover) : 0;
            var note = released > 0 ? $" Removed {released} leftover kill switch(es)." : "";
            // Also lifts a block left without any tunnel rule.
            if (group == null) new KillSwitchService(MakeLog()).CleanupStaleRules();

            if (done < active.Count)
            {
                PrintResult(quiet, json, "error",
                    $"Disconnected {done} of {active.Count} tunnel(s).{note}");
                return 1;
            }
            if (active.Count == 0 && released == 0)
            {
                PrintResult(quiet, json, "already_disconnected",
                    group == null ? "No active tunnels."
                                  : $"No active tunnels in group '{group}'.");
                return 2;
            }

            PrintResult(quiet, json, "disconnected",
                $"Disconnected {done} tunnel(s).{note}");
            return 0;
        }

        // ── info ──────────────────────────────────────────────────────────────

        private static int CmdInfo(string[] args, AppConfig cfg, bool json)
        {
            var name = args.Skip(1).FirstOrDefault(a =>
                !a.StartsWith("--", StringComparison.Ordinal));
            if (name == null) { CliOutput.Error($"Usage: {ExeName} info <name> [--json]"); return 1; }

            var tunnel = FindTunnel(cfg, name);
            if (tunnel == null) { CliOutput.Error($"Tunnel '{name}' not found."); return 1; }

            bool isActive = IsActive(tunnel);

            var hist = new HistoryService();
            hist.Load();

            var openSession = hist.Entries.FirstOrDefault(e =>
                e.TunnelName.Equals(tunnel.Name, StringComparison.OrdinalIgnoreCase)
                && e.DisconnectedAt == null);

            var lastSession = hist.Entries.FirstOrDefault(e =>
                e.TunnelName.Equals(tunnel.Name, StringComparison.OrdinalIgnoreCase));

            TimeSpan? uptime = isActive && openSession != null
                ? DateTime.UtcNow - openSession.ConnectedAt : (TimeSpan?)null;

            if (json)
            {
                CliOutput.PrintJson(new
                {
                    name           = tunnel.Name,
                    status         = isActive ? "connected" : "idle",
                    type           = tunnel.Source,
                    group          = string.IsNullOrEmpty(tunnel.Group) ? null : (string?)tunnel.Group,
                    uptime_sec     = uptime.HasValue ? (int?)((int)uptime.Value.TotalSeconds) : null,
                    last_source    = lastSession?.Source,
                    last_connected = lastSession?.ConnectedAt.ToLocalTime().ToString("o"),
                    split_mode     = SplitModeActive(tunnel) ? tunnel.SplitMode : null,
                    split_ranges   = SplitModeActive(tunnel) ? tunnel.SplitRanges.ToArray() : null,
                    endpoint_ip    = Services.EndpointResolver.Effective(tunnel.EndpointIpVersion, cfg.EndpointIpVersion),
                    endpoint_ip_setting = Services.EndpointResolver.NormalizeChoice(tunnel.EndpointIpVersion),
                });
            }
            else
            {
                CliOutput.Info($"  Name:    {tunnel.Name}");
                CliOutput.Info($"  Group:   {(string.IsNullOrEmpty(tunnel.Group) ? "-" : tunnel.Group)}");
                CliOutput.Info($"  Status:  {(isActive ? $"● Connected  {(uptime.HasValue ? FormatUptime(uptime.Value) : "unknown")}" : "○ Disconnected")}");

                if (SplitModeActive(tunnel))
                {
                    var verb = tunnel.SplitMode!.Equals("exclude", StringComparison.OrdinalIgnoreCase)
                        ? "exclude" : "include";
                    CliOutput.Info($"  Split:   {verb} - {string.Join(", ", tunnel.SplitRanges)}");
                }

                var endpointIp = Services.EndpointResolver.Effective(tunnel.EndpointIpVersion, cfg.EndpointIpVersion);
                var fromGlobal = Services.EndpointResolver.NormalizeChoice(tunnel.EndpointIpVersion) == Services.EndpointResolver.Global;
                if (!fromGlobal || endpointIp != Services.EndpointResolver.Default)
                {
                    var text = endpointIp switch
                    {
                        Services.EndpointResolver.PreferV6 => "prefer IPv6",
                        Services.EndpointResolver.OnlyV6   => "IPv6 only",
                        Services.EndpointResolver.Windows  => "Windows order",
                        _                                  => "WireGuard default (IPv4 first)",
                    };
                    CliOutput.Info($"  Endpoint IP: {text}{(fromGlobal ? " (global setting)" : "")}");
                }

                if (isActive)
                    foreach (var p in Services.WireGuardApi.GetPeers(tunnel.Name) ?? new())
                        CliOutput.Info($"  Peer:    {(p.Address == null ? "no endpoint" : p.Address.Contains(':') ? $"[{p.Address}]:{p.Port}" : $"{p.Address}:{p.Port}")}, " +
                                       $"handshake {(p.LastHandshakeUtc is { } h ? $"{(int)(DateTime.UtcNow - h).TotalSeconds} s ago" : "never")}, " +
                                       $"sent {p.TxBytes} B, received {p.RxBytes} B");

                if (lastSession != null)
                {
                    var when = FormatWhen(lastSession.ConnectedAt.ToLocalTime());
                    var src  = string.IsNullOrEmpty(lastSession.Source) ? "Manual" : lastSession.Source;
                    if (isActive)
                        CliOutput.Info($"  Source:  {src}  ({when})");
                    else
                    {
                        var dur = lastSession.DisconnectedAt.HasValue
                            ? FormatUptime(lastSession.DisconnectedAt.Value - lastSession.ConnectedAt) : "-";
                        CliOutput.Info($"  Last:    {when}  -  {dur}  ({src})");
                    }
                }
            }
            return 0;
        }

        // ── log ───────────────────────────────────────────────────────────────

        private static int CmdLog(string[] args, bool json, string logType)
        {
            int n = 20;
            var nArg = args.Skip(1).FirstOrDefault(a => !a.StartsWith("-", StringComparison.Ordinal));
            if (nArg != null) int.TryParse(nArg, out n);
            if (n <= 0) n = 20;

            bool extended = string.Equals(logType, "extended", StringComparison.OrdinalIgnoreCase);

            var hist = new HistoryService();
            hist.Load();
            var entries = hist.Entries.Take(n).ToList();

            if (json)
            {
                CliOutput.PrintJson(entries.Select(e => new
                {
                    tunnel          = e.TunnelName,
                    connected_at    = e.ConnectedAt.ToLocalTime().ToString("o"),
                    disconnected_at = e.DisconnectedAt?.ToLocalTime().ToString("o"),
                    duration_sec    = e.DisconnectedAt.HasValue
                        ? (int?)(int)(e.DisconnectedAt.Value - e.ConnectedAt).TotalSeconds : null,
                    active = e.DisconnectedAt == null,
                    source = extended ? e.Source : null,
                }));
                return 0;
            }

            if (entries.Count == 0) { CliOutput.Info("No history entries found."); return 0; }

            int nameW = Math.Max(entries.Max(e => e.TunnelName.Length), 6);
            int whenW = 18, durW = 10;

            CliOutput.Info(extended
                ? $"  {"Tunnel".PadRight(nameW)}  {"When".PadRight(whenW)}  {"Duration".PadRight(durW)}  Source"
                : $"  {"Tunnel".PadRight(nameW)}  {"When".PadRight(whenW)}  Duration");
            CliOutput.Info($"  {new string('─', nameW)}  {new string('─', whenW)}  {new string('─', durW)}{(extended ? "  ──────────────────" : "")}");

            foreach (var e in entries)
            {
                var when = FormatWhen(e.ConnectedAt.ToLocalTime()).PadRight(whenW);
                var dur  = e.DisconnectedAt.HasValue
                    ? FormatUptime(e.DisconnectedAt.Value - e.ConnectedAt).PadRight(durW)
                    : "active    ";

                if (extended)
                    CliOutput.Info($"  {e.TunnelName.PadRight(nameW)}  {when}  {dur}  {(string.IsNullOrEmpty(e.Source) ? "Manual" : e.Source)}");
                else
                    CliOutput.Info($"  {e.TunnelName.PadRight(nameW)}  {when}  {dur.TrimEnd()}");
            }
            return 0;
        }

        // ── tunnel-history ────────────────────────────────────────────────

        private static int CmdTunnelHistory(string[] args, bool json)
        {
            int n = 20;
            var nArg = args.Skip(1).FirstOrDefault(a => !a.StartsWith("-", StringComparison.Ordinal));
            if (nArg != null) int.TryParse(nArg, out n);
            if (n <= 0) n = 20;

            var hist = new HistoryService();
            hist.Load();
            var entries = hist.Entries.Take(n).ToList();

            if (json)
            {
                CliOutput.PrintJson(entries.Select(e => new
                {
                    tunnel          = e.TunnelName,
                    connected_at    = e.ConnectedAt.ToLocalTime().ToString("o"),
                    disconnected_at = e.DisconnectedAt?.ToLocalTime().ToString("o"),
                    duration_sec    = e.DisconnectedAt.HasValue
                        ? (int?)(int)(e.DisconnectedAt.Value - e.ConnectedAt).TotalSeconds : null,
                    active          = e.DisconnectedAt == null,
                    source          = e.Source,
                    rx_bytes        = e.SessionRxBytes,
                    tx_bytes        = e.SessionTxBytes,
                }));
                return 0;
            }

            if (entries.Count == 0) { CliOutput.Info("No connection history."); return 0; }

            int nameW = Math.Max(entries.Max(e => e.TunnelName.Length), 6);
            int whenW = 18, durW = 10;

            CliOutput.Info($"  {"Tunnel".PadRight(nameW)}  {"When".PadRight(whenW)}  {"Duration".PadRight(durW)}  Source");
            CliOutput.Info($"  {new string('─', nameW)}  {new string('─', whenW)}  {new string('─', durW)}  ──────────────────");

            foreach (var e in entries)
            {
                var when = FormatWhen(e.ConnectedAt.ToLocalTime()).PadRight(whenW);
                var dur  = e.DisconnectedAt.HasValue
                    ? FormatUptime(e.DisconnectedAt.Value - e.ConnectedAt).PadRight(durW)
                    : "active    ";
                var src  = string.IsNullOrEmpty(e.Source) ? "Manual" : e.Source;
                CliOutput.Info($"  {e.TunnelName.PadRight(nameW)}  {when}  {dur}  {src}");
            }
            return 0;
        }

        // ── wifi-history ──────────────────────────────────────────────────────

        private static int CmdWifiHistory(string[] args, bool json)
        {
            int n = 20;
            var nArg = args.Skip(1).FirstOrDefault(a => !a.StartsWith("-", StringComparison.Ordinal));
            if (nArg != null) int.TryParse(nArg, out n);
            if (n <= 0) n = 20;

            var hist = new HistoryService();
            hist.LoadSsid();
            var entries = hist.SsidEntries.Take(n).ToList();

            if (json)
            {
                CliOutput.PrintJson(entries.Select(e => new
                {
                    ssid            = e.Ssid,           // display label: SSID, or the wired network's suffix / adapter
                    kind            = e.Kind,
                    adapter         = string.IsNullOrEmpty(e.AdapterName) ? null : e.AdapterName,
                    dns_suffix      = e.DnsSuffix,
                    connected_at    = e.ConnectedAt.ToLocalTime().ToString("o"),
                    disconnected_at = e.DisconnectedAt?.ToLocalTime().ToString("o"),
                    duration_sec    = e.DisconnectedAt.HasValue
                        ? (int?)(int)(e.DisconnectedAt.Value - e.ConnectedAt).TotalSeconds : null,
                    active          = e.DisconnectedAt == null,
                    open            = e.IsOpen,
                }));
                return 0;
            }

            if (entries.Count == 0) { CliOutput.Info("No network history."); return 0; }

            int ssidW = Math.Max(entries.Max(e => (e.Ssid ?? "").Length), 7);
            int whenW = 18, durW = 10;

            CliOutput.Info($"  {"Network".PadRight(ssidW)}  {"Type".PadRight(6)}  {"When".PadRight(whenW)}  {"Duration".PadRight(durW)}  Security");
            CliOutput.Info($"  {new string('─', ssidW)}  {new string('─', 5)}  {new string('─', whenW)}  {new string('─', durW)}  ────────");

            foreach (var e in entries)
            {
                var ssid = (e.Ssid ?? "").PadRight(ssidW);
                var type = (e.IsWired ? "wired" : e.IsMobile ? "mobile" : "wifi").PadRight(6);
                var when = FormatWhen(e.ConnectedAt.ToLocalTime()).PadRight(whenW);
                var dur  = e.DisconnectedAt.HasValue
                    ? FormatUptime(e.DisconnectedAt.Value - e.ConnectedAt).PadRight(durW)
                    : "active    ";
                var sec  = e.IsWired || e.IsMobile ? "-" : e.IsOpen ? "open" : "secured";
                CliOutput.Info($"  {ssid}  {type}  {when}  {dur}  {sec}");
            }
            return 0;
        }

        // ── import ────────────────────────────────────────────────────────────

        private static int CmdImport(string[] args, AppConfig cfg, ConfigService configSvc,
                                     bool json, bool quiet)
        {
            var filePath = args.Skip(1).FirstOrDefault(a =>
                !a.StartsWith("--", StringComparison.Ordinal));
            if (filePath == null)
            {
                CliOutput.Error($"Usage: {ExeName} import <file.conf|file.mgconf|file.conf.dpapi>");
                CliOutput.Error("       Options: --name <display-name>  --group <name>  --password <pw>  --unsecure");
                return 1;
            }

            if (!File.Exists(filePath))
            {
                CliOutput.Error($"File not found: {filePath}");
                return 1;
            }

            bool unsecure = args.Any(a => string.Equals(a, "--unsecure", StringComparison.OrdinalIgnoreCase));
            string? nameOverride = ParseFlagValue(args, "--name");
            string? groupArg    = ParseFlagValue(args, "--group");
            string? passwordArg = ParseFlagValue(args, "--password");

            // Derive tunnel name
            string tunnelName = nameOverride
                ?? Path.GetFileNameWithoutExtension(
                   Path.GetFileNameWithoutExtension(filePath)); // strips both .dpapi and .conf
            if (string.IsNullOrWhiteSpace(tunnelName))
                tunnelName = Path.GetFileNameWithoutExtension(filePath);

            // WireGuard's rule (spaces allowed): an invalid name typed with --name is refused,
            // one taken from the file name is converted.
            if (!TunnelName.IsValid(tunnelName))
            {
                if (nameOverride != null)
                {
                    PrintResult(quiet, json, "error",
                        $"Invalid tunnel name '{tunnelName}': use only A-Z, 0-9, spaces and _ = + . - (at most {TunnelName.MaxLength} characters). " +
                        $"For example: --name \"{TunnelName.Sanitize(tunnelName)}\"");
                    return 1;
                }
                var converted = TunnelName.Sanitize(tunnelName);
                if (!quiet && !json) CliOutput.Info($"Tunnel name '{tunnelName}' is saved as '{converted}'.");
                tunnelName = converted;
            }

            // Duplicate check
            if (cfg.Tunnels.Any(t => TunnelName.Clashes(t.Name, tunnelName)))
            {
                PrintResult(quiet, json, "error",
                    $"A tunnel named '{tunnelName}' already exists. Use --name to import with a different name.");
                return 1;
            }

            // Read / decrypt input file
            string plainText;
            try
            {
                bool isEncrypted = filePath.EndsWith(TunnelExportService.EncryptedExtension, StringComparison.OrdinalIgnoreCase);
                bool isDpapi = filePath.EndsWith(".conf.dpapi", StringComparison.OrdinalIgnoreCase)
                            || filePath.EndsWith(".dpapi",      StringComparison.OrdinalIgnoreCase);
                if (isEncrypted)
                {
                    // Password-encrypted MasselGUARD export (portable AES-256-GCM).
                    var enc = File.ReadAllBytes(filePath);
                    if (string.IsNullOrEmpty(passwordArg))
                    {
                        CliOutput.Error($"'{filePath}' is password-encrypted. Provide the password with --password <pw>.");
                        return 1;
                    }
                    try
                    {
                        plainText = TunnelExportService.Decrypt(enc, passwordArg);
                    }
                    catch (Exception ex)
                    {
                        CliOutput.Error($"Failed to decrypt '{filePath}': {ex.Message}");
                        return 1;
                    }
                }
                else if (isDpapi)
                {
                    var cipher = File.ReadAllBytes(filePath);

                    // Try CurrentUser scope first (MasselGUARD's own tunnel storage).
                    byte[]? plain = null;
                    try
                    {
                        plain = System.Security.Cryptography.ProtectedData.Unprotect(
                            cipher, null,
                            System.Security.Cryptography.DataProtectionScope.CurrentUser);
                    }
                    catch { }

                    // Fall back to LocalMachine scope - WireGuard for Windows uses this.
                    if (plain == null)
                    {
                        try
                        {
                            plain = System.Security.Cryptography.ProtectedData.Unprotect(
                                cipher, null,
                                System.Security.Cryptography.DataProtectionScope.LocalMachine);
                        }
                        catch { }
                    }

                    if (plain == null)
                    {
                        CliOutput.Error($"Failed to decrypt '{filePath}': DPAPI decryption failed " +
                                        "(tried CurrentUser and LocalMachine scopes). " +
                                        "Run as Administrator and ensure the file was encrypted on this machine.");
                        return 1;
                    }

                    plainText = System.Text.Encoding.UTF8.GetString(plain);
                    // Strip UTF-8 BOM if present
                    if (plainText.Length > 0 && plainText[0] == '﻿')
                        plainText = plainText.Substring(1);
                }
                else
                {
                    plainText = File.ReadAllText(filePath, System.Text.Encoding.UTF8);
                }
            }
            catch (Exception ex)
            {
                CliOutput.Error($"Failed to read '{filePath}': {ex.Message}");
                return 1;
            }

            // Split out any embedded MasselGUARD settings so only the clean
            // WireGuard config is written to disk; the extras are applied below.
            var (confText, importSettings) = TunnelExportService.ParseImportText(plainText);
            plainText = confText;

            // Build StoredTunnel
            StoredTunnel stored;

            if (unsecure)
            {
                // Copy plaintext .conf to <exedir>\tunnels\<name>.conf
                var tunnelsDir = Path.Combine(AppContext.BaseDirectory, "tunnels");
                Directory.CreateDirectory(tunnelsDir);
                var destPath = Path.Combine(tunnelsDir, SanitizeName(tunnelName) + ".conf");

                try { File.WriteAllText(destPath, plainText, System.Text.Encoding.UTF8); }
                catch (Exception ex)
                {
                    CliOutput.Error($"Failed to write tunnel file: {ex.Message}");
                    return 1;
                }

                stored = new StoredTunnel
                {
                    Name   = tunnelName,
                    Source = "local",
                    Path   = destPath,
                    Group  = groupArg ?? "",
                };

                if (!quiet && !json)
                    CliOutput.Info("⚠  Stored without DPAPI encryption. The config is readable on disk.");
            }
            else
            {
                stored = new StoredTunnel
                {
                    Name   = tunnelName,
                    Source = "local",
                    Path   = TunnelService.SaveConfigToFile(tunnelName, plainText),
                    Group  = groupArg ?? "",
                };
            }

            // Restore embedded MasselGUARD settings, then let explicit flags /
            // global policy win over what the export carried.
            importSettings?.ApplyTo(stored);
            if (!string.IsNullOrEmpty(groupArg))         stored.Group         = groupArg;
            if (cfg.KillSwitchMode == "always")          stored.KillSwitch    = false;
            if (cfg.AutoReconnectMode == "always")       stored.AutoReconnect = false;

            cfg.Tunnels.Add(stored);
            configSvc.Save();

            PrintResult(quiet, json, "imported", $"Tunnel '{tunnelName}' imported successfully.");
            return 0;
        }

        // ── delete ────────────────────────────────────────────────────────────

        private static int CmdDelete(string[] args, AppConfig cfg, ConfigService configSvc,
                                     bool json, bool quiet)
        {
            var name = args.Skip(1).FirstOrDefault(a =>
                !a.StartsWith("--", StringComparison.Ordinal));
            if (name == null)
            {
                CliOutput.Error($"Usage: {ExeName} delete <name> [--force] [--json] [--quiet]");
                return 1;
            }

            var tunnel = FindTunnel(cfg, name);
            if (tunnel == null)
            {
                PrintResult(quiet, json, "error", $"Tunnel '{name}' not found.");
                return 1;
            }

            bool force = args.Any(a => string.Equals(a, "--force", StringComparison.OrdinalIgnoreCase));

            if (IsActive(tunnel))
            {
                if (!force)
                {
                    PrintResult(quiet, json, "error",
                        $"Tunnel '{tunnel.Name}' is active. Disconnect it first, or use --force.");
                    return 1;
                }
                MakeTunnelService().Disconnect(tunnel);
            }
            ReleaseLeftover(tunnel.Name);   // nothing could remove it by name once the tunnel is gone

            // Delete associated file if path-based
            if (!string.IsNullOrEmpty(tunnel.Path) && File.Exists(tunnel.Path))
            {
                try { File.Delete(tunnel.Path); }
                catch { /* non-critical */ }
            }

            cfg.Tunnels.Remove(tunnel);
            configSvc.Save();

            PrintResult(quiet, json, "deleted", $"Tunnel '{tunnel.Name}' deleted.");
            return 0;
        }

        // ── rawconnect ────────────────────────────────────────────────────────

        private static int CmdRawConnect(string[] args, AppConfig cfg, ConfigService configSvc,
                                         bool json, bool quiet)
        {
            // Required
            var endpoint = ParseFlagValue(args, "--endpoint");
            var pubkey   = ParseFlagValue(args, "--pubkey");

            // Private key - inline or file
            var privkeyRaw  = ParseFlagValue(args, "--privkey");
            var privkeyFile = ParseFlagValue(args, "--privkeyfile");

            // PSK - inline or file
            var pskRaw  = ParseFlagValue(args, "--psk");
            var pskFile = ParseFlagValue(args, "--pskfile");

            // Optional
            var address   = ParseFlagValue(args, "--address");
            var dns       = ParseFlagValue(args, "--dns");
            var allowed   = ParseFlagValue(args, "--allowed");
            var nameArg   = ParseFlagValue(args, "--name");
            var groupArg  = ParseFlagValue(args, "--group");
            bool save     = args.Any(a => string.Equals(a, "--save", StringComparison.OrdinalIgnoreCase));

            // Validate required args
            if (string.IsNullOrEmpty(endpoint) || string.IsNullOrEmpty(pubkey)
                || (string.IsNullOrEmpty(privkeyRaw) && string.IsNullOrEmpty(privkeyFile)))
            {
                CliOutput.Error($"Usage: {ExeName} rawconnect --endpoint <host:port> --pubkey <key>");
                CliOutput.Error("                        (--privkey <key> | --privkeyfile <path>)");
                CliOutput.Error("                        [--address <CIDR>] [--dns <servers>] [--allowed <CIDRs>]");
                CliOutput.Error("                        [--psk <key> | --pskfile <path>]");
                CliOutput.Error("                        [--name <display>] [--group <name>] [--save]");
                return 1;
            }

            // Resolve private key
            string privkey;
            if (!string.IsNullOrEmpty(privkeyFile))
            {
                if (!File.Exists(privkeyFile))
                {
                    CliOutput.Error($"Private key file not found: {privkeyFile}");
                    return 1;
                }
                privkey = File.ReadAllText(privkeyFile).Trim();
            }
            else
            {
                privkey = privkeyRaw!;
                if (!quiet && !json)
                    CliOutput.Error(
                        "⚠  WARNING: private key is visible in process listings and shell history.\n" +
                        "   Use --privkeyfile <path> to load it from a file instead.");
            }

            // Resolve PSK
            string? psk = null;
            if (!string.IsNullOrEmpty(pskFile))
            {
                if (!File.Exists(pskFile)) { CliOutput.Error($"PSK file not found: {pskFile}"); return 1; }
                psk = File.ReadAllText(pskFile).Trim();
            }
            else if (!string.IsNullOrEmpty(pskRaw))
            {
                psk = pskRaw;
            }

            // Build the conf text
            string confText;
            try
            {
                confText = WireGuardConf.Build(
                    privateKey:   privkey,
                    publicKey:    pubkey,
                    endpoint:     endpoint,
                    address:      address,
                    dns:          dns,
                    allowedIPs:   allowed,
                    presharedKey: psk);
            }
            catch (Exception ex)
            {
                CliOutput.Error($"Failed to build config: {ex.Message}");
                return 1;
            }

            var displayName = !string.IsNullOrWhiteSpace(nameArg)
                ? nameArg
                : $"rawconnect-{DateTime.Now:yyMMddHHmm}";
            if (!TunnelName.IsValid(displayName))
            {
                PrintResult(quiet, json, "error",
                    $"Invalid tunnel name '{displayName}': use only A-Z, 0-9, spaces and _ = + . - (at most {TunnelName.MaxLength} characters). " +
                    $"For example: --name \"{TunnelName.Sanitize(displayName)}\"");
                return 1;
            }

            var stored = new StoredTunnel
            {
                Name   = displayName,
                Source = "local",
                Path   = TunnelService.SaveConfigToFile(displayName, confText),
                Group  = groupArg ?? "",
            };

            // Optionally persist
            if (save)
            {
                if (cfg.Tunnels.Any(t => TunnelName.Clashes(t.Name, displayName)))
                {
                    PrintResult(quiet, json, "error",
                        $"A tunnel named '{displayName}' already exists. Use --name to choose a different name.");
                    return 1;
                }
                cfg.Tunnels.Add(stored);
                configSvc.Save();
                if (!quiet && !json)
                    CliOutput.Info($"Tunnel '{displayName}' saved to config.");
            }

            if (IsActive(stored))
            {
                PrintResult(quiet, json, "already_connected",
                    $"Tunnel '{displayName}' is already connected.");
                return 2;
            }

            bool ok = MakeTunnelService().Connect(stored, cfg, "CLI");
            if (ok)
                PrintResult(quiet, json, "connected", $"Tunnel '{displayName}' connected.{KillSwitchNote(displayName)}");
            else
                PrintResult(quiet, json, "error", $"Failed to connect tunnel '{displayName}'.");

            return ok ? 0 : 1;
        }

        // ── check-update ──────────────────────────────────────────────────────

        private static int CmdCheckUpdate(AppConfig cfg, Action saveConfig, bool json, bool quiet)
        {
            if (!quiet && !json) CliOutput.Info("Checking for updates...");

            ReleaseInfo? latest = null;
            string error = "";
            try
            {
                latest = System.Threading.Tasks.Task
                    .Run(() => UpdateChecker.CheckNowAsync(cfg, saveConfig))
                    .GetAwaiter().GetResult();
            }
            catch (Exception ex) { error = ex.Message; }

            if (!string.IsNullOrEmpty(error))
            {
                PrintResult(quiet, json, "error", $"Update check failed: {error}");
                return 1;
            }

            if (latest == null)
            {
                PrintResult(quiet, json, "unknown", "No release information available.");
                return 1;
            }

            var current     = UpdateChecker.CurrentVersionString;
            bool updateAvail = UpdateChecker.IsNewerVersion(latest.TagName);
            bool ahead       = UpdateChecker.IsAheadOfLatest(latest.TagName);

            string statusKey = updateAvail ? "update_available" : ahead ? "ahead" : "up_to_date";
            string statusMsg = updateAvail
                ? $"Update available: v{latest.TagName}  (current: v{current})"
                : ahead ? $"Running ahead of latest release ({latest.TagName})."
                        : $"Up to date - v{current} is the latest release.";

            if (json)
                CliOutput.PrintJson(new { result = statusKey, current, latest = latest.TagName, message = statusMsg });
            else if (!quiet)
                CliOutput.Ok(statusMsg);

            return updateAvail ? 1 : 0;
        }

        // ── version ───────────────────────────────────────────────────────────

        private static int CmdVersion(AppConfig cfg, bool json)
        {
            var ver      = UpdateChecker.CurrentVersionString;
            var stamp    = UpdateChecker.BuildStamp;
            var codename = UpdateChecker.Codename;

            var    latestKnown = cfg.LatestKnownVersion;
            string updateStatus =
                string.IsNullOrEmpty(latestKnown) ? $"unknown - run '{ExeName} check-update'" :
                UpdateChecker.IsNewerVersion(latestKnown) ? $"update available - v{latestKnown}" :
                UpdateChecker.IsAheadOfLatest(latestKnown) ? $"ahead of latest ({latestKnown})" :
                "up to date";

            var arch = UpdateChecker.ArchMoniker;

            if (json)
            {
                CliOutput.PrintJson(new
                {
                    version       = ver,
                    codename      = string.IsNullOrEmpty(codename) ? null : (string?)codename,
                    build         = string.IsNullOrEmpty(stamp)    ? null : (string?)stamp,
                    arch,
                    update_status = updateStatus,
                });
            }
            else
            {
                CliOutput.Info(string.IsNullOrEmpty(codename)
                    ? $"{ExeName} v{ver}"
                    : $"{ExeName} v{ver}  |  {codename}");
                if (!string.IsNullOrEmpty(stamp)) CliOutput.Info($"build:   {stamp}");
                CliOutput.Info($"arch:    {arch}");
                CliOutput.Info("Harold Masselink  |  https://masselink.net");
                CliOutput.Info($"Update:  {updateStatus}");
            }
            return 0;
        }

        // ── help ──────────────────────────────────────────────────────────────

        private static int CmdHelp()
        {
            CliOutput.Info($"{ExeName} - MasselGUARD command-line interface");
            CliOutput.Info("");
            CliOutput.Info("Usage:");
            CliOutput.Info($"  {ExeName} <command> [options]");
            CliOutput.Info("");
            CliOutput.Info("Commands:");
            CliOutput.Info("  list,    --list            List all tunnels and their status");
            CliOutput.Info("  status,  --status          Show active tunnel count and names");
            CliOutput.Info("  connect <name>             Connect a tunnel by name");
            CliOutput.Info("  connect --default          Connect the configured default tunnel");
            CliOutput.Info("  connect --all              Connect all tunnels");
            CliOutput.Info("  disconnect <name>          Disconnect a tunnel by name");
            CliOutput.Info("  disconnect-all             Disconnect all active tunnels");
            CliOutput.Info("  info <name>                Detailed status for one tunnel");
            CliOutput.Info("  dns status                 Show DNS-automation config + live resolvers");
            CliOutput.Info("  service install|uninstall|status   Manage the privileged MasselGUARD service (needs admin; allow/deny/users manage who may use it)");
            CliOutput.Info("  dns bypass [seconds|stop]  Use the bypass DNS profile for a short time (needs the running window)");
            CliOutput.Info("  network status             Show connected networks (Wi-Fi, wired, mobile), the primary one, and what the rules would do");
            CliOutput.Info("  log [n]                    Recent connections (default 20)");
            CliOutput.Info("  tunnel-history [n]         Connection history with source and traffic (default 20)");
            CliOutput.Info("  wifi-history [n]           Network history (Wi-Fi, wired, mobile) with duration and security (default 20)");
            CliOutput.Info("  import <file>              Import a .conf, .mgconf or .conf.dpapi tunnel");
            CliOutput.Info("  delete <name>              Remove a tunnel from config");
            CliOutput.Info("  rawconnect                 Connect a tunnel built from inline parameters");
            CliOutput.Info("  check-update               Check GitHub for a newer version");
            CliOutput.Info("  version, --version, -v     Show version, build and update status");
            CliOutput.Info("  help,    --help,    -h     Show this help");
            CliOutput.Info("");
            CliOutput.Info("Options (any command):");
            CliOutput.Info("  --json                     Output in JSON format");
            CliOutput.Info("  --quiet, -q                No output - exit code only");
            CliOutput.Info("  --group <name>             Scope list / connect --all / disconnect-all");
            CliOutput.Info("  --active                   Filter list to connected tunnels only");
            CliOutput.Info("  --logtype normal|extended  Log detail level (default: normal)");
            CliOutput.Info("");
            CliOutput.Info("connect overrides (patch a stored config before connecting):");
            CliOutput.Info("  --override-dns <servers>   Override DNS server(s)");
            CliOutput.Info("  --override-endpoint <h:p>  Override server endpoint");
            CliOutput.Info("  --override-address <CIDR>  Override interface address");
            CliOutput.Info("");
            CliOutput.Info("import options:");
            CliOutput.Info("  --name <display-name>      Display name (default: filename)");
            CliOutput.Info("  --group <name>             Assign to a tunnel group");
            CliOutput.Info("  --password <pw>            Password for a .mgconf encrypted export");
            CliOutput.Info("  --unsecure                 Store without DPAPI encryption");
            CliOutput.Info("");
            CliOutput.Info("delete options:");
            CliOutput.Info("  --force                    Disconnect first if active");
            CliOutput.Info("");
            CliOutput.Info("rawconnect options:");
            CliOutput.Info("  --endpoint <host:port>     Server endpoint  (required)");
            CliOutput.Info("  --pubkey <key>             Server public key  (required)");
            CliOutput.Info("  --privkey <key>            Client private key (WARNING! visible in ps/console)");
            CliOutput.Info("  --privkeyfile <path>       Client private key from file (safer)");
            CliOutput.Info("  --address <CIDR>           Interface address");
            CliOutput.Info("  --dns <servers>            DNS servers");
            CliOutput.Info("  --psk <key>                Pre-shared key (inline)");
            CliOutput.Info("  --pskfile <path>           Pre-shared key from file");
            CliOutput.Info("  --allowed <CIDRs>          Allowed IPs (default: 0.0.0.0/0, ::/0)");
            CliOutput.Info("  --name <display>           Display name for this session");
            CliOutput.Info("  --save                     Import permanently before connecting");
            CliOutput.Info("");
            CliOutput.Info("Exit codes: 0 success  1 error  2 already in desired state");
            CliOutput.Info("Coexists safely with the GUI.");
            return 0;
        }

        // ── unknown command ───────────────────────────────────────────────────

        private static int UnknownCmd(string cmd)
        {
            CliOutput.Error($"Unknown command: '{cmd}'. Run '{ExeName} help' for a list of commands.");
            return 1;
        }

        // ── Internal helpers ──────────────────────────────────────────────────

        private static bool IsActive(StoredTunnel tunnel)
        {
            try { return TunnelDll.IsRunning(tunnel.Name); }
            catch { return false; }
        }

        /// <summary>True when the tunnel has a route-based split configured (mode != off + ranges).</summary>
        private static bool SplitModeActive(StoredTunnel t)
            => !string.IsNullOrEmpty(t.SplitMode)
               && !t.SplitMode.Equals("off", StringComparison.OrdinalIgnoreCase)
               && t.SplitRanges != null && t.SplitRanges.Count > 0;

        private static StoredTunnel? FindTunnel(AppConfig cfg, string name)
            => cfg.Tunnels.FirstOrDefault(t =>
                string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));

        // Warnings of the connect and disconnect code go to stderr, so --json output stays clean.
        private static LogService MakeLog()
        {
            var log = new LogService();
            log.EntryAdded += e => { if (e.Level == LogLevel.Warn) CliOutput.Error(e.Message); };
            return log;
        }

        private static TunnelService MakeTunnelService()
        {
            var log = MakeLog();
            return new TunnelService(log, new ScriptService(), new HistoryService(), new KillSwitchService(log));
        }

        /// <summary>The tunnels that still have kill-switch rules although they are not running
        /// (dropped, rebooted, or not in the config any more).</summary>
        private static List<string> LeftoverKillSwitches()
            => new KillSwitchService(MakeLog()).ProtectedTunnels().Where(n => !TunnelDll.IsRunning(n)).ToList();

        /// <summary>Removes the kill switch of a tunnel that is not running. False = there was none.</summary>
        private static bool ReleaseLeftover(string name)
        {
            var match = LeftoverKillSwitches().FirstOrDefault(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (match == null) return false;
            new KillSwitchService(MakeLog()).Disable(match);
            return true;
        }

        private static string KillSwitchNote(string name)
            => new KillSwitchService(MakeLog()).ProtectedTunnels().Contains(name, StringComparer.OrdinalIgnoreCase)
                ? " Kill switch is on." : "";

        private static void PrintResult(bool quiet, bool json, string result, string message)
        {
            if (quiet) return;
            if (json)  { CliOutput.PrintJson(new { result, message }); return; }
            if (result == "error") CliOutput.Error(message);
            else                   CliOutput.Ok(message);
        }

        /// <summary>Returns the value after --flag, or null if the flag is absent.</summary>
        private static string? ParseFlagValue(string[] args, string flag)
        {
            var idx = Array.FindIndex(args,
                a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));
            return idx >= 0 && idx + 1 < args.Length ? args[idx + 1] : null;
        }

        /// <summary>
        /// Collects all --override-&lt;Field&gt; &lt;value&gt; pairs from args and
        /// returns them as a dictionary suitable for WireGuardConf.Patch().
        /// </summary>
        private static Dictionary<string, string> ParseOverrides(string[] args)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (!args[i].StartsWith("--override-", StringComparison.OrdinalIgnoreCase)) continue;
                var field = args[i]["--override-".Length..];  // e.g. "dns", "endpoint", "address"
                // Capitalise to match WireGuard field names (Dns → DNS, Endpoint → Endpoint)
                field = field.ToUpperInvariant() switch
                {
                    "DNS"      => "DNS",
                    "ENDPOINT" => "Endpoint",
                    "ADDRESS"  => "Address",
                    "PRIVKEY"  => "PrivateKey",
                    "ALLOWED"  => "AllowedIPs",
                    _          => System.Globalization.CultureInfo.InvariantCulture
                                       .TextInfo.ToTitleCase(field.ToLowerInvariant())
                };
                result[field] = args[i + 1];
            }
            return result;
        }

        private static string SanitizeName(string name)
            => string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

        private static string FormatUptime(TimeSpan t)
        {
            if (t.TotalSeconds < 60)  return $"{(int)t.TotalSeconds}s";
            if (t.TotalMinutes < 60)  return $"{(int)t.TotalMinutes}m {t.Seconds:D2}s";
            if (t.TotalHours   < 24)  return $"{(int)t.TotalHours}h {t.Minutes:D2}m";
            return                           $"{(int)t.TotalDays}d {t.Hours:D2}h {t.Minutes:D2}m";
        }

        private static string FormatWhen(DateTime local)
        {
            var today = DateTime.Now.Date;
            if (local.Date == today)               return $"today {local:HH:mm}";
            if (local.Date == today.AddDays(-1))   return $"yesterday {local:HH:mm}";
            if (local.Year == today.Year)          return local.ToString("dd MMM HH:mm");
            return                                        local.ToString("dd MMM yyyy");
        }
    }
}
