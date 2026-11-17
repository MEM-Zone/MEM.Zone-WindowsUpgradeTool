using System;
using System.Globalization;

namespace Win10Upgrade.Core
{
    public enum FinishAction { WaitForRestart, Fail, InstallBaseLcu, InstallEsuPrep, InstallLatestLcu, Activate }

    public sealed class FinishInputs
    {
        public Lane Lane { get; set; }
        public int Build { get; set; }
        public int Ubr { get; set; }
        public DateTime LastBootUtc { get; set; }
        public DateTime StagedUtc { get; set; }
        public DateTime? RestartRequestedUtc { get; set; }
        public bool BaseLcuDone { get; set; }
        public bool HasBaseLcuPackage { get; set; }
        public bool EsuRequested { get; set; }
        public bool EsuPrepInstalled { get; set; }
        public bool EsuPrepDone { get; set; }
        public bool HasEsuPrepPackage { get; set; }
        public bool LatestLcuDone { get; set; }
        public bool HasLatestLcuPackage { get; set; }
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

            if (i.Build != Thresholds.TargetBuild)
            {
                if (i.Lane == Lane.Fast && i.LastBootUtc <= i.StagedUtc)
                    return new FinishDecision { Action = FinishAction.WaitForRestart, Reason = "The enablement package activates after a restart." };
                return new FinishDecision { Action = FinishAction.Fail, Reason = $"The device is on build {i.Build}.{i.Ubr}, not {Thresholds.TargetBuild}." };
            }

            string esuBlocked = null;
            if (i.Ubr < Thresholds.EsuReadyUbr)
            {
                if (i.HasBaseLcuPackage && !i.BaseLcuDone)
                    return new FinishDecision { Action = FinishAction.InstallBaseLcu, Reason = $"Below KB{Thresholds.BaseLcuKb}." };
                esuBlocked = i.BaseLcuDone
                    ? $"KB{Thresholds.BaseLcuKb} was installed but the build is still {i.Build}.{i.Ubr}; install updates via WSUS or Windows Update"
                    : $"waiting for KB{Thresholds.BaseLcuKb} or later from WSUS or Windows Update";
            }

            if (esuBlocked == null && i.EsuRequested && !i.EsuPrepInstalled && !i.EsuPrepDone)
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
                EsuBlockedReason = i.EsuRequested ? esuBlocked : null,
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
