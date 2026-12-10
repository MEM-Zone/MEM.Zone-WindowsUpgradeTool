using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Text;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    internal sealed class ProcResult
    {
        public int ExitCode { get; set; }
        public string Output { get; set; }
        public uint Code => unchecked((uint)ExitCode);
        public string Hex => "0x" + Code.ToString("X8");

        public string Tail(int lines = 8)
        {
            var all = (Output ?? "").Replace("\r", "").Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return string.Join(" | ", all, Math.Max(0, all.Length - lines), Math.Min(lines, all.Length));
        }
    }

    internal static class Proc
    {
        /// <param name="logArguments">What goes to the log instead of <paramref name="arguments"/> when they carry a key.</param>
        /// <param name="killable">A cancel kills it (and its children) and throws; otherwise the cancel waits for it to exit.</param>
        /// <param name="progressLabel">Set for a tool that reports progress: its progress lines drive the bar and stay out of the log.</param>
        /// <param name="progress">How its lines show progress; DISM's bar when not given.</param>
        public static ProcResult Run(string file, string arguments, Logger log, string logArguments = null, string workingDirectory = null,
            bool killable = true, string progressLabel = null, Func<string, int?> progress = null)
        {
            log.Detail($"> {Path.GetFileName(file)} {logArguments ?? arguments}");
            if (progressLabel != null) Ui.Part(progressLabel);
            var psi = new ProcessStartInfo(file, arguments)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = workingDirectory ?? Paths.System32,
            };
            var output = new StringBuilder();
            var gate = new object();
            using (var p = new Process { StartInfo = psi })
            {
                DataReceivedEventHandler collect = (s, e) =>
                {
                    if (e.Data == null) return;
                    // sfc writes wide characters, which arrive with a NUL after each one.
                    var data = e.Data.Replace("\0", "");
                    if (progressLabel != null && (progress ?? DismProgress.Parse)(data) is int percent)
                    {
                        // DISM draws a full bar when it has staged a package, then keeps working, sometimes for many minutes:
                        // while it runs, a full bar means nothing left to measure, not done.
                        Ui.Progress(progressLabel, percent < 100 ? percent : (int?)null);
                        return;
                    }
                    lock (gate) output.AppendLine(data);
                    // The tool's own lines go to the log as they come, for the log reader following the run.
                    if (progressLabel != null && data.Trim().Length > 0) log.Detail("  " + data.Trim());
                };
                p.OutputDataReceived += collect;
                p.ErrorDataReceived += collect;
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                var activity = progressLabel != null && progress == null ? new DismActivity(DateTime.UtcNow) : null;
                try
                {
                    for (int wait = 1; !p.WaitForExit(500); wait++)
                    {
                        if (activity != null && wait % 10 == 0)
                        {
                            activity.Sample(DateTime.UtcNow, ServicingCpu(p), ServicingLogBytes());
                            Ui.Activity(activity.LastActiveUtc);
                        }
                        if (!killable || !Cancellation.Requested) continue;
                        log.Detail($"Cancelled: stopping {Path.GetFileName(file)}");
                        KillTree(p.Id);
                        p.CancelOutputRead();
                        p.CancelErrorRead();
                        p.WaitForExit(5000);
                        throw new OperationCanceledException("Cancelled.");
                    }
                }
                finally
                {
                    if (activity != null) Ui.Activity(null);
                }
                p.WaitForExit();
                if (progressLabel != null) Ui.EndProgress();
                var result = new ProcResult { ExitCode = p.ExitCode, Output = output.ToString() };
                log.Detail($"< {Path.GetFileName(file)} exit {result.Hex}");
                return result;
            }
        }

        /// <summary>CPU time of DISM, its DismHost workers and TiWorker (which does online servicing).</summary>
        private static TimeSpan ServicingCpu(Process dism)
        {
            var total = CpuOf(dism);
            foreach (var name in new[] { "DismHost", "TiWorker" })
                foreach (var process in Process.GetProcessesByName(name))
                    using (process) total += CpuOf(process);
            return total;
        }

        private static TimeSpan CpuOf(Process process)
        {
            try
            {
                return process.TotalProcessorTime;
            }
            catch (Exception ex) when (ex is Win32Exception || ex is InvalidOperationException || ex is NotSupportedException)
            {
                return TimeSpan.Zero;
            }
        }

        private static long ServicingLogBytes()
        {
            long total = 0;
            foreach (var log in new[] { @"Logs\DISM\dism.log", @"Logs\CBS\CBS.log" })
            {
                try
                {
                    var info = new FileInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), log));
                    if (info.Exists) total += info.Length;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            }
            return total;
        }

        public static string PowerShell(string script, Logger log)
        {
            // Caught in there: an encoded command writes its errors and progress as CLIXML, which nobody can read.
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(
                "$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'\ntry {\n" + script + "\n} catch { [Console]::Error.WriteLine($_.Exception.Message.Trim()); exit 1 }"));
            var r = Run(Paths.PowerShell, "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + encoded, log, "-EncodedCommand <script>");
            if (r.ExitCode != 0) throw new ToolException($"PowerShell failed ({r.Hex}): {r.Tail()}");
            return r.Output;
        }

        /// <summary>Single-quoted PowerShell literal.</summary>
        public static string Ps(string value) => "'" + value.Replace("'", "''") + "'";

        /// <summary>
        /// Offline DISM (an image file or a mounted image) is killed on cancel and the mount discarded by the caller. Online
        /// DISM services the running Windows and is never killed: a cancel waits for its current operation.
        /// </summary>
        /// <param name="label">What the window says it's doing; DISM's operation in words when not given.</param>
        public static ProcResult Dism(string arguments, Logger log, string label = null)
        {
            label = label ?? DismProgress.Label(arguments);
            if (arguments.IndexOf("/Online", StringComparison.OrdinalIgnoreCase) < 0) return Run(Paths.Dism, "/English " + arguments, log, progressLabel: label);
            using (Cancellation.Defer("DISM's current operation on this Windows"))
                return Run(Paths.Dism, "/English " + arguments, log, killable: false, progressLabel: label);
        }

        /// <summary>Kills a process and everything it started (DISM runs its work in DismHost.exe).</summary>
        public static void KillTree(int pid)
        {
            try
            {
                using (var searcher = new ManagementObjectSearcher($"SELECT ProcessId FROM Win32_Process WHERE ParentProcessId = {pid}"))
                using (var children = searcher.Get())
                {
                    foreach (ManagementObject child in children)
                        using (child) KillTree(Convert.ToInt32(child["ProcessId"]));
                }
            }
            catch (Exception ex) when (ex is ManagementException || ex is System.Runtime.InteropServices.COMException)
            {
                // WMI may be stopped or broken: still kill the root process below.
            }
            try
            {
                using (var p = Process.GetProcessById(pid)) p.Kill();
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception)
            {
                // Already gone, or exiting.
            }
        }
    }
}
