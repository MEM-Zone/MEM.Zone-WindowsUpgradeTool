using System;
using System.IO;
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
            var build = SystemProbe.CurrentBuild(out var ubr);
            state.Terminal = true;
            state.LastError = detail;
            state.Note(TimelineEntry.Failed, detail);
            state.Note(TimelineEntry.RolledBack, $"Rolled back to {build}.{ubr}");
            Json.WriteFile(Paths.State, state);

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
                Timeline = state.Timeline,
                Target = Targets.FromStored(state.Target).ToString(),
            }, state.ResultShare, log);
            return ExitCode.Failed;
        }
    }
}
