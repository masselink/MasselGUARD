using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using System.Security.AccessControl;
using System.Security.Cryptography;
using MasselGUARD;
using System.Security.Principal;
using System.ServiceProcess;
using MasselGUARD.Models;
using MasselGUARD.Infrastructure;

namespace MasselGUARD.Services
{
    /// <summary>
    /// Connects and disconnects WireGuard tunnels.
    /// Supports two backends:
    ///   Local  - tunnel.dll + wireguard.dll (wireguard-NT)
    ///   WireGuard - WireGuard for Windows ServiceController
    ///
    /// All side-effect operations (DPAPI, ACL, services) live here.
    /// No UI references.
    /// </summary>
    public class TunnelService
    {
        /// <summary>Persistent storage for .conf.dpapi files - one per tunnel.</summary>
        public static readonly string TunnelStorageDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "MasselGUARD", "tunnels");

        private static readonly string TunnelDir = Path.Combine(
            AppContext.BaseDirectory, "tunnels");
        private static readonly string TempDir = Path.Combine(TunnelDir, "temp");

        private readonly LogService         _log;
        private readonly ScriptService      _scripts;
        private readonly HistoryService     _history;
        private readonly IKillSwitchOps? _ks;
        private readonly ITunnelOps _ops;
        private readonly EndpointRefresher _refresher;
        // Route/IP-based split backend (4.0.0). Stateless; a future WinDivert backend
        // would be selected here per SplitConfig. See docs/Reference.md section 43.
        private readonly ISplitTunnelBackend _splitBackend = new RouteBasedBackend();
        private readonly System.Collections.Generic.Dictionary<string, DateTime>      _connectTimes = new();
        /// <summary>Byte counts snapshotted at connect time, for session-delta reporting on disconnect.</summary>
        private readonly System.Collections.Generic.Dictionary<string, (long rx, long tx)> _connectBytes = new();
        /// <summary>
        /// Tunnels that were deliberately stopped by MasselGUARD (user click, WiFi rule, CLI).
        /// Consumed by TunnelEntryViewModel.RefreshStatus() to suppress auto-reconnect.
        /// </summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _intentionalDisconnects =
            new(StringComparer.OrdinalIgnoreCase);

        public TunnelService(LogService log, ScriptService scripts, HistoryService history,
                             IKillSwitchOps? killSwitch = null, ITunnelOps? tunnelOps = null)
        {
            _log     = log;
            _scripts = scripts;
            _history = history;
            _ks      = killSwitch;
            _ops     = tunnelOps ?? new TunnelDllOps();
            _refresher = new EndpointRefresher(_ops);
        }

        /// <summary>A network change: stuck tunnels may be judged sooner.</summary>
        public void NoteNetworkChanged() => _refresher.NetworkChanged(DateTime.UtcNow);

        public bool IsWatchingEndpoint(string name) => _refresher.IsWatching(name);

        /// <summary>Keeps a connected tunnel's server address working (see <see cref="EndpointRefresher"/>).
        /// Blocks on name lookups and the service: call it off the UI thread.</summary>
        public EndpointRefresher.Outcome CheckEndpoint(StoredTunnel stored, AppConfig cfg)
        {
            var outcome = _refresher.Check(stored.Name, DateTime.UtcNow, addresses =>
            {
                // The kill switch must allow the new address before WireGuard sends to it.
                if (_ks != null && ShouldKillSwitch(stored, cfg))
                    _ks.Enable(stored.Name, string.Join(",", addresses),
                               _splitBackend.KillSwitchBypassRanges(Models.SplitConfig.From(stored)));
            }, line => _log.Warn($"{stored.Name}: {line}"));
            return outcome;
        }

        private static bool ShouldKillSwitch(StoredTunnel s, AppConfig cfg) =>
            cfg.KillSwitchMode == "always" || s.KillSwitch;

        public static bool ShouldAutoReconnect(StoredTunnel s, AppConfig cfg) =>
            cfg.AutoReconnectMode switch
            {
                "always"     => true,
                "per-tunnel" => s.AutoReconnect,
                _            => false,
            };

