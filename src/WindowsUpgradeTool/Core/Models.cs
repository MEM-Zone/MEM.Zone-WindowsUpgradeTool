using System;
using System.Collections.Generic;
using System.Linq;

namespace WindowsUpgradeTool.Core
{
    public enum Severity { Pass, Info, Warn, Stop }

    public enum Family { Home, Pro, Enterprise, Ltsc, Other }

    /// <summary>Iso = setup.exe from media; Fast = enablement package; FinishOnly = already 22H2, patch + ESU only.</summary>
    public enum Lane { None, Iso, Fast, FinishOnly }

    public static class Thresholds
    {
        public const int TargetBuild = 19045;
        public const int EsuReadyUbr = 6456;        // KB5066791, October 2025
        public const int EnablementMinUbr = 1865;   // KB5015878, required by KB5015684
        public const int FirstSharedBuild = 19041;
        public const int LastEnablementBuild = 19044;
        public const long GiB = 1024L * 1024 * 1024;
        public const long IsoLaneFreeBytes = 20 * GiB;
        public const long IsoLaneFreeBytesWithTempDrive = 10 * GiB;
        public const long ServicingFreeBytes = 10 * GiB;
        public const long TempDriveMinFreeBytes = 20 * GiB;
        public const string BaseLcuKb = "5066791";
        public const string EsuPrepKb = "5072653";
        public const string EnablementKb = "5015684";
    }

    public sealed class CheckResult
    {
        public CheckResult(string id, Severity severity, string title, string detail)
        {
            Id = id;
            Severity = severity;
            Title = title;
            Detail = detail ?? "";
        }

        public string Id { get; }
        public Severity Severity { get; }
        public string Title { get; }
        public string Detail { get; }

        public override string ToString() => $"[{Severity}] {Title}{(Detail.Length > 0 ? " — " + Detail : "")}";
    }

    public sealed class ImageInfo
    {
        public int Index { get; set; }
        public string EditionId { get; set; }
        public string Architecture { get; set; }
        public int Build { get; set; }
        public int SpBuild { get; set; }
        public List<string> Languages { get; set; } = new List<string>();
        /// <summary>The language DISM names the default (by index or "(Default)"), or the only one; null when DISM doesn't say.</summary>
        public string DefaultLanguage { get; set; }

        public override string ToString() =>
            $"#{Index} {EditionId} {Architecture} 10.0.{Build}.{SpBuild} {string.Join(",", Languages)}";
    }

    public sealed class Win11Facts
    {
        public bool Is64Bit { get; set; }
        public int TpmMajorVersion { get; set; }
        public bool Uefi { get; set; }
        public bool SecureBootCapable { get; set; }
        public long InstalledRamBytes { get; set; }
        public long SystemDriveBytes { get; set; }
        public int LogicalProcessors { get; set; }
        public int ClockMhz { get; set; }
        public string CpuVendor { get; set; }
        public int CpuFamily { get; set; }
        public int CpuModel { get; set; }
        public int CpuStepping { get; set; }

        // The Windows 11 target's checks. Null means the probe couldn't tell: never read as "missing" or "MBR", so an
        // unknown is never offered a fix.
        /// <summary>Win32_Tpm has an instance; false when it has none (absent, or hidden by the firmware).</summary>
        public bool? TpmFound { get; set; }
        public bool? TpmEnabled { get; set; }
        public bool? TpmActivated { get; set; }
        /// <summary>Win32_Tpm.IsReady: provisioned and usable by Windows.</summary>
        public bool? TpmReady { get; set; }
        /// <summary>UEFISecureBootEnabled is 1; only meaningful when <see cref="SecureBootCapable"/>.</summary>
        public bool? SecureBootOn { get; set; }
        /// <summary>The disk with the system partition is GPT (MSFT_Disk.PartitionStyle 2).</summary>
        public bool? SystemDiskGpt { get; set; }
        /// <summary>
        /// IsProcessorFeaturePresent(38). Null when Windows doesn't report the SSE feature family at all (older Windows 10
        /// kernels predate those flags), so a "false" there isn't the CPU's answer.
        /// </summary>
        public bool? Sse42 { get; set; }
    }

