using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;

namespace WindowsUpgradeTool.Core
{
    public enum ComponentStore { Healthy, Repairable, NotRepairable, Unknown }

    /// <summary>A drive Setup's temporary files could go on.</summary>
    public sealed class DriveSpace
    {
        public string Letter { get; set; }
        public long FreeBytes { get; set; }
        public bool Fixed { get; set; }
        /// <summary>On a USB disk: Windows reports those as fixed too.</summary>
        public bool External { get; set; }
    }

    public sealed class ProfileEntry
    {
        public string Sid { get; set; }
        public string Path { get; set; }
        public bool PathExists { get; set; }
    }

    /// <summary>repair.json in the work folder: what the repair before Setup did, so a run after its restart doesn't repeat it.</summary>
    [DataContract]
    public sealed class RepairMarker
    {
        /// <summary>When the long scans (DISM, SFC, chkdsk) last succeeded. Older markers only recorded completion and are ignored.</summary>
        [DataMember(Name = "PassedScansUtc", Order = 1)] public string ScansUtc { get; set; }
        /// <summary>When the repair last asked for a restart, and the boot it asked in.</summary>
        [DataMember(Order = 2)] public string RestartAskedUtc { get; set; }
        [DataMember(Order = 3)] public string RestartAskedBootUtc { get; set; }
        /// <summary>When the repair granted Administrators rights back: missing again later means a policy removes them.</summary>
        [DataMember(Order = 4)] public string PrivilegesGrantedUtc { get; set; }
        [DataMember(Order = 5)] public string CleanupUtc { get; set; }
        /// <summary>When the long repair last ran because the ISO couldn't be mounted, and when that got it to mount.</summary>
        [DataMember(Order = 6)] public string MediaRepairUtc { get; set; }
        [DataMember(Order = 7)] public string MediaFixedUtc { get; set; }
        /// <summary>What the run that asked for the restart had found and done, for the run that goes on after it.</summary>
        [DataMember(Order = 8)] public List<RepairRecord> Records { get; set; }
    }

    /// <summary>The decisions of the device repair before Setup, apart from probing and fixing.</summary>
    public static class Health
    {
        /// <summary>
        /// Rights Windows 10's User Rights Assignment gives Administrators by default, and an elevated administrator's token
        /// holds, that Setup's steps use: copying and replacing protected files (Backup, Restore, Take ownership, Security),
        /// boot entries in firmware (System environment), drivers (Load driver), links, volumes, impersonation, restarts. A
        /// hardening policy that takes one away can leave Setup with ERROR_PRIVILEGE_NOT_HELD (0x80070522): a manual upgrade
        /// that failed so mounting SafeOS\winre.wim was fixed by resetting the local security policy to Windows' defaults
        /// (Microsoft Q&amp;A 514805), which setting it was isn't known. Unverified against a healthy device's whoami /priv.
        /// </summary>
        public static readonly string[] AdminPrivileges =
        {
            "SeSecurityPrivilege",
            "SeBackupPrivilege",
            "SeRestorePrivilege",
            "SeTakeOwnershipPrivilege",
            "SeDebugPrivilege",
            "SeSystemEnvironmentPrivilege",
            "SeLoadDriverPrivilege",
            "SeCreateSymbolicLinkPrivilege",
            "SeManageVolumePrivilege",
            "SeImpersonatePrivilege",
            "SeShutdownPrivilege",
        };

        /// <summary>The privilege names from 'whoami /priv /fo csv /nh': its first column, which Windows doesn't translate.</summary>
        public static List<string> ParseWhoamiPrivileges(string csv) =>
            (csv ?? "").Replace("\r", "").Split('\n')
                .Select(l => l.Trim())
                .Where(l => l.StartsWith("\"Se", StringComparison.Ordinal))
                .Select(l => new { Line = l, End = l.IndexOf('"', 1) })
                .Where(x => x.End > 1)
                .Select(x => x.Line.Substring(1, x.End - 1))
                .ToList();

        public static List<string> MissingPrivileges(IEnumerable<string> held) =>
            AdminPrivileges.Except(held, StringComparer.OrdinalIgnoreCase).ToList();

        /// <summary>
        /// Services Setup starts, with the start type Windows installs them with (Start value: 2 automatic, 3 manual). WIMMount
        /// is the filter driver behind every WIM mount, such as Setup's of SafeOS\winre.wim late in its run.
        /// </summary>
        public static readonly KeyValuePair<string, int>[] RequiredServices =
        {
            new KeyValuePair<string, int>("TrustedInstaller", 3),
            new KeyValuePair<string, int>("CryptSvc", 2),
            new KeyValuePair<string, int>("Winmgmt", 2),
            new KeyValuePair<string, int>("msiserver", 3),
            new KeyValuePair<string, int>("WIMMount", 3),
        };

        /// <summary>A service's Start value when it's disabled.</summary>
        public const int Disabled = 4;

        /// <summary>
        /// What earlier upgrade attempts leave at the system drive's root: Setup's and its Windows Update variant's folders, the
        /// Media Creation Tool's, and the Update Assistant's. A half-finished one makes the next Setup fail (0xC1900107) or
        /// mix states. Windows.old isn't one: it's the rollback of a finished upgrade.
        /// </summary>
        public static readonly string[] Leftovers = { "$WINDOWS.~BT", "$WINDOWS.~WS", "$GetCurrent", @"ESD\Windows", "Windows10Upgrade" };