        /// <summary>
        /// Returns true and removes the entry when the named tunnel was intentionally
        /// disconnected by MasselGUARD (user, WiFi rule, CLI). Used by
        /// TunnelEntryViewModel to suppress auto-reconnect on deliberate stops.
        /// </summary>
        public bool ConsumeIntentionalDisconnect(string name) =>
            _intentionalDisconnects.TryRemove(name, out _);


        // ── Connect ───────────────────────────────────────────────────────────

        /// <param name="source">Human-readable trigger, e.g. "Manual", "Auto-reconnect",
        /// "Rule: HomeNet → Work VPN". Stored in connection history.</param>
        public bool Connect(StoredTunnel stored, AppConfig cfg, string source = "Manual")
        {
            try
            {
                RunScript(stored.PreConnectScript, "pre-connect", stored.Name);

                bool ok = ConnectLocal(stored, cfg);

                if (ok)
                {
                    // A successful connect supersedes any earlier intentional-disconnect
                    // mark. Without this, a stale entry from a previous GUI/rule disconnect
                    // (never consumed - the poll misses MasselGUARD's own transitions)
                    // would swallow the next external-drop event.
                    _intentionalDisconnects.TryRemove(stored.Name, out _);
                    _history.RecordConnect(stored.Name, source);
                    RunScript(stored.PostConnectScript, "post-connect", stored.Name);
                }

                return ok;
            }
            catch (Exception ex)
            {
                _log.Warn($"Connect failed ({stored.Name}): {ex.Message}");
                return false;
            }
        }

