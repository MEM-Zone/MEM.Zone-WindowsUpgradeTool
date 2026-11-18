using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Win10Upgrade.Core;
using Win10Upgrade.Platform;

namespace Win10Upgrade.Flows
{
    /// <summary>
    /// Post-upgrade stage, resumable: the scheduled task runs it at boot and hourly ('finish /Yes'), and
    /// 'Win10Upgrade finish' runs it by hand. FinishPlanner picks each step; this class carries it out.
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
            Tasks.RegisterFinish(log);
            if (Json.ReadFile<FinishState>(Paths.State).Lane == nameof(Lane.Iso)) Tasks.RegisterConfirm(log);
            return ExitCode.Ok;
        }

        public static int Run(Logger log, bool interactive, bool noRestart)
        {
            if (!File.Exists(Paths.State))
            {
                log.Info("No post-upgrade work is pending.");
                return ExitCode.Ok;
            }
            using (var mutex = new Mutex(false, @"Global\Win10Upgrade.Finish"))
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
                    BaseLcuDone = state.IsDone(Step.BaseLcu),
                    HasBaseLcuPackage = packages.Find(PackageRoles.BaseLcu) != null,
                    EsuRequested = state.EsuRequested,
                    EsuPrepInstalled = state.EsuRequested && Licensing.HotfixInstalled(Thresholds.EsuPrepKb),
                    EsuPrepDone = state.IsDone(Step.EsuPrep),
                    HasEsuPrepPackage = packages.Find(PackageRoles.EsuPrep) != null,
                    LatestLcuDone = state.IsDone(Step.LatestLcu) || state.IsDone(Step.LatestLcuFailed),
                    HasLatestLcuPackage = packages.Find(PackageRoles.LatestLcu) != null,
                });
                log.Detail($"Next step: {decision.Action} {decision.Reason}");

                if (round == 0 && decision.Action != FinishAction.WaitForRestart)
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
                            if (!noRestart && UnattendedRestartAllowed(state, log)) Tasks.Restart(log, 120, "continue the post-upgrade steps");
                            return ExitCode.Ok;
                        }
                        if (!noRestart && Ui.Confirm("Restart now?")) Tasks.Restart(log, 15, "continue the post-upgrade steps");
                        return ExitCode.RestartRequired;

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
                            // activation: carry on and retry it once ESU is active.
                            log.Warn(ex.Message + " Carrying on; it's tried again after ESU activation.");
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
                return Terminal(state, "Success", state.EsuRequested ? "22H2, Windows and ESU activated." : "22H2, Windows activated.", log,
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
            if (step != null) state.MarkDone(step);
            Save(state);
            return result == PackageResult.RestartRequired;
        }

        private static int RequestRestart(FinishState state, Logger log, bool interactive, bool noRestart)
        {
            state.RestartRequestedUtc = Json.UtcNow();
            Save(state);
            if (noRestart) log.Info("Restart when convenient; the task continues afterwards (or run 'Win10Upgrade finish').");
            else if (!interactive)
            {
                if (UnattendedRestartAllowed(state, log)) Tasks.Restart(log, 120, "finish installing updates");
            }
            else if (Ui.Confirm("Updates need a restart. Restart now?")) Tasks.Restart(log, 15, "finish installing updates");
            else log.Info("Restart when convenient; the task continues afterwards (or run 'Win10Upgrade finish').");
            return ExitCode.RestartRequired;
        }

        /// <summary>The ISO's restart policy against who is signed in (any session with Explorer, remote ones included).</summary>
        private static bool UnattendedRestartAllowed(FinishState state, Logger log)
        {
            bool signedIn = false;
            foreach (var explorer in Process.GetProcessesByName("explorer"))
                using (explorer) signedIn |= explorer.SessionId != 0;
            if (RestartPolicy.AllowsNow(state.UnattendedRestart, signedIn)) return true;
            log.Info(state.UnattendedRestart == RestartPolicy.Never
                ? "Waiting for the device to be restarted; this ISO doesn't let the task restart it."
                : "Someone is signed in, so the task restarts the device once nobody is (it checks hourly), or continues after the next restart.");
            return false;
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
            state.Terminal = true;
            Save(state);
            var build = SystemProbe.CurrentBuild(out var ubr);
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
            }, state.ResultShare, log);
            return outcome == "Success" ? ExitCode.Ok : ExitCode.Failed;
        }

        private static void Save(FinishState state) => Json.WriteFile(Paths.State, state);
    }
}
