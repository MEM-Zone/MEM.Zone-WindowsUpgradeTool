using System;
using System.IO;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Flows
{
    /// <summary>
    /// Undoes the upgrade within the rollback window (DISM /Initiate-OSUninstall). Distinct from 'rollback', the hook Setup
    /// calls after it rolled back by itself. Only runs from a click in the window or with /Yes.
    /// </summary>
    internal static class GoBackFlow
    {
        public static int Run(Options o, Logger log)
        {
            if (!SystemProbe.IsAdmin())
            {
                log.Error("go-back needs an elevated prompt.");
                return ExitCode.Blocked;
            }
            if (!ConfirmFlow.RollbackPresent)
            {
                log.Error(@"No previous Windows to go back to: C:\Windows.old is gone or the rollback window has passed.");
                return ExitCode.Blocked;
            }
            if (!o.Yes)
            {
                if (!Ui.Interactive)
                {
                    log.Error("Unattended run: pass /Yes to go back.");
                    return ExitCode.Usage;
                }
                if (!Ui.Confirm("Go back to the previous Windows? Apps and settings changed since the upgrade are lost, and the device restarts."))
                {
                    log.Info("Cancelled.");
                    return ExitCode.Cancelled;
                }
            }

            // Start it without restarting first: if DISM refuses (e.g. the uninstall window has passed), nothing has changed.
            // With /NoRestart, DISM returns 0 or 3010 (ERROR_SUCCESS_REBOOT_REQUIRED) when the uninstall is queued.
            var r = Proc.Dism("/Online /Initiate-OSUninstall /NoRestart", log);
            if (r.ExitCode != 0 && r.ExitCode != ExitCode.RestartRequired)
            {
                log.Error($"DISM couldn't start going back ({r.Hex}): {r.Tail()}");
                return ExitCode.Failed;
            }

            // The previous Windows returns with its own records, so the copy in the results folder is the one that lasts.
            UpgradeFlow.ClearPreflightCache();
            FinishState state = null;
            try
            {
                if (File.Exists(Paths.State)) state = Json.ReadFile<FinishState>(Paths.State);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.Serialization.SerializationException)
            {
                log.Warn($"state.json unreadable during go-back ({ex.Message}).");
            }
            state?.Note(TimelineEntry.RolledBack, "An operator went back to the previous Windows");
            var build = SystemProbe.CurrentBuild(out var ubr);
            Results.Publish(new UpgradeResult
            {
                ComputerName = Environment.MachineName,
                Outcome = Results.WentBack,
                Detail = "An operator went back to the previous Windows.",
                Lane = state?.Lane,
                SourceEdition = state?.SourceEdition,
                SourceBuild = state == null ? null : $"{state.SourceBuild}.{state.SourceUbr}",
                TargetEdition = state?.TargetEdition,
                FinalBuild = $"{build}.{ubr}",
                StartedUtc = state?.StartedUtc,
                FinishedUtc = Json.UtcNow(),
                Timeline = state?.Timeline ?? new System.Collections.Generic.List<TimelineEntry>(),
                Target = Targets.FromStored(state?.Target).ToString(),
            }, state?.ResultShare ?? Results.StartFolder(), log);
            Tasks.UnregisterFinish(log);
            Tasks.Unregister(Paths.ConfirmTaskName, log);
            try
            {
                Tasks.Restart(log, 15, "go back to the previous Windows");
            }
            catch (ToolException ex)
            {
                log.Warn(ex.Message);
            }
            log.Success("Going back to the previous Windows; the device restarts.");
            return ExitCode.RestartRequired;
        }
    }
}