    public sealed class DeviceFacts
    {
        public string ComputerName { get; set; }
        public bool IsAdmin { get; set; }
        public string InstallationType { get; set; }
        public string EditionId { get; set; }
        public int Build { get; set; }
        public int Ubr { get; set; }
        /// <summary>Windows' architecture as image architectures are named: x86, x64 or arm64.</summary>
        public string Architecture { get; set; }
        public string UiLanguage { get; set; }
        public string LicenseChannel { get; set; }
        public string KmsHost { get; set; }
        public bool? KmsReachable { get; set; }
        public bool? EsuEndpointReachable { get; set; }
        public bool RebootPendingCbs { get; set; }
        public bool RebootPendingWu { get; set; }
        public bool PendingFileRename { get; set; }
        public DateTime? LastBootUtc { get; set; }
        public bool SetupRunning { get; set; }
        public bool HasBattery { get; set; }
        public bool OnAc { get; set; }
        public bool BitLockerOn { get; set; }
        /// <summary>Antivirus registered with Security Center other than Microsoft Defender.</summary>
        public List<string> ThirdPartyAntivirus { get; set; } = new List<string>();
        /// <summary>A full-disk encryption product other than BitLocker, by display name; null when none is found.</summary>
        public string ThirdPartyEncryption { get; set; }
        public long SystemFreeBytes { get; set; }
        public Win11Facts Win11 { get; set; }

        // What the repair before Setup looks at. Null when it couldn't be read: the check is then left out.
        /// <summary>Rights from Health.AdminPrivileges this process's token lacks.</summary>
        public List<string> MissingPrivileges { get; set; }
        /// <summary>Drives on USB disks, by letter, other than the one the tool or its media runs from.</summary>
        public List<string> ExternalDrives { get; set; }
        public List<string> ProfileProblems { get; set; }
        /// <summary>Parts of WMI that don't answer (WmiParts).</summary>
        public List<WmiFault> WmiFaults { get; set; }
        /// <summary>Required services (Health.RequiredServices) set to Disabled.</summary>
        public List<string> DisabledServices { get; set; }
        public long? SystemPartitionFreeBytes { get; set; }
        /// <summary>The system partition is an EFI system partition (GPT), not an MBR System Reserved one.</summary>
        public bool? SystemPartitionEfi { get; set; }
        public bool? VolumeDirty { get; set; }
        public TimeSpan? Uptime { get; set; }
        /// <summary>Devices whose driver reports a problem, by name.</summary>
        public List<string> DriverProblems { get; set; }
        /// <summary>Microsoft's safeguard holds (their IDs) by the Windows build they hold back, from Windows' own compatibility appraisal.</summary>
        public Dictionary<int, List<string>> SafeguardHolds { get; set; }
        /// <summary>The older SMART flag (MSStorageDriver_FailurePredictStatus), used when SystemDisk couldn't be read.</summary>
        public bool? DiskFailurePredicted { get; set; }
        /// <summary>The disk holding C:, from the storage stack (works for NVMe too); null when it couldn't be read.</summary>
        public DiskHealthFacts SystemDisk { get; set; }
        /// <summary>Earlier upgrade attempts' folders found (Health.Leftovers, and $WINDOWS.~BT on the temp drive), as full paths.</summary>
        public List<string> UpgradeLeftovers { get; set; }

        /// <summary>Probes replace lists rather than change them, so a shallow copy is enough.</summary>
        public DeviceFacts Copy() => (DeviceFacts)MemberwiseClone();
    }

    public sealed class MediaFacts
    {
        public string SourcePath { get; set; }
        public bool IsFolder { get; set; }
        public string LoadError { get; set; }
        /// <summary>LoadError is Windows' failure to mount the ISO, which can be the device's fault and not the file's.</summary>
        public bool MountFailed { get; set; }
        public bool ManifestFound { get; set; }
        public bool? HashMatches { get; set; }
        public string ManifestSummary { get; set; }
        public bool HasSetupExe { get; set; }
        public List<ImageInfo> Images { get; set; } = new List<ImageInfo>();
        public bool EsuKeyOnMedia { get; set; }
        /// <summary>Last ESU year with a key on the media; the keys run from Year 1.</summary>
        public int EsuYears { get; set; }
        public bool HasEnablementPackage { get; set; }
        public bool HasBaseLcuPackage { get; set; }
        public bool HasEsuPrepPackage { get; set; }
        public bool HasLatestLcuPackage { get; set; }
        /// <summary>The UBR the newest LCU on the media brings; 0 when unknown.</summary>
        public int LatestLcuUbr { get; set; }

        /// <summary>What the media is, from its image builds.</summary>
        public Target Target => Targets.OfImages(Images);

