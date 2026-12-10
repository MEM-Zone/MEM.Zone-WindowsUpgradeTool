using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Xml;
using Microsoft.Win32;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    internal static class WinSetup
    {
        /// <summary>A line at least this often while Setup runs, when its percentage doesn't move.</summary>
        private static readonly TimeSpan SetupHeartbeat = TimeSpan.FromMinutes(10);

        /// <param name="tempDrive">/TempDrive: where Setup's $WINDOWS.~BT and its log are.</param>
        public static SetupOutcome Run(string mediaRoot, string arguments, string maskedArguments, bool scanOnly, Logger log, string tempDrive = null)
        {
            var setup = Path.Combine(mediaRoot, "setup.exe");
            log.Info(scanOnly ? "Running the Setup compatibility scan (10–30 minutes)…" : "Running Setup (30–90 minutes; don't power off)…");
            log.Detail("> setup.exe " + maskedArguments);
            using (new KeepAwake())
            using (Cancellation.Block("Windows Setup is running and can't be stopped safely"))
            {
                bool accountLogged = false;
                var started = DateTime.UtcNow;
                var lastLine = started;
                int lastTenth = -1;
                var setupLog = new SetupLogWatch(PantherFolders(tempDrive).Select(p => Path.Combine(p, "setupact.log")).ToList());
                // The log, not only the bar, says how far Setup is: a log read later, or on another computer, shows it too.
                void Tick()
                {
                    var percent = ReadProgress();
                    if (percent.HasValue)
                    {
                        Ui.Progress(scanOnly ? "Scanning" : "Setup", percent.Value);
                        if (percent.Value / 10 > lastTenth)
                        {
                            lastTenth = percent.Value / 10;
                            log.Info($"Windows Setup: {percent.Value}%");
                            lastLine = DateTime.UtcNow;
                        }
                    }
                    if (setupLog.Poll(log)) lastLine = DateTime.UtcNow;
                    if (DateTime.UtcNow - lastLine >= SetupHeartbeat)
                    {
                        log.Info($"Windows Setup is still running ({(int)(DateTime.UtcNow - started).TotalMinutes} minutes so far).");
                        lastLine = DateTime.UtcNow;
                    }
                    if (!accountLogged && SetupHostAccount() is string account)
                    {
                        log.Info("SetupHost.exe runs as " + account + ".");
                        accountLogged = true;
                    }
                }
                int? exitCode = ThroughSystemTask(mediaRoot) ? RunAsSystem(setup, arguments, mediaRoot, Tick, log) : null;
                if (exitCode == null)
                {
                    var psi = new ProcessStartInfo(setup, arguments) { UseShellExecute = false, WorkingDirectory = mediaRoot };
                    using (var p = Process.Start(psi))
                    {
                        while (!p.WaitForExit(5000)) Tick();
                        exitCode = p.ExitCode;
                    }
                }
                Ui.EndProgress();
                var outcome = SetupExitCodes.Describe(exitCode.Value, scanOnly);
                log.Info($"Setup exit code {outcome.Hex}: {outcome.Title}");
                return outcome;
            }
        }

        /// <summary>
        /// Setup runs as SYSTEM, as ConfigMgr and Intune run it: through a one-time task when an administrator starts the tool
        /// and the media is on this device (a mounted ISO or a local folder). SYSTEM reaches a share only as the computer
        /// account and doesn't see mapped drives, so media there starts Setup as the administrator.
        /// </summary>
        public static bool SetupRunsAsSystem(string mediaRoot) =>
            System.Security.Principal.WindowsIdentity.GetCurrent().IsSystem || ThroughSystemTask(mediaRoot);

        private static bool ThroughSystemTask(string mediaRoot) =>
            !System.Security.Principal.WindowsIdentity.GetCurrent().IsSystem && !Fs.IsNetworkPath(mediaRoot);

        /// <summary>
        /// Setup through the WindowsUpgradeTool-Setup task, as SYSTEM; its exit code, or null when it can't run that way (the
        /// task can't be registered or started, or SYSTEM can't see setup.exe), so Setup starts as the administrator instead.
        /// The script holds the product key: it sits in the work folder (SYSTEM and Administrators only) and goes at the end.
        /// </summary>
        private static int? RunAsSystem(string setup, string arguments, string mediaRoot, Action tick, Logger log)
        {
            var folder = Paths.SetupTaskFolder;
            var wrapper = Path.Combine(folder, "setup.cmd");
            var exitFile = Path.Combine(folder, "exitcode.txt");
            try
            {
                Fs.EnsureSecureDir(Paths.WorkDir);
                Fs.DeleteDirectoryIfExists(folder);
                Directory.CreateDirectory(folder);
                File.WriteAllText(wrapper, TaskXml.SetupCmd(setup, arguments, mediaRoot, exitFile), new System.Text.UTF8Encoding(false));
                try
                {
                    Tasks.RegisterSetup(wrapper, log);
                    Tasks.Run(Paths.SetupTaskName, log);
                }
                catch (ToolException ex)
                {
                    log.Warn($"Setup can't run as SYSTEM here ({ex.Message}); it runs as this administrator.");
                    return null;
                }
                log.Info("Setup runs as SYSTEM, through the " + Paths.SetupTaskName + " task.");

                var started = DateTime.UtcNow;
                int gone = 0;
                while (true)
                {
                    System.Threading.Thread.Sleep(5000);
                    tick();
                    var result = ReadExitFile(exitFile);
                    if (result == "missing")
                    {
                        log.Warn("SYSTEM can't see the media's setup.exe; Setup runs as this administrator.");
                        return null;
                    }
                    if (result != null)
                    {
                        if (int.TryParse(result, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var code)) return code;
                        throw new ToolException($"Setup's task wrote an exit code that isn't one ('{result}'); see the Setup logs.");
                    }
                    // Gone for three checks in a row, after a start-up minute: the task ended without writing a result.
                    gone = ScriptRunning(wrapper) ? 0 : gone + 1;
                    if (gone >= 3 && DateTime.UtcNow - started > TimeSpan.FromMinutes(1))
                    {
                        result = ReadExitFile(exitFile);
                        if (result != null && int.TryParse(result, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var late)) return late;
                        throw new ToolException($"Setup's {Paths.SetupTaskName} task ended without a result; Task Scheduler's history for it says why.");
                    }
                }
            }
            finally
            {
                Tasks.Unregister(Paths.SetupTaskName, log);
                try
                {
                    Fs.DeleteDirectoryIfExists(folder);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    log.Warn($"Couldn't remove {folder}, which holds Setup's command line with the product key ({ex.Message}); delete it.");
                }
            }
        }

        private static string ReadExitFile(string path)
        {
            try
            {
                return File.Exists(path) ? File.ReadAllText(path).Trim() is string text && text.Length > 0 ? text : null : null;
            }
            catch (IOException)
            {
                // Still being written.
                return null;
            }
        }

        /// <summary>The task's cmd.exe is still running the script; unknown counts as running.</summary>
        private static bool ScriptRunning(string wrapper)
        {
            try
            {
                using (var searcher = new System.Management.ManagementObjectSearcher("SELECT CommandLine FROM Win32_Process WHERE Name = 'cmd.exe'"))
                using (var results = searcher.Get())
                {
                    foreach (System.Management.ManagementObject p in results)
                        using (p)
                            if ((p["CommandLine"] as string)?.IndexOf(wrapper, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                    return false;
                }
            }
            catch (Exception ex) when (ex is System.Management.ManagementException || ex is System.Runtime.InteropServices.COMException)
            {
                return true;
            }
        }

        /// <summary>
        /// Setup staged the upgrade in this run: it wrote its logs under $WINDOWS.~BT since <paramref name="startedUtc"/>. The
        /// folder alone isn't proof, since an earlier run can leave it behind.
        /// </summary>
        public static bool Staged(string tempDrive, DateTime startedUtc) =>
            PantherFolders(tempDrive).Where(Directory.Exists)
                .Any(p => new DirectoryInfo(p).EnumerateFiles().Any(f => f.LastWriteTimeUtc >= startedUtc));

        /// <summary>
        /// Setup's setupact.log while it runs, into the tool's log: its newest line every two minutes (so a stall shows), its
        /// own overall progress at each 10%, its errors as details, and a warning when it hasn't been written for a while.
        /// Only what Setup writes after the tool starts it: an earlier attempt's lines are skipped.
        /// </summary>
        private sealed class SetupLogWatch
        {
            private static readonly TimeSpan ShowEvery = TimeSpan.FromMinutes(2);
            private static readonly TimeSpan Quiet = TimeSpan.FromMinutes(15);
            private const int MaxErrors = 200;
            private readonly Dictionary<string, long> _offsets = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            private readonly System.Text.StringBuilder _partial = new System.Text.StringBuilder();
            private string _file;
            private string _newest;
            private DateTime _shown = DateTime.UtcNow;
            private int _tenth = -1, _errors;
            private bool _quietWarned;

            public SetupLogWatch(List<string> candidates)
            {
                foreach (var file in candidates)
                    _offsets[file] = File.Exists(file) ? new FileInfo(file).Length : 0;
            }

            /// <summary>Whether it wrote a line to the tool's log.</summary>
            public bool Poll(Logger log)
            {
                var current = _offsets.Keys.Where(File.Exists).Select(f => new FileInfo(f)).OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
                if (current == null) return false;
                bool wrote = false;
                if (!string.Equals(_file, current.FullName, StringComparison.OrdinalIgnoreCase))
                {
                    _file = current.FullName;
                    _partial.Clear();
                }
                var quiet = DateTime.UtcNow - current.LastWriteTimeUtc;
                if (quiet >= Quiet && !_quietWarned)
                {
                    log.Warn($"Setup's log hasn't changed for {(int)quiet.TotalMinutes} minutes ({current.FullName}). Some phases are quiet for long; " +
                             "if it stays like this for an hour, Setup may be stuck.");
                    _quietWarned = true;
                    wrote = true;
                }
                if (_quietWarned && quiet < Quiet)
                {
                    log.Info("Setup's log is being written again.");
                    _quietWarned = false;
                    wrote = true;
                }
                foreach (var line in ReadNew(current.FullName))
                {
                    var parsed = SetupActivity.Parse(line);
                    if (parsed == null || parsed.Message.Length == 0) continue;
                    _newest = parsed.Message;
                    if (SetupActivity.OverallProgress(parsed.Message) is int percent && percent / 10 > _tenth)
                    {
                        _tenth = percent / 10;
                        log.Info($"Setup's log: overall progress {percent}%");
                        wrote = true;
                    }
                    // Setup logs many errors it recovers from: details only, and not without end.
                    if (parsed.IsError && _errors++ < MaxErrors) log.Detail("setupact.log: " + parsed.Message);
                }
                if (_newest != null && DateTime.UtcNow - _shown >= ShowEvery)
                {
                    log.Info("Setup is at: " + SetupActivity.Short(_newest));
                    _newest = null;
                    _shown = DateTime.UtcNow;
                    wrote = true;
                }
                return wrote;
            }

            private IEnumerable<string> ReadNew(string file)
            {
                string text;
                try
                {
                    using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        long offset = _offsets[file];
                        if (stream.Length < offset) offset = 0;
                        stream.Seek(offset, SeekOrigin.Begin);
                        using (var reader = new StreamReader(stream))
                            text = reader.ReadToEnd();
                        _offsets[file] = stream.Length;
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    return Enumerable.Empty<string>();
                }
                _partial.Append(text);
                var all = _partial.ToString();
                int end = all.LastIndexOf('\n');
                if (end < 0) return Enumerable.Empty<string>();
                _partial.Remove(0, end + 1);
                return all.Substring(0, end).Split('\n').Select(l => l.TrimEnd('\r'));
            }
        }

        /// <summary>Setup's logs before the restart.</summary>
        private static IEnumerable<string> PantherFolders(string tempDrive) =>
            SetupFolders(tempDrive).Select(f => Path.Combine(f, @"Sources\Panther"));

        /// <summary>Setup's $WINDOWS.~BT: on the /TempDrive drive when one was given, then on C:.</summary>
        public static IEnumerable<string> SetupFolders(string tempDrive)
        {
            var folders = new List<string>();
            if (!string.IsNullOrEmpty(tempDrive)) folders.Add(tempDrive + @":\$WINDOWS.~BT");
            folders.Add(Paths.WindowsBt);
            return folders.Distinct(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>The /TempDrive the upgrade recorded; null without one, or when the record can't be read (C: is searched anyway).</summary>
        public static string RecordedTempDrive()
        {
            try
            {
                return File.Exists(Paths.State) ? Json.ReadFile<FinishState>(Paths.State).TempDrive : null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException)
            {
                return null;
            }
        }

        /// <summary>A name for a $WINDOWS.~BT's contents among others: "Setup" for C:'s, "Setup on D" for the temporary drive's.</summary>
        public static string SetupFolderName(string folder) =>
            string.Equals(folder, Paths.WindowsBt, StringComparison.OrdinalIgnoreCase) ? "Setup" : "Setup on " + folder.Substring(0, 1);

        /// <summary>
        /// The account SetupHost.exe runs as, once it has started; null before or when it can't be read. Logged because whether
        /// Setup works with the starting administrator's token or SYSTEM's decides whether rights a policy took from
        /// Administrators can make it fail.
        /// </summary>
        private static string SetupHostAccount()
        {
            try
            {
                // Every property, so the instance carries the path GetOwner is invoked on.
                using (var searcher = new System.Management.ManagementObjectSearcher("SELECT * FROM Win32_Process WHERE Name = 'SetupHost.exe'"))
                using (var results = searcher.Get())
                {
                    foreach (System.Management.ManagementObject process in results)
                    {
                        using (process)
                        using (var owner = process.InvokeMethod("GetOwner", null, null))
                        {
                            if (owner != null && Convert.ToUInt32(owner["ReturnValue"] ?? 1u) == 0 && owner["User"] is string user && user.Length > 0)
                                return (owner["Domain"] is string domain && domain.Length > 0 ? domain + "\\" : "") + user;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is System.Management.ManagementException || ex is System.Runtime.InteropServices.COMException || ex is InvalidOperationException || ex is UnauthorizedAccessException)
            {
            }
            return null;
        }

        /// <summary>Unverified: Setup's own progress value (0–100) under MoSetup\Volatile.</summary>
        private static int? ReadProgress()
        {
            try
            {
                using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (var key = hklm.OpenSubKey(@"SYSTEM\Setup\MoSetup\Volatile"))
                    return key?.GetValue("SetupProgress") is int value ? value : (int?)null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
            {
                return null;
            }
        }

        /// <summary>Hard blocks from the newest CompatData_*.xml, read from the $WINDOWS.~BT Setup used (the /TempDrive drive's, or C:'s).</summary>
        public static List<CompatBlock> ReadCompatBlocks(string tempDrive, Logger log)
        {
            var latest = PantherFolders(tempDrive).Where(Directory.Exists)
                .SelectMany(p => new DirectoryInfo(p).GetFiles("CompatData_*.xml"))
                .OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
            if (latest == null) return new List<CompatBlock>();
            try
            {
                return Parsers.ParseCompatData(string.Join("\n", ReadShared(latest.FullName)));
            }
            catch (Exception ex) when (ex is XmlException || ex is IOException || ex is UnauthorizedAccessException)
            {
                log.Warn($"Couldn't read {latest.Name}: {ex.Message}");
                return new List<CompatBlock>();
            }
        }

        public static void Report(SetupOutcome outcome, string tempDrive, DateTime startedUtc, Logger log)
        {
            if (outcome.Success || outcome.CompatPassed) log.Success(outcome.ToString());
            else
            {
                log.Error(outcome.ToString());
                ReportSetupLogs(outcome.Hex, tempDrive, startedUtc, log);
                KeepSetupLogs(tempDrive, startedUtc, log);
            }
            if (!outcome.ShowCompatBlocks) return;
            var blocks = ReadCompatBlocks(tempDrive, log);
            if (blocks.Count == 0)
                log.Warn("No hard blocks listed; see " + string.Join(" or ", PantherFolders(tempDrive).Select(p => p + @"\CompatData_*.xml")) + ".");
            foreach (var block in blocks) log.Warn("  " + block);
        }

        /// <summary>
        /// Setup's own account of the failure, from the logs it wrote in this run: SetupDiag's verdict, the line carrying the
        /// exit code, and setuperr.log's last errors. Older logs are skipped, since an earlier run can leave them behind.
        /// </summary>
        private static void ReportSetupLogs(string hex, string tempDrive, DateTime startedUtc, Logger log)
        {
            if (File.Exists(Paths.SetupDiagResults) && File.GetLastWriteTimeUtc(Paths.SetupDiagResults) >= startedUtc)
            {
                try
                {
                    var summary = Parsers.ParseSetupDiag(File.ReadAllText(Paths.SetupDiagResults));
                    if (summary != null) log.Error("SetupDiag: " + summary);
                }
                catch (XmlException ex)
                {
                    log.Warn("SetupDiag results unreadable: " + ex.Message);
                }
            }

            var setuperr = PantherFolders(tempDrive).Select(p => new FileInfo(Path.Combine(p, "setuperr.log")))
                .Where(f => f.Exists && f.LastWriteTimeUtc >= startedUtc)
                .OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
            if (setuperr == null)
            {
                log.Warn("Setup wrote no setuperr.log in this run under " + string.Join(" or ", PantherFolders(tempDrive)) + ".");
                return;
            }
            var setupact = Path.Combine(setuperr.DirectoryName, "setupact.log");
            SetupLogExcerpt excerpt;
            try
            {
                excerpt = Parsers.SetupLogExcerpt(ReadShared(setuperr.FullName), File.Exists(setupact) ? ReadShared(setupact) : Enumerable.Empty<string>(), hex, 10);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                log.Warn($"Couldn't read Setup's logs in {setuperr.DirectoryName}: {ex.Message}");
                return;
            }
            if (excerpt.Failure.Count > 0)
            {
                log.Info($"Where Setup failed, in {setuperr.DirectoryName}:");
                foreach (var line in excerpt.Failure.Take(excerpt.Failure.Count - 1)) log.Detail("  " + line);
                log.Error("  " + excerpt.Failure.Last());
            }
            if (excerpt.Errors.Count == 0)
            {
                log.Info($"setuperr.log lists no other errors; see setupact.log in {setuperr.DirectoryName}.");
                return;
            }
            log.Info($"Last errors in {setuperr.FullName}:");
            foreach (var line in excerpt.Errors) log.Detail("  " + line);
        }

        /// <summary>A failed run's Setup logs, under the tool's Logs, which go to the device's folder in the results location.</summary>
        public static string FailureLogs => Path.Combine(Paths.Logs, LogNames.SetupFailure);

        /// <summary>
        /// Setup's logs from this run kept for review: $WINDOWS.~BT's Panther and Rollback folders and SetupDiag's results, text
        /// logs and XML only (no dumps or traces), under their flat names (LogNames). The last failure's are replaced.
        /// </summary>
        private static void KeepSetupLogs(string tempDrive, DateTime startedUtc, Logger log)
        {
            int kept = 0;
            try
            {
                Fs.DeleteDirectoryIfExists(FailureLogs);
                foreach (var setup in SetupFolders(tempDrive)) kept += CopySetupLogs(setup, FailureLogs, startedUtc, log);
                if (File.Exists(Paths.SetupDiagResults) && File.GetLastWriteTimeUtc(Paths.SetupDiagResults) >= startedUtc
                    && CopyShared(Paths.SetupDiagResults, Path.Combine(FailureLogs, Path.GetFileName(Paths.SetupDiagResults)), log)) kept++;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                log.Warn($"Couldn't keep Setup's logs in {FailureLogs}: {ex.Message}");
                return;
            }
            log.Info(kept > 0 ? $"{kept} Setup log file(s) from this run kept in {FailureLogs}, for the device's results folder." : "Setup wrote no logs in this run to keep.");
        }

        /// <summary>
        /// A $WINDOWS.~BT's Panther and Rollback logs written since <paramref name="sinceUtc"/>, copied into
        /// <paramref name="destination"/> under their flat names (LogNames). How many were copied.
        /// </summary>
        internal static int CopySetupLogs(string setup, string destination, DateTime sinceUtc, Logger log)
        {
            int copied = 0;
            var drive = string.Equals(setup.TrimEnd('\\'), Paths.WindowsBt, StringComparison.OrdinalIgnoreCase) ? null : setup.Substring(0, 1);
            foreach (var part in new[] { "Panther", "Rollback" })
            {
                var source = Path.Combine(setup, "Sources", part);
                // Setup's folders hold subfolders only SYSTEM may list: what can be read is kept.
                foreach (var file in LogBundle.FilesUnder(source, null).Where(f => IsLog(f) && File.GetLastWriteTimeUtc(f) >= sinceUtc))
                    if (CopyShared(file, Path.Combine(destination, LogNames.Setup(drive, part, file.Substring(source.Length + 1))), log)) copied++;
            }
            return copied;
        }

        private static bool IsLog(string file)
        {
            var extension = Path.GetExtension(file);
            return new[] { ".log", ".xml", ".txt" }.Any(e => string.Equals(e, extension, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>One file copied while Setup's processes may still hold it open; one that can't be read is skipped.</summary>
        private static bool CopyShared(string source, string destination, Logger log)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination));
                using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None))
                    input.CopyTo(output);
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                log.Detail($"Not kept: {source} ({ex.Message})");
                return false;
            }
        }

        /// <summary>A log's lines, read while Setup's own processes may still hold it open.</summary>
        private static IEnumerable<string> ReadShared(string path)
        {
            using (var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)))
            {
                string line;
                while ((line = reader.ReadLine()) != null) yield return line;
            }
        }
    }
}