        private bool ConnectLocal(StoredTunnel stored, AppConfig cfg)
        {
            // Validate DLLs exist and appear to be the correct (wireguard-NT) version
            var dllError = TunnelDll.ValidateDlls();
            if (dllError != null)
            {
                _log.Warn(dllError);
                return false;
            }

            // Spaces are replaced on the way to Windows; anything else WireGuard refuses would only
            // show up as "cannot start service", so say what is wrong here.
            if (!TunnelName.IsValid(stored.Name))
            {
                _log.Warn($"Cannot connect '{stored.Name}': tunnel names can use only A-Z, 0-9, spaces and _ = + . - " +
                          $"(at most {TunnelName.MaxLength} characters). Rename the tunnel, for example to '{TunnelName.Sanitize(stored.Name)}'.");
                return false;
            }

            // Decrypt config
            string plaintext = DecryptConfig(stored);
            if (string.IsNullOrEmpty(plaintext))
            {
                _log.Warn($"Could not decrypt config for {stored.Name}");
                return false;
            }

            string baseConf = plaintext;   // before the split rewrite: this is what the service stores

            // Split tunneling - rewrite AllowedIPs before validating/writing so wireguard-NT
            // programs the split routes. No-op unless the tunnel has a route-based split
            // configured (SplitMode != off with ranges). See docs/Reference.md section 43.
            var split = Models.SplitConfig.From(stored);
            if (split.HasRouteSplit)
            {
                try
                {
                    var rewritten = _splitBackend.ApplyToConfig(plaintext, split);
                    if (!ReferenceEquals(rewritten, plaintext) && rewritten != plaintext)
                    {
                        plaintext = rewritten;
                        _log.Info($"Split ({split.Mode}) applied to {stored.Name}: " +
                                   $"{split.Ranges.Count} range(s).");
                    }
                }
                catch (Exception ex)
                {
                    // Fail safe: on any split-computation error, connect with the original config
                    // rather than blocking the tunnel entirely.
                    _log.Warn($"Split tunneling skipped for {stored.Name}: {ex.Message}");
                }
            }

            // Validate before writing - tunnel.dll exits with code 2 for any parse error.
            // Active by default; only the global bypass switch can turn it off.
            if (!cfg.SkipTunnelValidation)
            {
                var validationError = Cli.WireGuardConf.Validate(plaintext);
                if (validationError != null)
                {
                    // Main message in accent colour, detail hint in grey below
                    _log.Ok($"Config validation failed - {stored.Name}: {validationError.Message}");
                    if (validationError.Detail != null)
                        _log.Write(LogLevel.Debug, validationError.Detail, isContinuation: true);
                    return false;
                }
            }
            else
            {
                _log.Info($"Config validation bypassed for {stored.Name} (global setting).");
            }

            // Service mode connects by name from the service's own store: no plaintext temp file here.
            var viaStore = _ops as IStoredConnectOps;
            // tunnel.dll derives the tunnel name from the file name, and refuses spaces.
            var tempPath = Path.Combine(TempDir, TunnelName.Wire(stored.Name) + ".conf");
            // Endpoint names are looked up here (service mode: in the service) when the tunnel prefers an
            // IP version, or the kill switch needs the address for its firewall rule.
            bool killSwitch = _ks != null && ShouldKillSwitch(stored, cfg);
            var ipVersion = EndpointResolver.Effective(stored.EndpointIpVersion, cfg.EndpointIpVersion);
            // Remember the server name's addresses now, while the tunnel cannot affect the lookup.
            if (cfg.EndpointRefresh) _refresher.Watch(stored.Name, plaintext, ipVersion);
            else _refresher.Forget(stored.Name);
            string endpoints = "";
            var endpointWarnings = new List<string>();
            if (viaStore == null)
            {
                var prepared = EndpointResolver.Prepare(plaintext, ipVersion, killSwitch);
                foreach (var line in prepared.Notes) _log.Info(line);
                foreach (var line in prepared.Warnings) _log.Warn(line);
                if (prepared.Refusal != null) { _log.Warn(prepared.Refusal); return false; }
                plaintext = prepared.Conf;
                endpoints = prepared.AddressList ?? "";

                // Write to secure temp file
                Directory.CreateDirectory(TempDir);
                WriteSecure(tempPath, plaintext);

                // Verify the written file - log size and first line so we can diagnose parse failures.
                try
                {
                    var raw   = File.ReadAllBytes(tempPath);
                    var check = System.Text.Encoding.UTF8.GetString(raw);
                    var first = check.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                                     .FirstOrDefault()?.Trim() ?? "(empty)";
                    bool hasBom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
                    _log.Debug($"Conf written: {raw.Length} bytes, BOM={hasBom}, first line={first}");
                }
                catch (Exception ex) { _log.Warn($"Conf verify failed: {ex.Message}"); }
            }

            // With the block already in place (kill switch mode Always, or another tunnel's kill switch) the
            // server address must be allowed before the first handshake; a failed connect takes it away again.
            bool preAllowed = killSwitch && viaStore == null && endpoints.Length > 0;
            if (preAllowed) _ks!.AllowEndpoint(stored.Name, endpoints);
            bool connected = false;
            try
            {
                _log.Info($"Connecting local tunnel: {stored.Name}");
                string err;
                bool ok2 = viaStore != null
                    ? viaStore.ConnectStored(stored.Name, baseConf, split, ipVersion, killSwitch, msg => _log.Debug(msg), out endpoints, out endpointWarnings, out err)
                    : _ops.Connect(stored.Name, tempPath, msg => _log.Debug(msg), out err);
                foreach (var line in endpointWarnings) _log.Warn(line);
                if (ok2)
                {
                    _log.Ok($"Connected: {stored.Name}");
                    _connectTimes[stored.Name] = DateTime.UtcNow;
                    // Snapshot initial bytes so we can compute session totals on disconnect
                    var s0 = _ops.GetTrafficStats(stored.Name);
                    _connectBytes[stored.Name] = (s0.RxBytes, s0.TxBytes);
                    // (The orphan-scan stamp on the service is written by TunnelDllOps.Connect / the service.)
                    // Enable kill switch after the tunnel adapter is up. In exclude-mode split
                    // the excluded ranges must stay reachable off-tunnel, so allow them past the
                    // global block (docs/Reference.md section 43). Empty for include/off.
                    if (viaStore != null && endpoints.Length > 0) _log.Info($"Endpoint address: {endpoints}");
                    if (killSwitch)
                    {
                        if (endpoints.Length == 0)
                            _log.Warn($"Kill switch: no endpoint address for {stored.Name}; traffic to the server is not allowed through.");
                        _ks!.Enable(stored.Name, endpoints.Length > 0 ? endpoints : null,
                                    _splitBackend.KillSwitchBypassRanges(split));
                    }
                    connected = true;
                    return true;
                }
                // Refused by the IP version setting (service mode): not a driver problem.
                if (err.StartsWith(EndpointResolver.RefusalPrefix, StringComparison.Ordinal)) { _log.Warn(err); return false; }
                _log.Warn($"TunnelDll: {err}");
                WarnIfCloudSyncedInstall();
                return false;
            }
            catch (Exception ex)
            {
                _log.Warn($"TunnelDll.Connect failed: {ex.Message}");
                WarnIfCloudSyncedInstall();
                return false;
            }
            finally
            {
                try { File.Delete(tempPath); } catch { }
                if (preAllowed && !connected) _ks!.Disable(stored.Name);
            }
        }

