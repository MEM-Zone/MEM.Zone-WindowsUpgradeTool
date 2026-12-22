using System.IO;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Flows
{
    /// <summary>
    /// The operator confirms the upgrade: the rollback files (Windows.old and Setup's files) go and the upgrade becomes final.
    /// After an ISO upgrade the confirm task opens the window for this at every administrator logon until it's done.
    /// </summary>
    internal static class ConfirmFlow
    {
        public static bool RollbackPresent => Directory.Exists(Path.Combine(Paths.SystemDriveRoot, "Windows.old"));

        public static int Run(Options o, Logger log)
        {
            if (!SystemProbe.IsAdmin())
            {
                log.Error("confirm needs an elevated prompt.");
                return ExitCode.Blocked;
            }
            if (!RollbackPresent)
            {
                log.Info("No rollback files on this device: nothing to remove.");
                Tasks.Unregister(Paths.ConfirmTaskName, log);
                return ExitCode.Ok;
            }
            if (!o.Yes && !Ui.Confirm("Does the device work as expected? Removing the rollback files frees the space, " +
                                      "and the device can no longer go back to the previous Windows version."))
            {
                log.Info("Rollback files kept. You'll be asked again at the next administrator logon.");
                return ExitCode.Cancelled;
            }

            if (!RemoveRollback(log))
            {
                log.Error(@"C:\Windows.old is still there; see the log. You'll be asked again at the next administrator logon.");
                return ExitCode.Failed;
            }
            log.Success("Rollback files removed. The upgrade is final.");
            return ExitCode.Ok;
        }

        /// <summary>Removes Windows.old and Setup's rollback files and unregisters the confirm task. True when Windows.old is gone.</summary>
        internal static bool RemoveRollback(Logger log)
        {
            if (!RollbackPresent)
            {
                Tasks.Unregister(Paths.ConfirmTaskName, log);
                return true;
            }
            using (new KeepAwake())
            {
                var r = Proc.Dism("/Online /Remove-OSUninstall", log);
                if (r.ExitCode != 0) log.Warn($"DISM couldn't remove the uninstall option ({r.Hex}); Disk Cleanup removes the files.");
                var result = CleanupFlow.VolumeCache(CleanupRules.RollbackHandlers, log);
                log.Detail($"Disk Cleanup: {result.Status}, {result.Detail}");
                // The cleaners run in the tool may lack something Disk Cleanup has: it gets its own go, with its own window.
                if (RollbackPresent)
                {
                    log.Warn(@"C:\Windows.old is still there after the tool's cleaning; Disk Cleanup itself tries now (its window shows).");
                    var fallback = CleanupFlow.DiskCleanupProgram(CleanupRules.RollbackHandlers, log);
                    log.Detail($"Disk Cleanup (cleanmgr): {fallback.Status}, {fallback.Detail}");
                }
            }
            if (RollbackPresent) return false;
            Tasks.Unregister(Paths.ConfirmTaskName, log);
            return true;
        }
    }
}
