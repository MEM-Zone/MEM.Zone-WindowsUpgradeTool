using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Linq;
using System.Threading;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Flows
{
    /// <summary>
    /// Post-upgrade stage, resumable: the scheduled task runs it at boot and hourly ('finish /Yes'), and
    /// 'WindowsUpgradeTool finish' runs it by hand. FinishPlanner picks each step; this class carries it out.
    /// </summary>
    internal static class FinishFlow
    {
        private const int MaxAttempts = 72;

        private static class Step
        {
            public const string UninstallWindow = "UninstallWindow";
            public const string BaseLcu = "BaseLcu";
            public const string EsuPrep = "EsuPrep";
            public const string LatestLcu = "LatestLcu";
            /// <summary>The newest LCU failed once; it's retried a single time after ESU is activated.</summary>
            public const string LatestLcuRetried = "LatestLcuRetried";
            public const string Esu = "Esu";
            public const string LatestDotNet = "LatestDotNet";
        }

        /// <summary>
        /// Called by setupcomplete.cmd: only registers the tasks, so Setup isn't held up by activation timeouts. The confirm
        /// task opens the window at the first administrator logon so the operator can approve removing Windows.old.
        /// </summary>
        public static int RegisterOnly(Logger log)
        {
            if (!File.Exists(Paths.State)) return ExitCode.Ok;
            // The boot task may be running: wait for it rather than write the state under it.
            var mutex = TakeLock(TimeSpan.FromMinutes(2));
            if (mutex == null)
            {
                log.Warn("Another finish run holds the lock; leaving state.json untouched and registering the tasks.");
                Tasks.RegisterFinish(log);
                return ExitCode.Ok;
            }
            try
            {
                FinishState state;
                try
                {
                    state = Json.ReadFile<FinishState>(Paths.State);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException)
                {
                    log.Warn($"state.json unreadable during register-finish ({ex.Message}).");
                    return ExitCode.Ok;
                }
                if (state.Terminal) return ExitCode.Ok;
                state.SetupCompleted = true;
                state.Note(TimelineEntry.Done, $"Setup finished: {Targets.Name(Targets.FromStored(state.Target), state.TargetBuild.ToString())} is running");
                Save(state);
                FileSharingRules.Restore(state.FileSharingRules, log);
                // Windows keeps the previous version only 10 days by default; a restart policy can wait longer than that.
                if (state.Lane == nameof(Lane.Iso)) ExtendRollbackWindow(state, log);
                Tasks.RegisterFinish(log);
                if (state.Lane == nameof(Lane.Iso)) Tasks.RegisterConfirm(log);
                return ExitCode.Ok;
            }
            finally
            {
                mutex.ReleaseMutex();
                mutex.Dispose();
            }
        }

        private static bool LogsWanted()
        {
            var file = new FileInfo(Path.Combine(Paths.WorkDir, RemoteRun.Folder, RemoteRun.LogsWantedFile));
            return RemoteRun.HoldsRestart(file.Exists ? file.LastWriteTimeUtc : (DateTime?)null, DateTime.UtcNow);
        }

        public static int Run(Logger log, bool interactive, bool noRestart)
        {
            if (!File.Exists(Paths.State))
            {
                log.Info("No post-upgrade work is pending.");
                return ExitCode.Ok;
            }
            var mutex = TakeLock(TimeSpan.Zero);
            if (mutex == null)
            {
                log.Info("Another finish run is in progress.");
                return ExitCode.Ok;
            }
            using (mutex)
            {
                try { return RunLocked(log, interactive, noRestart); }
                finally { mutex.ReleaseMutex(); }
            }
        }

        /// <summary>
        /// The finish lock, or null when another run holds it. One that SYSTEM created denies an administrator full access, and
        /// it only exists while that run does: held too.
        /// </summary>
        private static Mutex TakeLock(TimeSpan wait)
        {
            Mutex mutex;
            try
            {
                mutex = new Mutex(false, @"Global\WindowsUpgradeTool.Finish");
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
            try
            {
                if (mutex.WaitOne(wait)) return mutex;
            }
            catch (AbandonedMutexException)
            {
                return mutex;
            }
            mutex.Dispose();
            return null;
        }

        private static int RunLocked(Logger log, bool interactive, bool noRestart)
        {
            FinishState state;
            try
            {
                state = Json.ReadFile<FinishState>(Paths.State);
            }
            catch (Exception ex) when (ex is SerializationException || ex is InvalidCastException || ex is System.Xml.XmlException)
            {
                return DamagedState(ex, log);
            }
            if (state.Terminal)
            {
                // A task left registered (a failed delete, or registered again after the end) stops here for good.
                Tasks.UnregisterFinish(log);
                log.Info($"Post-upgrade stage already finished; see {Paths.Result}.");
                return ExitCode.Ok;
            }

            int attemptsBefore = state.Attempts;
            try
            {
                return Steps(state, log, interactive, noRestart);
            }
            // WMI, a damaged esu.dat or anything else: still one attempt of 72, so the task can't run hourly forever.
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                if (!(ex is ToolException)) log.Detail(ex.ToString());
                // It may have failed before this run counted itself.
                if (state.Attempts == attemptsBefore) state.Attempts++;
                state.LastError = ex.Message;
                Save(state);
                log.Error(ex.Message);
                return state.Attempts >= MaxAttempts
                    ? Terminal(state, "Partial", "Retries exhausted: " + ex.Message, log, SafeWindowsActivated(), state.IsDone(Step.Esu))
                    : ExitCode.Error;
            }
        }

        /// <summary>
        /// state.json can't be read: without it the stage can't go on, so it ends as Failed instead of failing hourly for ever.
        /// The file is kept beside for the logs.
        /// </summary>
        private static int DamagedState(Exception ex, Logger log)
        {
            log.Error($"The post-upgrade state can't be read ({ex.Message}); the stage stops. Check the device and run the upgrade again.");
            var aside = Paths.State + ".damaged";
            Fs.DeleteFileIfExists(aside);
            File.Move(Paths.State, aside);
            Tasks.UnregisterFinish(log);
            DeleteEsuCopies();
            var build = SystemProbe.CurrentBuild(out var ubr);
            Results.Publish(new UpgradeResult
            {
                ComputerName = Environment.MachineName,
                Outcome = "Failed",
                Detail = "The post-upgrade state was damaged; the stage stopped.",
                FinalBuild = $"{build}.{ubr}",
                WindowsActivated = SafeWindowsActivated(),
                FinishedUtc = Json.UtcNow(),
            }, null, log);
            return ExitCode.Failed;
        }

        private static bool SafeWindowsActivated()
        {
            try
            {
                return Licensing.WindowsActivated();
            }
            catch (Exception ex) when (Licensing.IsWmiError(ex))
            {
                return false;
            }
        }

        /// <summary>esu.dat and the copy Setup put in Windows.old with the previous Windows.</summary>
        private static void DeleteEsuCopies()
        {
            Fs.DeleteFileIfExists(Paths.Esu);
            Fs.DeleteFileIfExists(Path.Combine(Paths.SystemDriveRoot, "Windows.old", "ProgramData", Path.GetFileName(Paths.WorkDir), Path.GetFileName(Paths.Esu)));
        }

        private static int Steps(FinishState state, Logger log, bool interactive, bool noRestart)
        {
            var lane = (Lane)Enum.Parse(typeof(Lane), state.Lane);
            var target = Targets.FromStored(state.Target);
            var packagesFile = Path.Combine(Paths.Packages, "packages.json");
            var packages = File.Exists(packagesFile) ? Json.ReadFile<PackageIndex>(packagesFile) : new PackageIndex();
            var latest = packages.FindAll(PackageRoles.LatestLcu);
            var latestDotNet = packages.FindAll(PackageRoles.LatestDotNet);
            bool activationAttempted = false;
            string activationError = null;
            // The window's circles: each install is a part of "Install the updates"; activation is a step of its own.
            string shown = null;
            void Show(string step, int parts = 0)
            {
                if (shown == step) return;
                shown = step;
                log.Step(step, parts);
                Results.PublishProgress(state, step, log);
            }
            int updates = packages.Packages.Count;
            // This run's failures: the planner moves past them now, and the next hourly run tries them again.
            bool baseFailed = false, prepFailed = false, latestFailed = false, latestLcuAttempted = false, dotNetFailed = false;

            for (int round = 0; round < 12; round++)
            {
                var build = SystemProbe.CurrentBuild(out var ubr);
                var decision = FinishPlanner.Next(new FinishInputs
                {
                    Lane = lane,
                    Build = build,
                    Ubr = ubr,
                    LastBootUtc = Native.LastBootUtc(),
                    StagedUtc = FinishPlanner.ParseUtc(state.StartedUtc) ?? DateTime.MinValue,
                    RestartRequestedUtc = FinishPlanner.ParseUtc(state.RestartRequestedUtc),
                    SetupCompleted = lane != Lane.Iso || state.SetupCompleted,
                    SetupIdle = SystemProbe.SetupIdle(),
                    EditionMatches = SystemProbe.EditionIs(state.TargetEdition),
                    BaseLcuDone = state.IsDone(Step.BaseLcu),
                    BaseLcuFailed = baseFailed,
                    HasBaseLcuPackage = packages.Find(PackageRoles.BaseLcu) != null,
                    EsuRequested = state.EsuRequested,
                    // An active ESU shows the preparation update did its job, whatever Windows lists.
                    EsuPrepInstalled = state.EsuRequested && (Licensing.HotfixInstalled(Thresholds.EsuPrepKb) || Licensing.EsuActive()),
                    EsuPrepDone = state.IsDone(Step.EsuPrep),
                    EsuPrepFailed = prepFailed,
                    HasEsuPrepPackage = packages.Find(PackageRoles.EsuPrep) != null,
                    LatestLcuDone = state.IsDone(Step.LatestLcu),
                    LatestLcuFailed = latestFailed,
                    LatestLcuRetried = state.IsDone(Step.LatestLcuRetried),
                    LatestLcuAttempted = latestLcuAttempted,
                    HasLatestLcuPackage = latest.Count > 0,
                    LatestLcuUbr = latest.Select(e => e.Ubr).DefaultIfEmpty(0).Max(),
                    HasLatestDotNetPackage = latestDotNet.Count > 0,
                    LatestDotNetDone = state.IsDone(Step.LatestDotNet),
                    LatestDotNetFailed = dotNetFailed,
                    WindowsActivated = Licensing.WindowsActivated(),
                    EsuActivated = state.IsDone(Step.Esu),
                    ActivationAttempted = activationAttempted,
                    Target = target,
                    TargetBuild = state.TargetBuild,
                });
                log.Detail($"Next step: {decision.Action} {decision.Reason}");

                if (round == 0 && decision.Action != FinishAction.WaitForRestart && decision.Action != FinishAction.WaitForSetup)
                {
                    state.Attempts++;
                    Save(state);
                    log.Info($"Post-upgrade stage, attempt {state.Attempts} ({state.Lane} lane), build {build}.{ubr}.");
                }

                switch (decision.Action)
                {
                    case FinishAction.WaitForRestart:
                        log.Info(decision.Reason);
                        try
                        {
                            if (!interactive && LogsWanted())
                            {
                                log.Info("The computer that started this upgrade is still copying the logs; the restart waits for it.");
                                return ExitCode.Ok;
                            }
                            if (!interactive)
                            {
                                // The hourly task restarts as soon as the policy allows, e.g. once the user has signed out.
                                var why = lane == Lane.Iso && !state.SetupCompleted ? "finish upgrading Windows" : "finish installing updates";
                                Results.PublishProgress(state, "Waiting for a restart to " + why, log);
                                if (!noRestart) Restarts.Unattended(state, why, log);
                                return ExitCode.Ok;
                            }
                            if (!noRestart && Ui.Confirm("Restart now?")) Tasks.Restart(log, 15, "continue the post-upgrade steps");
                        }
                        catch (ToolException ex)
                        {
                            log.Warn(ex.Message);
                        }
                        return ExitCode.RestartRequired;

                    case FinishAction.WaitForSetup:
                        log.Info(decision.Reason);
                        return ExitCode.Ok;

                    case FinishAction.Fail:
                        // Back on the Windows it came from: setuprollback.cmd reports that too, with Setup's reason, unless it didn't run.
                        return Terminal(state, lane == Lane.Iso && build == state.SourceBuild && state.TargetBuild != state.SourceBuild ? "RolledBack" : "Failed", decision.Reason, log);

                    case FinishAction.InstallBaseLcu:
                        Show(FinishSteps.Install, updates);
                        var baseResult = TryInstall(state, Step.BaseLcu, packages.Find(PackageRoles.BaseLcu), log);
                        baseFailed = baseResult == null;
                        if (NeedsRestart(baseResult, ubr, Thresholds.EsuReadyUbr)) return RequestRestart(state, log, interactive, noRestart);
                        break;

                    case FinishAction.InstallEsuPrep:
                        Show(FinishSteps.Install, updates);
                        // Microsoft: KB5072653 is followed by a restart before ESU activation.
                        var prepResult = TryInstall(state, Step.EsuPrep, packages.Find(PackageRoles.EsuPrep), log);
                        prepFailed = prepResult == null;
                        if (prepResult == PackageResult.Installed || prepResult == PackageResult.RestartRequired)
                            return RequestRestart(state, log, interactive, noRestart);
                        break;

                    case FinishAction.InstallLatestLcu:
                        Show(FinishSteps.Install, updates);
                        bool isRetry = state.IsDone(Step.LatestLcu);
                        latestLcuAttempted = true;
                        bool restart = false;
                        try
                        {
                            int latestUbr = latest.Select(e => e.Ubr).DefaultIfEmpty(0).Max();
                            foreach (var entry in latest) restart |= NeedsRestart(Install(state, null, entry, log), ubr, latestUbr);
                            if (isRetry) state.MarkDone(Step.LatestLcuRetried);
                            state.MarkDone(Step.LatestLcu);
                        }
                        catch (ToolException ex)
                        {
                            log.Warn(ex.Message + " Carrying on; the next hourly run tries again.");
                            latestFailed = true;
                        }
                        Save(state);
                        if (restart) return RequestRestart(state, log, interactive, noRestart);
                        break;

                    case FinishAction.InstallLatestDotNet:
                        Show(FinishSteps.Install, updates);
                        // One file per .NET version (4.8, 4.8.1): the one this Windows doesn't have reports that it doesn't apply.
                        bool dotNetRestart = false;
                        try
                        {
                            foreach (var entry in latestDotNet) dotNetRestart |= Install(state, null, entry, log) == PackageResult.RestartRequired;
                            state.MarkDone(Step.LatestDotNet);
                        }
                        catch (ToolException ex)
                        {
                            log.Warn(ex.Message + " Carrying on; the next hourly run tries again.");
                            dotNetFailed = true;
                        }
                        Save(state);
                        if (dotNetRestart) return RequestRestart(state, log, interactive, noRestart);
                        break;

                    case FinishAction.Activate:
                        Show(FinishSteps.Activate(state.EsuRequested && Targets.HasEsu(target)));
                        if (lane == Lane.Iso) ExtendRollbackWindow(state, log);
                        activationError = ActivateWindows(log);
                        if (state.EsuRequested && Targets.HasEsu(target) && !state.IsDone(Step.Esu) && decision.EsuBlockedReason == null)
                            ActivateEsu(state, log);
                        activationAttempted = true;
                        break;

                    case FinishAction.Complete:
                        if (lane == Lane.Iso) ExtendRollbackWindow(state, log);
                        bool windowsActivated = Licensing.WindowsActivated();
                        bool esuActivated = state.IsDone(Step.Esu);
                        if (decision.Pending != null)
                        {
                            if (state.Attempts >= MaxAttempts)
                                return Terminal(state, "Partial", "Retries exhausted: " + decision.Pending, log, windowsActivated, esuActivated);
                            state.LastError = decision.Pending;
                            state.Waiting = FinishWaits.Words(decision.Pending, activationError);
                            Save(state);
                            Results.PublishProgress(state, state.Waiting, log);
                            log.Warn($"Not finished yet ({decision.Pending}); the task retries hourly.");
                            return ExitCode.Ok;
                        }
                        if (decision.Shortfall != null) return Terminal(state, "Partial", decision.Shortfall, log, windowsActivated, esuActivated);
                        return Terminal(state, "Success", Targets.Name(target, state.TargetBuild.ToString()) + (state.EsuRequested ? ", Windows and ESU activated." : ", Windows activated."), log,
                            windowsActivated, esuActivated);
                }
            }
            throw new ToolException("Post-upgrade steps didn't settle after several rounds; see the log.");
        }

        /// <summary>
        /// Null when it failed: the failure is noted and the planner moves on, so an update that won't install doesn't hold up
        /// Windows activation; the next run tries again.
        /// </summary>
        private static PackageResult? TryInstall(FinishState state, string step, PackageEntry entry, Logger log)
        {
            try
            {
                return Install(state, step, entry, log);
            }
            catch (ToolException ex)
            {
                log.Warn($"{entry.Describe()} didn't install: {ex.Message}");
                state.Note(TimelineEntry.Failed, $"{entry.Title} didn't install");
                Save(state);
                return null;
            }
        }

        /// <summary>
        /// The build only moves at a restart: an update that installed (or was already installed, waiting for one) needs it
        /// before the build can show it took.
        /// </summary>
        private static bool NeedsRestart(PackageResult? result, int ubrNow, int ubrExpected) =>
            result == PackageResult.RestartRequired || (result == PackageResult.Installed && ubrNow < ubrExpected);

        private static void ExtendRollbackWindow(FinishState state, Logger log)
        {
            if (state.IsDone(Step.UninstallWindow)) return;
            var r = Proc.Dism("/Online /Set-OSUninstallWindow /Value:30", log);
            if (r.ExitCode != 0)
            {
                // Retried at the next run: only a success is final.
                log.Warn($"Couldn't extend the rollback window yet ({r.Hex}).");
                return;
            }
            log.Info("Rollback window set to 30 days.");
            state.MarkDone(Step.UninstallWindow);
            Save(state);
        }

        private static PackageResult Install(FinishState state, string step, PackageEntry entry, Logger log)
        {
            var file = Path.Combine(Paths.Packages, entry.File);
            log.Info($"Installing {entry.Describe()}…");
            var result = PackageInstaller.Online(file, log, allowNotApplicable: true, label: "Installing " + entry.ShortName());
            log.Info($"  {result}");
            state.Note(TimelineEntry.Done, result == PackageResult.NotApplicable ? entry.Title + " doesn't apply to this device" : "Installed " + entry.Title);
            if (step != null) state.MarkDone(step);
            Save(state);
            return result;
        }

        private static int RequestRestart(FinishState state, Logger log, bool interactive, bool noRestart)
        {
            state.RestartRequestedUtc = Json.UtcNow();
            state.Waiting = null;
            Save(state);
            try
            {
                if (noRestart) log.Info("Restart when convenient; the task continues afterwards (or run 'WindowsUpgradeTool finish').");
                else if (!interactive)
                {
                    if (Environment.GetEnvironmentVariable(RemoteEvents.Variable) == "1")
                    {
                        var remoteDir = Path.Combine(Paths.WorkDir, RemoteRun.Folder);
                        Directory.CreateDirectory(remoteDir);
                        File.WriteAllText(Path.Combine(remoteDir, RemoteRun.LogsWantedFile), "");
                        Results.PublishProgress(state, "Waiting for a restart to finish installing updates", log);
                        log.Info("The computer that started this run copies the logs, then sees to the restart to finish installing updates. Without it, this device restarts once its policy allows (checked hourly).");
                        return ExitCode.RestartRequired;
                    }
                    Results.PublishProgress(state, "Waiting for a restart to finish installing updates", log);
                    Restarts.Unattended(state, "finish installing updates", log);
                }
                else if (Ui.Confirm("Updates need a restart. Restart now?")) Tasks.Restart(log, 15, "finish installing updates");
                else log.Info("Restart when convenient; the task continues afterwards (or run 'WindowsUpgradeTool finish').");
            }
            catch (ToolException ex)
            {
                log.Warn(ex.Message + " Restart when convenient; the task continues afterwards.");
            }
            return ExitCode.RestartRequired;
        }

        /// <summary>What Windows said when it couldn't; null when it's activated.</summary>
        private static string ActivateWindows(Logger log)
        {
            if (Licensing.WindowsActivated()) return null;
            try
            {
                Ui.Progress("Activating Windows", null);
                Licensing.ActivateWindows();
            }
            catch (Exception ex) when (Licensing.IsWmiError(ex))
            {
                log.Warn("Windows activation failed: " + Licensing.Describe(ex));
                return Licensing.Describe(ex);
            }
            if (!Licensing.WindowsActivated()) return "";
            log.Success("Windows activated.");
            return null;
        }

        private static bool ActivateEsu(FinishState state, Logger log)
        {
            if (Licensing.EsuActive())
            {
                log.Info("ESU is already active.");
                state.MarkDone(Step.Esu);
                Save(state);
                DeleteEsuCopies();
                return true;
            }
            if (!File.Exists(Paths.Esu))
            {
                log.Warn("esu.dat is missing; ESU can't be activated by this tool.");
                return false;
            }
            // ESU is cumulative: every year is installed and activated, Year 1 first. One year failing doesn't stop the
            // others; what counts is the year in effect (or the last one on the media).
            List<EsuKey> keys;
            try
            {
                keys = EsuFlow.ReadKeys(File.ReadAllText(Paths.Esu));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is FormatException
                                       || ex is CryptographicException || ex is SerializationException)
            {
                log.Warn($"esu.dat can't be read ({ex.Message}); ESU can't be activated by this tool.");
                return false;
            }
            bool allLicensed = true;
            // As Set-WindowsESU does: the activation addresses first, so a blocked one is named before activation fails on it.
            List<EndpointResult> endpoints = null;
            if (keys.Any(k => !Licensing.IsEsuYearActive(k.Year)))
            {
                Ui.Progress("Checking Microsoft's activation addresses", null);
                endpoints = ActivationEndpoints.Test(log);
                var unreachable = endpoints.Where(e => !e.Ok).ToList();
                if (unreachable.Count > 0) log.Warn(EsuStatus.Unreachable(unreachable) + " Trying anyway.");
            }
            foreach (var key in keys)
            {
                if (Licensing.IsEsuYearActive(key.Year)) continue;
                Ui.Progress($"Activating ESU Year {key.Year}", null);
                try
                {
                    if (!Licensing.HasKey(key.ActivationId))
                    {
                        Licensing.InstallProductKey(key.Mak);
                        log.Info($"ESU Year {key.Year} key {Keys.Mask(key.Mak)} installed.");
                    }
                    Licensing.Activate(key.ActivationId);
                }
                catch (Exception ex) when (Licensing.IsWmiError(ex) || ex is ToolException)
                {
                    log.Warn($"ESU Year {key.Year} activation failed: " + (ex is ToolException ? ex.Message : Licensing.Describe(ex)));
                }
                if (Licensing.IsEsuYearActive(key.Year)) log.Success($"ESU Year {key.Year} activated.");
                else allLicensed = false;
            }
            // Why a year didn't activate, in the log: no key, the licence's state, unreachable activation addresses, and the
            // Installation ID for phone activation.
            if (!allLicensed)
            {
                try
                {
                    EsuDiagnosis.WhyNotActive(keys.Where(k => !Licensing.IsEsuYearActive(k.Year)).Select(k => k.Year), log, out _, endpoints);
                }
                catch (Exception ex) when (Licensing.IsWmiError(ex))
                {
                    log.Warn("Why ESU didn't activate couldn't be read: " + Licensing.Describe(ex));
                }
            }
            // The year in effect is what protects the device: media with older years only isn't enough.
            int yearNow = Math.Max(1, Keys.EsuYearFor(DateTime.Today));
            if (!Licensing.EsuActive())
            {
                var inEffect = keys.FirstOrDefault(k => k.Year == yearNow);
                if (inEffect == null && !Licensing.IsEsuYearActive(yearNow))
                {
                    log.Warn($"The media has no ESU key for Year {yearNow}, which is in effect. Build the ISO again with the Year {yearNow} key.");
                    return false;
                }
                if (inEffect != null && !Licensing.IsLicensed(inEffect.ActivationId)) return false;
            }
            if (!allLicensed) log.Warn($"ESU Year {yearNow} is active, but an earlier year didn't activate; see the log.");

            state.MarkDone(Step.Esu);
            Save(state);
            try
            {
                Licensing.ClearKeyFromRegistry();
            }
            catch (Exception ex) when (Licensing.IsWmiError(ex))
            {
                log.Warn("Couldn't clear the key from the registry: " + Licensing.Describe(ex));
            }
            DeleteEsuCopies();
            return true;
        }

        private static int Terminal(FinishState state, string outcome, string detail, Logger log, bool windowsActivated = false, bool esuActivated = false)
        {
            try
            {
                DeleteEsuCopies();
                Fs.DeleteDirectoryIfExists(Paths.Packages);
                Fs.DeleteDirectoryIfExists(Paths.MediaCache);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                log.Warn("Couldn't remove staged files: " + ex.Message);
            }
            UpgradeFlow.ClearPreflightCache();
            Tasks.UnregisterFinish(log);
            var build = SystemProbe.CurrentBuild(out var ubr);
            state.Terminal = true;
            if (windowsActivated) state.Note(TimelineEntry.Done, esuActivated ? "Windows and ESU activated" : "Windows activated");
            state.Note(outcome == "Success" ? TimelineEntry.Done : TimelineEntry.Failed, outcome == "Success" ? $"Finished at {build}.{ubr}" : detail);
            Save(state);
            Results.Publish(new UpgradeResult
            {
                ComputerName = state.ComputerName,
                Outcome = outcome,
                Detail = detail,
                Lane = state.Lane,
                SourceEdition = state.SourceEdition,
                SourceBuild = $"{state.SourceBuild}.{state.SourceUbr}",
                TargetEdition = state.TargetEdition,
                FinalBuild = $"{build}.{ubr}",
                WindowsActivated = windowsActivated,
                EsuActivated = esuActivated,
                StartedUtc = state.StartedUtc,
                FinishedUtc = Json.UtcNow(),
                Timeline = state.Timeline,
                Target = Targets.FromStored(state.Target).ToString(),
                Blocks = state.Blocks,
            }, state.ResultShare, log);
            return outcome == "Success" ? ExitCode.Ok : ExitCode.Failed;
        }

        private static void Save(FinishState state) => Json.WriteFileAtomic(Paths.State, state);
    }
}
