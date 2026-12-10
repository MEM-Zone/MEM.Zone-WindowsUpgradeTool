using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace WindowsUpgradeTool.Core
{
    public enum FinishAction { WaitForRestart, WaitForSetup, Fail, InstallBaseLcu, InstallEsuPrep, InstallLatestLcu, InstallLatestDotNet, Activate, Complete }

    public sealed class FinishInputs
    {
        public Lane Lane { get; set; }
        public int Build { get; set; }
        public int Ubr { get; set; }
        public DateTime LastBootUtc { get; set; }
        public DateTime StagedUtc { get; set; }
        public DateTime? RestartRequestedUtc { get; set; }
        /// <summary>ISO lane: setupcomplete.cmd has run. Always true on the other lanes.</summary>
        public bool SetupCompleted { get; set; } = true;
        /// <summary>Windows' own setup flags are clear (SystemSetupInProgress and OOBEInProgress are 0).</summary>
        public bool SetupIdle { get; set; } = true;
        /// <summary>The running edition is the one the upgrade aimed for; a rolled-back Home-to-Pro upgrade keeps the build but not Pro.</summary>
        public bool EditionMatches { get; set; } = true;
        public bool BaseLcuDone { get; set; }
        /// <summary>This run only: the next hourly run tries again.</summary>
        public bool BaseLcuFailed { get; set; }
        public bool HasBaseLcuPackage { get; set; }
        public bool EsuRequested { get; set; }
        public bool EsuPrepInstalled { get; set; }
        public bool EsuPrepDone { get; set; }
        public bool EsuPrepFailed { get; set; }
        public bool HasEsuPrepPackage { get; set; }
        /// <summary>Installed, or failed to install: either way it has had its turn.</summary>
        public bool LatestLcuDone { get; set; }
        public bool LatestLcuRetried { get; set; }
        /// <summary>This run only: prevents retrying a NotApplicable LCU back-to-back in the same run without a restart.</summary>
        public bool LatestLcuAttempted { get; set; }
        /// <summary>This run only, like <see cref="BaseLcuFailed"/>.</summary>
        public bool LatestLcuFailed { get; set; }
        public bool HasLatestLcuPackage { get; set; }
        /// <summary>The UBR the newest LCU brings; 0 when unknown.</summary>
        public int LatestLcuUbr { get; set; }
        /// <summary>Windows 10's newest .NET Framework update, an ESU update like the newest LCU.</summary>
        public bool HasLatestDotNetPackage { get; set; }
        public bool LatestDotNetDone { get; set; }
        /// <summary>This run only, like <see cref="BaseLcuFailed"/>.</summary>
        public bool LatestDotNetFailed { get; set; }
        public bool WindowsActivated { get; set; }
        public bool EsuActivated { get; set; }
        /// <summary>Activation already ran in this run: don't loop on an activation that can't succeed yet.</summary>
        public bool ActivationAttempted { get; set; }
        public Target Target { get; set; } = Target.Win10;
        /// <summary>The build the chosen image brings; 0 for the target's default.</summary>
        public int TargetBuild { get; set; }

        public int ExpectedBuild => TargetBuild != 0 ? TargetBuild : Targets.Build(Target);
    }

    public sealed class FinishDecision
    {
        public FinishAction Action { get; set; }
        public string Reason { get; set; }
        /// <summary>Set when ESU can't be activated yet; Windows activation still proceeds.</summary>
        public string EsuBlockedReason { get; set; }
        /// <summary>Complete: what's still missing, to retry hourly; null when there's nothing left to wait for.</summary>
        public string Pending { get; set; }
        /// <summary>Complete: done, but short of the newest cumulative update.</summary>
        public string Shortfall { get; set; }
    }

    /// <summary>
    /// Decides the next post-upgrade step from the device state. Restarts are detected from the last boot time. Windows 10
    /// follows Microsoft's ESU order: KB5066791 or later, then KB5072653 and a restart, then activation (Windows by KMS, ESU
    /// by MAK), and only after a successful ESU activation the newest cumulative and .NET updates, which are ESU updates and
    /// fail without the licence. Without ESU, Windows 10 stops at KB5066791. Windows 11 has no ESU: the newest cumulative
    /// update when the image lacked it, and activation.
    /// </summary>
    /// <summary>The post-upgrade stage's steps, by name: the window's plan and the stage's own steps must match.</summary>
    public static class FinishSteps
    {
        public const string Install = "Install the updates";

        public static string Activate(bool esu) => esu ? "Activate ESU" : "Activate Windows";

        /// <summary>A run that finishes right away: the steps before, preparing, installing (when there's anything) and activating.</summary>
        public static List<string> Plan(IEnumerable<string> before, int updates, bool esu)
        {
            var steps = before.Concat(new[] { "Prepare the device" }).ToList();
            if (updates > 0) steps.Add(Install);
            steps.Add(Activate(esu));
            return steps;
        }
    }

    /// <summary>What an upgraded device still waits for, in words.</summary>
    public static class FinishWaits
    {
        /// <param name="pending">FinishDecision.Pending: "Windows activation pending".</param>
        /// <param name="activationError">What Windows said when it couldn't activate, with its code.</param>
        public static string Words(string pending, string activationError)
        {
            var why = pending.StartsWith("Windows activation", System.StringComparison.Ordinal) ? Activation(activationError) : null;
            return char.ToUpperInvariant(pending[0]) + pending.Substring(1) + (why == null ? "" : ": " + why) + ". Tried again every hour.";
        }

        private static string Activation(string error)
        {
            if (error == null) return null;
            bool Is(string code) => error.IndexOf(code, System.StringComparison.OrdinalIgnoreCase) >= 0;
            return Is("8007232B") || Is("8007232A") || Is("8007251D") ? "no activation server (KMS) was found in DNS"
                : Is("C004F074") || Is("80072EE2") || Is("800706BA") ? "the activation server (KMS) doesn't respond"
                : Is("C004F038") ? "the activation server (KMS) has fewer than 25 clients so far"
                : null;
        }
    }

    public static class FinishPlanner
    {
        public static FinishDecision Next(FinishInputs i)
        {
            if (i.RestartRequestedUtc.HasValue && i.LastBootUtc <= i.RestartRequestedUtc.Value)
                return new FinishDecision { Action = FinishAction.WaitForRestart, Reason = "Updates are waiting for a restart." };

            // ISO lane before setupcomplete.cmd: the task only waits, so it never installs or restarts during Setup's last phases.
            if (i.Lane == Lane.Iso && !i.SetupCompleted)
            {
                if (i.LastBootUtc <= i.StagedUtc)
                    return new FinishDecision { Action = FinishAction.WaitForRestart, Reason = "The upgrade is staged; Setup finishes it after a restart." };
                if (i.Build != i.ExpectedBuild)
                    return new FinishDecision { Action = FinishAction.Fail, Reason = $"The device is on build {i.Build}.{i.Ubr} after the restart: Setup rolled back or the upgrade was undone." };
                // setupcomplete.cmd normally says Setup is done; when it didn't run, Windows' own setup flags do, so the
                // stage can't wait forever.
                if (!i.SetupIdle)
                    return new FinishDecision { Action = FinishAction.WaitForSetup, Reason = "Setup is finishing the upgrade." };
                if (!i.EditionMatches)
                    return new FinishDecision { Action = FinishAction.Fail, Reason = "The device kept its old edition: Setup rolled back or the upgrade was undone." };
            }

            if (i.Build != i.ExpectedBuild)
            {
                // No restart since staging: failing now would end the stage before Setup or the enablement package ran.
                if (i.Lane != Lane.FinishOnly && i.LastBootUtc <= i.StagedUtc)
                    return new FinishDecision
                    {
                        Action = FinishAction.WaitForRestart,
                        Reason = i.Lane == Lane.Fast ? "The enablement package activates after a restart." : "The upgrade is staged; Setup finishes it after a restart.",
                    };
                return new FinishDecision { Action = FinishAction.Fail, Reason = $"The device is on build {i.Build}.{i.Ubr}, not {i.ExpectedBuild}." };
            }

            bool windows10 = Targets.HasEsu(i.Target);
            bool esu = windows10 && i.EsuRequested;
            string esuBlocked = null;
            if (windows10 && i.Ubr < Thresholds.EsuReadyUbr)
            {
                // KB5066791 is public; the newer Windows 10 cumulative updates are ESU updates, so they come after ESU activation.
                if (i.HasBaseLcuPackage && !i.BaseLcuDone && !i.BaseLcuFailed)
                    return new FinishDecision { Action = FinishAction.InstallBaseLcu, Reason = $"Below KB{Thresholds.BaseLcuKb}." };
                esuBlocked = i.BaseLcuFailed ? $"KB{Thresholds.BaseLcuKb} didn't install; install it via WSUS or Windows Update"
                    : i.BaseLcuDone || i.LatestLcuDone ? $"a cumulative update was installed but the build is still {i.Build}.{i.Ubr}; install updates via WSUS or Windows Update"
                    : $"waiting for KB{Thresholds.BaseLcuKb} or later from WSUS or Windows Update";
            }

            if (esu && esuBlocked == null && !i.EsuPrepInstalled)
            {
                if (i.EsuPrepFailed) esuBlocked = $"KB{Thresholds.EsuPrepKb} didn't install; install it via WSUS or Windows Update";
                else if (i.EsuPrepDone) esuBlocked = $"KB{Thresholds.EsuPrepKb} was installed or skipped, but Windows still doesn't report it; install it via WSUS or Windows Update";
                else if (i.HasEsuPrepPackage) return new FinishDecision { Action = FinishAction.InstallEsuPrep, Reason = $"KB{Thresholds.EsuPrepKb} missing." };
                else esuBlocked = $"waiting for KB{Thresholds.EsuPrepKb} from WSUS or Windows Update";
            }

            bool esuPossible = esu && esuBlocked == null;
            if (!i.ActivationAttempted && (!i.WindowsActivated || (esuPossible && !i.EsuActivated)))
                return new FinishDecision { Action = FinishAction.Activate, EsuBlockedReason = esu ? esuBlocked : null };

            // Windows 10's newest updates are ESU updates: only after a successful ESU activation, never without ESU.
            bool newestAllowed = !windows10 || (esu && i.EsuActivated);
            bool lcuShort = i.HasLatestLcuPackage && i.LatestLcuDone && i.LatestLcuUbr > 0 && i.Ubr < i.LatestLcuUbr;
            if (newestAllowed && i.HasLatestLcuPackage && !i.LatestLcuDone && !i.LatestLcuFailed)
                return new FinishDecision { Action = FinishAction.InstallLatestLcu, Reason = "Newest cumulative update." };
            // DISM can accept it and the restart still roll it back: the build is what shows it took. One more try.
            if (newestAllowed && lcuShort && !i.LatestLcuRetried && !i.LatestLcuFailed && !i.LatestLcuAttempted)
                return new FinishDecision { Action = FinishAction.InstallLatestLcu, Reason = $"The newest cumulative update didn't take ({i.Build}.{i.Ubr}, expected {i.LatestLcuUbr}); trying once more." };
            if (newestAllowed && i.HasLatestDotNetPackage && !i.LatestDotNetDone && !i.LatestDotNetFailed)
                return new FinishDecision { Action = FinishAction.InstallLatestDotNet, Reason = "Newest .NET Framework update." };

            // A failed install is retried at the next hourly run: it may have been a moment's problem.
            var pending = !i.WindowsActivated ? "Windows activation pending"
                : esu && !i.EsuActivated ? esuBlocked ?? "ESU activation pending"
                : i.BaseLcuFailed ? $"KB{Thresholds.BaseLcuKb} didn't install"
                : i.LatestLcuFailed ? "the newest cumulative update didn't install"
                : i.LatestDotNetFailed ? "the newest .NET Framework update didn't install"
                : null;
            return new FinishDecision
            {
                Action = FinishAction.Complete,
                EsuBlockedReason = esu ? esuBlocked : null,
                Pending = pending,
                Shortfall = pending == null && lcuShort
                    ? $"The newest cumulative update didn't install (still {i.Build}.{i.Ubr}); WSUS or Windows Update offers it."
                    : null,
            };
        }

        public const string TimestampFormat = "yyyy-MM-ddTHH:mm:ssZ";

        /// <summary>Null when missing or malformed: timestamps also come from files other tools and versions wrote.</summary>
        public static DateTime? ParseUtc(string value) =>
            DateTime.TryParseExact(value, TimestampFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc)
                ? utc
                : (DateTime?)null;

        public static string FormatUtc(DateTime utc) => utc.ToUniversalTime().ToString(TimestampFormat, CultureInfo.InvariantCulture);
    }
}
