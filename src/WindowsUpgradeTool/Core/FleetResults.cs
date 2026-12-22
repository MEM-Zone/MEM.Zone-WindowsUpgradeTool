using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.Serialization;

namespace WindowsUpgradeTool.Core
{
    /// <summary>readiness.json: what 'check' or 'scan' found, written next to result.json for a fleet-wide readiness sweep.</summary>
    [DataContract]
    public sealed class ReadinessResult
    {
        [DataMember(Order = 1)] public string ComputerName { get; set; }
        [DataMember(Order = 2)] public string Command { get; set; }
        [DataMember(Order = 3)] public string CheckedUtc { get; set; }
        [DataMember(Order = 4)] public bool Ready { get; set; }
        [DataMember(Order = 5)] public string Lane { get; set; }
        [DataMember(Order = 6)] public string SourceEdition { get; set; }
        [DataMember(Order = 7)] public string SourceBuild { get; set; }
        [DataMember(Order = 8)] public string TargetEdition { get; set; }
        [DataMember(Order = 9)] public string ScanResult { get; set; }
        [DataMember(Order = 10)] public List<ReadinessCheck> Checks { get; set; } = new List<ReadinessCheck>();
        /// <summary>When the scan in ScanResult ran; a later check keeps both, so "last scanned" survives.</summary>
        [DataMember(Order = 11)] public string ScanUtc { get; set; }
        /// <summary>"Win10" or "Win11", the target checked against; readiness from before 2.1.0 has none and is Windows 10.</summary>
        [DataMember(Order = 12)] public string Target { get; set; }
        /// <summary>How the run was started (<see cref="Core.StartedFrom"/>); none before 3.40.0.</summary>
        [DataMember(Order = 13)] public string StartedFrom { get; set; }
        /// <summary>What Windows Setup's compatibility scan says blocks the upgrade.</summary>
        [DataMember(Order = 14)] public List<string> Blocks { get; set; }

        /// <summary>A check doesn't scan: it carries the previous scan forward, for the same target only.</summary>
        public void KeepScan(ReadinessResult previous)
        {
            if (ScanResult != null || previous?.ScanResult == null || Targets.FromStored(previous.Target) != Targets.FromStored(Target)) return;
            ScanResult = previous.ScanResult;
            ScanUtc = previous.ScanUtc;
            Ready = Ready && ScanResult.StartsWith("Passed", StringComparison.Ordinal);
        }

        public static ReadinessResult From(string computer, string command, PreflightReport report, DeviceFacts device, string scanResult) =>
            From(computer, command, report, device, scanResult, Core.Target.Win10);

        public static ReadinessResult From(string computer, string command, PreflightReport report, DeviceFacts device, string scanResult,
            Target target) => new ReadinessResult
        {
            Target = target.ToString(),
            ComputerName = computer,
            Command = command,
            CheckedUtc = Json.UtcNow(),
            Ready = report.CanProceed && (scanResult == null || scanResult.StartsWith("Passed", StringComparison.Ordinal)),
            Lane = report.Route?.Lane.ToString(),
            SourceEdition = device.EditionId,
            SourceBuild = $"{device.Build}.{device.Ubr}",
            TargetEdition = report.Route?.TargetEdition,
            ScanResult = scanResult,
            ScanUtc = scanResult == null ? null : Json.UtcNow(),
            Checks = report.Checks.Select(c => new ReadinessCheck { Id = c.Id, Severity = c.Severity.ToString(), Title = c.Title, Detail = c.Detail }).ToList(),
        };
    }

    [DataContract]
    public sealed class ReadinessCheck
    {
        [DataMember(Order = 1)] public string Id { get; set; }
        [DataMember(Order = 2)] public string Severity { get; set; }
        [DataMember(Order = 3)] public string Title { get; set; }
        [DataMember(Order = 4)] public string Detail { get; set; }
    }

    /// <summary>deleted.json in a results location: computers taken off the list, so an older copy on a stick doesn't bring them back.</summary>
    [DataContract]
    public sealed class DeletedDevices
    {
        public const string FileName = "deleted.json";
        [DataMember(Order = 1)] public Dictionary<string, string> Devices { get; set; } = new Dictionary<string, string>();

        public void Add(string computer, DateTime nowUtc)
        {
            if (Devices == null) Devices = new Dictionary<string, string>();
            if (string.IsNullOrEmpty(computer)) return;
            Devices[computer.ToUpperInvariant()] = FinishPlanner.FormatUtc(nowUtc);
        }

        /// <summary>Those of the location used before, so what was deleted there doesn't come back here; the later deletion counts.</summary>
        public void Take(DeletedDevices other)
        {
            if (other?.Devices == null) return;
            if (Devices == null) Devices = new Dictionary<string, string>();
            foreach (var entry in other.Devices)
                if (!Devices.TryGetValue(entry.Key, out var at) || FleetResults.Parse(entry.Value) > FleetResults.Parse(at)) Devices[entry.Key] = entry.Value;
        }

