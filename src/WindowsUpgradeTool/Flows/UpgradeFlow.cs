using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Principal;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Flows
{
    /// <summary>check, scan and upgrade.</summary>
    internal static class UpgradeFlow
    {
        public static int Run(Options o, Logger log)
        {
            var target = o.Target ?? Target.Win10;
            // Setup runs with the media as its working folder: a relative driver path must be made absolute here.
            var reflect = o.ReflectDrivers == null ? null : Path.GetFullPath(o.ReflectDrivers);
            if (reflect != null && !Directory.Exists(reflect)) throw new ToolException("Encryption driver folder not found: " + reflect);
            // Nobody has to pick a drive: when C: is short, Setup's temporary files go on the internal drive with the most room.
            if (o.TempDrive == null && HealthProbe.AutoTempDrive(log) is string auto)
            {
                o.TempDrive = auto;
                log.Info($"C: is short of space: Setup's temporary files go on {auto}:.");
            }
            var preflightOptions = new PreflightOptions
            {
                HomeProKey = o.ProKey, TempDrive = o.TempDrive, CheckOnly = o.Command == Command.Check, ReflectDrivers = reflect,
                Target = target,
            };
            if (o.TempDrive != null)
            {
                var drive = new DriveInfo(o.TempDrive + @":\");
                preflightOptions.TempDriveFreeBytes = drive.IsReady ? drive.AvailableFreeSpace : 0;
                preflightOptions.TempDriveType = drive.DriveType;
            }
            // One check, scan or upgrade at a time: two would race for the same work folder and Setup, and a check that mounted
            // the ISO dismounts it at its end, under a Setup that started from it meanwhile.
            var mutex = TakeLock();
            if (mutex == null)
            {
                log.Error("Another check, scan or upgrade is running on this device. Wait for it to end, then try again.");
                return ExitCode.Blocked;
            }
            using (mutex)
            {
                try
                {
                    RepairFlow.NewRun();
                    preflightOptions.Lock = o.PassLock ? null : LockFile.Read();
                    preflightOptions.InProgress = UnfinishedUpgrade();
                    if (o.Resumed) WaitForMedia(o.Iso, log);
                    else if (o.Command == Command.Upgrade && preflightOptions.InProgress == null && preflightOptions.Lock == null) Resume.Clear(log);
                    return Evaluate(o, preflightOptions, log);
                }
                finally { mutex.ReleaseMutex(); }
            }
        }

        /// <summary>
        /// The run lock, or null when another check, scan or upgrade holds it. One that a SYSTEM run (a deployment) created
        /// denies an administrator access, and it only exists while that run does: held too.
        /// </summary>
        internal static System.Threading.Mutex TakeLock()
        {
            System.Threading.Mutex mutex;
            try
            {
                mutex = new System.Threading.Mutex(false, @"Global\WindowsUpgradeTool.Upgrade");
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
            try
            {
                if (mutex.WaitOne(0)) return mutex;
            }
            catch (System.Threading.AbandonedMutexException)
            {
                return mutex;
            }
            mutex.Dispose();
            return null;
        }

        /// <summary>Right after a start, the network or a stick may not be there yet.</summary>
        private static void WaitForMedia(string iso, Logger log)
        {
            var until = DateTime.UtcNow.AddMinutes(10);
            if (!File.Exists(iso) && !Directory.Exists(iso)) log.Info($"Waiting up to 10 minutes for {iso}…");
            while (!File.Exists(iso) && !Directory.Exists(iso) && DateTime.UtcNow < until)
            {
                Cancellation.ThrowIfRequested();
                System.Threading.Thread.Sleep(TimeSpan.FromSeconds(5));
            }
        }

        /// <summary>state.json of an upgrade whose post-upgrade stage hasn't ended, described; null when there's none.</summary>
        private static string UnfinishedUpgrade()
        {
            if (!File.Exists(Paths.State)) return null;
            try
            {
                var state = Json.ReadFile<FinishState>(Paths.State);
                return state.Terminal ? null : $"Started {state.StartedUtc} ({state.Lane} lane){(string.IsNullOrEmpty(state.LastError) ? "" : ": " + state.LastError)}.";
            }
            catch (System.Runtime.Serialization.SerializationException)
            {
                return "Its state.json is unreadable.";
            }
        }

        /// <summary>Where this device reports: /NoResultShare turns reporting off; else /ResultShare (a remote run passes the launcher's), else the ISO's, else beside the tool.</summary>
        private static string ResultsRoot(Options o, MediaSession media, bool lasting = false)
        {
            if (o.NoResultShare) return null;
            if (!string.IsNullOrWhiteSpace(o.ResultShare)) return o.ResultShare;
            var share = media.Manifest?.ResultShare;
            if (!string.IsNullOrWhiteSpace(share)
                && (RemoteRun.IsOtherOperatorShare(share, Environment.MachineName, Paths.RunningExe) || RemoteFlow.IsDeadLocalShare(share)))
                return Results.StartFolder(lasting);
            return Results.Root(media.Manifest, lasting);
        }

        /// <summary>The window runs checks in its own process: its last full check, which a check of one row builds on.</summary>
        private static LastCheck _lastCheck;

        private sealed class LastCheck
        {
            public DeviceFacts Device;
            public string Fingerprint;
            public Target Target;
            public string TempDrive;
            public DateTime BootUtc;
            public DateTime CheckedUtc;
            /// <summary>A cleanup, repair or other change ran since the full check.</summary>
            public bool DeviceChanged;

            public bool Holds(string fingerprint, Target target, string tempDrive, DateTime bootUtc) =>
                Fingerprint == fingerprint && Target == target && string.Equals(TempDrive, tempDrive, StringComparison.OrdinalIgnoreCase)
                && Math.Abs((BootUtc - bootUtc).TotalMinutes) < 1 && Device.ComputerName == Environment.MachineName;
        }

        private static int Evaluate(Options o, PreflightOptions preflightOptions, Logger log)
        {
            var target = preflightOptions.Target;
            // The window lists the steps ahead with their circles; the upgrade's last one is known once the lane is.
            var checkStep = o.SkipChecks ? "Check launch prerequisites" : "Check the device";
            var steps = new List<string> { "Open the media", checkStep };
            if (o.Command == Command.Scan) steps.Add("Compatibility scan");
            if (o.Command == Command.Upgrade) steps.AddRange(o.SkipRepair ? new[] { "Prepare the device", "Run Setup" } : (o.SkipChecks ? new[] { RepairFlow.Fixes } : RepairFlow.Steps).Concat(new[] { "Prepare the device", "Run Setup" }));
            log.Plan(steps);
            log.Step("Open the media");
            log.Info(o.Iso);
            var media = MediaAccess.Open(o.Iso, log);
            try
            {
                log.Step(checkStep);
                var fingerprint = MediaAccess.Fingerprint(o.Iso, media);
                var existingCache = ReadPreflightCache();
                var nowUtc = DateTime.UtcNow;
                var lastBootUtc = Native.LastBootUtc();
                string cachedScanResult = null;

                bool quickUpgrade = o.SkipChecks;
                var earlier = o.Recheck != null && _lastCheck != null && _lastCheck.Holds(fingerprint, target, o.TempDrive, lastBootUtc) ? _lastCheck : null;
                DeviceFacts device;
                PreflightReport report;
                var repairs = RepairFlow.Records(o, log);
                if (o.Recheck == null && !o.SkipChecks && !o.ForceCheck && TryCachedPreflight(o, preflightOptions, media, existingCache, fingerprint, nowUtc, lastBootUtc,
                        out var cachedDevice, out var cachedReport))
                {
                    quickUpgrade = o.Command == Command.Upgrade;
                    device = cachedDevice;
                    report = cachedReport;
                    cachedScanResult = existingCache.ScanPassed ? existingCache.ScanResult : null;
                    log.Info("Prerequisite check already passed since the last restart; skipping.");
                }
                else
                {
                    if (o.SkipChecks) log.Info("Skipping device diagnostics and long repair scans by request.");
                    // Cleanup and repair change what the health probes read: a check again after them reads those too.
                    var groups = o.Recheck?.Select(CheckGroups.Of).ToList() ?? new List<ProbeGroup>();
                    if (earlier?.DeviceChanged == true) groups.Add(ProbeGroup.Health);
                    if (earlier != null)
                        log.Info($"Checking {string.Join(", ", o.Recheck)} again; the other checks keep what the check at {earlier.CheckedUtc.ToLocalTime():HH:mm} found.");
                    else if (o.Recheck != null) log.Info("No earlier check since the last restart to build on: checking everything.");
                    device = earlier != null ? SystemProbe.Recheck(earlier.Device, groups, log) : SystemProbe.Collect(log, o.SkipChecks);
                    var restart = RepairFindings(o, preflightOptions, checkStep, ref media, ref device, repairs, log, out bool repaired);
                    RepairFlow.Report(repairs, log);
                    if (repaired)
                    {
                        // Read again in full since, so this is a check of its own.
                        earlier = null;
                        nowUtc = DateTime.UtcNow;
                        fingerprint = MediaAccess.Fingerprint(o.Iso, media);
                    }
                    if (restart != null)
                    {
                        Ui.PrintChecks(Preflight.Evaluate(device, media.Facts, preflightOptions, o.SkipChecks).Checks);
                        return AskRestart(o, restart, media, repairs, log);
                    }
                    // The whole repair ran already, for the ISO: Setup only needs the settings checked once more.
                    if (repairs.Ran) quickUpgrade = true;
                    if (!o.SkipChecks)
                        _lastCheck = new LastCheck
                        {
                            Device = device, Fingerprint = fingerprint, Target = target, TempDrive = o.TempDrive, BootUtc = lastBootUtc,
                            CheckedUtc = earlier?.CheckedUtc ?? nowUtc, DeviceChanged = earlier?.DeviceChanged == true,
                        };
                    if (target == Target.Win11 && media.Facts.EsuKeyOnMedia)
                        log.Info($"ESU keys beside the media ({Path.GetFileName(media.EsuPath)}) are ignored: Windows 11 has no ESU.");
                    report = Preflight.Evaluate(device, media.Facts, preflightOptions, o.SkipChecks);

                    bool keyMissing = report.Route.NeedsTypedKey && report.Route.Lane == Lane.Iso && string.IsNullOrWhiteSpace(o.ProKey);
                    if (keyMissing && o.Command != Command.Check && Ui.Interactive)
                    {
                        preflightOptions.HomeProKey = Ui.ReadSecret("This is a Home device and becomes Pro. Pro product key: ");
                        report = Preflight.Evaluate(device, media.Facts, preflightOptions, o.SkipChecks);
                    }

                    // Ignored stops are still stops: nothing passing is remembered.
                    bool ignored = o.IgnoreFailedChecks && report.IgnoreRisks() > 0;
                    if (ignored) log.Warn("Ignoring failed checks, as asked. The upgrade may fail because of them.");
                    // A check of one row is dated by the full check it builds on: none of its facts is older.
                    if (report.HasStops || ignored) DeleteCachedCheck();
                    // After a cleanup or repair, facts older than it aren't remembered as a pass.
                    else if (!o.SkipChecks && report.CanProceed && !_lastCheck.DeviceChanged)
                        SavePreflightCache(BuildPreflightCache(device, report, target, fingerprint, o.TempDrive, preflightOptions.ReflectDrivers,
                            existingCache, nowUtc, lastBootUtc, _lastCheck.CheckedUtc));
                }

                Ui.PrintChecks(report.Checks);
                foreach (var check in report.Checks) log.Detail(check.ToString());

                if (o.Command == Command.Check)
                {
                    Results.PublishReadiness(ReadinessResult.From(device.ComputerName, "check", report, device, null, target), ResultsRoot(o, media), log);
                    log.Info(report.HasStops ? BlockedBy(report) : "Ready to upgrade.");
                    return report.HasStops ? ExitCode.Blocked : ExitCode.Ok;
                }
                // Windows itself waits for a restart, and nothing else is in the way: on from here after it.
                if (RepairRules.OnlyNeedsRestart(report) && preflightOptions.InProgress == null && Resume.Possible(o)
                    && RepairFlow.RestartFor("Windows has changes waiting for a restart", log) is string waiting)
                    return AskRestart(o, waiting, media, repairs, log);
                if (!report.CanProceed)
                {
                    // Results lists it with what blocks it, as after a check. An upgrade still going on reports for itself.
                    if (preflightOptions.InProgress == null)
                    {
                        if (o.Command == Command.Upgrade && OnlyAlreadyOnTarget(report, device, target) && AlreadySucceededFor(target, log))
                            log.Detail("Keeping the existing Success result; device is already on the target version.");
                        else
                            Results.PublishReadiness(ReadinessResult.From(device.ComputerName, "check", report, device, null, target), ResultsRoot(o, media), log);
                    }
                    log.Error(BlockedBy(report));
                    return ExitCode.Blocked;
                }

                if (o.Command == Command.Scan)
                {
                    if (!report.CanScan)
                    {
                        log.Error($"The compatibility scan only applies to the ISO lane; this device takes the {report.Route.Lane} lane.");
                        return ExitCode.Blocked;
                    }
                    if (!o.ForceCheck && cachedScanResult != null && PreflightCache.ScanHolds(existingCache, Program.Version,
                            $"{device.Build}.{device.Ubr}", target, fingerprint, o.TempDrive, preflightOptions.ReflectDrivers, o.IgnoreWarnings, nowUtc, lastBootUtc))
                    {
                        log.Step("Compatibility scan");
                        log.Info("Compatibility scan already passed since the last restart; skipping.");
                        return ExitCode.Ok;
                    }
                    return Scan(o, media, device, report, preflightOptions, fingerprint, log);
                }

                if (!quickUpgrade && !o.SkipRepair && !o.ForceCheck && report.Route.Lane == Lane.Iso && RepairFlow.RecentlyCompleted(log))
                {
                    quickUpgrade = true;
                    log.Info("Repair scans and cleanup already completed within the last day.");
                }
                if (quickUpgrade && !o.SkipRepair && report.Route.Lane == Lane.Iso)
                    log.Plan(new[] { "Open the media", checkStep, RepairFlow.Fixes, "Prepare the device", "Run Setup" });
                if (report.Route.Lane == Lane.Fast) log.Plan(new[] { "Open the media", checkStep, "Prepare the device", "Install the 22H2 enablement package" });
                // What the device will copy and install afterwards: computed once, shown in the summary and staged as shown.
                var plan = Staging.Select(media.Packages, report.Route.Lane, report.Image, media.Manifest, device.Ubr, EsuWanted(media, target, report.Image),
                    kb => !string.IsNullOrEmpty(kb) && Licensing.HotfixInstalled(kb), target);
                // Already on the target: the post-upgrade stage runs right here, so its steps are this run's too.
                if (report.Route.Lane == Lane.FinishOnly) log.Plan(FinishSteps.Plan(new[] { "Open the media", checkStep }, plan.Count, EsuWanted(media, target, report.Image)));
                if (!Confirm(o, device, media, report, preflightOptions, plan, log, quickUpgrade)) return ExitCode.Cancelled;
                if ((o.PassLock || o.IgnoreFailedChecks) && LockFile.Read() != null) LockFile.Remove(log);

                switch (report.Route.Lane)
                {
                    case Lane.Iso: return IsoUpgrade(o, device, media, report, preflightOptions, plan, repairs, log, quickUpgrade);
                    case Lane.Fast: return FastLane(o, device, media, report, plan, log);
                    default: return FinishOnly(o, device, media, report, plan, log);
                }
            }
            finally { media.Dispose(); }
        }

        private static int AskRestart(Options o, string reason, MediaSession media, RepairLog repairs, Logger log) =>
            RepairFlow.AskRestart(o, reason, ResultsRoot(o, media, lasting: true), media.Manifest?.UnattendedRestart, repairs, log);

        /// <summary>
        /// What the check found and the tool can repair by itself: first what takes a minute (WMI, disabled services), then,
        /// when Windows still can't mount the ISO and the device is at fault, the whole repair the upgrade runs before Setup
        /// anyway. The device and the ISO are read again after each. Why the device must restart first, or null.
        /// </summary>
        private static string RepairFindings(Options o, PreflightOptions pfo, string checkStep, ref MediaSession media, ref DeviceFacts device,
            RepairLog repairs, Logger log, out bool repaired)
        {
            repaired = false;
            if (!device.IsAdmin || device.SetupRunning || pfo.InProgress != null) return null;
            // A launch without checks hasn't looked for what keeps the ISO from mounting.
            if (media.Facts.MountFailed && o.SkipChecks) HealthProbe.FillRepairFacts(device, log);
            repairs.GoneAfterRestart(device.WmiFaults, !media.Facts.MountFailed);
            if (!media.Facts.MountFailed)
            {
                if (!RepairFlow.Quick(device, repairs, log)) return null;
                repaired = true;
                log.Step(checkStep);
                device = SystemProbe.Collect(log, o.SkipChecks);
                return null;
            }

            var mount = repairs.MountFailed(media.Facts.LoadError);
            if (RepairFlow.Quick(device, repairs, log))
            {
                repaired = true;
                if (Reopen(o, checkStep, mount, ref media, ref device, log)) return null;
                // Registered again, WMI may only answer once Windows has started afresh: minutes, before an hour of repairs.
                if (repairs.WmiMayNeedRestart && RepairFlow.RestartFor("the repair of WMI takes effect at the next start", log) is string restart)
                {
                    mount.Outcome = RepairOutcome.AfterRestart;
                    return restart;
                }
            }
            var report = Preflight.Evaluate(device, media.Facts, pfo, o.SkipChecks);
            if (o.SkipRepair || !RepairFlow.WorthRepairing(report, media.Facts, device, log))
            {
                mount.End(false);
                return null;
            }
            log.Info("Windows still can't mount the ISO, and the ISO isn't at fault: repairing Windows first. The upgrade doesn't repeat it.");
            log.Plan(new[] { "Open the media", checkStep }.Concat(RepairFlow.Steps).ToList());
            repaired = true;
            if (RepairFlow.RepairForMedia(o, device, repairs, log) is string needed)
            {
                mount.Tried("repair Windows", true, "it finishes at the next start");
                mount.Outcome = RepairOutcome.AfterRestart;
                return needed;
            }
            mount.Tried("repair Windows", repairs.Records.All(r => r == mount || r.Outcome != RepairOutcome.NotFixed), "disk, cleanup, component store, system files");
            if (Reopen(o, checkStep, mount, ref media, ref device, log)) RepairFlow.MediaFixed(log);
            else mount.End(false);
            return null;
        }

        /// <summary>The ISO and the device again, after a repair. Whether the ISO mounts now.</summary>
        private static bool Reopen(Options o, string checkStep, RepairRecord mount, ref MediaSession media, ref DeviceFacts device, Logger log)
        {
            log.Step("Open the media");
            media.Dispose();
            media = MediaAccess.Open(o.Iso, log);
            bool mounted = !media.Facts.MountFailed;
            mount.Tried("mount the ISO again", mounted, mounted ? null : media.Facts.LoadError);
            if (mounted) mount.End(true);
            log.Step(checkStep);
            device = SystemProbe.Collect(log, o.SkipChecks);
            // The checks left out of this launch still decide whether WMI is at fault.
            if (!mounted && o.SkipChecks) HealthProbe.FillRepairFacts(device, log);
            return mounted;
        }

        /// <summary>"Blocked: No matching Windows image. The media is…": what to fix, not where to look for it.</summary>
        private static string BlockedBy(PreflightReport report) => "Blocked: " + string.Join(" ", report.Checks.Where(c => c.Severity == Severity.Stop)
            .Select(c => c.Title + (string.IsNullOrEmpty(c.Detail) ? "." : ". " + c.Detail)));

        private static bool OnlyAlreadyOnTarget(PreflightReport report, DeviceFacts device, Target target)
        {
            var stops = report.Checks.Where(c => c.Severity == Severity.Stop).ToList();
            return stops.Count > 0 && stops.All(c =>
                (c.Id == "lane" && c.Title.StartsWith("Already Windows 10 22H2", StringComparison.Ordinal))
                || (c.Id == "release" && c.Title.StartsWith("Already on ", StringComparison.Ordinal))
                || (c.Id == "os" && target == Target.Win11 && device.Build >= 22000 && c.Title == "Windows 11 detected"));
        }

        private static bool AlreadySucceededFor(Target target, Logger log)
        {
            if (!File.Exists(Paths.Result)) return false;
            try
            {
                var previous = Json.ReadFile<UpgradeResult>(Paths.Result);
                return previous != null && previous.Outcome == "Success" && Targets.FromStored(previous.Target) == target;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.Serialization.SerializationException)
            {
                log.Detail($"result.json unreadable while checking previous success ({ex.Message}).");
                return false;
            }
        }

        private static int Scan(Options o, MediaSession media, DeviceFacts device, PreflightReport report, PreflightOptions pfo, string fingerprint, Logger log)
        {
            Directory.CreateDirectory(Path.Combine(Paths.Logs, "Setup"));
            var key = report.SetupKey(pfo);
            var p = new SetupParameters
            {
                ImageIndex = report.Image.Index, ProductKey = key, WorkDir = Paths.WorkDir, IgnoreWarnings = o.IgnoreWarnings,
                TempDrive = o.TempDrive, ReflectDrivers = pfo.ReflectDrivers, AcceptEula = pfo.Target == Target.Win11,
            };
            var args = SetupCommand.ScanOnly(p);
            log.Step("Compatibility scan");
            var startedUtc = DateTime.UtcNow;
            var outcome = WinSetup.Run(media.Root, args, SetupCommand.Mask(args, key), true, log, o.TempDrive);
            WinSetup.Report(outcome, o.TempDrive, startedUtc, log);
            var scan = (outcome.CompatPassed ? "Passed: " : "Failed: ") + outcome;
            UpdateScanCache(device, report, pfo, fingerprint, o.IgnoreWarnings, outcome.CompatPassed, scan);
            var scanned = ReadinessResult.From(device.ComputerName, "scan", report, device, scan, pfo.Target);
            scanned.Blocks = outcome.Blocks;
            Results.PublishReadiness(scanned, ResultsRoot(o, media), log);
            if (!outcome.CompatPassed) Results.PublishLogs(ResultsRoot(o, media), device.ComputerName, log);
            return outcome.CompatPassed ? ExitCode.Ok : ExitCode.Failed;
        }

        internal static PreflightCache ReadPreflightCache()
        {
            try
            {
                return File.Exists(Paths.PreflightCache) ? Json.ReadFile<PreflightCache>(Paths.PreflightCache) : null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.Serialization.SerializationException)
            {
                return null;
            }
        }

        /// <summary>Something changed the device: the cached check doesn't hold, and the window's last check is re-read where it changed.</summary>
        internal static void ClearPreflightCache()
        {
            if (_lastCheck != null) _lastCheck.DeviceChanged = true;
            DeleteCachedCheck();
        }

        private static void DeleteCachedCheck()
        {
            try
            {
                Fs.DeleteFileIfExists(Paths.PreflightCache);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
            }
        }

        private static void SavePreflightCache(PreflightCache cache)
        {
            try
            {
                Fs.EnsureSecureDir(Paths.WorkDir);
                Json.WriteFileAtomic(Paths.PreflightCache, cache);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.Serialization.SerializationException)
            {
            }
        }

        private static PreflightCache BuildPreflightCache(DeviceFacts device, PreflightReport report, Target target, string fingerprint,
            string tempDrive, string reflectDrivers, PreflightCache previous, DateTime nowUtc, DateTime lastBootUtc, DateTime? checkedUtc = null)
        {
            var windows = $"{device.Build}.{device.Ubr}";
            bool keepScan = PreflightCache.ScanHolds(previous, Program.Version, windows, target, fingerprint, tempDrive, reflectDrivers,
                previous?.IgnoreWarnings == true, nowUtc, lastBootUtc);
            return new PreflightCache
            {
                CheckedUtc = FinishPlanner.FormatUtc(checkedUtc ?? nowUtc),
                ToolVersion = Program.Version,
                Target = target.ToString(),
                Windows = windows,
                MediaFingerprint = fingerprint,
                TempDrive = tempDrive,
                ReflectDrivers = reflectDrivers,
                IgnoreWarnings = keepScan && previous.IgnoreWarnings,
                Ready = true,
                ScanPassed = keepScan && previous.ScanPassed,
                ScanUtc = keepScan ? previous.ScanUtc : null,
                ScanResult = keepScan ? previous.ScanResult : null,
                Checks = report.Checks.Select(c => new ReadinessCheck
                {
                    Id = c.Id,
                    Severity = c.Severity.ToString(),
                    Title = c.Title,
                    Detail = c.Detail,
                }).ToList(),
                Device = CachedDeviceSnapshot.From(device),
            };
        }

        private static void UpdateScanCache(DeviceFacts device, PreflightReport report, PreflightOptions pfo, string fingerprint,
            bool ignoreWarnings, bool passed, string scan)
        {
            var cache = ReadPreflightCache() ?? BuildPreflightCache(device, report, pfo.Target, fingerprint, pfo.TempDrive, pfo.ReflectDrivers,
                null, DateTime.UtcNow, Native.LastBootUtc());
            cache.IgnoreWarnings = passed && ignoreWarnings;
            cache.ScanPassed = passed;
            cache.ScanUtc = passed ? Json.UtcNow() : null;
            cache.ScanResult = passed ? scan : null;
            SavePreflightCache(cache);
        }

        private static bool TryCachedPreflight(Options o, PreflightOptions pfo, MediaSession media, PreflightCache cache, string fingerprint,
            DateTime nowUtc, DateTime lastBootUtc, out DeviceFacts device, out PreflightReport report)
        {
            device = null;
            report = null;
            if (media.Facts.LoadError != null || media.Facts.HashMatches == false) return false;
            SystemProbe.ReadVersion(out var edition, out var installType, out var build, out var ubr);
            var windows = $"{build}.{ubr}";
            if (!PreflightCache.Holds(cache, Program.Version, windows, pfo.Target, fingerprint, o.TempDrive, pfo.ReflectDrivers, nowUtc, lastBootUtc))
                return false;

            var candidate = cache.Device.ToDeviceFacts();
            if (!string.Equals(candidate.ComputerName, Environment.MachineName, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(edition, candidate.EditionId, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(installType, candidate.InstallationType, StringComparison.OrdinalIgnoreCase)
                || build != candidate.Build || ubr != candidate.Ubr)
                return false;

            var route = Routing.Route(candidate, media.Facts, pfo.Target);
            if (route.Lane == Lane.None || media.Facts.Target != pfo.Target) return false;
            ImageInfo image = null;
            if (route.Lane == Lane.Iso)
            {
                if (!media.Facts.HasSetupExe) return false;
                var selection = Routing.SelectImage(media.Facts.Images, route.TargetEdition, candidate.Architecture, candidate.UiLanguage, candidate.Build);
                if (!selection.Ok) return false;
                image = selection.Image;
            }

            if (route.NeedsTypedKey && route.Lane == Lane.Iso)
            {
                if (o.Command != Command.Check)
                {
                    if (string.IsNullOrWhiteSpace(pfo.HomeProKey) && Ui.Interactive)
                        pfo.HomeProKey = Ui.ReadSecret("This is a Home device and becomes Pro. Pro product key: ");
                    if (!Keys.IsWellFormed(Keys.Normalize(pfo.HomeProKey))) return false;
                }
                else if (!string.IsNullOrWhiteSpace(pfo.HomeProKey) && !Keys.IsWellFormed(Keys.Normalize(pfo.HomeProKey)))
                {
                    return false;
                }
            }

            if (!LiveGuardsPass(pfo, route, candidate)) return false;

            var checks = PreflightCache.ToCheckResults(cache);
            if (checks.Count == 0) return false;
            if (route.NeedsTypedKey && route.Lane == Lane.Iso && Keys.IsWellFormed(Keys.Normalize(pfo.HomeProKey)))
            {
                var key = Keys.Normalize(pfo.HomeProKey);
                checks.RemoveAll(c => c.Id == "prokey");
                checks.Add(new CheckResult("prokey", Severity.Pass, $"Pro key {Keys.Mask(key)}", "Setup validates it during the upgrade."));
            }

            device = candidate;
            report = new PreflightReport { Route = route, Image = image, Checks = checks };
            return !report.HasStops;
        }

        private static bool LiveGuardsPass(PreflightOptions pfo, RouteDecision route, DeviceFacts cached)
        {
            if (!SystemProbe.IsAdmin()) return false;
            if (pfo.InProgress != null || pfo.Lock != null) return false;
            if (System.Diagnostics.Process.GetProcessesByName("SetupHost").Length > 0) return false;
            if (Native.GetSystemPowerStatus(out var power) && power.BatteryFlag != 255 && (power.BatteryFlag & 128) == 0 && power.ACLineStatus != 1)
                return false;
            if (SystemProbe.PendingReboot()) return false;

            long systemFree = new DriveInfo(Paths.SystemDriveRoot).AvailableFreeSpace;
            long need = route.Lane == Lane.Iso
                ? (pfo.TempDriveSelected ? Thresholds.IsoLaneFreeBytesWithTempDrive : Thresholds.IsoLaneFreeBytes)
                : Thresholds.ServicingFreeBytes;
            if (systemFree < need) return false;
            if (pfo.TempDriveSelected && (pfo.TempDriveType != DriveType.Fixed || pfo.TempDriveFreeBytes < Thresholds.TempDriveMinFreeBytes))
                return false;

            cached.PendingFileRename = SystemProbe.PendingFileRenameOps();
            return true;
        }

        internal const string BackupReminder =
            "Back up important files first. Setup keeps apps and files and rolls back if it fails, but it doesn't replace a backup.";

        private static bool Confirm(Options o, DeviceFacts d, MediaSession media, PreflightReport report, PreflightOptions pfo,
            List<PackageEntry> plan, Logger log, bool quickUpgrade)
        {
            var lines = new List<string>
            {
                $"Device: {d.ComputerName}, {d.EditionId} {d.Build}.{d.Ubr}",
                $"Plan: {report.Route.Summary}",
            };
            if (quickUpgrade && !o.SkipRepair && report.Route.Lane == Lane.Iso)
                lines.Add("Before Setup: fix settings, remove leftovers and prepare the device. Long repair scans and cleanup are skipped.");
            if (report.Image != null) lines.Add($"Image: {report.Image}");
            if (report.Route.Lane == Lane.Iso) lines.Add($"Key: {Keys.Mask(report.SetupKey(pfo))}");
            // Setup reinstalls Windows in place: the last moment to make sure files are safe elsewhere.
            if (report.Route.Lane == Lane.Iso) lines.Add("Backup: " + BackupReminder);
            lines.Add("Afterwards: " + (plan.Count > 0 ? string.Join(", ", plan.Where(e => e.Role != PackageRoles.Checkpoint).Select(e => "KB" + e.Kb)) : "no updates needed"));
            if (Targets.HasEsu(pfo.Target))
                lines.Add("ESU: " + (media.Facts.EsuKeyOnMedia ? $"Year 1–{media.Facts.EsuYears} keys, activated after the upgrade" : "no keys on the media"));
            var warnings = report.Checks.Count(c => c.Severity == Severity.Warn);
            if (warnings > 0) lines.Add($"Warnings: {warnings}, see the checks");
            foreach (var line in lines) log.Info(line);
            if (o.Yes || o.Confirmed) return true;
            if (!Ui.Interactive)
            {
                log.Error("Unattended run: pass /Yes to confirm.");
                return false;
            }
            var go = Ui.Confirm("Start the upgrade?", string.Join("\n", lines));
            if (!go) log.Info("Cancelled.");
            o.Confirmed = go;
            return go;
        }

        private static int IsoUpgrade(Options o, DeviceFacts d, MediaSession media, PreflightReport report, PreflightOptions pfo, List<PackageEntry> plan, RepairLog repairs, Logger log, bool quickUpgrade)
        {
            // Before anything is staged: a restart it needs leaves nothing behind, and the upgrade runs again after it.
            if (quickUpgrade && !o.SkipRepair) HealthProbe.FillRepairFacts(d, log);
            if (!o.SkipRepair && RepairFlow.Repair(o, d, WinSetup.SetupRunsAsSystem(media.Root), repairs, log, quickUpgrade) is string restart)
                return AskRestart(o, restart, media, repairs, log);
            var key = report.SetupKey(pfo);
            bool handedOff = false;
            try
            {
                Prepare(o, Lane.Iso, d, media, report, plan, log);
                var p = new SetupParameters
                {
                    ImageIndex = report.Image.Index,
                    ProductKey = key,
                    IgnoreWarnings = o.IgnoreWarnings,
                    WorkDir = Paths.WorkDir,
                    TempDrive = o.TempDrive,
                    ReflectDrivers = pfo.ReflectDrivers,
                    AcceptEula = pfo.Target == Target.Win11,
                };
                var args = SetupCommand.Upgrade(p);
                log.Step("Run Setup");
                var setupStartedUtc = DateTime.UtcNow;
                var outcome = WinSetup.Run(media.Root, args, SetupCommand.Mask(args, key), false, log, o.TempDrive);
                // A success code alone isn't proof: restarting into nothing leaves the device without the finish stage.
                if (outcome.Success && !WinSetup.Staged(o.TempDrive, setupStartedUtc))
                {
                    outcome.Success = false;
                    outcome.Title = "Setup reported success but staged nothing";
                    outcome.Detail = @"It wrote no log under $WINDOWS.~BT\Sources\Panther during this run; see the Setup logs.";
                }
                WinSetup.Report(outcome, o.TempDrive, setupStartedUtc, log);
                if (!outcome.Success)
                {
                    var failed = Result(d, report, "Failed", outcome.Title, outcome.Hex, pfo.Target);
                    failed.Blocks = outcome.Blocks.Concat(report.Holds ?? new List<string>()).ToList();
                    failed.Timeline = Note(TimelineEntry.Failed, "Setup stopped before the restart: " + outcome.Title)?.Timeline ?? failed.Timeline;
                    Results.Publish(failed, ResultsRoot(o, media), log);
                    return ExitCode.Failed;
                }
                handedOff = true;
                using (Cancellation.Recovering())
                {
                    // Results shows it upgrading from here on, step by step after the restarts.
                    Results.PublishProgress(Note(TimelineEntry.Done, "Setup prepared the upgrade"), "Setup is ready; restarts to continue the upgrade", log);
                    // Before the restart the task only waits, and restarts when the ISO's policy allows (e.g. once nobody is
                    // signed in); setupcomplete.cmd registers it again on the new Windows.
                    if (!TryRegisterFinish(log)) log.Warn("The device continues once someone restarts it.");
                }
            }
            finally
            {
                if (!handedOff) ClearStagedWork(log);
            }

            using (Cancellation.Recovering())
            {
                media.Dispose();
                SayStickNotNeeded(o, log);
                log.Success("Upgrade staged. Setup finishes over 2–3 restarts; updates and activation follow automatically.");
                return OfferRestart(o, log, $"continue the {WindowsReleases.Name(report.Image.Build)} upgrade");
            }
        }

        private static int FastLane(Options o, DeviceFacts d, MediaSession media, PreflightReport report, List<PackageEntry> plan, Logger log)
        {
            bool handedOff = false;
            try
            {
                Prepare(o, Lane.Fast, d, media, report, plan, log);
                var enablement = media.Packages.Find(PackageRoles.Enablement);
                log.Step("Install the 22H2 enablement package");
                try
                {
                    PackageInstaller.Online(media.PackagePath(enablement), log, allowNotApplicable: false);
                }
                catch (ToolException ex)
                {
                    // Recorded and locked like a failed Setup: a deployment mustn't repeat the same failing install.
                    var failed = Result(d, report, "Failed", "The enablement package didn't install: " + ex.Message, null, Target.Win10);
                    failed.Timeline = Note(TimelineEntry.Failed, "The enablement package didn't install")?.Timeline ?? failed.Timeline;
                    Results.Publish(failed, ResultsRoot(o, media), log);
                    log.Error(ex.Message);
                    return ExitCode.Failed;
                }
                // Installed: the device becomes 22H2 at the next start whatever happens next, so the staged work stays.
                handedOff = true;
                Note(TimelineEntry.Done, "Enablement package installed");
                // Nothing else registers the task on this lane (no setupcomplete.cmd): once more, then say so plainly.
                using (Cancellation.Recovering())
                {
                    if (!TryRegisterFinish(log) && !TryRegisterFinish(log))
                    {
                        log.Error("The finish task couldn't be registered. Restart, then run 'WindowsUpgradeTool finish' for the updates and activation.");
                        return ExitCode.Error;
                    }
                }
            }
            finally
            {
                if (!handedOff) ClearStagedWork(log);
            }
            using (Cancellation.Recovering())
            {
                media.Dispose();
                SayStickNotNeeded(o, log);
                log.Success("Enablement package installed. After the restart the device is 22H2; updates and ESU follow automatically.");
                return OfferRestart(o, log, "switch to Windows 10 22H2");
            }
        }

        private static bool TryRegisterFinish(Logger log)
        {
            try
            {
                Tasks.RegisterFinish(log);
                return true;
            }
            catch (ToolException ex)
            {
                log.Warn(ex.Message);
                return false;
            }
        }

        internal static int FinishOnly(Options o, DeviceFacts d, MediaSession media, PreflightReport report, List<PackageEntry> plan, Logger log)
        {
            bool handedOff = false;
            try
            {
                Prepare(o, Lane.FinishOnly, d, media, report, plan, log);
                Tasks.RegisterFinish(log);
                handedOff = true;
            }
            finally
            {
                if (!handedOff) ClearStagedWork(log);
                media?.Dispose();
            }
            return FinishFlow.Run(log, interactive: !o.Yes && Ui.Interactive, noRestart: o.NoRestart);
        }

        /// <summary>
        /// Everything the post-upgrade stage needs, under the SYSTEM/Administrators-only work folder:
        /// a copy of this exe, Setup hook scripts, the ESU blob, servicing packages and state.json.
        /// </summary>
        private static void Prepare(Options o, Lane lane, DeviceFacts d, MediaSession media, PreflightReport report, List<PackageEntry> plan, Logger log)
        {
            log.Step("Prepare the device");
            Fs.EnsureSecureDir(Paths.WorkDir);
            foreach (var dir in new[] { Paths.Logs, Paths.PostOobe, Paths.Rollback, Paths.Packages })
                Directory.CreateDirectory(dir);

            if (!Fs.SamePath(Paths.RunningExe, Paths.ExeCopy)) File.Copy(Paths.RunningExe, Paths.ExeCopy, true);
            BrandingFile.CopyTo(Paths.WorkDir);

            if (lane == Lane.Iso)
            {
                File.WriteAllText(Path.Combine(Paths.PostOobe, "setupcomplete.cmd"), TaskXml.SetupCompleteCmd(Paths.ExeCopy));
                File.WriteAllText(Path.Combine(Paths.Rollback, "setuprollback.cmd"), TaskXml.SetupRollbackCmd(Paths.ExeCopy));
            }

            var target = o.Target ?? Target.Win10;
            // The esu command always asks for ESU, keys or not: already active needs none, and the newest updates come only with ESU.
            bool esu = EsuWanted(media, target, report.Image) || o.Command == Command.Esu;
            bool esuAlreadyActive = esu && Targets.HasEsu(target) && Licensing.EsuActive();
            if (esuAlreadyActive)
            {
                // ESU is already active for the current year: never copy or keep a stale esu.dat that lacks the current year.
                Fs.DeleteFileIfExists(Paths.Esu);
            }
            else if (esu && media.Facts.EsuKeyOnMedia)
            {
                EsuFlow.ReadKeys(File.ReadAllText(media.EsuPath));
                File.Copy(media.EsuPath, Paths.Esu, true);
            }

            var staged = new PackageIndex();
            // Only what the device lacks: an up-to-date device copies nothing and the finish stage goes straight to activation.
            foreach (var entry in plan)
            {
                var source = media.PackagePath(entry);
                if (!File.Exists(source))
                {
                    log.Warn($"{entry.Describe()} is listed for this device but missing on the media; the finish stage goes without it.");
                    continue;
                }
                log.Info($"Staging {entry.Describe()}");
                Fs.CopyFile(source, Path.Combine(Paths.Packages, entry.File), pct => Ui.Progress("Copying " + entry.ShortName(), pct));
                Ui.EndProgress();
                staged.Packages.Add(entry);
            }
            Json.WriteFile(Path.Combine(Paths.Packages, "packages.json"), staged);

            var state = new FinishState
            {
                Lane = lane.ToString(),
                ComputerName = d.ComputerName,
                StartedUtc = Json.UtcNow(),
                SourceBuild = d.Build,
                SourceUbr = d.Ubr,
                SourceEdition = d.EditionId,
                TargetEdition = report.Route.TargetEdition,
                EsuRequested = esu,
                ResultShare = ResultsRoot(o, media, lasting: true),
                UnattendedRestart = media.Manifest?.UnattendedRestart,
                NoRestart = o.NoRestart,
                Target = target.ToString(),
                // The chosen image's build is where Setup lands; the finish stage compares against it.
                TargetBuild = lane == Lane.Iso && report.Image != null ? report.Image.Build : 0,
                TempDrive = o.TempDrive,
                Blocks = report.Holds,
            };
            StickResults.Record(state);
            state.StartedFrom = Results.HowStarted();
            if (state.StartedFrom == StartedFrom.Remote) state.FileSharingRules = FileSharingRules.Open(log);
            state.Note(TimelineEntry.Done, "Readiness checks passed");
            Json.WriteFileAtomic(Paths.State, state);
            Results.MarkInProgress(lane.ToString(), target, log);
            ClearPreflightCache();
            log.Detail("Prepared " + Paths.WorkDir);
        }

        /// <summary>Adds a line to "What happened" in state.json; returns the state, or null before Prepare wrote it.</summary>
        private static FinishState Note(string kind, string text)
        {
            if (!File.Exists(Paths.State)) return null;
            var state = Json.ReadFile<FinishState>(Paths.State);
            state.Note(kind, text);
            Json.WriteFileAtomic(Paths.State, state);
            return state;
        }

        /// <summary>Setup copied what it needs to C:, so a stick the media came from can go: left in, it only risks confusion.</summary>
        private static void SayStickNotNeeded(Options o, Logger log)
        {
            var root = Path.GetPathRoot(Path.GetFullPath(o.Iso));
            if (root.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(root).DriveType != DriveType.Removable) return;
            if (o.TempDrive != null && root.StartsWith(o.TempDrive, StringComparison.OrdinalIgnoreCase)) return;
            log.Info($"The installation media on {root.TrimEnd('\\')} isn't needed any more: you can unplug the stick.");
        }

        /// <summary>Nothing was handed to Setup or the task: remove the ESU blob, packages, hooks and state.</summary>
        private static void ClearStagedWork(Logger log)
        {
            using var recovering = Cancellation.Recovering();
            Tasks.UnregisterFinish(log);
            Fs.DeleteFileIfExists(Paths.Esu);
            Fs.DeleteDirectoryIfExists(Paths.Packages);
            Fs.DeleteDirectoryIfExists(Paths.PostOobe);
            Fs.DeleteDirectoryIfExists(Paths.Rollback);
            Fs.DeleteFileIfExists(Paths.State);
            Results.MarkNotStarted(log);
            log.Detail("Cleared staged work after the failed start.");
        }

        /// <summary>ESU keys beside the media count only for Windows 10: Windows 11 has no ESU.</summary>
        /// <param name="image">The image Setup installs; null on the other lanes, which end on 22H2.</param>
        private static bool EsuWanted(MediaSession media, Target target, ImageInfo image) =>
            media.Facts.EsuKeyOnMedia && Targets.HasEsu(target) && (image == null || image.Build == Thresholds.TargetBuild);

        private static UpgradeResult Result(DeviceFacts d, PreflightReport report, string outcome, string detail, string exitCode, Target target) => new UpgradeResult
        {
            Target = target.ToString(),
            ComputerName = d.ComputerName,
            Outcome = outcome,
            Detail = detail,
            Lane = report.Route.Lane.ToString(),
            SourceEdition = d.EditionId,
            SourceBuild = $"{d.Build}.{d.Ubr}",
            TargetEdition = report.Route.TargetEdition,
            FinalBuild = $"{d.Build}.{d.Ubr}",
            SetupExitCode = exitCode,
            FinishedUtc = Json.UtcNow(),
        };

        public static int OfferRestart(Options o, Logger log, string reason)
        {
            if (o.NoRestart)
            {
                log.Info("Restart the device to " + reason + ".");
                return ExitCode.RestartRequired;
            }
            try
            {
                if (!o.Yes)
                {
                    if (Ui.Confirm("Restart now to " + reason + "?")) Tasks.Restart(log, 15, reason);
                    else log.Info("Restart the device to " + reason + ".");
                }
                else if (RestartPolicy.OperatorRun(WindowsIdentity.GetCurrent().IsSystem, Environment.UserInteractive)) Tasks.Restart(log, 15, reason);
                // Started from another computer: it copies this run's logs first, then offers the restart. Without it, the
                // hourly task restarts the device once its policy allows.
                else if (Environment.GetEnvironmentVariable(RemoteEvents.Variable) == "1")
                {
                    File.WriteAllText(Path.Combine(Paths.WorkDir, RemoteRun.Folder, RemoteRun.LogsWantedFile), "");
                    log.Info($"The computer that started this run copies the logs, then sees to the restart to {reason}. Without it, this device restarts once its policy allows (checked hourly).");
                }
                else Restarts.Unattended(Json.ReadFile<FinishState>(Paths.State), reason, log);
            }
            catch (ToolException ex)
            {
                // E.g. a restart Windows Update already scheduled: the staged work waits for whichever restart comes.
                log.Warn(ex.Message + " Restart the device to " + reason + ".");
            }
            return ExitCode.RestartRequired;
        }

        /// <summary>
        /// 'unlock' also clears the record of an upgrade nothing is working on: a run stopped before its hand-off (power loss,
        /// a killed process) leaves state.json behind with no finish task and no Setup running, and every later run would stop
        /// at "in progress". A staged upgrade waiting for its restart looks the same, so the operator decides.
        /// </summary>
        public static void ClearAbandoned(Options o, Logger log)
        {
            if (!File.Exists(Paths.State)) return;
            FinishState state = null;
            try
            {
                state = Json.ReadFile<FinishState>(Paths.State);
            }
            catch (System.Runtime.Serialization.SerializationException)
            {
                // Unreadable: nothing can continue from it.
            }
            if (state?.Terminal == true) return;
            if (Tasks.Exists(Paths.TaskName, log) || System.Diagnostics.Process.GetProcessesByName("SetupHost").Length > 0)
            {
                log.Info("An upgrade is still in progress here (its task or Setup is running); its record stays.");
                return;
            }
            var question = $"An upgrade record from {state?.StartedUtc ?? "an unknown time"} has no finish task and Setup isn't running: the run was " +
                           "probably stopped. Clear it? Keep it if this device is waiting for a restart to continue an upgrade.";
            if (!o.Yes && !Ui.Confirm(question)) return;
            ClearStagedWork(log);
            log.Success("The unfinished upgrade record was cleared: the upgrade can run again.");
        }
    }
}