        /// <summary>
        /// Unverified threshold: below this free on the EFI or System Reserved partition, Setup can fail to update it
        /// ("We couldn't update the system reserved partition", 0x800F0922).
        /// </summary>
        public const long SystemPartitionMinFreeBytes = 15L * 1024 * 1024;

        public const int StaleUptimeDays = 7;

        /// <summary>
        /// Why the device must restart before Setup, or null. Pending file renames count only after an hour up: some security
        /// products add them again at every start, and a restart that can't clear them mustn't be asked for again and again.
        /// A long uptime alone only warns (LongUptime): with Fast Startup, nightly shutdowns don't reset it.
        /// </summary>
        public static string RestartReason(bool pendingRenames, bool volumeDirty, TimeSpan uptime)
        {
            if (volumeDirty) return "C: is marked for a disk check, which Windows runs at startup";
            if (pendingRenames && uptime > TimeSpan.FromHours(1)) return "file replacements are waiting for a restart";
            return null;
        }

        public static bool LongUptime(TimeSpan uptime) => uptime > TimeSpan.FromDays(StaleUptimeDays);

        /// <summary>
        /// Where Setup's temporary files go when C: has less free than the ISO upgrade needs: the internal fixed drive with
        /// the most free space past the minimum; null when C: has enough or no drive qualifies. External disks are left out:
        /// unplugged during the upgrade's restarts, they would strand it.
        /// </summary>
        public static string ChooseTempDrive(long systemFreeBytes, IEnumerable<DriveSpace> drives)
        {
            if (systemFreeBytes >= Thresholds.IsoLaneFreeBytes) return null;
            return drives.Where(d => d.Fixed && !d.External && d.FreeBytes >= Thresholds.TempDriveMinFreeBytes)
                .OrderByDescending(d => d.FreeBytes)
                .Select(d => d.Letter.TrimEnd(':', '\\').ToUpperInvariant())
                .FirstOrDefault();
        }

        /// <summary>
        /// The long scans already ran in the last day: the run after the repair's restart, or a repair right before the
        /// upgrade, doesn't repeat them.
        /// </summary>
        public static bool ScansRecent(RepairMarker marker, DateTime nowUtc) =>
            Recent(marker?.ScansUtc, nowUtc);

        /// <summary>
        /// Whether the repair may ask for a restart: once a day at most, and not again after the restart it asked for, so a
        /// cause that a restart doesn't clear warns instead of looping.
        /// </summary>
        public static bool MayAskRestart(RepairMarker marker, DateTime bootUtc, DateTime nowUtc)
        {
            if (!Recent(marker?.RestartAskedUtc, nowUtc)) return true;
            // Asked in this boot (the restart hasn't happened yet): asking again is the same request.
            return Parse(marker.RestartAskedBootUtc) is DateTime asked && Math.Abs((asked - bootUtc).TotalMinutes) < 2;
        }

        /// <summary>The upgrade skips the long repair: it ran in the last day, and either all of it passed or it fixed what it ran for.</summary>
        public static bool RepairRecent(RepairMarker marker, DateTime nowUtc) =>
            (ScansRecent(marker, nowUtc) && Recent(marker.CleanupUtc, nowUtc)) || Recent(marker?.MediaFixedUtc, nowUtc);

        internal static bool Recent(string utc, DateTime nowUtc) => Parse(utc) is DateTime t && t <= nowUtc && nowUtc - t < TimeSpan.FromDays(1);

        private static DateTime? Parse(string utc) =>
            DateTime.TryParse(utc, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : (DateTime?)null;

        /// <summary>DISM /ScanHealth's verdict, from its English output (the tool runs DISM with /English).</summary>
        public static ComponentStore ParseScanHealth(string output)
        {
            var text = output ?? "";
            if (text.IndexOf("No component store corruption detected", StringComparison.OrdinalIgnoreCase) >= 0) return ComponentStore.Healthy;
            if (text.IndexOf("component store is repairable", StringComparison.OrdinalIgnoreCase) >= 0) return ComponentStore.Repairable;
            if (text.IndexOf("component store cannot be repaired", StringComparison.OrdinalIgnoreCase) >= 0) return ComponentStore.NotRepairable;
            return ComponentStore.Unknown;
        }

        /// <summary>
        /// What in the profile list can break Setup's migration of users: entries whose folder is gone, '.bak' duplicates of a
        /// profile, and the Users or ProgramData folder moved off the system drive, which Setup doesn't support.
        /// </summary>
        public static List<string> ProfileProblems(IEnumerable<ProfileEntry> entries, string profilesDirectory, string programData, string systemDrive)
        {
            var problems = new List<string>();
            foreach (var entry in entries)
            {
                if (entry.Sid.EndsWith(".bak", StringComparison.OrdinalIgnoreCase))
                    problems.Add($"Profile entry {entry.Sid} is a .bak duplicate ({entry.Path})");
                else if (!entry.PathExists && entry.Sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase))
                    problems.Add($"Profile {entry.Path} is listed but its folder is missing");
            }
            if (OffSystemDrive(profilesDirectory, systemDrive)) problems.Add($"The Users folder is on {profilesDirectory}, not the system drive");
            if (OffSystemDrive(programData, systemDrive)) problems.Add($"ProgramData is on {programData}, not the system drive");
            return problems;
        }

        private static bool OffSystemDrive(string path, string systemDrive) =>
            !string.IsNullOrEmpty(path) && !path.StartsWith("%SystemDrive%", StringComparison.OrdinalIgnoreCase)
            && !path.StartsWith(systemDrive.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }
}