        /// <summary>A report from before the deletion; one made after it puts the computer back on the list.</summary>
        public bool Covers(string computer, DateTime? reportedUtc) =>
            !string.IsNullOrEmpty(computer) && Devices != null
            && Devices.TryGetValue(computer.ToUpperInvariant(), out var at) && FleetResults.Parse(at) is DateTime deleted && !(reportedUtc > deleted);
    }

    public sealed class DeviceStatus
    {
        public string Computer { get; set; }
        public string Status { get; set; }
        public string Detail { get; set; }
        public string Build { get; set; }
        public string Lane { get; set; }
        /// <summary>How its last run was started, in words; empty when it didn't say.</summary>
        public string Started { get; set; } = "";
        public DateTime? UpdatedUtc { get; set; }
        public string Label => StatusText.Label(Status);
        public StatusGroup Group => StatusText.Group(Status);
        public string Method => StatusText.Method(Lane);
        public string Updated => UpdatedUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "";
    }

    /// <summary>One line per device from the results folder. Files come from every device on the share: nothing is trusted.</summary>
    public static class FleetResults
    {
        /// <summary>An upgrade restarts the device several times over this long at most; after it, not answering means something else.</summary>
        private static readonly TimeSpan RestartsWithin = TimeSpan.FromHours(3);

        /// <summary>The device last said its upgrade was going on, a short while ago: if it doesn't answer, it's most likely restarting.</summary>
        public static bool RestartLikely(UpgradeResult progress, UpgradeResult result, DateTime nowUtc)
        {
            var at = Parse(progress?.FinishedUtc);
            return progress?.Outcome == "InProgress" && at != null && nowUtc - at.Value < RestartsWithin && at > (Parse(result?.FinishedUtc) ?? DateTime.MinValue);
        }

        /// <summary>
        /// The newer record wins, so a check run after a failed upgrade shows the device as it is now. <paramref name="progress"/>
        /// is the upgrade going on (progress.json, written after each step): newer than both, the device is upgrading.
        /// </summary>
        /// <param name="noContact">The upgrade goes on as far as is known, but the device hasn't answered for over an hour (<see cref="PendingDevices.Overdue"/>).</param>
        public static DeviceStatus Of(string computer, UpgradeResult result, ReadinessResult readiness, UpgradeResult progress = null, bool noContact = false)
        {
            var resultAt = Parse(result?.FinishedUtc);
            var readinessAt = Parse(readiness?.CheckedUtc);
            var progressAt = Parse(progress?.FinishedUtc);
            if (progress != null && progressAt > (resultAt ?? DateTime.MinValue) && progressAt > (readinessAt ?? DateTime.MinValue))
                return new DeviceStatus
                {
                    Computer = computer, // Waiting for its activation, say: no restart is under way that it could be stuck in.
                    Status = progress.Outcome == "Partial" ? "Partial" : noContact ? StatusText.NoContact : "InProgress", Detail = progress.Detail ?? "", Build = progress.FinalBuild ?? progress.SourceBuild ?? "",
                    Lane = progress.Lane, UpdatedUtc = progressAt, Started = StartedFrom.Label(progress.StartedFrom),
                };
            if (result != null && (readiness == null || (resultAt ?? DateTime.MinValue) >= (readinessAt ?? DateTime.MinValue)))
                return new DeviceStatus
                {
                    Computer = computer, Status = result.Outcome ?? "Unknown", Detail = result.Detail ?? "", Build = result.FinalBuild ?? "", Lane = result.Lane,
                    UpdatedUtc = resultAt, Started = StartedFrom.Label(result.StartedFrom),
                };
            if (readiness == null) return new DeviceStatus { Computer = computer, Status = "Unknown", Detail = "No readable result" };

            var stops = (readiness.Checks ?? new List<ReadinessCheck>()).Where(c => c?.Severity == nameof(Severity.Stop)).Select(c => c.Title).ToList();
            var detail = stops.Count > 0 ? string.Join("; ", stops) : readiness.ScanResult ?? $"{readiness.Lane} lane";
            return new DeviceStatus
            {
                Computer = computer,
                Status = readiness.Ready ? "Ready" : "Blocked",
                Detail = detail,
                Build = readiness.SourceBuild ?? "",
                Lane = readiness.Lane,
                UpdatedUtc = readinessAt,
                Started = StartedFrom.Label(readiness.StartedFrom),
            };
        }

        public static string Summary(IList<DeviceStatus> devices) =>
            devices.Count == 0
                ? "No results yet."
                : $"{devices.Count} device(s): " + string.Join(", ", devices.GroupBy(d => d.Label).OrderByDescending(g => g.Count()).Select(g => $"{g.Count()} {g.Key}"));

        public static DateTime? Parse(string utc)
        {
            try
            {
                return FinishPlanner.ParseUtc(utc);
            }
            catch (FormatException)
            {
                return null;
            }
        }
    }
}