        /// <summary>"Windows 11 24H2": the newest release among the images; null without any.</summary>
        public string Release => Images.Count == 0 ? null : WindowsReleases.Name(Images.Max(i => i.Build));

        /// <summary>Whether the media has an update a 22H2 device at <paramref name="ubr"/> still lacks (newest LCU and KB5072653 only matter with ESU).</summary>
        public bool HasUpdatesFor(int ubr) =>
            (EsuKeyOnMedia && HasLatestLcuPackage && (LatestLcuUbr == 0 || ubr < LatestLcuUbr)) || (HasBaseLcuPackage && ubr < Thresholds.EsuReadyUbr);
    }

    public sealed class RouteDecision
    {
        public Family Family { get; set; }
        public Lane Lane { get; set; }
        public string TargetEdition { get; set; }
        /// <summary>Volume key passed to /PKey. Null for Home (technician types a Pro key) and for non-ISO lanes.</summary>
        public string VolumeKey { get; set; }
        public bool NeedsTypedKey { get; set; }
        public string Summary { get; set; }
    }

    public sealed class ImageSelection
    {
        public ImageInfo Image { get; set; }
        public string Problem { get; set; }
        public bool Ok => Image != null;
    }

    public sealed class PreflightOptions
    {
        public string HomeProKey { get; set; }
        public string TempDrive { get; set; }
        public long TempDriveFreeBytes { get; set; }
        public DateTime Today { get; set; } = DateTime.Today;
        /// <summary>'check' only: a missing Pro key is needed later, at the upgrade, so it warns instead of blocking.</summary>
        public bool CheckOnly { get; set; }
        /// <summary>Left by a failed, rolled-back or undone upgrade; blocks until an operator removes it.</summary>
        public UpgradeLock Lock { get; set; }
        /// <summary>Folder with a third-party encryption driver, handed to Setup with /ReflectDrivers.</summary>
        public string ReflectDrivers { get; set; }
        /// <summary>An earlier upgrade on this device hasn't finished (state.json not terminal); null when none.</summary>
        public string InProgress { get; set; }
        /// <summary>What Windows reports the temp drive as: Setup keeps $WINDOWS.~BT there across restarts, so only Fixed will do.</summary>
        public System.IO.DriveType TempDriveType { get; set; }
        /// <summary>The operator's choice for this device; the media must match it.</summary>
        public Target Target { get; set; } = Target.Win10;

        public bool TempDriveSelected => !string.IsNullOrEmpty(TempDrive);
    }

    public sealed class PreflightReport
    {
        public List<CheckResult> Checks { get; set; } = new List<CheckResult>();
        public RouteDecision Route { get; set; }
        public ImageInfo Image { get; set; }

        public bool HasStops => Checks.Any(c => c.Severity == Severity.Stop);
        /// <summary>Microsoft's safeguard holds, in words; null without any.</summary>
        public List<string> Holds => Checks.Where(c => c.Id == "safeguard").Select(c => $"{c.Title}. {c.Detail}").ToList() is List<string> holds && holds.Count > 0 ? holds : null;
        public bool CanProceed => !HasStops && Route != null && Route.Lane != Lane.None;

        /// <summary>
        /// Failed checks Upgrade Anyway may ignore: free space, battery, pending restart, temp drive, upgrade lock. The
        /// upgrade can still work without them; with the others it can't.
        /// </summary>
        public static bool Ignorable(string checkId) =>
            checkId == "disk" || checkId == "power" || checkId == "reboot" || checkId == "tempdrive" || checkId == "lock";

        /// <summary>Upgrade Anyway: the ignorable stops become warnings that say so. How many there were.</summary>
        public int IgnoreRisks()
        {
            int ignored = 0;
            for (int i = 0; i < Checks.Count; i++)
            {
                var c = Checks[i];
                if (c.Severity != Severity.Stop || !Ignorable(c.Id)) continue;
                Checks[i] = new CheckResult(c.Id, Severity.Warn, c.Title, ("Ignored for this upgrade. " + c.Detail).Trim());
                ignored++;
            }
            return ignored;
        }
        public bool CanScan => CanProceed && Route.Lane == Lane.Iso;

        /// <summary>The product key setup.exe receives: the volume key, or the technician's Pro key on Home.</summary>
        public string SetupKey(PreflightOptions options) =>
            Route.NeedsTypedKey ? Keys.Normalize(options.HomeProKey) : Route.VolumeKey;
    }
}