        /// <summary>
        /// When a local tunnel fails to start AND MasselGUARD is running from a cloud-synced folder
        /// (OneDrive), log that as the concrete cause: the tunnel is hosted by a LocalSystem service
        /// which cannot read the exe / native DLLs / temp .conf inside a per-user cloud folder (the
        /// failure surfaces as "Element not found"). Only fires from a genuinely cloud-synced install,
        /// so it never mis-blames a normal local install for an unrelated connect failure.
        /// </summary>
        private void WarnIfCloudSyncedInstall()
        {
            if (IsCloudSyncedLocation(AppContext.BaseDirectory, out string cloudDir))
                _log.Warn($"Likely cause: MasselGUARD is running from a cloud-synced folder ({cloudDir}). " +
                          "Local tunnels run as a LocalSystem service that cannot read files there. " +
                          "Move MasselGUARD to a normal local folder (e.g. C:\\MasselGUARD or Program Files) and reconnect.");
        }

        /// <summary>
        /// True only when <paramref name="dir"/> can be reliably confirmed as a cloud-synced location
        /// a LocalSystem service can't read: under a real OneDrive root (from the OneDrive* environment
        /// variables), or the folder / an ancestor carries a cloud placeholder / offline / reparse-point
        /// attribute. Returns the matched directory via <paramref name="cloudDir"/>. WPF-free (CLI-shared).
        /// </summary>
        private static bool IsCloudSyncedLocation(string? dir, out string cloudDir)
        {
            cloudDir = dir ?? "";
            if (string.IsNullOrEmpty(dir)) return false;

            foreach (var v in new[] { "OneDrive", "OneDriveCommercial", "OneDriveConsumer" })
            {
                var root = Environment.GetEnvironmentVariable(v);
                if (!string.IsNullOrEmpty(root) &&
                    dir.StartsWith(root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                { cloudDir = dir; return true; }
            }

            const FileAttributes RecallOnOpen       = (FileAttributes)0x00040000;
            const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;
            try
            {
                var di = new DirectoryInfo(dir);
                while (di != null)
                {
                    var a = di.Attributes;
                    if ((a & FileAttributes.ReparsePoint) != 0
                        || (a & FileAttributes.Offline) != 0
                        || (a & RecallOnOpen) != 0
                        || (a & RecallOnDataAccess) != 0)
                    { cloudDir = dir; return true; }
                    di = di.Parent;
                }
            }
            catch { /* can't read attributes → can't detect → stay quiet */ }
            return false;
        }

        // ── Disconnect ────────────────────────────────────────────────────────

        public bool Disconnect(StoredTunnel stored, AppConfig? cfg = null)
        {
            // Mark as intentional before the stop so RefreshStatus() doesn't trigger auto-reconnect.
            _intentionalDisconnects[stored.Name] = true;
            try
            {
                RunScript(stored.PreDisconnectScript, "pre-disconnect", stored.Name);

                bool storeTraffic = cfg?.StoreConnectionHistory != false;
                bool ok = DisconnectLocal(stored, storeTraffic);

                if (ok)
                    RunScript(stored.PostDisconnectScript, "post-disconnect", stored.Name);

                return ok;
            }
            catch (Exception ex)
            {
                _log.Warn($"Disconnect failed ({stored.Name}): {ex.Message}");
                return false;
            }
        }

        private bool DisconnectLocal(StoredTunnel stored, bool storeTraffic)
        {
            try
            {
                // Snapshot bytes BEFORE the adapter is torn down - it disappears on disconnect
                var finalStats = _ops.GetTrafficStats(stored.Name);
                if (!_ops.Disconnect(stored.Name, out string disconnErr))
                {
                    // Nothing was stopped: keep the history entry and the kill switch as they are.
                    _log.Warn($"Disconnect failed ({stored.Name}): {disconnErr}");
                    return false;
                }
                _refresher.Forget(stored.Name);
                LogDisconnect(stored.Name, finalStats, storeTraffic);
                if (!string.IsNullOrEmpty(disconnErr)) _log.Warn(disconnErr);
                _ks?.Disable(stored.Name);
                return true;
            }
            catch (Exception ex) { _log.Warn($"TunnelDll.Disconnect failed: {ex.Message}"); return false; }
        }

        private void LogDisconnect(string name,
            TunnelDll.TunnelStats finalStats = default, bool storeTraffic = true,
            string logSuffix = "")
        {
            // Compute session byte delta unconditionally - used for history and extended log
            long sessionRx = 0, sessionTx = 0;
            if (finalStats.AdapterFound && _connectBytes.TryGetValue(name, out var startBytes))
            {
                sessionTx = Math.Max(0, finalStats.TxBytes - startBytes.tx);
                sessionRx = Math.Max(0, finalStats.RxBytes - startBytes.rx);
            }

            _history.RecordDisconnect(name,
                storeTraffic ? sessionRx : 0,
                storeTraffic ? sessionTx : 0);

            // Write continuation lines BEFORE the "Disconnected" message.
            // The log displays newest-at-top, so writing first = appears BELOW the disconnect.
            if (_log.IsExtended && _connectTimes.TryGetValue(name, out var connectedAt))
            {
                var now     = DateTime.UtcNow;
                var elapsed = now - connectedAt;
                string dur = elapsed.TotalSeconds < 60  ? $"{(int)elapsed.TotalSeconds}s"
                           : elapsed.TotalMinutes < 60  ? $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds:D2}s"
                           : elapsed.TotalHours < 24    ? $"{(int)elapsed.TotalHours}h {elapsed.Minutes:D2}m"
                           : $"{(int)elapsed.TotalDays}d {elapsed.Hours:D2}h {elapsed.Minutes:D2}m";

                // Line 2 (traffic) - logged first so it appears lowest
                if (finalStats.AdapterFound)
                    _log.Write(LogLevel.Debug,
                        $"Traffic: ↑ {FormatBytes(sessionTx)}  ↓ {FormatBytes(sessionRx)}",
                        isContinuation: true);

                // Line 1 (time) - logged second so it appears directly below disconnect
                _log.Write(LogLevel.Debug,
                    $"Time: {connectedAt.ToLocalTime():HH:mm:ss} → {now.ToLocalTime():HH:mm:ss}  |  {dur}",
                    isContinuation: true);
            }

            // Log disconnect last so it sits on top in newest-at-top view
            _log.Ok($"Disconnected: {name}{logSuffix}");

            _connectTimes.Remove(name);
            _connectBytes.Remove(name);
        }

        // ── Status ────────────────────────────────────────────────────────────

        public bool IsActive(StoredTunnel stored)
        {
            try { return _ops.IsRunning(stored.Name); }
            catch { return false; }
        }

        // ── DPAPI helpers ─────────────────────────────────────────────────────

        public static string DecryptConfig(StoredTunnel stored)
        {
            // ── Primary source: .conf.dpapi file ──────────────────────────────
            // This is the canonical location for all new/migrated tunnels.
            // Check Path before Config so that even if a stale Config blob exists
            // (e.g. migration didn't null it out), the file always wins.
            if (!string.IsNullOrEmpty(stored.Path) && File.Exists(stored.Path))
            {
                if (stored.Path.EndsWith(".dpapi", StringComparison.OrdinalIgnoreCase))
                {
                    byte[]? raw = null;
                    try { raw = File.ReadAllBytes(stored.Path); } catch { return ""; }

                    // Try CurrentUser scope first (MasselGUARD's own tunnel storage).
                    try
                    {
                        var bytes = ProtectedData.Unprotect(raw, null,
                            DataProtectionScope.CurrentUser);
                        return StripBom(System.Text.Encoding.UTF8.GetString(bytes));
                    }
                    catch { }

                    // Try LocalMachine scope - WireGuard for Windows encrypts its own
                    // configs with LocalMachine DPAPI.  Succeeds when running as admin.
                    try
                    {
                        var bytes = ProtectedData.Unprotect(raw, null,
                            DataProtectionScope.LocalMachine);
                        return StripBom(System.Text.Encoding.UTF8.GetString(bytes));
                    }
                    catch { }

                    return "";
                }
                // Plain .conf file
                try
                {
                    return StripBom(File.ReadAllText(stored.Path,
                        new System.Text.UTF8Encoding(false)));
                }
                catch { return ""; }
            }

            // ── Legacy fallback: inline DPAPI blob in config.json ─────────────
            // Only reached when migration has not yet run or Config was not nulled.
            if (!string.IsNullOrEmpty(stored.Config))
            {
                try
                {
                    var bytes = ProtectedData.Unprotect(
                        Convert.FromBase64String(stored.Config), null,
                        DataProtectionScope.CurrentUser);
                    return StripBom(System.Text.Encoding.UTF8.GetString(bytes));
                }
                catch { }
                // Last resort: Config stored as raw plaintext by very old builds.
                return StripBom(stored.Config);
            }

            return "";
        }

        /// <summary>Removes a leading UTF-8 BOM (U+FEFF) if present.</summary>
        private static string StripBom(string s) =>
            s.Length > 0 && s[0] == '﻿' ? s.Substring(1) : s;

        private static string FormatBytes(long bytes)
        {
            if (bytes < 1024)          return $"{bytes} B";
            if (bytes < 1_048_576)     return $"{bytes / 1024.0:F1} KB";
            if (bytes < 1_073_741_824) return $"{bytes / 1_048_576.0:F1} MB";
            return                             $"{bytes / 1_073_741_824.0:F2} GB";
        }

        public static string EncryptConfig(string plaintext)
        {
            var bytes = ProtectedData.Protect(
                System.Text.Encoding.UTF8.GetBytes(plaintext), null,
                DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(bytes);
        }

        /// <summary>
        /// DPAPI-encrypts <paramref name="plaintext"/> and writes it to
        /// TunnelStorageDir\{safeName}.conf.dpapi. Returns the full path.
        /// </summary>
        public static string SaveConfigToFile(string tunnelName, string plaintext)
        {
            Directory.CreateDirectory(TunnelStorageDir);
            var invalid = System.IO.Path.GetInvalidFileNameChars();
            var safeName = new string(tunnelName.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray());
            var path = System.IO.Path.Combine(TunnelStorageDir, safeName + ".conf.dpapi");
            var bytes = ProtectedData.Protect(
                System.Text.Encoding.UTF8.GetBytes(plaintext), null,
                DataProtectionScope.CurrentUser);
            File.WriteAllBytes(path, bytes);
            return path;
        }

        // ── ACL secure write ─────────────────────────────────────────────────

        private static void WriteSecure(string path, string content)
        {
            // Create empty file first - inherits parent directory ACL
            File.Create(path).Dispose();

            // Lock down to SYSTEM + Admins + current user before writing
            var fi   = new FileInfo(path);
            var acl  = new FileSecurity();
            acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            void Allow(IdentityReference id)
                => acl.AddAccessRule(new FileSystemAccessRule(id,
                    FileSystemRights.FullControl,
                    AccessControlType.Allow));

            Allow(new SecurityIdentifier(WellKnownSidType.LocalSystemSid,    null));
            Allow(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            Allow(WindowsIdentity.GetCurrent().User!);
            fi.SetAccessControl(acl);

            // Explicitly UTF-8 without BOM - WireGuard's config parser rejects a BOM.
            using var sw = new StreamWriter(
                new FileStream(path, FileMode.Open, FileAccess.Write,
                    FileShare.None, 4096, FileOptions.WriteThrough),
                new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            sw.Write(content);
        }

        // ── Script helper ─────────────────────────────────────────────────────

        private void RunScript(string script, string hook, string tunnel)
        {
            if (string.IsNullOrWhiteSpace(script)) return;
            var result = _scripts.Run(script, hook, tunnel);
            _log.Info($"[Script:{hook}] exit={result.ExitCode}" +
                (string.IsNullOrEmpty(result.Output) ? "" : $" - {result.Output}"));
            if (result.ExitCode != 0)
                _log.Warn($"Script {hook} exited {result.ExitCode}" +
                    // -1 = not run or stopped (e.g. not approved, issue #70): the reason must show at the Normal log level.
                    (result.ExitCode == -1 && !string.IsNullOrEmpty(result.Output) ? $" - {result.Output}" : ""));
        }
    }
}
