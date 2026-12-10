using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Security.Principal;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Flows
{
    /// <summary>
    /// The repair before Setup: what commonly makes an in-place upgrade fail, fixed where the tool safely can. Rights a policy
    /// took from Administrators (offered to someone at the device), disabled services Setup needs, earlier upgrade attempts'
    /// folders, a full EFI system partition, the WMI repository, the component store, system files and the file system, then
    /// the cleanup's caches. It runs before Setup in every ISO upgrade (unless /SkipRepair) and on its own as 'repair'. A
    /// restart it needs ends the run with 3010; the upgrade runs again after it.
    /// </summary>
    internal static class RepairFlow
    {
        /// <summary>The reason in the restart question, which the window shows on its main card.</summary>
        public const string RestartReason = "finish the repairs before the upgrade";

        /// <summary>
        /// The repair's steps, each its own circle in the window so an hour of work shows where it is. The window also tells
        /// an upgrade stopped for the repair's restart by them. The disk comes first: errors only the next start can fix would
        /// waste the hour of scans after it. The cleanup comes before the scans, which (like Setup) need the room it makes.
        /// </summary>
        public static readonly string[] Steps = { Fixes, DiskStep, CleanStep, StoreStep, FilesStep };
        internal const string Fixes = "Fix settings and leftovers";
        private const string StoreStep = "Check the component store";
        private const string FilesStep = "Check system files";
        private const string DiskStep = "Check the disk";
        private const string CleanStep = "Clean up";

        private static string MarkerPath => Path.Combine(Paths.WorkDir, "repair.json");

        private static string SystemDrive => Paths.SystemDriveRoot.TrimEnd('\\');

        public static int Run(Options o, Logger log)
        {
            if (!SystemProbe.IsAdmin())
            {
                log.Error("repair needs an elevated prompt.");
                return ExitCode.Blocked;
            }
            using (var mutex = UpgradeFlow.TakeLock())
            {
                if (mutex == null)
                {
                    log.Error("Another check, scan, repair or upgrade is running. Wait for it to finish.");
                    return ExitCode.Blocked;
                }
                try { return RunLocked(o, log); }
                finally { mutex.ReleaseMutex(); }
            }
        }

        private static int RunLocked(Options o, Logger log)
        {
            // It removes $WINDOWS.~BT, which an upgrade waiting for its restart still needs.
            try
            {
                if (File.Exists(Paths.State) && !Json.ReadFile<FinishState>(Paths.State).Terminal)
                {
                    log.Error("An upgrade started by this tool isn't finished. Restart the device or let the post-upgrade stage finish first.");
                    return ExitCode.Blocked;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException)
            {
                log.Error("An upgrade started by this tool has an unreadable state.json. Run 'WindowsUpgradeTool unlock' if nothing is running.");
                return ExitCode.Blocked;
            }
            if (System.Diagnostics.Process.GetProcessesByName("SetupHost").Length > 0)
            {
                log.Error("Windows Setup is running. Wait for it to finish or restart the device first.");
                return ExitCode.Blocked;
            }
            log.Plan(new[] { "Check the device" }.Concat(Steps).ToList());
            log.Step("Check the device");
            var device = SystemProbe.Collect(log);
            // The media isn't known here: Setup may still run as this administrator, so missing rights are offered back.
            var restart = Repair(o, device, setupAsSystem: false, log);
            if (restart != null) return AskRestart(o, restart, log);
            log.Success("Repairs and cleanup done: the device is ready for the upgrade.");
            return ExitCode.Ok;
        }

        /// <summary>Why the device must restart before Setup, or null to go on.</summary>
        /// <param name="setupAsSystem">Setup will run as SYSTEM, which rights taken from Administrators don't limit.</param>
        public static string Repair(Options o, DeviceFacts d, bool setupAsSystem, Logger log, bool fixesOnly = false)
        {
            log.Step(Fixes);
            UpgradeFlow.ClearPreflightCache();
            Fs.EnsureSecureDir(Paths.WorkDir);
            var marker = ReadMarker(log);
            var now = DateTime.UtcNow;
            var boot = Native.LastBootUtc();
            if (!fixesOnly)
            {
                marker.CleanupUtc = null;
                if (o.ForceCheck) marker.ScansUtc = null;
                SaveMarker(marker, log);
            }
            bool mayAsk = Health.MayAskRestart(marker, boot, now);

            // A stale device restarts first, before the long work: the restart clears what that work would trip over.
            var stale = d.Uptime is TimeSpan uptime ? Health.RestartReason(d.PendingFileRename, d.VolumeDirty == true, uptime) : null;
            if (stale != null)
            {
                if (o.IgnoreFailedChecks) log.Warn($"Not restarting first, as failed checks are ignored: {stale}.");
                else if (mayAsk) return Asked(marker, boot, stale, log);
                else log.Warn($"Still waiting after the restart the repair asked for: {stale}. Security software often adds file replacements at every start. The upgrade continues, but it might fail.");
            }

            // What this run changed needs its restart every time: it can't recur, since the scans run once a day and the
            // rights are granted once. Only what was there before (pending changes) is held to the once-a-day guard.
            var needed = new List<string>();
            if (setupAsSystem && d.MissingPrivileges?.Count > 0)
                log.Info($"Administrators lack {string.Join(", ", d.MissingPrivileges)}; Setup runs as SYSTEM, which they don't limit.");
            else if (OfferPrivileges(o, d, marker, log)) needed.Add("the rights granted to Administrators take effect at the next sign-in");
            Doing("Turning on services Setup needs");
            EnableServices(d, log);
            Doing("Removing earlier upgrade attempts' files");
            RemoveLeftovers(o.TempDrive, log);
            Doing("Checking the system partition");
            FreeSystemPartition(d, log);
            Doing("Checking WMI");
            RepairWmi(log);
            Doing("Clearing old Windows image mounts");
            CleanupMounts(log);
            if (fixesOnly) return needed.Count == 0 ? null : Asked(marker, boot, string.Join("; ", needed), log);
            bool scansRecent = !o.ForceCheck && Health.ScansRecent(marker, now);
            if (!scansRecent)
            {
                marker.ScansUtc = null;
                SaveMarker(marker, log);
            }
            bool scansOk = true;
            // The circles of scans done in the last day still close, saying why there's nothing to do.
            const string recent = "Checked in the last day; not again.";

            log.Step(DiskStep);
            if (scansRecent) log.Info(recent);
            else
            {
                scansOk = CheckDisk(log, out var diskRestart);
                if (diskRestart != null)
                {
                    needed.Add(diskRestart);
                    return Asked(marker, boot, string.Join("; ", needed), log);
                }
            }

            // Its parts: Disk Cleanup, the update cache, the ConfigMgr cache.
            log.Step(CleanStep, parts: 3);
            bool pending = CleanupFlow.RunSteps(log, storeSteps: false, asSteps: false, out var cleaned);

            // Its parts: the scan, the repair when one is needed, and the component cleanup and its DISM run.
            log.Step(StoreStep, parts: 4);
            if (scansRecent) log.Info(recent);
            else scansOk &= CheckStore(log, needed);
            cleaned &= CleanupFlow.RunStep(CleanupFlow.ComponentCleanupStep, () => CleanupFlow.ComponentCleanup(log, ref pending), log) && !pending;

            log.Step(FilesStep);
            if (scansRecent) log.Info(recent);
            else
            {
                scansOk &= CheckFiles(log);
                if (scansOk) marker.ScansUtc = Json.UtcNow();
                SaveMarker(marker, log);
            }

            if (cleaned && needed.Count == 0 && Health.ScansRecent(marker, DateTime.UtcNow))
            {
                marker.CleanupUtc = Json.UtcNow();
                SaveMarker(marker, log);
            }

            if (needed.Count > 0) return Asked(marker, boot, string.Join("; ", needed), log);
            if (!pending) return null;
            const string why = "component store changes apply at the next start";
            if (o.IgnoreFailedChecks)
            {
                log.Warn($"Not restarting, as failed checks are ignored: {why}.");
                return null;
            }
            if (mayAsk) return Asked(marker, boot, why, log);
            log.Warn($"A restart would help ({why}), but the device restarted for the repair already; going on.");
            return null;
        }

        /// <summary>
        /// Restart, then the upgrade again. A deployment (SYSTEM, or no desktop) gets 3010 and restarts the device itself, so a
        /// signed-in user's session isn't cut without warning.
        /// </summary>
        public static int AskRestart(Options o, string reason, Logger log)
        {
            log.Warn($"Restart before the upgrade: {reason}. Then run the upgrade again.");
            if (o.NoRestart) return ExitCode.RestartRequired;
            try
            {
                if (o.Yes)
                {
                    if (RestartPolicy.OperatorRun(WindowsIdentity.GetCurrent().IsSystem, Environment.UserInteractive)) Tasks.Restart(log, 15, RestartReason);
                }
                else if (Ui.Confirm($"Restart now to {RestartReason}?")) Tasks.Restart(log, 15, RestartReason);
            }
            catch (ToolException ex)
            {
                log.Warn(ex.Message);
            }
            return ExitCode.RestartRequired;
        }

        private static string Asked(RepairMarker marker, DateTime boot, string reason, Logger log)
        {
            marker.RestartAskedUtc = Json.UtcNow();
            marker.RestartAskedBootUtc = FinishPlanner.FormatUtc(boot);
            SaveMarker(marker, log);
            return reason;
        }

        /// <summary>
        /// Rights a policy took from Administrators, granted back only when someone at the device agrees: it changes a
        /// security setting, so /Yes and unattended runs only warn.
        /// </summary>
        private static bool OfferPrivileges(Options o, DeviceFacts d, RepairMarker marker, Logger log)
        {
            if (!(d.MissingPrivileges?.Count > 0)) return false;
            var names = string.Join(", ", d.MissingPrivileges);
            if (marker.PrivilegesGrantedUtc != null)
            {
                log.Warn($"Administrators lack {names} again after the tool granted them on {marker.PrivilegesGrantedUtc}: a policy removes them. " +
                         "Fix it in Group Policy (User Rights Assignment) for this device; Setup can fail with 0x80070522 until then.");
                return false;
            }
            if (o.Yes || !Ui.Interactive)
            {
                log.Warn($"Administrators lack {names}; Setup can fail with 0x80070522. Run the repair at the device to grant them back, or fix the policy that removes them.");
                return false;
            }
            var details = $"Rights: {names}\nTakes effect: after a restart, which follows the repair\n" +
                          "Domain policy: one that assigns these rights removes them again at its next refresh; then fix it in Group Policy";
            if (!Ui.Confirm("Grant Administrators the rights Setup uses that a policy took away?", details))
            {
                log.Warn($"Administrators still lack {names}; Setup can fail with 0x80070522.");
                return false;
            }
            try
            {
                UserRights.Grant(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), d.MissingPrivileges);
            }
            catch (Win32Exception ex)
            {
                log.Warn($"Couldn't grant {names} to Administrators: {ex.Message}");
                return false;
            }
            marker.PrivilegesGrantedUtc = Json.UtcNow();
            SaveMarker(marker, log);
            log.Success($"Granted {names} to Administrators in the local security policy.");
            return true;
        }

        private static void EnableServices(DeviceFacts d, Logger log)
        {
            if (!(d.DisabledServices?.Count > 0)) return;
            // Through the service manager, which applies it at once; a registry write would wait for a restart.
            foreach (var service in Health.RequiredServices.Where(s => d.DisabledServices.Contains(s.Key)))
            {
                var start = service.Value == 2 ? "auto" : "demand";
                var r = Proc.Run(Path.Combine(Paths.System32, "sc.exe"), $"config {service.Key} start= {start}", log);
                if (r.ExitCode == 0)
                    log.Info($"{service.Key} was disabled: set back to {(service.Value == 2 ? "automatic" : "manual")} start. A policy that disables it does so again at its next refresh.");
                else log.Warn($"{service.Key} is disabled and couldn't be turned back on ({r.Hex}): {r.Tail(1)}. Setup may fail without it.");
            }
        }

        /// <summary>Earlier upgrade attempts' folders go, after their Setup logs are kept in Logs\SetupEarlier.</summary>
        private static void RemoveLeftovers(string tempDrive, Logger log)
        {
            var earlier = Path.Combine(Paths.Logs, "SetupEarlier");
            foreach (var dir in HealthProbe.Leftovers(tempDrive))
            {
                if (string.Equals(Path.GetFileName(dir), "$WINDOWS.~BT", StringComparison.OrdinalIgnoreCase))
                {
                    int kept = WinSetup.CopySetupLogs(dir, earlier, DateTime.MinValue, log);
                    if (kept > 0) log.Info($"Kept {kept} Setup log file(s) of the earlier attempt from {dir} in {earlier}.");
                }
                try
                {
                    DeleteTree(new DirectoryInfo(dir));
                    log.Info("Removed " + dir + ", left by an earlier upgrade attempt.");
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    log.Warn($"Couldn't remove {dir} ({ex.Message}); Disk Cleanup's Temporary Setup Files tries next.");
                }
            }
        }

        /// <summary>
        /// A folder and what's in it. Links inside are removed, never followed: an applied image's junctions point at this
        /// Windows's own folders (C:\Users).
        /// </summary>
        private static void DeleteTree(DirectoryInfo dir)
        {
            foreach (var entry in dir.EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    entry.Delete();
                    continue;
                }
                entry.Attributes = FileAttributes.Normal;
                if (entry is DirectoryInfo sub) DeleteTree(sub);
                else entry.Delete();
            }
            dir.Attributes = FileAttributes.Directory;
            dir.Delete();
        }

        /// <summary>
        /// A nearly full EFI system partition: the boot manager's fonts go, as Microsoft advises for 0x800F0922. An MBR System
        /// Reserved partition is only reported: freeing it means moving or shrinking partitions.
        /// </summary>
        private static void FreeSystemPartition(DeviceFacts d, Logger log)
        {
            if (!(d.SystemPartitionFreeBytes < Health.SystemPartitionMinFreeBytes)) return;
            if (d.SystemPartitionEfi != true)
            {
                log.Warn("The System Reserved partition is nearly full; Setup can fail to update it (0x800F0922). Free space on it by Microsoft's steps; the tool doesn't change it.");
                return;
            }
            var used = new HashSet<char>(DriveInfo.GetDrives().Select(v => char.ToUpperInvariant(v.Name[0])));
            var letter = "ZYXWVUTSRQPONMLKJIHGFED".FirstOrDefault(c => !used.Contains(c));
            if (letter == default(char))
            {
                log.Warn("The EFI system partition is nearly full, and no drive letter is free to open it.");
                return;
            }
            var mountvol = Path.Combine(Paths.System32, "mountvol.exe");
            var mount = Proc.Run(mountvol, $"{letter}: /s", log);
            if (mount.ExitCode != 0)
            {
                log.Warn($"Couldn't open the EFI system partition ({mount.Hex}): {mount.Tail(2)}");
                return;
            }
            try
            {
                var fonts = new DirectoryInfo($@"{letter}:\EFI\Microsoft\Boot\Fonts");
                var files = fonts.Exists ? fonts.GetFiles() : new FileInfo[0];
                long freed = files.Sum(f => f.Length);
                foreach (var file in files)
                {
                    file.Attributes = FileAttributes.Normal;
                    file.Delete();
                }
                log.Info(files.Length > 0
                    ? $"Removed the boot manager's {files.Length} font file(s) from the EFI system partition ({freed / 1024} KB), as Microsoft advises for 0x800F0922."
                    : "The EFI system partition is nearly full and has no boot manager fonts to remove; free space on it by hand.");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                log.Warn($"Couldn't free space on the EFI system partition: {ex.Message}");
            }
            finally
            {
                Proc.Run(mountvol, $"{letter}: /d", log);
            }
        }

        /// <summary>
        /// What WIM images mounted by an earlier Setup or DISM run that ended badly left behind: Setup mounts SafeOS\winre.wim
        /// late in its run, where a reported 0x80070522 failure happened. Healthy mounts stay.
        /// </summary>
        private static void CleanupMounts(Logger log)
        {
            foreach (var operation in new[] { "/Cleanup-Mountpoints", "/Cleanup-Wim" })
            {
                var r = Proc.Dism(operation, log);
                if (r.ExitCode != 0) log.Warn($"DISM {operation} returned {r.Hex}: {r.Tail(2)}");
            }
            log.Info("Leftovers of WIM images mounted by earlier runs cleaned up.");
        }

        /// <summary>Unverified: winmgmt exits 0 when the repository is consistent and otherwise not. Salvage keeps what it can; it never resets.</summary>
        private static void RepairWmi(Logger log)
        {
            var winmgmt = Path.Combine(Paths.System32, @"wbem\winmgmt.exe");
            var check = Proc.Run(winmgmt, "/verifyrepository", log);
            if (check.ExitCode == 0)
            {
                log.Info("WMI repository: consistent.");
                return;
            }
            log.Warn($"WMI repository check returned {check.Hex}: salvaging it, which rebuilds an inconsistent repository with what it can keep.");
            Proc.Run(winmgmt, "/salvagerepository", log);
            var again = Proc.Run(winmgmt, "/verifyrepository", log);
            if (again.ExitCode == 0) log.Success("WMI repository: consistent after salvaging.");
            else log.Warn($"WMI repository check still returns {again.Hex}; Setup may fail on WMI.");
        }

        /// <summary>DISM's component store scan and repair, System File Checker, and an online file system scan of the system drive.</summary>
        /// <summary>What the current step is doing, under its circle in the window (and nothing in the console).</summary>
        private static void Doing(string what) => Ui.Progress(what, null);

        /// <summary>Whether the component store is healthy or was repaired.</summary>
        private static bool CheckStore(Logger log, List<string> restart)
        {
            log.Info("Scanning the component store (DISM /ScanHealth, 5–20 minutes)…");
            var scan = Proc.Dism("/Online /Cleanup-Image /ScanHealth", log);
            var store = Health.ParseScanHealth(scan.Output);
            bool storeOk = scan.ExitCode == 0 && store == ComponentStore.Healthy;
            if (storeOk) log.Success("Component store: no corruption.");
            else if (store == ComponentStore.NotRepairable)
                log.Warn("Component store: DISM says it can't be repaired. The upgrade replaces it, but Setup can fail on it; see the DISM log.");
            else
            {
                var problem = CleanupFlow.RepairSourceProblem(log);
                var found = store == ComponentStore.Repairable ? "corruption found" : $"the scan's result is unclear ({scan.Hex})";
                if (problem != null) log.Warn($"Component store: {found}, but repairing needs Windows Update: {problem}.");
                else
                {
                    log.Info($"Component store: {found}; repairing it (DISM /RestoreHealth)…");
                    var fix = Proc.Dism("/Online /Cleanup-Image /RestoreHealth", log);
                    if (fix.ExitCode == 3010) restart.Add("the component store repair finishes at the next start");
                    storeOk = fix.ExitCode == 0 || fix.ExitCode == 3010;
                    if (storeOk) log.Success("Component store repaired.");
                    else log.Warn($"Component store repair failed ({fix.Hex}): {fix.Tail(2)}");
                }
            }

            return storeOk;
        }

        /// <summary>Whether sfc finished cleanly.</summary>
        private static bool CheckFiles(Logger log)
        {
            // Unverified: sfc's exit codes. Its findings are in CBS.log whatever it returns.
            log.Info("Checking system files (sfc /scannow, 10–20 minutes)…");
            var sfc = Proc.Run(Path.Combine(Paths.System32, "sfc.exe"), "/scannow", log, killable: false,
                progressLabel: "Comparing Windows' files with their originals", progress: DismProgress.LastPercent);
            log.Info($"System File Checker finished ({sfc.Hex}); its findings are in %WinDir%\\Logs\\CBS\\CBS.log.");
            return sfc.ExitCode == 0;
        }

        /// <summary>Whether the file system has no errors left; <paramref name="restartReason"/> when the next start fixes them.</summary>
        private static bool CheckDisk(Logger log, out string restartReason)
        {
            restartReason = null;
            // chkdsk's exit codes: 0 no errors, 1 errors fixed, 2 cleanup done, 3 errors left or the disk couldn't be checked.
            log.Info($"Checking the file system on {SystemDrive} (chkdsk /scan)…");
            var chk = Proc.Run(Path.Combine(Paths.System32, "chkdsk.exe"), $"{SystemDrive} /scan", log, killable: false,
                progressLabel: $"Checking the file system on {SystemDrive} while Windows runs", progress: DismProgress.LastPercent);
            if (chk.ExitCode >= 0 && chk.ExitCode <= 2) log.Success($"File system on {SystemDrive}: no errors left.");
            else if (chk.ExitCode == 3)
            {
                // A volume marked dirty is checked and fixed by Windows at the next start, with no question to answer.
                var dirty = Proc.Run(Path.Combine(Paths.System32, "fsutil.exe"), $"dirty set {SystemDrive}", log);
                if (dirty.ExitCode == 0)
                {
                    log.Warn($"chkdsk found problems on {SystemDrive} it can't fix while Windows runs: Windows fixes them at the next start.");
                    restartReason = $"Windows fixes the file system errors on {SystemDrive} at the next start";
                }
                else log.Warn($"chkdsk found problems on {SystemDrive}, and the check at the next start couldn't be scheduled ({dirty.Hex}).");
            }
            else log.Warn($"chkdsk ended with code {chk.ExitCode}, which it doesn't document; couldn't tell whether {SystemDrive} has errors. It said: {chk.Tail(2)}");
            return chk.ExitCode >= 0 && chk.ExitCode <= 2;
        }

        internal static bool RecentlyCompleted(Logger log) => Health.RepairRecent(ReadMarker(log), DateTime.UtcNow);

        private static RepairMarker ReadMarker(Logger log)
        {
            if (!File.Exists(MarkerPath)) return new RepairMarker();
            try
            {
                return Json.ReadFile<RepairMarker>(MarkerPath);
            }
            catch (Exception ex) when (ex is SerializationException || ex is IOException)
            {
                log.Detail($"{MarkerPath} unreadable ({ex.Message}); starting afresh.");
                return new RepairMarker();
            }
        }

        private static void SaveMarker(RepairMarker marker, Logger log)
        {
            try
            {
                Json.WriteFile(MarkerPath, marker);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                log.Detail($"{MarkerPath} not written: {ex.Message}");
            }
        }
    }
}
