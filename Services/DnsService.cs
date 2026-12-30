using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text.Json;
using Microsoft.Win32;
using MasselGUARD.Models;

namespace MasselGUARD.Services
{
    /// <summary>
    /// Applies / reverts a DNS resolver on a physical network interface (see
    /// <c>docs/dev/DnsAutomation-Design.md</c> §5). The pure precedence that decides *which*
    /// resolver lives in <see cref="DnsPolicy"/>; this is the side-effecting half.
    ///
    /// Step 3 uses <c>netsh</c> for plain (Do53) IPv4/IPv6 - reliable across Win10/11 and
    /// trivial to revert to DHCP. DoH (<c>SetInterfaceDnsSettings</c> / <c>netsh dns add
    /// encryption</c>) arrives in step 6; an encrypted profile currently applies its plain
    /// servers and logs that encryption is pending.
    ///
    /// Before the first override of an interface, the interface's current static/DHCP DNS is
    /// snapshotted to <c>%APPDATA%\MasselGUARD\dns_state.json</c> (keyed by adapter GUID) so it
    /// can be restored exactly - on leaving the network, on app exit, and on the next launch
    /// after a crash (see <see cref="Restore"/> / <see cref="RestoreAll"/>). GUI-side only
    /// (not in <c>MasselGUARDcli.csproj</c>); the app is always elevated so the writes succeed.
    /// </summary>
    public sealed class DnsService : IDnsOps
    {
        /// <summary>Captured pre-override DNS for one interface. A null static list = the
        /// family was DHCP-managed (restore = back to DHCP); a value = restore that static list.</summary>
        private sealed class DnsSnapshot
        {
            public string? V4Static    { get; set; }
            public string? V6Static    { get; set; }
            /// <summary>An override touched this family, so a restore must put it back. Null = saved by a
            /// version that did not record it: treated as changed.</summary>
            public bool?   V4Changed   { get; set; }
            public bool?   V6Changed   { get; set; }
            public string  Alias       { get; set; } = "";
            public DateTime CapturedUtc { get; set; }
        }

        private static readonly string DefaultStatePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "MasselGUARD", "dns_state.json");

        private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

        private readonly LogService? _log;
        private readonly object _lock = new();
        private Dictionary<string, DnsSnapshot> _state;   // key = GUID "B" form, upper-cased

        private readonly string _statePath;

        /// <param name="statePath">Where the pre-override snapshot lives. The service passes a path under
        /// ProgramData (it runs as SYSTEM, whose %APPDATA% is hidden and per-profile).</param>
        public DnsService(LogService? log = null, string? statePath = null)
        {
            _log       = log;
            _statePath = statePath ?? DefaultStatePath;
            _state     = Load();
        }

        // ── Test seams (selftest only; null in the app) ───────────────────────────
        // They replace the three things that touch the real machine: netsh, the adapter alias
        // lookup and the registry read of the current static DNS. With NetshOverride set, the
        // ipconfig flush is skipped too.
        internal Func<string[], bool>?     NetshOverride      { get; init; }
        internal Func<Guid, string?>?      AliasOverride      { get; init; }
        internal Func<Guid, bool, string?>? StaticDnsOverride { get; init; }
        internal Func<Guid, bool, bool>?    OnlyOtherFamilyOverride { get; init; }

