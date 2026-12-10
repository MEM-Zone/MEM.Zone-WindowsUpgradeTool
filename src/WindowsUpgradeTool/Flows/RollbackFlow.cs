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
            UpgradeFlow.ClearPreflightCache();
            Tasks.UnregisterFinish(log);
            FinishState state;
            try
            {
                state = File.Exists(Paths.State) ? Json.ReadFile<FinishState>(Paths.State) : new FinishState { ComputerName = Environment.MachineName };
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.Serialization.SerializationException)
            {
                log.Warn($"state.json unreadable during rollback ({ex.Message}); recording rollback without it.");
                state = new FinishState { ComputerName = Environment.MachineName };
            }
            var detail = "Setup rolled back.";
            if (File.Exists(Paths.SetupDiagResults))
            {
                try
                {
                    var summary = Parsers.ParseSetupDiag(File.ReadAllText(Paths.SetupDiagResults));
                    if (summary != null) detail = "Setup rolled back: " + summary;
                }
                catch (Exception ex) when (ex is XmlException || ex is IOException || ex is UnauthorizedAccessException)
                {
                    log.Warn("SetupDiag results unreadable: " + ex.Message);
                }
            }

            var target = Path.Combine(Paths.Logs, "Rollback");
            foreach (var setup in WinSetup.SetupFolders(state.TempDrive))
            {
                var panther = Path.Combine(setup, @"Sources\Panther");
                var name = WinSetup.SetupFolderName(setup) == "Setup" ? "Panther" : "Panther on " + setup.Substring(0, 1);
                if (Directory.Exists(panther)) CopyPantherBestEffort(panther, Path.Combine(target, name), log);
            }
            if (File.Exists(Paths.SetupDiagResults))
            {
                try
                {
                    Directory.CreateDirectory(target);
                    File.Copy(Paths.SetupDiagResults, Path.Combine(target, "SetupDiagResults.xml"), true);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    log.Warn("Couldn't copy SetupDiagResults.xml: " + ex.Message);
                }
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
                Blocks = state.Blocks,
            }, state.ResultShare, log);
            return ExitCode.Failed;
        }

        private static void CopyPantherBestEffort(string source, string destination, Logger log)
        {
            var trimmed = source.TrimEnd('\\');
            foreach (var file in LogBundle.FilesUnder(source, null))
            {
                try
                {
                    var dest = Path.Combine(destination, file.Substring(trimmed.Length + 1));
                    Directory.CreateDirectory(Path.GetDirectoryName(dest));
                    using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None))
                        input.CopyTo(output);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    log.Detail($"Not kept: {file} ({ex.Message})");
                }
            }
        }
    }
}
