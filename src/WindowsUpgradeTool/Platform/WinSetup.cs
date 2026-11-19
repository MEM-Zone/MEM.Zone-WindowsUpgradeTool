using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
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
                    while (!p.WaitForExit(5000))
                    {
                        var percent = ReadProgress();
                        if (percent.HasValue) Ui.Progress(scanOnly ? "Scanning" : "Setup", percent.Value);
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

        /// <summary>Setup's logs before the restart: $WINDOWS.~BT on the /TempDrive drive when one was given, and on C:.</summary>
        private static IEnumerable<string> PantherFolders(string tempDrive)
        {
            if (!string.IsNullOrEmpty(tempDrive)) yield return tempDrive + @":\$WINDOWS.~BT\Sources\Panther";
            yield return Path.Combine(Paths.WindowsBt, @"Sources\Panther");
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

        public static void Report(SetupOutcome outcome, string tempDrive, Logger log)
        {
            if (outcome.Success || outcome.CompatPassed) log.Success(outcome.ToString());
            else log.Error(outcome.ToString());
            if (!outcome.ShowCompatBlocks) return;
            var blocks = ReadCompatBlocks(tempDrive, log);
            if (blocks.Count == 0)
                log.Warn("No hard blocks listed; see " + string.Join(" or ", PantherFolders(tempDrive).Select(p => p + @"\CompatData_*.xml")) + ".");
            foreach (var block in blocks) log.Warn("  " + block);
        }
    }
}
