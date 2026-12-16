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
    /// the cleanup's caches. It runs before Setup in every ISO upgrade (unless /SkipRepair), on its own as 'repair', and
    /// before the ISO is open when the device keeps Windows from mounting it. The checks run its quick part by themselves
    /// when they find something for it. A restart it needs ends the run with 3010; the run goes on after it (Resume).
    /// Everything found is recorded with its cause, what was tried and how it ended (RepairLog).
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

        /// <summary>The checks' own repairs: a minute, not an hour.</summary>
        internal const string QuickStep = "Repair what the check found";

        /// <summary>This run ended because its repairs need a restart, and whether it goes on by itself after it.</summary>
        internal static bool RestartAsked { get; private set; }
        internal static bool Resumes { get; private set; }

        internal static void NewRun() => RestartAsked = Resumes = false;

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
                NewRun();
                if (!o.Resumed) Resume.Clear(log);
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
            var repairs = Records(o, log);
            var restart = Repair(o, device, setupAsSystem: false, repairs, log);
            if (restart != null) return AskRestart(o, restart, null, null, repairs, log);
            if (repairs.Records.Any(r => r.Outcome == RepairOutcome.NotFixed)) log.Warn("The repair ran, but not everything could be repaired; see the lines above.");
            else log.Success("Repairs and cleanup done: the device is ready for the upgrade.");
            return ExitCode.Ok;
        }

        /// <summary>What this run repairs. One that goes on after a restart takes up what it did before it.</summary>
        internal static RepairLog Records(Options o, Logger log) => new RepairLog(o.Resumed ? ReadMarker(log).Records : null);

        /// <summary>
        /// What a check repairs as soon as it finds it: WMI that doesn't answer and disabled services Setup needs. True when
        /// it did something, so the device has to be read again; a device without these problems isn't touched.
        /// </summary>
        internal static bool Quick(DeviceFacts d, RepairLog repairs, Logger log)
        {
            if (!(d.DisabledServices?.Count > 0) && !(d.WmiFaults?.Count > 0)) return false;
            log.Step(QuickStep);
            EnableServices(d, repairs, log);
            RepairWmi(d, repairs, log);
            return true;
        }

        /// <summary>The whole repair because the ISO can't be mounted, at most once a day (RepairRules.RepairForMedia).</summary>
        internal static string RepairForMedia(Options o, DeviceFacts d, RepairLog repairs, Logger log)
        {
            var restart = Repair(o, d, setupAsSystem: true, repairs, log);
            // After a restart halfway, the run that goes on does the rest.
            if (restart == null || repairs.Ran) Stamp(m => m.MediaRepairUtc = Json.UtcNow(), log);
            return restart;
        }

        /// <summary>Free Up Space did all of the repair's cleanup: it isn't done again for a day.</summary>
        internal static void CleanedUp(Logger log) => Stamp(m => m.CleanupUtc = Json.UtcNow(), log);

        /// <summary>The ISO mounts now: the upgrade doesn't run the same repair again.</summary>
        internal static void MediaFixed(Logger log) => Stamp(m => m.MediaFixedUtc = Json.UtcNow(), log);

        internal static bool WorthRepairing(PreflightReport report, MediaFacts media, DeviceFacts d, Logger log) =>
            RepairRules.RepairForMedia(report, media, d, ReadMarker(log), DateTime.UtcNow);

        /// <summary>Why to restart, noted so that the same cause asks once a day at most; null when it already did.</summary>
        internal static string RestartFor(string reason, Logger log)
        {
            var marker = ReadMarker(log);
            var boot = Native.LastBootUtc();
            return Health.MayAskRestart(marker, boot, DateTime.UtcNow) ? Asked(marker, boot, reason, log) : null;
        }

        private static void Stamp(Action<RepairMarker> set, Logger log)
        {
            var marker = ReadMarker(log);
            set(marker);
            SaveMarker(marker, log);
        }

        /// <summary>The log's account of the repairs: each cause, what was tried against it, and how it ended.</summary>
        internal static void Report(RepairLog repairs, Logger log)
        {
            foreach (var record in repairs.News())
            {
                var lines = record.Lines();
                // The window shows the last warning as what's wrong: the cause, not the last thing tried.
                if (record.Outcome == RepairOutcome.NotFixed) log.Warn(lines[0]);
                else log.Info(lines[0]);
                foreach (var line in lines.Skip(1)) log.Info(line);
            }
        }

        /// <summary>Why the device must restart before Setup, or null to go on.</summary>
        /// <param name="setupAsSystem">Setup will run as SYSTEM, which rights taken from Administrators don't limit.</param>
        public static string Repair(Options o, DeviceFacts d, bool setupAsSystem, RepairLog repairs, Logger log, bool fixesOnly = false)
        {
            try { return RunSteps(o, d, setupAsSystem, repairs, log, fixesOnly); }
            // Also when it's cancelled or fails halfway: what was done by then is said.
            finally { Report(repairs, log); }
        }

        private static string RunSteps(Options o, DeviceFacts d, bool setupAsSystem, RepairLog repairs, Logger log, bool fixesOnly)
        {
            log.Step(Fixes);
            UpgradeFlow.ClearPreflightCache();
            Fs.EnsureSecureDir(Paths.WorkDir);
            var marker = ReadMarker(log);
            var now = DateTime.UtcNow;
            var boot = Native.LastBootUtc();
            if (!fixesOnly && o.ForceCheck)
            {
                marker.CleanupUtc = marker.ScansUtc = null;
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
            EnableServices(d, repairs, log);
            Doing("Removing earlier upgrade attempts' files");
            RemoveLeftovers(o.TempDrive, repairs, log);
            Doing("Checking the system partition");
            FreeSystemPartition(d, repairs, log);
            Doing("Checking WMI");
            RepairWmi(d, repairs, log);
            Doing("Clearing old Windows image mounts");
            CleanupMounts(repairs, log);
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
                scansOk = CheckDisk(repairs, log, out var diskRestart);
                if (diskRestart != null)
                {
                    needed.Add(diskRestart);
                    return Asked(marker, boot, string.Join("; ", needed), log);
                }
            }

            // Its parts: Disk Cleanup, the update cache, the ConfigMgr cache.
            log.Step(CleanStep, parts: 3);
            bool cleanRecent = Health.Recent(marker.CleanupUtc, now), pending = false, cleaned = false;
            if (cleanRecent) log.Info("Cleaned up in the last day; not again.");
            else pending = CleanupFlow.RunSteps(log, storeSteps: false, asSteps: false, out cleaned);

            // Its parts: the scan, the repair when one is needed, and the component cleanup and its DISM run.
            log.Step(StoreStep, parts: 4);
            if (scansRecent) log.Info(recent);
            else scansOk &= CheckStore(repairs, log, needed);
            if (!cleanRecent)
            {
                cleaned &= CleanupFlow.RunStep(CleanupFlow.ComponentCleanupStep, () => CleanupFlow.ComponentCleanup(log, ref pending), log) && !pending;
                if (cleaned) marker.CleanupUtc = Json.UtcNow();
                SaveMarker(marker, log);
            }

            log.Step(FilesStep);
            if (scansRecent) log.Info(recent);
            else
            {
                scansOk &= CheckFiles(repairs, log);
                if (scansOk) marker.ScansUtc = Json.UtcNow();
                SaveMarker(marker, log);
                // The scans may have put back the files it needs.
                if (d.WmiFaults?.Count > 0) d.WmiFaults = WmiHealth.Repair(d.WmiFaults, repairs, log);
            }

            repairs.Ran = true;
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
        /// Restart, then on from here (Resume). A deployment (SYSTEM, or no desktop) gets 3010, restarts the device and runs
        /// the tool again itself, so a signed-in user's session isn't cut without warning.
        /// </summary>
        /// <param name="resultRoot">Where the run reports, for the part after the restart.</param>
        /// <param name="restartPolicy">The ISO's policy for restarts nobody confirms.</param>
        public static int AskRestart(Options o, string reason, string resultRoot, string restartPolicy, RepairLog repairs, Logger log)
        {
            RestartAsked = true;
            Stamp(m => m.Records = repairs.Records, log);
            Resumes = Resume.Save(o, reason, resultRoot, restartPolicy, log);
            log.Warn($"Restart needed: {reason}. " + (Resumes ? "It goes on from here after the restart." : $"Then run the {o.Command.ToString().ToLowerInvariant()} again."));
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

        private static void EnableServices(DeviceFacts d, RepairLog repairs, Logger log)
        {
            if (!(d.DisabledServices?.Count > 0)) return;
            var record = repairs.Found("Services Windows Setup needs are disabled: " + string.Join(", ", d.DisabledServices));
            // Through the service manager, which applies it at once; a registry write would wait for a restart.
            foreach (var service in Health.RequiredServices.Where(s => d.DisabledServices.Contains(s.Key)))
            {
                var start = service.Value == 2 ? "auto" : "demand";
                var r = Proc.Run(Path.Combine(Paths.System32, "sc.exe"), $"config {service.Key} start= {start}", log);
                record.Tried($"set {service.Key} back to {(service.Value == 2 ? "automatic" : "manual")} start", r.ExitCode == 0,
                    r.ExitCode == 0 ? "a policy that disables it does so again at its next refresh" : $"{r.Hex}: {r.Tail(1)}");
            }
            record.End(record.Attempts.All(a => a.Worked));
        }

        /// <summary>Earlier upgrade attempts' folders go, after their Setup logs are kept in Logs\SetupEarlier.</summary>
        private static void RemoveLeftovers(string tempDrive, RepairLog repairs, Logger log)
        {
            var earlier = Path.Combine(Paths.Logs, "SetupEarlier");
            foreach (var dir in HealthProbe.Leftovers(tempDrive))
            {
                var record = repairs.Found("Files of an earlier upgrade attempt in " + dir);
                if (string.Equals(Path.GetFileName(dir), "$WINDOWS.~BT", StringComparison.OrdinalIgnoreCase))
                {
                    int kept = WinSetup.CopySetupLogs(dir, earlier, DateTime.MinValue, log);
                    if (kept > 0) record.Tried($"keep its {kept} Setup log file(s) in {earlier}", true);
                }
                try
                {
                    DeleteTree(new DirectoryInfo(dir));
                    record.End(record.Tried("remove the folder", true));
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    record.End(record.Tried("remove the folder", false, ex.Message + "; Disk Cleanup's Temporary Setup Files tries next"));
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
        private static void FreeSystemPartition(DeviceFacts d, RepairLog repairs, Logger log)
        {
            if (!(d.SystemPartitionFreeBytes < Health.SystemPartitionMinFreeBytes)) return;
            if (d.SystemPartitionEfi != true)
            {
                log.Warn("The System Reserved partition is nearly full; Setup can fail to update it (0x800F0922). Free space on it by Microsoft's steps; the tool doesn't change it.");
                return;
            }
            var record = repairs.Found($"The EFI system partition has {d.SystemPartitionFreeBytes / 1024 / 1024} MB free; Setup can fail to update it (0x800F0922)");
            var used = new HashSet<char>(DriveInfo.GetDrives().Select(v => char.ToUpperInvariant(v.Name[0])));
            var letter = "ZYXWVUTSRQPONMLKJIHGFED".FirstOrDefault(c => !used.Contains(c));
            if (letter == default(char))
            {
                record.End(record.Tried("open the partition", false, "no drive letter is free"));
                return;
            }
            var mountvol = Path.Combine(Paths.System32, "mountvol.exe");
            var mount = Proc.Run(mountvol, $"{letter}: /s", log);
            if (mount.ExitCode != 0)
            {
                record.End(record.Tried("open the partition", false, $"{mount.Hex}: {mount.Tail(2)}"));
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
                record.End(record.Tried("remove the boot manager's fonts, as Microsoft advises", files.Length > 0,
                    files.Length > 0 ? $"{files.Length} file(s), {freed / 1024} KB" : "there are none; free space on the partition by hand"));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                record.End(record.Tried("remove the boot manager's fonts, as Microsoft advises", false, ex.Message));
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
        private static void CleanupMounts(RepairLog repairs, Logger log)
        {
            foreach (var operation in new[] { "/Cleanup-Mountpoints", "/Cleanup-Wim" })
            {
                var r = Proc.Dism(operation, log);
                if (r.ExitCode == 0) continue;
                var record = repairs.Found("Windows images mounted by an earlier run may be left over");
                record.End(record.Tried("DISM " + operation, false, $"{r.Hex}: {r.Tail(2)}"));
            }
        }

        /// <summary>Unverified: winmgmt exits 0 when the repository is consistent and otherwise not. Salvage keeps what it can; it never resets.</summary>
        private static void RepairWmi(DeviceFacts d, RepairLog repairs, Logger log)
        {
            var winmgmt = Path.Combine(Paths.System32, @"wbem\winmgmt.exe");
            var check = Proc.Run(winmgmt, "/verifyrepository", log);
            if (check.ExitCode == 0) log.Info("WMI repository: consistent.");
            else
            {
                var record = repairs.Found($"The WMI repository is inconsistent (winmgmt /verifyrepository: {check.Hex}, {check.Tail(1)})");
                var salvage = Proc.Run(winmgmt, "/salvagerepository", log);
                record.Tried("winmgmt /salvagerepository", salvage.ExitCode == 0, $"{salvage.Hex}: {salvage.Tail(1)}");
                var again = Proc.Run(winmgmt, "/verifyrepository", log);
                record.End(record.Tried("check it again", again.ExitCode == 0, again.ExitCode == 0 ? null : $"{again.Hex}: {again.Tail(1)}"));
            }
            // A consistent repository can still lack what a part of WMI needs. What this run couldn't repair already waits for
            // the system file scans.
            var faults = d.WmiFaults?.Where(f => !repairs.FailedNow(f.ToString())).ToList();
            if (!(faults?.Count > 0)) return;
            var known = d.WmiFaults.Except(faults).ToList();
            d.WmiFaults = known.Concat(WmiHealth.Repair(faults, repairs, log)).ToList();
        }

        /// <summary>What the current step is doing, under its circle in the window (and nothing in the console).</summary>
        private static void Doing(string what) => Ui.Progress(what, null);

        /// <summary>Whether the component store is healthy or was repaired.</summary>
        private static bool CheckStore(RepairLog repairs, Logger log, List<string> restart)
        {
            log.Info("Scanning the component store (DISM /ScanHealth, 5–20 minutes)…");
            var scan = Proc.Dism("/Online /Cleanup-Image /ScanHealth", log);
            var store = Health.ParseScanHealth(scan.Output);
            bool storeOk = scan.ExitCode == 0 && store == ComponentStore.Healthy;
            if (storeOk)
            {
                log.Success("Component store: no corruption.");
                return true;
            }
            const string restore = "DISM /RestoreHealth";
            var record = repairs.Found(store == ComponentStore.Healthy || store == ComponentStore.Unknown
                ? $"The component store scan's result is unclear (DISM /ScanHealth: {scan.Hex}, {scan.Tail(1)})" : "The component store is corrupt (DISM /ScanHealth)");
            if (store == ComponentStore.NotRepairable)
            {
                record.End(record.Tried(restore, false, "not started: DISM says the store can't be repaired. The upgrade replaces it, but Setup can fail on it; see the DISM log"));
                return false;
            }
            if (CleanupFlow.RepairSourceProblem(log) is string problem)
            {
                record.End(record.Tried(restore, false, $"not started: it needs Windows Update, and {problem}"));
                return false;
            }
            log.Info("Repairing the component store (DISM /RestoreHealth)…");
            var fix = Proc.Dism("/Online /Cleanup-Image /RestoreHealth", log);
            storeOk = record.Tried(restore, fix.ExitCode == 0 || fix.ExitCode == 3010, fix.ExitCode == 0 ? null : $"{fix.Hex}: {fix.Tail(2)}");
            record.End(storeOk);
            if (fix.ExitCode != 3010 || record.Restarted) return storeOk;
            record.Outcome = RepairOutcome.AfterRestart;
            restart.Add("the component store repair finishes at the next start");
            return true;
        }

        /// <summary>Whether sfc finished cleanly.</summary>
        private static bool CheckFiles(RepairLog repairs, Logger log)
        {
            // Unverified: sfc's exit codes. Its findings are in CBS.log whatever it returns.
            log.Info("Checking system files (sfc /scannow, 10–20 minutes)…");
            var sfc = Proc.Run(Path.Combine(Paths.System32, "sfc.exe"), "/scannow", log, killable: false,
                progressLabel: "Comparing Windows' files with their originals", progress: DismProgress.LastPercent);
            log.Info($"System File Checker finished ({sfc.Hex}); its findings are in %WinDir%\\Logs\\CBS\\CBS.log.");
            if (sfc.ExitCode == 0) return true;
            var record = repairs.Found("System File Checker didn't finish cleanly");
            record.End(record.Tried("sfc /scannow", false, $"{sfc.Hex}: {sfc.Tail(2)}"));
            return false;
        }

        /// <summary>Whether the file system has no errors left; <paramref name="restartReason"/> when the next start fixes them.</summary>
        private static bool CheckDisk(RepairLog repairs, Logger log, out string restartReason)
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
                var record = repairs.Found($"The file system on {SystemDrive} has errors (chkdsk /scan)");
                record.Tried("chkdsk /scan while Windows runs", false, $"{chk.ExitCode}: {chk.Tail(2)}");
                var dirty = Proc.Run(Path.Combine(Paths.System32, "fsutil.exe"), $"dirty set {SystemDrive}", log);
                record.End(record.Tried("schedule a check at the next start", dirty.ExitCode == 0, dirty.ExitCode == 0 ? null : $"{dirty.Hex}: {dirty.Tail(1)}"));
                // Errors that are back after the restart that was to fix them: another one wouldn't, so the repair goes on.
                if (dirty.ExitCode == 0 && record.Restarted) record.End(false);
                else if (dirty.ExitCode == 0)
                {
                    record.Outcome = RepairOutcome.AfterRestart;
                    restartReason = $"Windows fixes the file system errors on {SystemDrive} at the next start";
                }
            }
            else
            {
                var record = repairs.Found($"The file system on {SystemDrive} couldn't be checked");
                record.End(record.Tried("chkdsk /scan", false, $"it ended with {chk.ExitCode}, which it doesn't document: {chk.Tail(2)}"));
            }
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
