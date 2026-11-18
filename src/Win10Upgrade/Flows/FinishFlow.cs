using System;
using System.IO;
using System.Linq;
using System.Threading;
using Win10Upgrade.Core;
using Win10Upgrade.Platform;

namespace Win10Upgrade.Flows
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
            public const string LatestLcuFailed = "LatestLcuFailed";
            public const string LatestLcuRetried = "LatestLcuRetried";
            public const string Esu = "Esu";
        }

        /// <summary>
        /// Called by setupcomplete.cmd: only registers the tasks, so Setup isn't held up by activation timeouts. The confirm
        /// task opens the window at the first administrator logon so the operator can approve removing Windows.old.
        /// </summary>
        public static int RegisterOnly(Logger log)
        {
            if (!File.Exists(Paths.State)) return ExitCode.Ok;
            var state = Json.ReadFile<FinishState>(Paths.State);
            state.SetupCompleted = true;
            state.Note(TimelineEntry.Done, $"Setup finished: {Targets.Name(Targets.FromStored(state.Target))} is running");
            Json.WriteFile(Paths.State, state);
            Tasks.RegisterFinish(log);
            if (state.Lane == nameof(Lane.Iso)) Tasks.RegisterConfirm(log);
            return ExitCode.Ok;
        }

        public static int Run(Logger log, bool interactive, bool noRestart)
        {
            if (!File.Exists(Paths.State))
            {
                log.Info("No post-upgrade work is pending.");
                return ExitCode.Ok;
            }
            using (var mutex = new Mutex(false, @"Global\WindowsUpgradeTool.Finish"))
            {
                bool owned;
                try { owned = mutex.WaitOne(0); }
                catch (AbandonedMutexException) { owned = true; }
                if (!owned)
                {
                    log.Info("Another finish run is in progress.");
                    return ExitCode.Ok;
                }
                try { return RunLocked(log, interactive, noRestart); }
                finally { mutex.ReleaseMutex(); }
            }
        }

        private static int RunLocked(Logger log, bool interactive, bool noRestart)
        {
            var state = Json.ReadFile<FinishState>(Paths.State);
            if (state.Terminal)
            {
                log.Info($"Post-upgrade stage already finished; see {Paths.Result}.");
                return ExitCode.Ok;
            }

            try
            {
                return Steps(state, log, interactive, noRestart);
            }
            catch (ToolException ex)
            {
                state.LastError = ex.Message;
                Save(state);
                log.Error(ex.Message);
                return state.Attempts >= MaxAttempts
                    ? Terminal(state, "Partial", "Retries exhausted: " + ex.Message, log)
                    : ExitCode.Error;
            }
        }

        private static int Steps(FinishState state, Logger log, bool interactive, bool noRestart)
        {
            var lane = (Lane)Enum.Parse(typeof(Lane), state.Lane);
            var target = Targets.FromStored(state.Target);
            var packagesFile = Path.Combine(Paths.Packages, "packages.json");
            var packages = File.Exists(packagesFile) ? Json.ReadFile<PackageIndex>(packagesFile) : new PackageIndex();

            for (int round = 0; round < 8; round++)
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
                    BaseLcuDone = state.IsDone(Step.BaseLcu),
                    HasBaseLcuPackage = packages.Find(PackageRoles.BaseLcu) != null,
                    EsuRequested = state.EsuRequested,
                    EsuPrepInstalled = state.EsuRequested && Licensing.HotfixInstalled(Thresholds.EsuPrepKb),
                    EsuPrepDone = state.IsDone(Step.EsuPrep),
                    HasEsuPrepPackage = packages.Find(PackageRoles.EsuPrep) != null,
                    LatestLcuDone = state.IsDone(Step.LatestLcu) || state.IsDone(Step.LatestLcuFailed),
                    HasLatestLcuPackage = packages.Find(PackageRoles.LatestLcu) != null,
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
                        if (!interactive)
                        {
                            // The hourly task restarts as soon as the policy allows, e.g. once the user has signed out.
                            if (!noRestart) Restarts.Unattended(state, lane == Lane.Iso && !state.SetupCompleted ? "finish upgrading Windows" : "finish installing updates", log);
                            return ExitCode.Ok;
                        }
                        if (!noRestart && Ui.Confirm("Restart now?")) Tasks.Restart(log, 15, "continue the post-upgrade steps");
                        return ExitCode.RestartRequired;

                    case FinishAction.WaitForSetup:
                        log.Info(decision.Reason);
                        return ExitCode.Ok;

                    case FinishAction.Fail:
                        return Terminal(state, "Failed", decision.Reason, log);

                    case FinishAction.InstallBaseLcu:
                        if (Install(state, Step.BaseLcu, packages.Find(PackageRoles.BaseLcu), log)) return RequestRestart(state, log, interactive, noRestart);
                        break;

                    case FinishAction.InstallEsuPrep:
                        if (Install(state, Step.EsuPrep, packages.Find(PackageRoles.EsuPrep), log)) return RequestRestart(state, log, interactive, noRestart);
                        break;

                    case FinishAction.InstallLatestLcu:
                        bool restart = false;
                        try
                        {
                            foreach (var entry in packages.FindAll(PackageRoles.LatestLcu)) restart |= Install(state, null, entry, log);
                            state.MarkDone(Step.LatestLcu);
                        }
                        catch (ToolException ex)
                        {
                            // An ESU-era LCU may need the ESU licence. Never let it hold up KB5066791 (the fallback) or
                            // activation: carry on and retry it once ESU is active (Windows 11: once Windows is activated).
                            log.Warn(ex.Message + (Targets.HasEsu(target) ? " Carrying on; it's tried again after ESU activation." : " Carrying on; it's tried again after activation."));
                            state.MarkDone(Step.LatestLcuFailed);
                        }
                        Save(state);
                        if (restart) return RequestRestart(state, log, interactive, noRestart);
                        break;

                    default:
                        if (lane == Lane.Iso) ExtendRollbackWindow(state, log);
                        return Activate(state, decision.EsuBlockedReason, packages, log, interactive, noRestart);
                }
            }
            throw new ToolException("Post-upgrade steps didn't settle after several rounds; see the log.");
        }

        private static int Activate(FinishState state, string esuBlockedReason, PackageIndex packages, Logger log, bool interactive, bool noRestart)
        {
            bool windowsActivated = ActivateWindows(log);
            bool esuActivated = state.IsDone(Step.Esu);
            if (state.EsuRequested && !esuActivated && esuBlockedReason == null)
                esuActivated = ActivateEsu(state, log);

            bool esuSatisfied = !state.EsuRequested || esuActivated;
            if (windowsActivated && esuSatisfied && state.IsDone(Step.LatestLcuFailed) && !state.IsDone(Step.LatestLcuRetried))
            {
                state.MarkDone(Step.LatestLcuRetried);
                Save(state);
                try
                {
                    bool restart = false;
                    foreach (var entry in packages.FindAll(PackageRoles.LatestLcu)) restart |= Install(state, null, entry, log);
                    state.MarkDone(Step.LatestLcu);
                    Save(state);
                    if (restart) return RequestRestart(state, log, interactive, noRestart);
                }
                catch (ToolException ex)
                {
                    log.Warn(ex.Message + " Leaving it to WSUS or Windows Update.");
                }
            }
            if (windowsActivated && esuSatisfied)
                return Terminal(state, "Success", Targets.FromStored(state.Target) == Target.Win11
                        ? "Windows 11 26H2, Windows activated."
                        : state.EsuRequested ? "22H2, Windows and ESU activated." : "22H2, Windows activated.", log,
                    windowsActivated, esuActivated);

            var pending = esuBlockedReason ?? (!esuSatisfied ? "ESU activation pending" : "Windows activation pending");
            if (state.Attempts >= MaxAttempts)
                return Terminal(state, "Partial", "Retries exhausted: " + pending, log, windowsActivated, esuActivated);

            state.LastError = pending;
            Save(state);
            log.Warn($"Not finished yet ({pending}); the task retries hourly.");
            return ExitCode.Ok;
        }

        private static void ExtendRollbackWindow(FinishState state, Logger log)
        {
            if (state.IsDone(Step.UninstallWindow)) return;
            var r = Proc.Dism("/Online /Set-OSUninstallWindow /Value:30", log);
            if (r.ExitCode == 0) log.Info("Rollback window set to 30 days.");
            else log.Warn($"Couldn't extend the rollback window ({r.Hex}).");
            state.MarkDone(Step.UninstallWindow);
            Save(state);
        }

        /// <summary>Returns true when the package needs a restart before the next step.</summary>
        private static bool Install(FinishState state, string step, PackageEntry entry, Logger log)
        {
            var file = Path.Combine(Paths.Packages, entry.File);
            log.Info($"Installing {entry.Title}…");
            var result = PackageInstaller.Online(file, log, allowNotApplicable: true);
            log.Info($"  {result}");
            state.Note(TimelineEntry.Done, "Installed " + entry.Title);
            if (step != null) state.MarkDone(step);
            Save(state);
            return result == PackageResult.RestartRequired;
        }

        private static int RequestRestart(FinishState state, Logger log, bool interactive, bool noRestart)
        {
            state.RestartRequestedUtc = Json.UtcNow();
            Save(state);
            if (noRestart) log.Info("Restart when convenient; the task continues afterwards (or run 'WindowsUpgradeTool finish').");
            else if (!interactive) Restarts.Unattended(state, "finish installing updates", log);
            else if (Ui.Confirm("Updates need a restart. Restart now?")) Tasks.Restart(log, 15, "finish installing updates");
            else log.Info("Restart when convenient; the task continues afterwards (or run 'WindowsUpgradeTool finish').");
            return ExitCode.RestartRequired;
        }

        private static bool ActivateWindows(Logger log)
        {
            if (Licensing.WindowsActivated()) return true;
            try
            {
                Licensing.ActivateWindows();
            }
            catch (Exception ex) when (Licensing.IsWmiError(ex))
            {
                log.Warn("Windows activation failed: " + Licensing.Describe(ex));
                return false;
            }
            bool ok = Licensing.WindowsActivated();
            if (ok) log.Success("Windows activated.");
            return ok;
        }

        private static bool ActivateEsu(FinishState state, Logger log)
        {
            if (!File.Exists(Paths.Esu))
            {
                log.Warn("esu.dat is missing; ESU can't be activated by this tool.");
                return false;
            }
            // ESU is cumulative: every year is installed and activated, Year 1 first. One year failing doesn't stop the
            // others; what counts is the year in effect (or the last one on the media).
            var keys = EsuBlob.Unprotect(File.ReadAllText(Paths.Esu));
            bool allLicensed = true;
            foreach (var key in keys)
            {
                if (Licensing.IsLicensed(key.ActivationId)) continue;
                try
                {
                    if (!Licensing.HasKey(key.ActivationId))
                    {
                        Licensing.InstallProductKey(key.Mak);
                        log.Info($"ESU Year {key.Year} key {Keys.Mask(key.Mak)} installed.");
                    }
                    Licensing.Activate(key.ActivationId);
                }
                catch (Exception ex) when (Licensing.IsWmiError(ex))
                {
                    log.Warn($"ESU Year {key.Year} activation failed: " + Licensing.Describe(ex));
                }
                if (Licensing.IsLicensed(key.ActivationId)) log.Success($"ESU Year {key.Year} activated.");
                else allLicensed = false;
            }
            var inEffect = keys.Last(k => k.Year <= Math.Max(1, Keys.EsuYearFor(DateTime.Today)));
            if (!Licensing.IsLicensed(inEffect.ActivationId)) return false;
            if (!allLicensed) log.Warn($"ESU Year {inEffect.Year} is active, but an earlier year didn't activate; see the log.");

            Licensing.ClearKeyFromRegistry();
            File.Delete(Paths.Esu);
            state.MarkDone(Step.Esu);
            Save(state);
            return true;
        }

        private static int Terminal(FinishState state, string outcome, string detail, Logger log, bool windowsActivated = false, bool esuActivated = false)
        {
            Fs.DeleteFileIfExists(Paths.Esu);
            Fs.DeleteDirectoryIfExists(Paths.Packages);
            Fs.DeleteDirectoryIfExists(Paths.MediaCache);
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
            }, state.ResultShare, log);
            return outcome == "Success" ? ExitCode.Ok : ExitCode.Failed;
        }

        private static void Save(FinishState state) => Json.WriteFile(Paths.State, state);
    }
}
