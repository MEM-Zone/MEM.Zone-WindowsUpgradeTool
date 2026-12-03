using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;

namespace WindowsUpgradeTool.Core
{
    /// <summary>Non-sensitive subset of <see cref="DeviceFacts"/> kept when a prerequisite check passes.</summary>
    [DataContract]
    public sealed class CachedDeviceSnapshot
    {
        [DataMember(Order = 1)] public string ComputerName { get; set; }
        [DataMember(Order = 2)] public string EditionId { get; set; }
        [DataMember(Order = 3)] public string InstallationType { get; set; }
        [DataMember(Order = 4)] public int Build { get; set; }
        [DataMember(Order = 5)] public int Ubr { get; set; }
        [DataMember(Order = 6)] public string Architecture { get; set; }
        [DataMember(Order = 7)] public string UiLanguage { get; set; }
        [DataMember(Order = 8)] public bool PendingFileRename { get; set; }
        [DataMember(Order = 9)] public bool? VolumeDirty { get; set; }
        [DataMember(Order = 10)] public long? UptimeTicks { get; set; }
        [DataMember(Order = 11)] public List<string> MissingPrivileges { get; set; }
        [DataMember(Order = 12)] public List<string> DisabledServices { get; set; }
        [DataMember(Order = 13)] public long? SystemPartitionFreeBytes { get; set; }
        [DataMember(Order = 14)] public bool? SystemPartitionEfi { get; set; }

        public static CachedDeviceSnapshot From(DeviceFacts d)
        {
            if (d == null) return null;
            return new CachedDeviceSnapshot
            {
                ComputerName = d.ComputerName,
                EditionId = d.EditionId,
                InstallationType = d.InstallationType,
                Build = d.Build,
                Ubr = d.Ubr,
                Architecture = d.Architecture,
                UiLanguage = d.UiLanguage,
                PendingFileRename = d.PendingFileRename,
                VolumeDirty = d.VolumeDirty,
                UptimeTicks = d.Uptime?.Ticks,
                MissingPrivileges = d.MissingPrivileges?.ToList(),
                DisabledServices = d.DisabledServices?.ToList(),
                SystemPartitionFreeBytes = d.SystemPartitionFreeBytes,
                SystemPartitionEfi = d.SystemPartitionEfi,
            };
        }

        public DeviceFacts ToDeviceFacts() => new DeviceFacts
        {
            ComputerName = ComputerName,
            IsAdmin = true,
            EditionId = EditionId,
            InstallationType = InstallationType,
            Build = Build,
            Ubr = Ubr,
            Architecture = Architecture,
            UiLanguage = UiLanguage,
            PendingFileRename = PendingFileRename,
            VolumeDirty = VolumeDirty,
            Uptime = UptimeTicks.HasValue ? TimeSpan.FromTicks(UptimeTicks.Value) : (TimeSpan?)null,
            MissingPrivileges = MissingPrivileges ?? new List<string>(),
            DisabledServices = DisabledServices ?? new List<string>(),
            SystemPartitionFreeBytes = SystemPartitionFreeBytes,
            SystemPartitionEfi = SystemPartitionEfi,
        };
    }

    /// <summary>
    /// %ProgramData%\WindowsUpgradeTool\preflight-cache.json: remembers a passing prerequisite check (and compatibility scan)
    /// so a subsequent run on the same tool version, Windows build, boot session, target and media skips re-running it.
    /// </summary>
    [DataContract]
    public sealed class PreflightCache
    {
        [DataMember(Order = 1)] public string CheckedUtc { get; set; }
        [DataMember(Order = 2)] public string ToolVersion { get; set; }
        [DataMember(Order = 3)] public string Target { get; set; }
        [DataMember(Order = 4)] public string Windows { get; set; }
        [DataMember(Order = 5)] public string MediaFingerprint { get; set; }
        [DataMember(Order = 6)] public string TempDrive { get; set; }
        [DataMember(Order = 7)] public string ReflectDrivers { get; set; }
        [DataMember(Order = 8)] public bool IgnoreWarnings { get; set; }
        [DataMember(Order = 9)] public bool Ready { get; set; }
        [DataMember(Order = 10)] public bool ScanPassed { get; set; }
        [DataMember(Order = 11)] public string ScanUtc { get; set; }
        [DataMember(Order = 12)] public string ScanResult { get; set; }
        [DataMember(Order = 13)] public List<ReadinessCheck> Checks { get; set; } = new List<ReadinessCheck>();
        [DataMember(Order = 14)] public CachedDeviceSnapshot Device { get; set; }

        public static bool Holds(PreflightCache cache, string version, string windows, Target target, string mediaFingerprint,
            string tempDrive, string reflectDrivers, DateTime nowUtc, DateTime lastBootUtc)
        {
            if (cache == null || !cache.Ready || cache.Device == null) return false;
            var checkedUtc = FinishPlanner.ParseUtc(cache.CheckedUtc);
            if (!checkedUtc.HasValue) return false;
            if (!CheckCache.Holds(checkedUtc.Value, cache.ToolVersion, cache.Windows, nowUtc, lastBootUtc, version, windows)) return false;
            if (Targets.FromStored(cache.Target) != target) return false;
            if (!string.Equals(cache.MediaFingerprint, mediaFingerprint, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.Equals(cache.TempDrive ?? "", tempDrive ?? "", StringComparison.OrdinalIgnoreCase)) return false;
            return string.Equals(cache.ReflectDrivers ?? "", reflectDrivers ?? "", StringComparison.OrdinalIgnoreCase);
        }

        public static bool ScanHolds(PreflightCache cache, string version, string windows, Target target, string mediaFingerprint,
            string tempDrive, string reflectDrivers, bool ignoreWarnings, DateTime nowUtc, DateTime lastBootUtc)
        {
            if (!Holds(cache, version, windows, target, mediaFingerprint, tempDrive, reflectDrivers, nowUtc, lastBootUtc)) return false;
            if (!cache.ScanPassed) return false;
            var scanUtc = FinishPlanner.ParseUtc(cache.ScanUtc);
            if (!scanUtc.HasValue) return false;
            if (!CheckCache.Holds(scanUtc.Value, cache.ToolVersion, cache.Windows, nowUtc, lastBootUtc, version, windows)) return false;
            return !cache.IgnoreWarnings || ignoreWarnings;
        }

        public static bool Win11PrereqHolds(PreflightCache cache, string version, string windows, DateTime nowUtc, DateTime lastBootUtc)
        {
            if (cache == null || !cache.Ready || Targets.FromStored(cache.Target) != Core.Target.Win11) return false;
            var checkedUtc = FinishPlanner.ParseUtc(cache.CheckedUtc);
            return checkedUtc.HasValue && CheckCache.Holds(checkedUtc.Value, cache.ToolVersion, cache.Windows, nowUtc, lastBootUtc, version, windows);
        }

        public static List<CheckResult> ToCheckResults(PreflightCache cache) =>
            (cache?.Checks ?? new List<ReadinessCheck>())
                .Where(c => c != null)
                .Select(c => new CheckResult(c.Id, Enum.TryParse(c.Severity, out Severity s) ? s : Severity.Info, c.Title, c.Detail ?? ""))
                .ToList();
    }
}
