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
        public static SetupOutcome Run(string mediaRoot, string arguments, string maskedArguments, bool scanOnly, Logger log)
        {
            var setup = Path.Combine(mediaRoot, "setup.exe");
            log.Info(scanOnly ? "Running the Setup compatibility scan (10–30 minutes)…" : "Running Setup (30–90 minutes; don't power off)…");
            log.Detail("> setup.exe " + maskedArguments);
            using (new KeepAwake())
            using (Cancellation.Block("Windows Setup is running and can't be stopped safely"))
            {
                var psi = new ProcessStartInfo(setup, arguments) { UseShellExecute = false, WorkingDirectory = mediaRoot };
                using (var p = Process.Start(psi))
                {
                    bool accountLogged = false;
                    while (!p.WaitForExit(5000))
                    {
                        var percent = ReadProgress();
                        if (percent.HasValue) Ui.Progress(scanOnly ? "Scanning" : "Setup", percent.Value);
                        if (!accountLogged && SetupHostAccount() is string account)
                        {
                            log.Info("SetupHost.exe runs as " + account + ".");
                            accountLogged = true;
                        }
                    }
                    Ui.EndProgress();
                    var outcome = SetupExitCodes.Describe(p.ExitCode, scanOnly);
                    log.Info($"Setup exit code {outcome.Hex}: {outcome.Title}");
                    return outcome;
                }
            }
        }

        /// <summary>
        /// Setup staged the upgrade in this run: it wrote its logs under $WINDOWS.~BT since <paramref name="startedUtc"/>. The
        /// folder alone isn't proof, since an earlier run can leave it behind.
        /// </summary>
        public static bool Staged(string tempDrive, DateTime startedUtc) =>
            PantherFolders(tempDrive).Where(Directory.Exists)
                .Any(p => new DirectoryInfo(p).EnumerateFiles().Any(f => f.LastWriteTimeUtc >= startedUtc));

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
                using (var searcher = new System.Management.ManagementObjectSearcher("SELECT ProcessId FROM Win32_Process WHERE Name = 'SetupHost.exe'"))
                {
                    foreach (System.Management.ManagementObject process in searcher.Get())
                    {
                        var owner = process.InvokeMethod("GetOwner", null, null);
                        if (owner?["User"] is string user) return (owner["Domain"] is string domain && domain.Length > 0 ? domain + "\\" : "") + user;
                    }
                }
            }
            catch (Exception ex) when (ex is System.Management.ManagementException || ex is System.Runtime.InteropServices.COMException)
            {
            }
            return null;
        }

        /// <summary>Unverified: Setup's own progress value (0–100) under MoSetup\Volatile.</summary>
        private static int? ReadProgress()
        {
            using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var key = hklm.OpenSubKey(@"SYSTEM\Setup\MoSetup\Volatile"))
                return key?.GetValue("SetupProgress") is int value ? value : (int?)null;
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
                return Parsers.ParseCompatData(File.ReadAllText(latest.FullName));
            }
            catch (XmlException ex)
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