        /// <summary>The interfaces that currently carry a MasselGUARD override.</summary>
        public IEnumerable<Guid> OverriddenGuids
        {
            get { lock (_lock) return _state.Keys.Select(k => Guid.TryParse(k, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToList(); }
        }

        // ── Public API ───────────────────────────────────────────────────────────

        /// <summary>True when this interface currently has a MasselGUARD DNS override on record.</summary>
        public bool HasOverride(Guid interfaceGuid)
        {
            lock (_lock) return _state.ContainsKey(Key(interfaceGuid));
        }

        /// <summary>Number of interfaces currently recorded as overridden (0 = nothing to restore).</summary>
        public int OverrideCount
        {
            get { lock (_lock) return _state.Count; }
        }

        /// <summary>Apply a profile to the interface (families = "both"|"v4"|"v6").
        /// Encrypted profiles (DoH) register auto-upgrade templates for their server IPs, gated on
        /// Windows-11 DoH support; a profile that <see cref="DnsProfile.RequireEncryption"/> on a
        /// build without DoH support is refused (fail-closed) rather than applied in the clear.
        /// Snapshots the original DNS first (once). Returns true on success.</summary>
        public bool ApplyProfile(Guid interfaceGuid, DnsProfile profile, string addressFamilies)
        {
            var alias = Alias(interfaceGuid);
            if (alias == null) { _log?.Warn($"DNS: no active interface for {interfaceGuid}"); return false; }

            bool wantDoh = profile.IsEncrypted;
            if (wantDoh && !IsDohSupported())
            {
                if (profile.RequireEncryption)
                {
                    _log?.Warn($"DNS: '{profile.Name}' requires encrypted DNS, but Windows build {OsBuild} has no per-interface DoH - not applied (fail-closed).");
                    return false;
                }
                _log?.Info($"DNS: '{profile.Name}' requested DoH; unsupported on build {OsBuild} - applying plain servers.");
                wantDoh = false;
            }

            bool v4 = addressFamilies != "v6";
            bool v6 = addressFamilies != "v4";
            lock (_lock)
            {
                Snapshot(interfaceGuid, alias, v4, v6);

                if (wantDoh)
                {
                    // Register the DoH template for each server IP (required for custom resolvers;
                    // harmless for well-known ones Windows already knows). autoupgrade=yes makes a
                    // plain `set dnsservers` resolve over DoH; udpfallback=no = fail-closed.
                    RegisterDoh(profile.V4Primary,   profile.DohTemplate, profile.RequireEncryption);
                    RegisterDoh(profile.V4Secondary, profile.DohTemplate, profile.RequireEncryption);
                    RegisterDoh(profile.V6Primary,   profile.DohTemplate, profile.RequireEncryption);
                    RegisterDoh(profile.V6Secondary, profile.DohTemplate, profile.RequireEncryption);
                }

                bool ok = ChangeFamilies(interfaceGuid, v4, v6,
                    (f, quiet) => f == "ipv4" ? SetStatic(alias, f, profile.V4Primary, profile.V4Secondary, quiet)
                                              : SetStatic(alias, f, profile.V6Primary, profile.V6Secondary, quiet));
                Flush();
                if (ok) _log?.Info($"DNS: applied '{profile.Name}' to {alias} ({addressFamilies}{(wantDoh ? ", DoH" : "")}).");
                else    _log?.Warn($"DNS: could not apply '{profile.Name}' to {alias} ({addressFamilies}{(wantDoh ? ", DoH" : "")}) (netsh error in the log).");
                return ok;
            }
        }

        /// <summary>Revert the interface to DHCP-provided DNS (the "Automatic" action).
        /// Snapshots the original DNS first (once), so a later <see cref="Restore"/> still works.</summary>
        public bool SetAutomatic(Guid interfaceGuid, string addressFamilies)
        {
            var alias = Alias(interfaceGuid);
            if (alias == null) { _log?.Warn($"DNS: no active interface for {interfaceGuid}"); return false; }

            bool v4 = addressFamilies != "v6";
            bool v6 = addressFamilies != "v4";
            lock (_lock)
            {
                Snapshot(interfaceGuid, alias, v4, v6);
                bool ok = ChangeFamilies(interfaceGuid, v4, v6, (f, quiet) => SetDhcp(alias, f, quiet));
                Flush();
                if (ok) _log?.Info($"DNS: set {alias} to automatic (DHCP).");
                else    _log?.Warn($"DNS: could not set {alias} to automatic (DHCP) (netsh error in the log).");
                return ok;
            }
        }

        /// <summary>Restore the interface to its captured pre-override settings and forget it.
        /// A no-op (returns true) when nothing was overridden. When the restore fails (typically an
        /// unplugged USB or dock adapter that netsh cannot reach) the saved settings are KEPT, so
        /// <see cref="HasOverride"/> stays true and the next attempt (the adapter coming back, the
        /// next start, the exit path) tries again (issue #77). Only the address families an override
        /// changed are put back, and a family that is switched off on the adapter does not count as a
        /// failure: netsh refuses it every time, so the saved settings would never be cleared.</summary>
        public bool Restore(Guid interfaceGuid)
        {
            lock (_lock)
            {
                var key = Key(interfaceGuid);
                if (!_state.TryGetValue(key, out var snap)) return true;

                var alias = Alias(interfaceGuid) ?? snap.Alias;
                bool v4Off = OnlyOtherFamily(interfaceGuid, ipv6: false);
                bool v6Off = OnlyOtherFamily(interfaceGuid, ipv6: true);
                bool ok = true;
                if (snap.V4Changed != false) ok &= RestoreFamily(alias, "ipv4", snap.V4Static, v4Off) || v4Off;
                if (snap.V6Changed != false) ok &= RestoreFamily(alias, "ipv6", snap.V6Static, v6Off) || v6Off;
                Flush();
                if (!ok)
                {
                    _log?.Warn($"DNS: could not restore {alias} yet (adapter not present?) - keeping its saved settings to try again.");
                    return false;
                }
                _state.Remove(key);
                Save();
                _log?.Info($"DNS: restored {alias} to its previous settings.");
                return true;
            }
        }

        /// <summary>Restore every interface recorded in <c>dns_state.json</c>. Call on app exit
        /// and once at startup (crash recovery - a prior run may have left an override).</summary>
        public void RestoreAll()
        {
            List<string> keys;
            lock (_lock) keys = _state.Keys.ToList();
            foreach (var k in keys)
                if (Guid.TryParse(k, out var g)) Restore(g);
        }

        // ── Snapshot ───────────────────────────────────────────────────────────────

        /// <summary>Saves the original DNS (once) and which families are about to change. Written BEFORE
        /// the change, so a crash halfway still restores them.</summary>
        private void Snapshot(Guid guid, string alias, bool v4, bool v6)
        {
            var key = Key(guid);
            if (_state.TryGetValue(key, out var have))   // keep the ORIGINAL - never overwrite with our own override
            {
                bool more = (v4 && have.V4Changed == false) || (v6 && have.V6Changed == false);
                if (v4) have.V4Changed = true;
                if (v6) have.V6Changed = true;
                if (more) Save();
                return;
            }
            _state[key] = new DnsSnapshot
            {
                V4Static    = StaticDnsOverride != null ? StaticDnsOverride(guid, false) : ReadStaticNameServer(guid, ipv6: false),
                V6Static    = StaticDnsOverride != null ? StaticDnsOverride(guid, true)  : ReadStaticNameServer(guid, ipv6: true),
                V4Changed   = v4,
                V6Changed   = v6,
                Alias       = alias,
                CapturedUtc = DateTime.UtcNow,
            };
            Save();
        }

        /// <summary>Runs <paramref name="change"/> (family, quiet) for the wanted families. A family that is
        /// switched off on the adapter may fail; true when nothing else failed and at least one worked.</summary>
        private bool ChangeFamilies(Guid guid, bool v4, bool v6, Func<string, bool, bool> change)
        {
            bool any = false, failed = false;
            void Try(string family, bool ipv6)
            {
                bool off = OnlyOtherFamily(guid, ipv6);
                if (change(family, off)) any = true;
                else if (!off) failed = true;
            }
            if (v4) Try("ipv4", false);
            if (v6) Try("ipv6", true);
            return any && !failed;
        }

        /// <summary>True when the adapter is present and has only the OTHER address family (for example IPv6
        /// unticked in the adapter's properties). False when it is missing or has neither: then nothing is
        /// known, and a failure stays a failure.</summary>
        private bool OnlyOtherFamily(Guid guid, bool ipv6)
        {
            if (OnlyOtherFamilyOverride != null) return OnlyOtherFamilyOverride(guid, ipv6);
            try
            {
                var id = guid.ToString("B");
                var ni = NetworkInterface.GetAllNetworkInterfaces()
                    .FirstOrDefault(n => string.Equals(n.Id, id, StringComparison.OrdinalIgnoreCase));
                if (ni == null) return false;
                bool has4 = ni.Supports(NetworkInterfaceComponent.IPv4), has6 = ni.Supports(NetworkInterfaceComponent.IPv6);
                return ipv6 ? has4 && !has6 : has6 && !has4;
            }
            catch { return false; }
        }

        private bool RestoreFamily(string alias, string family, string? staticList, bool quiet)
        {
            if (string.IsNullOrWhiteSpace(staticList)) return SetDhcp(alias, family, quiet);
            var parts = staticList.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            return SetStatic(alias, family,
                parts.ElementAtOrDefault(0) ?? "", parts.ElementAtOrDefault(1) ?? "", quiet);
        }

        /// <summary>Reads the interface's *static* DNS from the registry. Empty/absent = the
        /// family is DHCP-managed → returns null.</summary>
        private static string? ReadStaticNameServer(Guid guid, bool ipv6)
        {
            try
            {
                string baseKey = ipv6
                    ? @"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters\Interfaces\"
                    : @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\";
                using var k = Registry.LocalMachine.OpenSubKey(baseKey + guid.ToString("B"));
                var ns = k?.GetValue("NameServer") as string;
                return string.IsNullOrWhiteSpace(ns) ? null : ns;
            }
            catch { return null; }
        }

        // ── netsh operations ─────────────────────────────────────────────────────

        // quiet = a refusal by netsh is expected (the family is switched off on the adapter) and not logged.
        private bool SetStatic(string alias, string family, string primary, string secondary, bool quiet)
        {
            if (string.IsNullOrWhiteSpace(primary))
                return SetDhcp(alias, family, quiet);   // no server for this family → leave it on DHCP

            bool ok = RunNetsh(quiet, "interface", family, "set", "dnsservers",
                               $"name={alias}", "static", primary.Trim(), "primary", "validate=no");
            if (ok && !string.IsNullOrWhiteSpace(secondary))
                RunNetsh("interface", family, "add", "dnsservers",
                         $"name={alias}", secondary.Trim(), "index=2", "validate=no");
            return ok;
        }

        private bool SetDhcp(string alias, string family, bool quiet)
            => RunNetsh(quiet, "interface", family, "set", "dnsservers", $"name={alias}", "dhcp");

        // ── DoH (DNS-over-HTTPS) ───────────────────────────────────────────────────

        /// <summary>Per-interface DoH is a Windows 11 (build 22000+) client feature; Windows 10
        /// has no native DoH client.</summary>
        private static bool IsDohSupported() => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

        private static int OsBuild => Environment.OSVersion.Version.Build;

        /// <summary>Registers (machine-wide) a DoH URI template for a server IP so Windows resolves
        /// it over HTTPS. Re-registers cleanly so the strictness (udpfallback) reflects the current
        /// profile. No-op without both an IP and a template (well-known IPs carry built-in templates).</summary>
        private void RegisterDoh(string ip, string template, bool strict)
        {
            if (string.IsNullOrWhiteSpace(ip) || string.IsNullOrWhiteSpace(template)) return;
            ip = ip.Trim();
            RunNetsh(allowFailure: true, "dns", "delete", "encryption", $"server={ip}");   // may not exist
            RunNetsh("dns", "add", "encryption", $"server={ip}",
                     $"dohtemplate={template.Trim()}", "autoupgrade=yes",
                     $"udpfallback={(strict ? "no" : "yes")}");
        }

        private const int NetshTimeoutMs = 5000;

        private bool RunNetsh(params string[] args) => RunNetsh(false, args);

        private bool RunNetsh(bool allowFailure, params string[] args)
        {
            if (NetshOverride != null) return NetshOverride(args);
            try
            {
                // Full System32 path so an elevated process can't pick up a planted netsh.exe.
                var netsh = Path.Combine(Environment.SystemDirectory, "netsh.exe");
                if (!File.Exists(netsh)) { _log?.Warn("DNS: netsh.exe not found."); return false; }

                var psi = new ProcessStartInfo { FileName = netsh };
                foreach (var a in args) psi.ArgumentList.Add(a);   // ArgumentList quotes spaces (aliases) for us

                // Both pipes are read asynchronously and the timeout really applies (issue #77).
                var r = ProcessCapture.Run(psi, NetshTimeoutMs);
                if (!r.Started) { _log?.Warn($"DNS: netsh did not start - {r.StdErr}"); return false; }
                if (r.TimedOut) { _log?.Warn($"DNS: netsh {string.Join(' ', args)} timed out after {NetshTimeoutMs / 1000} s."); return false; }

                if (r.ExitCode != 0)
                {
                    if (!allowFailure)
                    {
                        // netsh writes most errors to stdout, not stderr.
                        var msg = (r.StdErr.Trim().Length > 0 ? r.StdErr : r.StdOut).Trim();
                        _log?.Warn($"DNS: netsh {string.Join(' ', args)} → exit {r.ExitCode} {msg}");
                    }
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                _log?.Warn($"DNS: netsh failed - {ex.Message}");
                return false;
            }
        }

        /// <summary>Best-effort DNS cache flush so already-resolved (old-resolver) entries drop.</summary>
        private void Flush()
        {
            if (NetshOverride != null) return;
            try
            {
                var ipconfig = Path.Combine(Environment.SystemDirectory, "ipconfig.exe");
                if (!File.Exists(ipconfig)) return;
                ProcessCapture.Run(new ProcessStartInfo { FileName = ipconfig, Arguments = "/flushdns" }, 3000);
            }
            catch { /* flushing is a nicety; the DNS change is what matters */ }
        }

        // ── Interface + state helpers ──────────────────────────────────────────────

        private static string Key(Guid g) => g.ToString("B").ToUpperInvariant();

        private string? Alias(Guid guid) => AliasOverride != null ? AliasOverride(guid) : AliasFor(guid);

        /// <summary>Maps an adapter GUID to its friendly alias (what netsh's name= wants).</summary>
        private static string? AliasFor(Guid guid)
        {
            var id = guid.ToString("B");
            var ni = NetworkInterface.GetAllNetworkInterfaces()
                .FirstOrDefault(n => string.Equals(n.Id, id, StringComparison.OrdinalIgnoreCase));
            return ni?.Name;
        }

        private Dictionary<string, DnsSnapshot> Load()
        {
            try
            {
                if (!File.Exists(_statePath)) return new();
                var json = File.ReadAllText(_statePath);
                return JsonSerializer.Deserialize<Dictionary<string, DnsSnapshot>>(json) ?? new();
            }
            catch { return new(); }
        }

        private void Save()
        {
            try
            {
                var dir = Path.GetDirectoryName(_statePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                if (_state.Count == 0) { if (File.Exists(_statePath)) File.Delete(_statePath); return; }
                File.WriteAllText(_statePath, JsonSerializer.Serialize(_state, JsonOpts));
            }
            catch (Exception ex) { _log?.Warn($"DNS: could not persist state - {ex.Message}"); }
        }

        // ── Self-test (run via `MasselGUARDcli selftest`) ────────────────────────

        /// <summary>Snapshot/restore bookkeeping with a fake netsh (issue #77): a failed restore keeps the
        /// saved settings (in memory and on disk) and a later restore can still finish the job; a failed
        /// apply is logged as a warning, not as "applied". Never touches the real adapters.</summary>
        public static (int passed, int failed, List<string> failures) RunSelfTest()
        {
            int passed = 0, failed = 0;
            var failures = new List<string>();
            void Check(string label, bool ok, string? detail = null)
            {
                if (ok) passed++;
                else { failed++; failures.Add(detail == null ? label : $"{label}: {detail}"); }
            }

            var dir = Path.Combine(Path.GetTempPath(), "mg-dns-selftest-" + Guid.NewGuid().ToString("N"));
            var statePath = Path.Combine(dir, "dns_state.json");
            try
            {
                var g = Guid.Parse("{11111111-2222-3333-4444-555555555555}");
                bool netshWorks = true;
                bool present    = true;
                var calls = new List<string>();
                var log = new LogService();
                log.SetLevel("debug");

                DnsService Make() => new DnsService(log, statePath)
                {
                    NetshOverride     = a => { calls.Add(string.Join(' ', a)); return netshWorks; },
                    AliasOverride     = _ => present ? "Dock Ethernet" : null,
                    StaticDnsOverride = (_, v6) => v6 ? null : "192.168.1.53",
                };
                var dns = Make();
                var profile = new DnsProfile { Name = "Quad9", V4Primary = "9.9.9.9", V4Secondary = "149.112.112.112" };

                bool LastIs(LogLevel level, string contains) =>
                    log.Entries.LastOrDefault() is { } e && e.Level == level && e.Message.Contains(contains, StringComparison.Ordinal);

                // Apply works: snapshot taken, logged as applied.
                Check("apply-ok",         dns.ApplyProfile(g, profile, "v4"));
                Check("apply-ok-logged",  LastIs(LogLevel.Info, "applied 'Quad9'"), log.Entries.LastOrDefault()?.Message);
                Check("apply-snapshot",   dns.HasOverride(g) && File.Exists(statePath));

                // Apply fails: a warning, not "applied".
                netshWorks = false;
                Check("apply-fail-false", !dns.ApplyProfile(g, profile, "v4"));
                Check("apply-fail-warn",  LastIs(LogLevel.Warn, "could not apply 'Quad9'"), log.Entries.LastOrDefault()?.Message);
                Check("auto-fail-warn",   !dns.SetAutomatic(g, "v4") && LastIs(LogLevel.Warn, "could not set"), log.Entries.LastOrDefault()?.Message);

                // Adapter unplugged: the restore fails and the saved settings stay (memory + disk).
                present = false;
                calls.Clear();
                Check("restore-fail-false",       !dns.Restore(g));
                Check("restore-fail-uses-saved-alias", calls.Count > 0 && calls[0].Contains("name=Dock Ethernet"), calls.FirstOrDefault());
                Check("restore-fail-keeps-state", dns.HasOverride(g) && dns.OverrideCount == 1);
                Check("restore-fail-keeps-file",  File.Exists(statePath));
                Check("restore-fail-warn",        LastIs(LogLevel.Warn, "could not restore"), log.Entries.LastOrDefault()?.Message);

                // A new instance (the next start) still knows about the override.
                var dns2 = Make();
                Check("restore-fail-survives-restart", dns2.HasOverride(g));

                // Adapter back: the restore puts back the ORIGINAL static server and forgets the snapshot.
                present = true; netshWorks = true;
                calls.Clear();
                Check("restore-ok-true",       dns2.Restore(g));
                Check("restore-ok-original",   calls.Any(c => c.Contains("ipv4") && c.Contains("static") && c.Contains("192.168.1.53")), string.Join(" | ", calls));
                Check("restore-ok-v6-untouched", !calls.Any(c => c.Contains("ipv6")), string.Join(" | ", calls));   // the override was v4 only
                Check("restore-ok-forgotten",  !dns2.HasOverride(g) && dns2.OverrideCount == 0);
                Check("restore-ok-file-gone",  !File.Exists(statePath));
                Check("restore-ok-info",       LastIs(LogLevel.Info, "restored Dock Ethernet"), log.Entries.LastOrDefault()?.Message);
                Check("restore-none-noop",     dns2.Restore(g));

                // An adapter with IPv6 switched off: netsh refuses every IPv6 change.
                DnsService MakeV4Only(bool known) => new DnsService(log, statePath)
                {
                    NetshOverride           = a => { calls.Add(string.Join(' ', a)); return netshWorks && a[1] != "ipv6"; },
                    AliasOverride           = _ => "Dock Ethernet",
                    StaticDnsOverride       = (_, v6) => v6 ? null : "192.168.1.53",
                    OnlyOtherFamilyOverride = (_, v6) => known && v6,
                };
                var dns4 = MakeV4Only(known: true);
                Check("v4only-apply-ok",         dns4.ApplyProfile(g, profile, "both") && LastIs(LogLevel.Info, "applied 'Quad9'"), log.Entries.LastOrDefault()?.Message);
                Check("v4only-auto-ok",          dns4.SetAutomatic(g, "both"));
                Check("v4only-apply-v6-fails",   !dns4.ApplyProfile(g, profile, "v6"));
                Check("v4only-restore-forgotten", dns4.Restore(g) && !dns4.HasOverride(g) && !File.Exists(statePath));
                dns4.ApplyProfile(g, profile, "both");
                netshWorks = false;
                Check("v4only-real-failure-kept", !dns4.Restore(g) && dns4.HasOverride(g));
                netshWorks = true;
                Check("v4only-then-restored",    dns4.Restore(g));

                // The same refusal without knowing the family is off (adapter missing): still a failure.
                var dnsU = MakeV4Only(known: false);
                Check("unknown-family-fails",    !dnsU.ApplyProfile(g, profile, "both") && !dnsU.Restore(g) && dnsU.HasOverride(g));
                File.Delete(statePath);

                // Only the changed family is put back; a second override with more families adds to it.
                var dns3 = Make();
                dns3.ApplyProfile(g, profile, "v4");
                calls.Clear();
                Check("restore-v4-only-touches-v4", dns3.Restore(g) && calls.Count > 0 && calls.All(c => c.Contains("ipv4")), string.Join(" | ", calls));
                dns3.ApplyProfile(g, profile, "v4");
                dns3.ApplyProfile(g, profile, "both");
                calls.Clear();
                Check("restore-both-after-widening", Make().Restore(g) && calls.Any(c => c.Contains("ipv6")), string.Join(" | ", calls));

                // Settings saved by an older version (no family record): both families are put back.
                File.WriteAllText(statePath, "{\"" + Key(g) + "\":{\"V4Static\":\"192.168.1.53\",\"Alias\":\"Dock Ethernet\"}}");
                calls.Clear();
                Check("restore-old-state-both", Make().Restore(g) && calls.Any(c => c.Contains("ipv4")) && calls.Any(c => c.Contains("ipv6")), string.Join(" | ", calls));
            }
            catch (Exception ex) { Check("no-exception", false, ex.Message); }
            finally
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            }
            return (passed, failed, failures);
        }
    }
}
