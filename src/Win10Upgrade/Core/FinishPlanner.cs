using System;
using System.Globalization;

namespace Win10Upgrade.Core
{
    public enum FinishAction { WaitForRestart, WaitForSetup, Fail, InstallBaseLcu, InstallEsuPrep, InstallLatestLcu, Activate }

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
        public bool BaseLcuDone { get; set; }
        public bool HasBaseLcuPackage { get; set; }
        public bool EsuRequested { get; set; }
        public bool EsuPrepInstalled { get; set; }
        public bool EsuPrepDone { get; set; }
        public bool HasEsuPrepPackage { get; set; }
        public bool LatestLcuDone { get; set; }
        public bool HasLatestLcuPackage { get; set; }
        public Target Target { get; set; } = Target.Win10;
        /// <summary>The build the upgrade lands on; 0 means the target's.</summary>
        public int TargetBuild { get; set; }

        public int ExpectedBuild => TargetBuild != 0 ? TargetBuild : Targets.Build(Target);
    }

    public sealed class FinishDecision
    {
        public FinishAction Action { get; set; }
        public string Reason { get; set; }
        /// <summary>Set when ESU can't be activated yet; Windows activation still proceeds.</summary>
        public string EsuBlockedReason { get; set; }
    }

    /// <summary>Decides the next post-upgrade step from the device state. Restarts are detected from the last boot time.</summary>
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
                return new FinishDecision { Action = FinishAction.WaitForSetup, Reason = "Setup is finishing the upgrade." };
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

            // Windows 11 has no ESU and no KB5066791 baseline: the newest LCU if the image lacked it, then activation.
            bool esu = Targets.HasEsu(i.Target);
            string esuBlocked = null;
            if (esu && i.Ubr < Thresholds.EsuReadyUbr)
            {
                // The newest LCU supersedes KB5066791, which is only the fallback when the newest didn't install.
                if (i.HasLatestLcuPackage && !i.LatestLcuDone)
                    return new FinishDecision { Action = FinishAction.InstallLatestLcu, Reason = $"Below KB{Thresholds.BaseLcuKb}; the newest cumulative update supersedes it." };
                if (i.HasBaseLcuPackage && !i.BaseLcuDone)
                    return new FinishDecision { Action = FinishAction.InstallBaseLcu, Reason = $"Below KB{Thresholds.BaseLcuKb}." };
                esuBlocked = i.BaseLcuDone || i.LatestLcuDone
                    ? $"a cumulative update was installed but the build is still {i.Build}.{i.Ubr}; install updates via WSUS or Windows Update"
                    : $"waiting for KB{Thresholds.BaseLcuKb} or later from WSUS or Windows Update";
            }

            if (esu && esuBlocked == null && i.EsuRequested && !i.EsuPrepInstalled && !i.EsuPrepDone)
            {
                if (i.HasEsuPrepPackage)
                    return new FinishDecision { Action = FinishAction.InstallEsuPrep, Reason = $"KB{Thresholds.EsuPrepKb} missing." };
                esuBlocked = $"waiting for KB{Thresholds.EsuPrepKb} from WSUS or Windows Update";
            }

            if (esuBlocked == null && i.HasLatestLcuPackage && !i.LatestLcuDone)
                return new FinishDecision { Action = FinishAction.InstallLatestLcu, Reason = "Latest cumulative update staged." };

            return new FinishDecision
            {
                Action = FinishAction.Activate,
                EsuBlockedReason = esu && i.EsuRequested ? esuBlocked : null,
            };
        }

        public const string TimestampFormat = "yyyy-MM-ddTHH:mm:ssZ";

        public static DateTime? ParseUtc(string value) =>
            string.IsNullOrEmpty(value)
                ? (DateTime?)null
                : DateTime.ParseExact(value, TimestampFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

        public static string FormatUtc(DateTime utc) => utc.ToUniversalTime().ToString(TimestampFormat, CultureInfo.InvariantCulture);
    }
}
