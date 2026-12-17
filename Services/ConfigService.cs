using System;
using System.Collections.Generic;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using MasselGUARD.Models;

namespace MasselGUARD.Services
{
    /// <summary>
    /// Handles all AppConfig persistence: load, save, import, export.
    /// No UI references. Raises ConfigChanged when the config is replaced.
    /// </summary>
    public class ConfigService
    {
        private static readonly string ConfigPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "MasselGUARD", "config.json");

        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
        };

        public AppConfig Config { get; private set; } = new();

        public event Action? ConfigChanged;

        /// <summary>
        /// True if no config.json existed when Load() was called
        /// (first run - show wizard).
        /// </summary>
        public bool IsFirstRun { get; private set; }

        // ── Managed preset (a .masselguard next to the exe = forced/locked config) ──
        private System.Text.Json.Nodes.JsonObject? _presetObj;   // cached for re-assert on save
        private HashSet<string> _lockedKeys = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>True when a *.masselguard file was found next to the exe.</summary>
        public bool    HasManagedPreset { get; private set; }
        /// <summary>Policy name from the preset (for the "managed by …" banner); may be null.</summary>
        public string? PolicyName       { get; private set; }

        /// <summary>True when the given AppConfig field is forced + locked by the managed preset.</summary>
        public bool IsLocked(string field) => _lockedKeys.Contains(field);
        /// <summary>True when the preset locks the tunnel list (only if a hand-authored preset
        /// includes a Tunnels value - the normal export never does).</summary>
        public bool TunnelsLocked => _lockedKeys.Contains("Tunnels");

        // ── Load ─────────────────────────────────────────────────────────────
        public void Load()
        {
            if (!File.Exists(ConfigPath))
            {
                IsFirstRun = true;
                Config     = new AppConfig();
                ApplyPreset();   // a managed preset still forces its values on first run
                return;
            }
            LoadError = null; DamagedCopyPath = null; SaveBlocked = false;
            try
            {
                Config = ParseConfig(File.ReadAllText(ConfigPath));
            }
            catch (Exception ex)
            {
                // Issue #79: never let a damaged file be replaced by defaults without the user
                // knowing. Keep a copy, remember why, and refuse to save over it until the user
                // has chosen (AcceptDefaults). The GUI asks at startup; the CLI stops.
                LoadError       = ex.Message;
                DamagedCopyPath = KeepDamagedCopy(ConfigPath);
                SaveBlocked     = true;
                Config          = new AppConfig();
                ApplyPreset();
                return;
            }

            // The shipped "grey" theme folder was renamed to "blueongrey" in 3.7 - keep
            // users who had it selected pointed at the right theme.
            if (string.Equals(Config.ActiveTheme, "grey", StringComparison.OrdinalIgnoreCase))
            {
                Config.ActiveTheme = "blueongrey";
                try { Save(); } catch { /* best-effort */ }
            }

            DropCompanionTunnels();
            MigrateInlineConfigsToFiles();
            ApplyPreset();
        }

        /// <summary>Why config.json could not be read at the last <see cref="Load"/>, else null.
        /// While set, <see cref="Config"/> holds defaults and <see cref="Save"/> does nothing.</summary>
        public string? LoadError { get; private set; }
        /// <summary>Where the unreadable config.json was copied (<c>config.json.damaged-&lt;time&gt;</c>), or null.</summary>
        public string? DamagedCopyPath { get; private set; }
        /// <summary>True while saving would overwrite a config.json that could not be read.</summary>
        public bool SaveBlocked { get; private set; }

        /// <summary>The user chose to start over: the damaged file stays in <see cref="DamagedCopyPath"/>
        /// and the defaults are written to config.json.</summary>
        public void AcceptDefaults()
        {
            SaveBlocked = false;
            LoadError   = null;
            Save();
        }

        /// <summary>Parses config.json text. Throws on invalid JSON; a "null" document or null
        /// collections (e.g. <c>"Tunnels": null</c>) become empty ones so nothing later trips on them.</summary>
        internal static AppConfig ParseConfig(string json)
        {
            var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOpts)
                      ?? throw new JsonException("config.json holds no settings (null)");
            Normalize(cfg);
            return cfg;
        }

        /// <summary>Replaces null collections (and null entries in them) with empty ones.</summary>
        internal static void Normalize(AppConfig c)
        {
            c.Rules                 ??= new();
            c.TrustedNetworks       ??= new();
            c.Tunnels               ??= new();
            c.TunnelGroups          ??= new();
            c.DnsProfiles           ??= new();
            c.ColumnLayouts         ??= new();
            c.ThemeUpdatesAvailable ??= new();
            c.ManualGroups          ??= new();
            c.Rules.RemoveAll(r => r == null);
            c.Tunnels.RemoveAll(t => t == null);
            c.TunnelGroups.RemoveAll(g => g == null);
            c.DnsProfiles.RemoveAll(p => p == null);
            c.TrustedNetworks.RemoveAll(n => n == null);
            c.ManualGroups.RemoveAll(g => g == null);
            c.PublicIpLookupUrl   ??= "";
        }

        /// <summary>Copies an unreadable config file next to itself as
        /// <c>config.json.damaged-yyyyMMdd-HHmmss</c>; reuses an identical earlier copy so that
        /// every start does not add another one. Returns the copy's path, or null when it failed.</summary>
        internal static string? KeepDamagedCopy(string path)
        {
            try
            {
                var dir  = Path.GetDirectoryName(path)!;
                var name = Path.GetFileName(path);
                var data = File.ReadAllBytes(path);
                foreach (var old in Directory.GetFiles(dir, name + ".damaged-*"))
                {
                    try { if (File.ReadAllBytes(old).AsSpan().SequenceEqual(data)) return old; } catch { }
                }
                var copy = Path.Combine(dir, $"{name}.damaged-{DateTime.Now:yyyyMMdd-HHmmss}");
                File.WriteAllBytes(copy, data);
                return copy;
            }
            catch { return null; }
        }

        /// <summary>Writes <paramref name="text"/> to a temporary file next to <paramref name="path"/>
        /// and then moves it over the target, so a crash or a full disk never leaves half a file.</summary>
        internal static void WriteAtomic(string path, string text)
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, text);
            File.Move(tmp, path, overwrite: true);
        }

        /// <summary>Companion (WireGuard-for-Windows) mode has been removed - MasselGUARD only manages
        /// its own local tunnels now. Any legacy tunnel with a non-"local" Source is dropped on load
        /// (users re-import the ones they still want via Import → from WireGuard).</summary>
        private void DropCompanionTunnels()
        {
            int before = Config.Tunnels.Count;
            Config.Tunnels.RemoveAll(t => !string.Equals(t.Source, "local", System.StringComparison.OrdinalIgnoreCase));
            int dropped = before - Config.Tunnels.Count;
            if (dropped > 0)
            {
                foreach (var t in Config.Tunnels) t.Source = "local";
                try { Save(); } catch { /* best-effort */ }
            }
        }

        /// <summary>
        /// Loads the managed preset (if present next to the exe), forces its values onto
        /// <see cref="Config"/>, and records what is locked. Called at the end of Load and
        /// re-asserted on every Save so a hand-edited config.json can never win.
        /// </summary>
        private void ApplyPreset()
        {
            _lockedKeys = new(StringComparer.OrdinalIgnoreCase);
            _presetObj  = null;
            PolicyName  = null;
            HasManagedPreset = false;

            try
            {
                var path = PresetService.FindPresetFile();
                if (path == null) return;
                var obj = PresetService.LoadObject(path);
                if (obj == null) return;

                var (name, locked) = PresetService.ApplyLocked(Config, obj);
                if (locked.Count == 0) return;   // a .masselguard with nothing marked Locked = not a policy

                _presetObj       = obj;
                _lockedKeys      = locked;
                PolicyName       = name;
                HasManagedPreset = true;
            }
            catch
            {
                // A broken preset must never prevent the app from starting - fail open.
                _presetObj = null;
                HasManagedPreset = false;
            }
        }

        /// <summary>
        /// One-time migration: move any inline Config blobs to .conf.dpapi files
        /// and clear the Config field so it no longer appears in config.json.
        /// </summary>
        private void MigrateInlineConfigsToFiles()
        {
            bool dirty = false;
            foreach (var t in Config.Tunnels)
            {
                if (string.IsNullOrEmpty(t.Config)) continue;

                // Decrypt the inline blob (DPAPI or legacy plaintext fallback).
                string plaintext;
                try
                {
                    var decrypted = ProtectedData.Unprotect(
                        Convert.FromBase64String(t.Config), null,
                        DataProtectionScope.CurrentUser);
                    plaintext = System.Text.Encoding.UTF8.GetString(decrypted);
                }
                catch
                {
                    plaintext = t.Config; // legacy plaintext stored by old GUI
                }

                // Only write a file when the existing path is missing or gone.
                if (string.IsNullOrEmpty(t.Path) || !File.Exists(t.Path))
                    t.Path = TunnelService.SaveConfigToFile(t.Name, plaintext);

                t.Config = null;
                dirty = true;
            }
            if (dirty) Save();
        }

        // ── Save ─────────────────────────────────────────────────────────────
        public void Save()
        {
            // Re-assert the managed preset's locked values so they're always persisted,
            // even if something tried to change them (or config.json was hand-edited).
            if (_presetObj != null) PresetService.ApplyLocked(Config, _presetObj);

            // config.json could not be read: do not overwrite it until the user chose (issue #79).
            if (SaveBlocked) return;

            var dir = Path.GetDirectoryName(ConfigPath)!;
            Directory.CreateDirectory(dir);
            EnsureDirectoryAcl(dir);
            WriteAtomic(ConfigPath, JsonSerializer.Serialize(Config, JsonOpts));
            ConfigChanged?.Invoke();
        }

        // ── Directory ACL ─────────────────────────────────────────────────────

        // Applied once per process run; also picks up existing installations
        // that were created before this hardening was added.
        private static bool _aclApplied;

        /// <summary>
        /// Restricts <paramref name="dir"/> (and everything inside it via
        /// inheritable rules) to the current user only - removes the default
        /// Administrators read-access inherited from %APPDATA%.
        /// Safe to call on an already-restricted directory.
        /// </summary>
        private static void EnsureDirectoryAcl(string dir)
        {
            if (_aclApplied) return;
            _aclApplied = true;
            try
            {
                var userSid  = WindowsIdentity.GetCurrent().User!;
                var security = new DirectorySecurity();

                // Block inheritance from %APPDATA% so our explicit rules are the only ones.
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

                // Current user: full control, propagates into all subfolders and files.
                security.AddAccessRule(new FileSystemAccessRule(
                    userSid,
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));

                new DirectoryInfo(dir).SetAccessControl(security);
            }
            catch
            {
                // Non-fatal - ACL tightening is best-effort.
                // Failure here does not affect functionality.
            }
        }

        // ── Export ───────────────────────────────────────────────────────────
        /// <summary>
        /// Writes a full <c>.masselguard</c> snapshot of every policy setting (defaults and
        /// empties included), plus rules and groups. Never includes tunnel configs or DPAPI
        /// material. A non-empty <paramref name="policyName"/> makes the file a managed policy:
        /// dropped next to the exe it forces + locks its settings and names the lock banner.
        /// </summary>
        public void Export(string path, string appVersion, string? policyName = null,
            IEnumerable<string>? lockedBlocks = null, IEnumerable<string>? lockedSettings = null)
        {
            var obj = PresetService.Build(Config, appVersion, policyName, lockedBlocks, lockedSettings);
            File.WriteAllText(path, PresetService.ToJson(obj));
        }

        // ── Import ───────────────────────────────────────────────────────────
        /// <summary>
        /// Reads a <c>.masselguard</c> file and applies its settings into Config (editable - no
        /// locking; that only happens for a file placed next to the exe). Returns the AppVersion
        /// string found in the file (empty if absent). Unknown fields are ignored.
        /// </summary>
        public string Import(string path)
        {
            var obj = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path)) as System.Text.Json.Nodes.JsonObject
                      ?? new System.Text.Json.Nodes.JsonObject();

            string fileVersion = "";
            try { fileVersion = obj["AppVersion"]?.GetValue<string>() ?? ""; } catch { }

            PresetService.ApplyAll(Config, obj);   // import applies all values; Locked is ignored
            Normalize(Config);

            Save();
            return fileVersion;
        }

        // ── Self-test (run via `MasselGUARDcli selftest`) ─────────────────────

        /// <summary>Issue #79 cases: parsing, null collections, the damaged-file copy and the
        /// atomic write. Uses a private temp folder; never touches the real config.json.</summary>
        public static (int passed, int failed, List<string> failures) RunSelfTest()
        {
            int pass = 0, fail = 0;
            var failures = new List<string>();
            void Check(string name, bool ok, string? detail = null)
            { if (ok) pass++; else { fail++; failures.Add(detail == null ? name : $"{name}: {detail}"); } }

            bool Throws(string json) { try { ParseConfig(json); return false; } catch (JsonException) { return true; } }

            Check("parse-invalid-json-throws", Throws("{ \"Tunnels\": [ "));
            Check("parse-null-document-throws", Throws("null"));
            Check("parse-empty-throws",        Throws(""));
            var nulls = ParseConfig("{ \"Tunnels\": null, \"Rules\": null, \"TrustedNetworks\": null, \"DnsProfiles\": null, \"TunnelGroups\": null, \"ColumnLayouts\": null, \"ThemeUpdatesAvailable\": null }");
            Check("null-collections-become-empty",
                  nulls.Tunnels != null && nulls.Rules != null && nulls.TrustedNetworks != null && nulls.DnsProfiles != null
                  && nulls.TunnelGroups != null && nulls.ColumnLayouts != null && nulls.ThemeUpdatesAvailable != null);
            Check("null-tunnels-count", nulls.Tunnels?.Count == 0);
            var nullItems = ParseConfig("{ \"Tunnels\": [ null ], \"Rules\": [ null ], \"TrustedNetworks\": [ \"Home\", null ] }");
            Check("null-entries-dropped", nullItems.Tunnels.Count == 0 && nullItems.Rules.Count == 0 && nullItems.TrustedNetworks.Count == 1);
            Check("parse-keeps-values", ParseConfig("{ \"Language\": \"nl\" }").Language == "nl");

            var dir = Path.Combine(Path.GetTempPath(), "MasselGUARD-selftest-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, "config.json");

                WriteAtomic(path, "{ \"a\": 1 }");
                WriteAtomic(path, "{ \"a\": 2 }");
                Check("atomic-write-replaces", File.ReadAllText(path) == "{ \"a\": 2 }");
                Check("atomic-write-no-tmp-left", !File.Exists(path + ".tmp"));

                File.WriteAllText(path, "{ broken");
                var copy1 = KeepDamagedCopy(path);
                Check("damaged-copy-made", copy1 != null && File.Exists(copy1) && File.ReadAllText(copy1) == "{ broken", copy1);
                Check("damaged-original-untouched", File.ReadAllText(path) == "{ broken");
                var copy2 = KeepDamagedCopy(path);
                Check("damaged-copy-reused", copy2 == copy1, $"{copy1} / {copy2}");
                Check("damaged-one-copy", Directory.GetFiles(dir, "config.json.damaged-*").Length == 1);
            }
            catch (Exception ex) { Check("temp-folder", false, ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }

            return (pass, fail, failures);
        }
    }
}
