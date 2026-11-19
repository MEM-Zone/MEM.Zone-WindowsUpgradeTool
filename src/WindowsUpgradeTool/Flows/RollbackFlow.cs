using System;
using System.IO;
using System.Xml;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Flows
{
    /// <summary>Called by setuprollback.cmd (as SYSTEM) after Setup rolled back.</summary>
    internal static class RollbackFlow
    {
        public static int Run(Logger log)
        {
            // The keys and the task go first: nothing below may leave them behind.
            Fs.DeleteFileIfExists(Paths.Esu);
            Fs.DeleteDirectoryIfExists(Paths.Packages);
            Tasks.UnregisterFinish(log);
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
            foreach (var setup in WinSetup.SetupFolders(state.TempDrive))
            {
                var panther = Path.Combine(setup, @"Sources\Panther");
                var name = WinSetup.SetupFolderName(setup) == "Setup" ? "Panther" : "Panther on " + setup.Substring(0, 1);
                if (Directory.Exists(panther)) Fs.CopyDirectory(panther, Path.Combine(target, name));
            }
            if (File.Exists(Paths.SetupDiagResults))
            {
                Directory.CreateDirectory(target);
                File.Copy(Paths.SetupDiagResults, Path.Combine(target, "SetupDiagResults.xml"), true);
            }

            var build = SystemProbe.CurrentBuild(out var ubr);
            state.Terminal = true;
            state.LastError = detail;
            state.Note(TimelineEntry.Failed, detail);
            state.Note(TimelineEntry.RolledBack, $"Rolled back to {build}.{ubr}");
            Json.WriteFileAtomic(Paths.State, state);

            // Setup runs this after an operator's go-back too; the previous Windows doesn't know, the results location does.
            // Only a go-back after this upgrade started: an older record is from an earlier attempt.
            var shared = Results.SharedResult(state.ResultShare, state.ComputerName);
            bool wentBack = shared?.Outcome == Results.WentBack
                            && FinishPlanner.ParseUtc(shared.FinishedUtc) >= FinishPlanner.ParseUtc(state.StartedUtc);
            Results.Publish(new UpgradeResult
            {
                ComputerName = state.ComputerName,
                Outcome = wentBack ? Results.WentBack : "RolledBack",
                Detail = wentBack ? "An operator went back to the previous Windows." : detail,
                Lane = state.Lane,
                SourceEdition = state.SourceEdition,
                SourceBuild = $"{state.SourceBuild}.{state.SourceUbr}",
                TargetEdition = state.TargetEdition,
                FinalBuild = $"{build}.{ubr}",
                StartedUtc = state.StartedUtc,
                FinishedUtc = Json.UtcNow(),
                Timeline = state.Timeline,
                Target = Targets.FromStored(state.Target).ToString(),
            }, state.ResultShare, log);
            return ExitCode.Failed;
        }
    }
}
