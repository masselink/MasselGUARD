using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace MasselGUARD.Services
{
    /// <summary>
    /// Runs a short-lived helper process (netsh, ipconfig, ...) and captures its output with a real
    /// timeout (issue #77). Both pipes are read asynchronously BEFORE waiting, so a process that fills
    /// one pipe can never deadlock against a reader blocked on the other, and the timeout is what
    /// actually ends the wait: <c>ReadToEnd()</c> first and <c>WaitForExit(ms)</c> after it blocks until
    /// the process ends, so the timeout never took effect. A process that runs past the timeout is
    /// killed (with its children). WPF-free and CLI-shared (listed in <c>MasselGUARDcli.csproj</c>).
    /// </summary>
    public static class ProcessCapture
    {
        public sealed record Result(bool Started, bool TimedOut, int ExitCode, string StdOut, string StdErr)
        {
            /// <summary>Started, finished in time and exit code 0.</summary>
            public bool Ok => Started && !TimedOut && ExitCode == 0;
        }

        /// <summary>Starts <paramref name="psi"/> (redirection and window settings are set here) and waits at
        /// most <paramref name="timeoutMs"/> for it to end. Never throws for a process that cannot start:
        /// <see cref="Result.Started"/> is false then and <see cref="Result.StdErr"/> holds the reason.</summary>
        public static Result Run(ProcessStartInfo psi, int timeoutMs)
        {
            psi.UseShellExecute        = false;
            psi.CreateNoWindow         = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError  = true;
            psi.RedirectStandardInput  = false;
            psi.WindowStyle            = ProcessWindowStyle.Hidden;

            Process? p;
            try { p = Process.Start(psi); }
            catch (Exception ex) { return new Result(false, false, -1, "", ex.Message); }
            if (p == null) return new Result(false, false, -1, "", "the process did not start");

            using (p)
            {
                Task<string> outTask = p.StandardOutput.ReadToEndAsync();
                Task<string> errTask = p.StandardError.ReadToEndAsync();

                if (!p.WaitForExit(Math.Max(0, timeoutMs)))
                {
                    try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
                    try { p.WaitForExit(2000); } catch { }
                    return new Result(true, true, -1, Collect(outTask), Collect(errTask));
                }

                p.WaitForExit();   // no timeout: lets the async readers reach end of stream
                return new Result(true, false, p.ExitCode, Collect(outTask), Collect(errTask));
            }
        }

        /// <summary>The text a reader collected; empty when it did not finish within a short grace period
        /// (a grandchild that inherited the pipe can keep it open after the process itself ended).</summary>
        private static string Collect(Task<string> t)
        {
            try { return t.Wait(1000) ? t.Result : ""; }
            catch { return ""; }
        }

        // ── Self-test (run via `MasselGUARDcli selftest`) ─────────────────────

        /// <summary>Runs real child processes: the system shell on Windows (cmd.exe from System32) or
        /// /bin/sh elsewhere. Returns (passed, failed, failure messages).</summary>
        public static (int passed, int failed, List<string> failures) RunSelfTest()
        {
            int passed = 0, failed = 0;
            var failures = new List<string>();
            void Check(string label, bool ok, string? detail = null)
            {
                if (ok) passed++;
                else { failed++; failures.Add(detail == null ? label : $"{label}: {detail}"); }
            }

            bool win = OperatingSystem.IsWindows();
            string shell = win ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh";
            ProcessStartInfo Shell(string script)
            {
                var psi = new ProcessStartInfo { FileName = shell };
                psi.ArgumentList.Add(win ? "/c" : "-c");
                psi.ArgumentList.Add(script);
                return psi;
            }

            if (!File.Exists(shell))
            {
                Check("shell-present", false, shell);
                return (passed, failed, failures);
            }

            // 1. Output on both pipes and the exit code come back.
            var r1 = Run(Shell(win ? "echo out& echo err 1>&2& exit /b 3" : "echo out; echo err 1>&2; exit 3"), 10000);
            Check("both-pipes-started",  r1.Started && !r1.TimedOut, $"started={r1.Started} timedOut={r1.TimedOut}");
            Check("both-pipes-exitcode", r1.ExitCode == 3, r1.ExitCode.ToString());
            Check("both-pipes-stdout",   r1.StdOut.Trim() == "out", r1.StdOut);
            Check("both-pipes-stderr",   r1.StdErr.Trim() == "err", r1.StdErr);
            Check("both-pipes-not-ok",   !r1.Ok);

            // 2. A process that writes far more than a pipe buffer to stderr AND stdout finishes (no deadlock).
            string big = win
                ? "for /L %i in (1,1,3000) do @(echo xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx 1>&2& echo yyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyy)"
                : "i=0; while [ $i -lt 3000 ]; do echo xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx 1>&2; echo yyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyy; i=$((i+1)); done";
            var r2 = Run(Shell(big), 30000);
            Check("big-output-no-deadlock", r2.Ok, $"timedOut={r2.TimedOut} exit={r2.ExitCode}");
            Check("big-output-stdout-size", r2.StdOut.Length > 100_000, r2.StdOut.Length.ToString());
            Check("big-output-stderr-size", r2.StdErr.Length > 100_000, r2.StdErr.Length.ToString());

            // 3. The timeout really ends the wait (the old code waited for the process to end).
            var sw = Stopwatch.StartNew();
            var r3 = Run(Shell(win ? "ping -n 30 127.0.0.1 >nul" : "sleep 30"), 700);
            sw.Stop();
            Check("timeout-reported", r3.Started && r3.TimedOut && !r3.Ok, $"timedOut={r3.TimedOut}");
            Check("timeout-honoured", sw.ElapsedMilliseconds < 10_000, $"{sw.ElapsedMilliseconds} ms");

            // 4. A program that does not exist is reported, not thrown.
            var r4 = Run(new ProcessStartInfo { FileName = Path.Combine(Path.GetTempPath(), "no-such-program-" + Guid.NewGuid().ToString("N")) }, 1000);
            Check("missing-program", !r4.Started && !r4.Ok);

            return (passed, failed, failures);
        }
    }
}
