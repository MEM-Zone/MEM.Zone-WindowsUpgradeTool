using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.Serialization;

namespace Win10Upgrade.Core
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

        public static ReadinessResult From(string computer, string command, PreflightReport report, DeviceFacts device, string scanResult) => new ReadinessResult
        {
            ComputerName = computer,
            Command = command,
            CheckedUtc = Json.UtcNow(),
            Ready = report.CanProceed && (scanResult == null || scanResult.StartsWith("Passed", StringComparison.Ordinal)),
            Lane = report.Route?.Lane.ToString(),
            SourceEdition = device.EditionId,
            SourceBuild = $"{device.Build}.{device.Ubr}",
            TargetEdition = report.Route?.TargetEdition,
            ScanResult = scanResult,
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

    public sealed class DeviceStatus
    {
        public string Computer { get; set; }
        public string Status { get; set; }
        public string Detail { get; set; }
        public string Build { get; set; }
        public DateTime? UpdatedUtc { get; set; }
        public string Updated => UpdatedUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "";
    }

    /// <summary>One line per device from the results folder. Files come from every device on the share: nothing is trusted.</summary>
    public static class FleetResults
    {
        /// <summary>The newer record wins, so a check run after a failed upgrade shows the device as it is now.</summary>
        public static DeviceStatus Of(string computer, UpgradeResult result, ReadinessResult readiness)
        {
            var resultAt = Parse(result?.FinishedUtc);
            var readinessAt = Parse(readiness?.CheckedUtc);
            if (result != null && (readiness == null || (resultAt ?? DateTime.MinValue) >= (readinessAt ?? DateTime.MinValue)))
                return new DeviceStatus { Computer = computer, Status = result.Outcome ?? "Unknown", Detail = result.Detail ?? "", Build = result.FinalBuild ?? "", UpdatedUtc = resultAt };
            if (readiness == null) return new DeviceStatus { Computer = computer, Status = "Unknown", Detail = "No readable result" };

            var stops = (readiness.Checks ?? new List<ReadinessCheck>()).Where(c => c?.Severity == nameof(Severity.Stop)).Select(c => c.Title).ToList();
            var detail = stops.Count > 0 ? string.Join("; ", stops) : readiness.ScanResult ?? $"{readiness.Lane} lane";
            return new DeviceStatus
            {
                Computer = computer,
                Status = readiness.Ready ? "Ready" : "Blocked",
                Detail = detail,
                Build = readiness.SourceBuild ?? "",
                UpdatedUtc = readinessAt,
            };
        }

        public static string Summary(IList<DeviceStatus> devices) =>
            devices.Count == 0
                ? "No results yet."
                : $"{devices.Count} device(s): " + string.Join(", ", devices.GroupBy(d => d.Status).OrderByDescending(g => g.Count()).Select(g => $"{g.Count()} {g.Key}"));

        private static DateTime? Parse(string utc)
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
