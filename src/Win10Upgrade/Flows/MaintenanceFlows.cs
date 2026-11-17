using System;
using System.IO;
using System.ServiceProcess;
using System.Xml;
using Win10Upgrade.Core;
using Win10Upgrade.Platform;

namespace Win10Upgrade.Flows
{
    /// <summary>Called by setuprollback.cmd (as SYSTEM) after Setup rolled back.</summary>
    internal static class RollbackFlow
    {
        public static int Run(Logger log)
        {
            var state = File.Exists(Paths.State) ? Json.ReadFile<FinishState>(Paths.State) : new FinishState { ComputerName = Environment.MachineName };
            var detail = "Setup rolled back.";
            if (File.Exists(Paths.SetupDiagResults))
            {
                try
                {
                    var summary = Parsers.ParseSetupDiag(File.ReadAllText(Paths.SetupDiagResults));
                    if (summary != null) detail = "Setup rolled back: " + summary;
                }
                catch (XmlException ex)
                {
                    log.Warn("SetupDiag results unreadable: " + ex.Message);
                }
            }

            var target = Path.Combine(Paths.Logs, "Rollback");
            var panther = Path.Combine(Paths.WindowsBt, @"Sources\Panther");
            if (Directory.Exists(panther)) Fs.CopyDirectory(panther, Path.Combine(target, "Panther"));
            if (File.Exists(Paths.SetupDiagResults))
            {
                Directory.CreateDirectory(target);
                File.Copy(Paths.SetupDiagResults, Path.Combine(target, "SetupDiagResults.xml"), true);
            }

            Fs.DeleteFileIfExists(Paths.Esu);
            Fs.DeleteDirectoryIfExists(Paths.Packages);
            Tasks.UnregisterFinish(log);
            state.Terminal = true;
            state.LastError = detail;
            Json.WriteFile(Paths.State, state);

            var build = SystemProbe.CurrentBuild(out var ubr);
            Results.Publish(new UpgradeResult
            {
                ComputerName = state.ComputerName,
                Outcome = "RolledBack",
                Detail = detail,
                Lane = state.Lane,
                SourceEdition = state.SourceEdition,
                SourceBuild = $"{state.SourceBuild}.{state.SourceUbr}",
                TargetEdition = state.TargetEdition,
                FinalBuild = $"{build}.{ubr}",
                StartedUtc = state.StartedUtc,
                FinishedUtc = Json.UtcNow(),
            }, state.ResultShare, log);
            return ExitCode.Failed;
        }
    }

    /// <summary>Frees space on C: before an upgrade.</summary>
    internal static class CleanupFlow
    {
        public static int Run(Logger log)
        {
            if (!SystemProbe.IsAdmin())
            {
                log.Error("cleanup needs an elevated prompt.");
                return ExitCode.Blocked;
            }
            var drive = new DriveInfo(Paths.SystemDriveRoot);
            long before = drive.AvailableFreeSpace;

            log.Info("Cleaning up the component store (can take a while)…");
            using (new KeepAwake())
            {
                var r = Proc.Dism("/Online /Cleanup-Image /StartComponentCleanup", log);
                if (r.ExitCode != 0) log.Warn($"Component cleanup returned {r.Hex}.");
            }

            log.Info("Clearing the Windows Update download cache…");
            using (var wu = new ServiceController("wuauserv"))
            {
                bool wasRunning = wu.Status == ServiceControllerStatus.Running;
                if (wasRunning)
                {
                    wu.Stop();
                    wu.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromMinutes(2));
                }
                EmptyDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"SoftwareDistribution\Download"), log);
                if (wasRunning) wu.Start();
            }

            log.Info("Clearing Windows\\Temp…");
            EmptyDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp"), log);

            drive = new DriveInfo(Paths.SystemDriveRoot);
            log.Success($"Freed {Text.Gb(Math.Max(0, drive.AvailableFreeSpace - before))}; C: now has {Text.Gb(drive.AvailableFreeSpace)} free.");
            return ExitCode.Ok;
        }

        /// <summary>Best effort: files in use are skipped.</summary>
        private static void EmptyDirectory(string path, Logger log)
        {
            if (!Directory.Exists(path)) return;
            int skipped = 0;
            foreach (var file in Directory.GetFiles(path, "*", SearchOption.AllDirectories))
            {
                try { File.Delete(file); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { skipped++; }
            }
            foreach (var dir in Directory.GetDirectories(path))
            {
                try { Directory.Delete(dir, true); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { skipped++; }
            }
            if (skipped > 0) log.Detail($"{path}: {skipped} items in use were skipped.");
        }
    }
}
