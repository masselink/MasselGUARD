using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace MasselGUARD.Services
{
    /// <summary>
    /// Executes pre/post tunnel scripts.
    /// Supports file paths (.bat / .ps1) and @embed:... inline scripts.
    /// Returns (exitCode, stdout+stderr). No UI references.
    /// <para>Security (issue #70): an ELEVATED process (direct mode, the CLI) runs a script only when its exact content was
    /// approved by an elevated save in the tunnel editor (<see cref="ScriptApproval"/>), because the script text and paths come
    /// from <c>config.json</c>, which any process of the same user can change without elevation. The content is read ONCE,
    /// checked, and the checked copy is what runs, from a folder only SYSTEM and Administrators can write, so it cannot be
    /// swapped between the check and the run. An unelevated process (service mode) runs scripts with the user's own rights
    /// and needs no approval.</para>
    /// </summary>
    public class ScriptService
    {
        public const string EmbedPrefix = "@embed:";

        /// <summary>A script that runs longer than this is stopped, so a hanging script cannot hang a connect for ever.</summary>
        public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

        public record ScriptResult(int ExitCode, string Output);

        // UTF-8 without BOM - cmd.exe chokes on BOM at the start of a .bat file.
        private static readonly Encoding NoBomUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        /// <summary>Strips a leading UTF-8 BOM (U+FEFF) if present.</summary>
        internal static string StripBom(string s) =>
            s.Length > 0 && s[0] == '\uFEFF' ? s[1..] : s;

        /// <summary>Overridable for tests: whether this process runs with administrator rights.</summary>
        public Func<bool> IsElevated { get; init; } = ServiceInstaller.IsElevated;

        /// <summary>Overridable for tests: whether a script hash was approved by an administrator.</summary>
        public Func<string, bool> IsApproved { get; init; } = ScriptApproval.IsApproved;

        public ScriptResult Run(string scriptValue, string hookName, string tunnelName)
        {
            if (string.IsNullOrWhiteSpace(scriptValue))
                return new(0, "");

            // Read the script ONCE. Everything after this works on this copy.
            var script = ScriptApproval.Resolve(scriptValue);
            if (script.Error != null) return new(-1, script.Error);

            bool elevated = IsElevated();
            if (elevated && !IsApproved(script.Hash))
                return new(-1, $"Script not run: it was not approved for running with administrator rights, or it changed since it was approved. " +
                               $"Open tunnel '{tunnelName}' in the editor, save it and approve its scripts when asked.");

            // Where the copy that runs goes: elevated = a fresh folder only SYSTEM/Administrators can write (no swap between
            // write and run); unelevated = %TEMP%, which only this user (who already has these rights) can change.
            string? workDir;
            if (elevated)
            {
                workDir = SecureFolders.EnsureDataSub(Path.Combine("scripts", "run", Guid.NewGuid().ToString("N")), out var err);
                if (workDir == null) return new(-1, "Script not run: no safe folder to run it from (" + err + ").");
            }
            else
            {
                workDir = Path.Combine(Path.GetTempPath(), "masselguard_script_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workDir);
            }

            try
            {
                string path = Path.Combine(workDir, $"{Sanitize(hookName)}{script.Ext}");
                // Write without BOM - cmd.exe interprets BOM as literal characters
                File.WriteAllText(path, script.Content, NoBomUtf8);

                // Full system paths: a bare "cmd.exe" is looked up in the app folder and the current folder first.
                var psi = script.Ext == ".ps1"
                    ? new ProcessStartInfo(PowerShellPath,
                        $"-ExecutionPolicy Bypass -NonInteractive -File \"{path}\"")
                    : new ProcessStartInfo(CmdPath, $"/c \"{path}\"");

                psi.UseShellExecute        = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError  = true;
                psi.CreateNoWindow         = true;
                // The script runs from a copy, so %~dp0 / $PSScriptRoot point at the copy. A script given by path can find
                // its own folder in MASSELGUARD_SCRIPT_DIR. Unelevated it also starts there. Elevated it starts in the
                // protected copy folder: cmd runs a command from the current folder before the system folders, so a
                // program planted next to an approved script (a folder its user can change) would run as administrator.
                if (script.SourceDir != null && Directory.Exists(script.SourceDir))
                    psi.Environment["MASSELGUARD_SCRIPT_DIR"] = script.SourceDir;
                psi.WorkingDirectory = WorkingDirectoryFor(elevated, script.SourceDir, workDir);
                if (elevated) psi.Environment["NoDefaultCurrentDirectoryInExePath"] = "1";
                psi.Environment["MASSELGUARD_TUNNEL"] = tunnelName;
                psi.Environment["MASSELGUARD_HOOK"]   = hookName;

                return RunProcess(psi, Timeout);
            }
            catch (Exception ex)
            {
                return new(-1, ex.Message);
            }
            finally
            {
                try { Directory.Delete(workDir, recursive: true); } catch { }
            }
        }

        /// <summary>Starts the process and reads stdout and stderr at the same time (reading one to the end first can block
        /// for ever once the other fills its pipe), with a time limit after which the whole process tree is stopped.</summary>
        internal static string CmdPath => Path.Combine(Environment.SystemDirectory, "cmd.exe");
        internal static string PowerShellPath =>
            Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

        /// <summary>Where a script starts: elevated always in its own protected copy folder; unelevated in the folder of
        /// a script given by path (when it exists), else the copy folder.</summary>
        internal static string WorkingDirectoryFor(bool elevated, string? sourceDir, string workDir) =>
            !elevated && sourceDir != null && Directory.Exists(sourceDir) ? sourceDir : workDir;

        internal static ScriptResult RunProcess(ProcessStartInfo psi, TimeSpan timeout)
        {
            using var proc = Process.Start(psi)!;
            Task<string> stdout = proc.StandardOutput.ReadToEndAsync();
            Task<string> stderr = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit((int)timeout.TotalMilliseconds))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                proc.WaitForExit(5000);
                return new(-1, $"Script stopped after {timeout.TotalMinutes:0} minutes without finishing.");
            }
            proc.WaitForExit();   // flushes the async readers
            string combined = (Finished(stdout) + Finished(stderr)).Trim();
            return new(proc.ExitCode, combined);
        }

        private static string Finished(Task<string> t)
        {
            try { return t.Wait(5000) && t.IsCompletedSuccessfully ? t.Result : ""; }
            catch { return ""; }
        }

        /// <summary>Hook and tunnel names come from config.json: keep only safe file-name characters.</summary>
        internal static string Sanitize(string s)
        {
            var sb = new StringBuilder();
            foreach (var c in s ?? "") sb.Append(char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
            return sb.Length == 0 ? "script" : sb.ToString(0, Math.Min(sb.Length, 40));
        }
    }

    /// <summary>
    /// Which script contents an administrator approved (issue #70). The store is a list of SHA-256 hashes in
    /// <c>%ProgramData%\MasselGUARD\scripts\approved.txt</c>, a folder created by <see cref="SecureFolders.EnsureDataSub"/>
    /// (SYSTEM + Administrators only, trusted owner), so a process without elevation can neither add a hash nor plant the
    /// folder beforehand. A hash covers the script type and its full text, so changing one character needs a new approval.
    /// CLI-shared, WPF-free; the hashing and the store format are pure and selftested.
    /// </summary>
    public static class ScriptApproval
    {
        public const int MaxEntries = 500;
        public const long MaxScriptBytes = 1024 * 1024;

        public record Script(string Ext, string Content, string Hash, string? SourceDir, string? Error);

        private static string StoreFile => Path.Combine(SecureFolders.DataRoot, "scripts", "approved.txt");

        /// <summary>The hash of a script as it runs: type + text (BOM removed, so saving the file with or without one is the same script).</summary>
        public static string Hash(string ext, string content)
        {
            var bytes = Encoding.UTF8.GetBytes(ext.ToLowerInvariant() + "\n" + ScriptService.StripBom(content));
            return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        }

        /// <summary>Reads a hook value (path or <c>@embed:</c>) into its type, text and hash. A path is read here, once.</summary>
        public static Script Resolve(string scriptValue)
        {
            if (scriptValue.StartsWith(ScriptService.EmbedPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string content = ScriptService.StripBom(scriptValue[ScriptService.EmbedPrefix.Length..]);
                string ext = content.TrimStart().StartsWith("#!") ? ".ps1" : ".bat";
                return new(ext, content, Hash(ext, content), null, null);
            }
            string path = scriptValue.Trim().Trim('"');
            string fext = Path.GetExtension(path).ToLowerInvariant();
            if (fext != ".bat" && fext != ".cmd" && fext != ".ps1")
                return new(fext, "", "", null, $"Script not run: '{path}' is not a .bat, .cmd or .ps1 file.");
            if (fext == ".cmd") fext = ".bat";
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists) return new(fext, "", "", null, $"Script not run: '{path}' was not found.");
                if (fi.Length > MaxScriptBytes) return new(fext, "", "", null, $"Script not run: '{path}' is larger than 1 MB.");
                string text = ScriptService.StripBom(File.ReadAllText(path, Encoding.UTF8));
                return new(fext, text, Hash(fext, text), fi.DirectoryName, null);
            }
            catch (Exception ex) { return new(fext, "", "", null, $"Script not run: '{path}' could not be read ({ex.Message})."); }
        }

        public static HashSet<string> ParseStore(string? text) =>
            new((text ?? "").Split('\n').Select(l => l.Trim().ToLowerInvariant())
                .Where(l => l.Length == 64 && l.All(Uri.IsHexDigit)), StringComparer.Ordinal);

        /// <summary>Adds hashes to a store's text, newest last, at most <see cref="MaxEntries"/> kept.</summary>
        public static string AddToStore(string? text, IEnumerable<string> hashes)
        {
            var list = (text ?? "").Split('\n').Select(l => l.Trim().ToLowerInvariant())
                .Where(l => l.Length == 64 && l.All(Uri.IsHexDigit)).ToList();
            foreach (var h in hashes)
            {
                list.Remove(h);
                list.Add(h);
            }
            if (list.Count > MaxEntries) list = list.Skip(list.Count - MaxEntries).ToList();
            return string.Join("\n", list) + (list.Count > 0 ? "\n" : "");
        }

        /// <summary>True when the hash is in the store. Only an elevated process asks; the store's folder is re-checked
        /// (owner and DACL) before the file is trusted.</summary>
        public static bool IsApproved(string hash)
        {
            if (string.IsNullOrEmpty(hash)) return false;
            try
            {
                if (SecureFolders.EnsureDataSub("scripts", out _) == null) return false;
                return File.Exists(StoreFile) && ParseStore(File.ReadAllText(StoreFile)).Contains(hash.ToLowerInvariant());
            }
            catch { return false; }
        }

        /// <summary>Approves the scripts as they are now (the tunnel editor calls this after an elevated save). Returns null on
        /// success, else why not. Unelevated it does nothing and returns null: scripts then run with the user's own rights.</summary>
        /// <summary>One script hook of a saved tunnel that is not approved yet (see <see cref="Plan"/>).</summary>
        public record Pending(string Hook, string Value, Script Script, bool Ask);

        public static readonly string[] Hooks = { "pre-connect", "post-connect", "pre-disconnect", "post-disconnect" };

        /// <summary>Which scripts of a saved tunnel to approve (issue #70 follow-up). <paramref name="before"/> holds the
        /// four hook values as they were before the edit (null for a new tunnel), <paramref name="after"/> as saved.
        /// A hook the user changed in this edit is approved as saved (Ask = false). A hook that was already there and is
        /// not approved (written into config.json by something else, imported, or a script file changed since) is never
        /// approved by a save alone: Ask = true, the editor shows it and asks. Empty, unreadable and approved hooks are left out.
        /// The script is read once here; approve <see cref="Script.Hash"/> so what was shown is what gets approved.</summary>
        public static List<Pending> Plan(IReadOnlyList<string?>? before, IReadOnlyList<string?> after, Func<string, bool> isApproved)
        {
            var list = new List<Pending>();
            for (int i = 0; i < after.Count; i++)
            {
                var value = after[i];
                if (string.IsNullOrWhiteSpace(value)) continue;
                var s = Resolve(value);
                if (s.Error != null || isApproved(s.Hash)) continue;
                string? old = before != null && i < before.Count ? before[i] : null;
                bool changed = before == null || !string.Equals((old ?? "").Trim(), value.Trim(), StringComparison.Ordinal);
                list.Add(new Pending(i < Hooks.Length ? Hooks[i] : "script", value, s, Ask: !changed));
            }
            return list;
        }

        /// <summary>The start of a script for the approval question: the file name for a script given by path, then
        /// up to <paramref name="maxLines"/> lines, each cut at 90 characters.</summary>
        public static string Preview(string value, Script s, int maxLines = 12)
        {
            var sb = new StringBuilder();
            if (!value.StartsWith(ScriptService.EmbedPrefix, StringComparison.OrdinalIgnoreCase))
                sb.Append(value.Trim().Trim('"')).Append('\n');
            var lines = s.Content.Replace("\r\n", "\n").Split('\n');
            foreach (var l in lines.Take(maxLines))
                sb.Append(l.Length > 90 ? l[..90] + "..." : l).Append('\n');
            if (lines.Length > maxLines) sb.Append($"... (+{lines.Length - maxLines})\n");
            return sb.ToString().TrimEnd();
        }

        public static bool IsApprovedValue(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return true;
            var s = Resolve(value);
            return s.Error != null || IsApproved(s.Hash);
        }

        public static string? Approve(IEnumerable<string?> scriptValues)
        {
            var hashes = new List<string>();
            foreach (var v in scriptValues)
            {
                if (string.IsNullOrWhiteSpace(v)) continue;
                var s = Resolve(v);
                if (s.Error == null) hashes.Add(s.Hash);
            }
            return ApproveHashes(hashes);
        }

        /// <summary>Adds these script hashes to the approved list (elevated only; unelevated does nothing).</summary>
        public static string? ApproveHashes(IEnumerable<string> scriptHashes)
        {
            var hashes = scriptHashes.Where(h => h.Length == 64 && h.All(Uri.IsHexDigit)).Select(h => h.ToLowerInvariant()).ToList();
            if (hashes.Count == 0 || !ServiceInstaller.IsElevated()) return null;
            try
            {
                if (SecureFolders.EnsureDataSub("scripts", out var err) == null) return err;
                string? old = File.Exists(StoreFile) ? File.ReadAllText(StoreFile) : null;
                var tmp = StoreFile + ".tmp";
                File.WriteAllText(tmp, AddToStore(old, hashes));
                File.Move(tmp, StoreFile, overwrite: true);
                return null;
            }
            catch (Exception ex) { return ex.Message; }
        }

        // ── self-test ───────────────────────────────────────────────────────────────

        public static (int pass, int fail, List<string> failures) RunSelfTest()
        {
            int pass = 0; var fails = new List<string>();
            void Check(bool ok, string what) { if (ok) pass++; else fails.Add(what); }

            var h = Hash(".bat", "echo hi");
            Check(h.Length == 64 && h.All(Uri.IsHexDigit), "hash: 64 hex characters");
            Check(Hash(".bat", "echo hi") == h && Hash(".BAT", "echo hi") == h, "hash: stable, type case-insensitive");
            Check(Hash(".bat", "\uFEFFecho hi") == h, "hash: a BOM does not change the script");
            Check(Hash(".bat", "echo hi ") != h, "hash: one changed character needs a new approval");
            Check(Hash(".ps1", "echo hi") != h, "hash: the same text as another type is another script");

            var e = Resolve("@embed:echo hi");
            Check(e.Error == null && e.Ext == ".bat" && e.Content == "echo hi" && e.Hash == h && e.SourceDir == null, "resolve: embedded batch");
            Check(Resolve("@EMBED:#!ps\nWrite-Host 1").Ext == ".ps1", "resolve: embedded PowerShell (#!)");
            Check(Resolve(@"C:\x\evil.exe").Error != null, "resolve: an .exe is refused");
            Check(Resolve(Path.Combine(Path.GetTempPath(), "mg-missing-" + Guid.NewGuid().ToString("N") + ".bat")).Error != null, "resolve: a missing file is refused");

            var dir = Path.Combine(Path.GetTempPath(), "mg-script-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(dir);
                var f = Path.Combine(dir, "a.cmd");
                File.WriteAllText(f, "echo hi", new UTF8Encoding(true));   // with a BOM
                var r = Resolve("  \"" + f + "\"  ");
                Check(r.Error == null && r.Ext == ".bat" && r.Hash == h && r.SourceDir == dir, "resolve: a .cmd file is read once, BOM stripped, hashed like the batch");
                File.WriteAllText(f, "echo pwned");
                Check(Resolve(f).Hash != h, "resolve: a file changed after approval no longer matches");
            }
            catch (Exception ex) { fails.Add("resolve file threw: " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }

            var a = new string('a', 64); var b = new string('b', 64);
            var store = AddToStore(null, new[] { a });
            Check(ParseStore(store).SetEquals(new[] { a }), "store: add to an empty store");
            store = AddToStore(store, new[] { b, a });
            Check(ParseStore(store).Count == 2 && store.TrimEnd().EndsWith(a), "store: no duplicates, re-approved moves to the end");
            Check(ParseStore("junk\n" + a.ToUpperInvariant() + "\r\nzz").SetEquals(new[] { a }), "store: junk lines ignored, case folded, CRLF ok");
            var many = AddToStore(null, Enumerable.Range(0, MaxEntries + 10).Select(i => i.ToString("x64")));
            Check(ParseStore(many).Count == MaxEntries && !ParseStore(many).Contains(0.ToString("x64")), "store: capped, oldest dropped");

            // Run: an elevated process refuses an unapproved script before writing or starting anything.
            // Approval plan: only a hook changed in this edit is approved by the save; an old unapproved one is asked about.
            string E(string t) => ScriptService.EmbedPrefix + t;
            var before = new string?[] { E("echo old"), E("echo planted"), null, "" };
            var after  = new string?[] { E("echo new"), E("echo planted"), E("echo added"), "  " };
            var plan = Plan(before, after, _ => false);
            Check(plan.Count == 3, "plan: empty hooks are left out");
            Check(plan.Any(p => p.Hook == "pre-connect" && !p.Ask), "plan: a script changed in the edit is approved");
            Check(plan.Any(p => p.Hook == "post-connect" && p.Ask), "plan: an unchanged, unapproved script is asked about, not approved");
            Check(plan.Any(p => p.Hook == "pre-disconnect" && !p.Ask), "plan: a script added in the edit is approved");
            Check(Plan(before, after, _ => true).Count == 0, "plan: approved scripts need nothing");
            Check(Plan(null, after, _ => false).All(p => !p.Ask), "plan: a new tunnel's scripts are its user's own");
            Check(Plan(new string?[] { "  " + E("echo x") }, new string?[] { E("echo x") + " " }, _ => false).Single().Ask,
                  "plan: surrounding spaces are not a change");
            Check(Plan(new string?[] { @"C:\x\a.exe" }, new string?[] { @"C:\x\a.exe" }, _ => false).Count == 0, "plan: a refused script is left out");
            var pv = Preview(E("line1\r\nline2"), Resolve(E("line1\r\nline2")));
            Check(pv == "line1\nline2", "preview: embedded lines");
            var longScript = E(string.Join("\n", Enumerable.Range(1, 20).Select(i => "echo " + i)) + "\n" + new string('x', 200));
            var pl = Preview(longScript, Resolve(longScript), 12);
            Check(pl.Split('\n').Length == 13 && pl.EndsWith("(+9)"), "preview: cut after 12 lines");

            // Where an elevated script starts (finding 2 of the review): never in a folder its user can change.
            Check(ScriptService.WorkingDirectoryFor(true, Path.GetTempPath(), "W") == "W", "workdir: elevated starts in the protected copy folder");
            Check(ScriptService.WorkingDirectoryFor(false, Path.GetTempPath(), "W") == Path.GetTempPath(), "workdir: unelevated starts in the script's own folder");
            Check(ScriptService.WorkingDirectoryFor(false, null, "W") == "W", "workdir: an embedded script starts in its copy folder");
            if (OperatingSystem.IsWindows())
                Check(Path.IsPathRooted(ScriptService.CmdPath) && Path.IsPathRooted(ScriptService.PowerShellPath), "run: cmd and PowerShell by full path");

            var elevatedNone = new ScriptService { IsElevated = () => true, IsApproved = _ => false };
            var res = elevatedNone.Run("@embed:echo hi", "pre-connect", "T");
            Check(res.ExitCode == -1 && res.Output.Contains("not approved"), "run: elevated + not approved = refused");
            Check(new ScriptService().Run("  ", "x", "T") == new ScriptService.ScriptResult(0, ""), "run: an empty hook does nothing");
            Check(ScriptService.Sanitize("..\\..\\x y") == "______x_y" && ScriptService.Sanitize("") == "script", "sanitize: file name from a hook name");

            if (OperatingSystem.IsWindows())
            {
                // Run: stderr larger than a pipe buffer must not hang (stdout and stderr are read together).
                var psi = new ProcessStartInfo("cmd.exe", "/c \"for /l %i in (1,1,3000) do @echo error line %i 1>&2\"")
                    { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
                var big = ScriptService.RunProcess(psi, TimeSpan.FromSeconds(60));
                Check(big.ExitCode == 0 && big.Output.Contains("error line 3000"), "run: a lot of stderr does not block");
                var slow = new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 >nul")
                    { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
                var t = ScriptService.RunProcess(slow, TimeSpan.FromSeconds(1));
                Check(t.ExitCode == -1 && t.Output.Contains("stopped"), "run: a script past the time limit is stopped");
            }
            return (pass, fails.Count, fails);
        }
    }
}
