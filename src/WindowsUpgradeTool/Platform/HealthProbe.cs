using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>
    /// The device facts the repair before Setup looks at. Each is read on its own: one that can't be read stays null and its
    /// check is left out, so a probe never fails the run.
    /// </summary>
    internal static class HealthProbe
    {
        public static void Fill(DeviceFacts d, Logger log)
        {
            FillRepairFacts(d, log);
            d.ExternalDrives = Read("external drives", log, ExternalDrives);
            d.ProfileProblems = Read("profiles", log, ProfileProblems);
            d.DriverProblems = Read("drivers", log, DriverProblems);
            d.SafeguardHolds = Read("safeguard holds", log, SafeguardHolds);
            d.DiskFailurePredicted = Read("disk health", log, () =>
            {
                using (var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT PredictFailure FROM MSStorageDriver_FailurePredictStatus"))
                using (var results = searcher.Get())
                {
                    int count = 0;
                    bool predicted = false;
                    foreach (ManagementObject v in results)
                    {
                        using (v)
                        {
                            count++;
                            if (v["PredictFailure"] as bool? == true) predicted = true;
                        }
                    }
                    return count == 0 ? (bool?)null : predicted;
                }
            });
            d.UpgradeLeftovers = Read("earlier upgrade files", log, () => Leftovers(null));
            d.SystemDisk = SystemDisk(log);
        }

        /// <summary>
        /// What Windows' compatibility appraiser noted per Windows version: GatedBlockId holds the safeguard IDs Windows Update
        /// doesn't offer it for, or "None", and DestBuildNumList the builds it's about. Empty on a device it hasn't run on yet.
        /// </summary>
        private static Dictionary<int, List<string>> SafeguardHolds()
        {
            var holds = new Dictionary<int, List<string>>();
            using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var versions = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\TargetVersionUpgradeExperienceIndicators"))
            {
                foreach (var name in versions?.GetSubKeyNames() ?? new string[0])
                    using (var version = versions.OpenSubKey(name))
                    {
                        var ids = (version?.GetValue("GatedBlockId") as string[] ?? new string[0]).SelectMany(v => v.Split(',')).Select(v => v.Trim())
                            .Where(v => v.Length > 0 && !v.Equals("None", StringComparison.OrdinalIgnoreCase)).ToList();
                        if (ids.Count == 0) continue;
                        foreach (var build in (version.GetValue("DestBuildNumList") as string ?? "").Split(','))
                            if (int.TryParse(build.Trim(), out var number)) holds[number] = ids;
                    }
            }
            return holds;
        }

        /// <summary>
        /// The physical disk holding C: and its reliability counters, queried directly via WMI (root\Microsoft\Windows\Storage)
        /// without spawning PowerShell. Null when unavailable (e.g. RAID or Storage Spaces).
        /// </summary>
        private static DiskHealthFacts SystemDisk(Logger log)
        {
            var letter = Paths.SystemDriveRoot.Substring(0, 1);
            const string storageScope = @"root\Microsoft\Windows\Storage";
            try
            {
                string diskNumber = null;
                using (var searcher = new ManagementObjectSearcher(storageScope, $"SELECT DiskNumber FROM MSFT_Partition WHERE DriveLetter = '{letter}'"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject part in results)
                    {
                        using (part)
                        {
                            diskNumber = part["DiskNumber"]?.ToString();
                            if (!string.IsNullOrEmpty(diskNumber)) break;
                        }
                    }
                }
                if (string.IsNullOrEmpty(diskNumber)) return null;

                using (var searcher = new ManagementObjectSearcher(storageScope, $"SELECT * FROM MSFT_PhysicalDisk WHERE DeviceId = '{diskNumber}'"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject disk in results)
                    {
                        using (disk)
                        {
                            var health = MapHealthStatus(disk["HealthStatus"]);
                            if (health == null) return null;
                            var facts = new DiskHealthFacts
                            {
                                Model = disk["FriendlyName"] as string,
                                Bus = MapBusType(disk["BusType"]),
                                Health = health,
                                Operational = MapOperationalStatus(disk["OperationalStatus"]),
                            };
                            if (!string.IsNullOrEmpty(disk.Path?.RelativePath))
                            {
                                try
                                {
                                    using (var relSearcher = new ManagementObjectSearcher(storageScope, $"ASSOCIATORS OF {{{disk.Path.RelativePath}}} WHERE AssocClass = MSFT_PhysicalDiskToStorageReliabilityCounter"))
                                    using (var relResults = relSearcher.Get())
                                    {
                                        foreach (ManagementObject reliability in relResults)
                                        {
                                            using (reliability)
                                            {
                                                if (reliability["Wear"] != null) facts.Wear = Convert.ToInt32(reliability["Wear"]);
                                                if (reliability["ReadErrorsUncorrected"] != null) facts.UncorrectedReadErrors = Convert.ToInt64(reliability["ReadErrorsUncorrected"]);
                                                break;
                                            }
                                        }
                                    }
                                }
                                catch (Exception ex) when (ex is ManagementException || ex is COMException || ex is InvalidCastException || ex is InvalidOperationException || ex is NotSupportedException)
                                {
                                    // Reliability counters aren't exposed by all controllers/VMs.
                                }
                            }
                            return facts;
                        }
                    }
                }
                return null;
            }
            catch (Exception ex) when (ex is ManagementException || ex is COMException || ex is InvalidCastException || ex is InvalidOperationException || ex is NotSupportedException)
            {
                log.Detail("Couldn't read the system disk's health: " + ex.Message);
                return null;
            }
        }

        private static string MapHealthStatus(object value)
        {
            if (value == null) return null;
            switch (Convert.ToUInt16(value))
            {
                case 0: return "Healthy";
                case 1: return "Warning";
                case 2: return "Unhealthy";
                default: return "Unknown";
            }
        }

        private static string MapBusType(object value)
        {
            if (value == null) return null;
            switch (Convert.ToUInt16(value))
            {
                case 1: return "SCSI";
                case 3: return "ATA";
                case 7: return "USB";
                case 8: return "RAID";
                case 9: return "iSCSI";
                case 10: return "SAS";
                case 11: return "SATA";
                case 12: return "SD";
                case 13: return "MMC";
                case 14: return "Virtual";
                case 16: return "Spaces";
                case 17: return "NVMe";
                default: return null;
            }
        }

        private static string MapOperationalStatus(object value)
        {
            if (!(value is ushort[] codes) || codes.Length == 0) return null;
            string Label(ushort code)
            {
                switch (code)
                {
                    case 2: return "OK";
                    case 3: return "Degraded";
                    case 4: return "Stressed";
                    case 5: return "Predictive Failure";
                    case 6: return "Error";
                    case 7: return "Non-Recoverable Error";
                    case 8: return "Starting";
                    case 9: return "Stopping";
                    case 10: return "Stopped";
                    case 11: return "In Service";
                    default: return code.ToString();
                }
            }
            return string.Join(", ", codes.Select(Label));
        }

        public static void FillRepairFacts(DeviceFacts d, Logger log)
        {
            // A filtered (non-elevated) token lacks these rights anyway: only an elevated one says anything about policy.
            if (d.IsAdmin) d.MissingPrivileges = Read("privileges", log, () => MissingPrivileges(log));
            d.DisabledServices = Read("services", log, DisabledServices);
            // Without elevation the storage classes are empty on a healthy device too.
            if (d.IsAdmin) d.WmiFaults = WmiHealth.Faults(log);
            d.SystemPartitionFreeBytes = null;
            d.SystemPartitionEfi = null;
            Read("system partition", log, () =>
            {
                using (var searcher = new ManagementObjectSearcher("SELECT FreeSpace, FileSystem FROM Win32_Volume WHERE SystemVolume = TRUE"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject volume in results)
                    {
                        using (volume)
                        {
                            d.SystemPartitionFreeBytes = (long)(ulong)volume["FreeSpace"];
                            // An EFI system partition is FAT32; MBR's System Reserved partition is NTFS.
                            d.SystemPartitionEfi = string.Equals(volume["FileSystem"] as string, "FAT32", StringComparison.OrdinalIgnoreCase);
                            return true;
                        }
                    }
                    return false;
                }
            });
            d.VolumeDirty = Read("dirty bit", log, () =>
            {
                var letter = Paths.SystemDriveRoot.TrimEnd('\\');
                using (var searcher = new ManagementObjectSearcher($"SELECT DirtyBitSet FROM Win32_Volume WHERE DriveLetter = '{letter}'"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject v in results)
                        using (v)
                            return v["DirtyBitSet"] as bool?;
                    return (bool?)null;
                }
            });
            d.Uptime = DateTime.UtcNow - Native.LastBootUtc();
        }

        /// <summary>
        /// The earlier upgrade attempts' folders on the system drive, and $WINDOWS.~BT on <paramref name="tempDrive"/>. While
        /// Windows.old is there, Setup's $WINDOWS.~BT and $WINDOWS.~WS belong to its rollback and aren't leftovers.
        /// </summary>
        public static List<string> Leftovers(string tempDrive)
        {
            bool rollback = Directory.Exists(Path.Combine(Paths.SystemDriveRoot, "Windows.old"));
            var found = Health.Leftovers.Select(l => Path.Combine(Paths.SystemDriveRoot, l)).ToList();
            if (!string.IsNullOrEmpty(tempDrive)) found.Add(tempDrive + @":\$WINDOWS.~BT");
            return found.Where(Directory.Exists)
                .Where(f => !rollback || !new[] { "$WINDOWS.~BT", "$WINDOWS.~WS" }.Contains(Path.GetFileName(f), StringComparer.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static T Read<T>(string what, Logger log, Func<T> read)
        {
            try
            {
                return read();
            }
            catch (Exception ex) when (ex is ManagementException || ex is System.Runtime.InteropServices.COMException || ex is IOException
                                       || ex is UnauthorizedAccessException || ex is System.Security.SecurityException || ex is InvalidCastException
                                       || ex is NullReferenceException)
            {
                log.Detail($"Couldn't read {what}: {ex.Message}");
                return default(T);
            }
        }

        private static List<string> MissingPrivileges(Logger log)
        {
            var r = Proc.Run(Path.Combine(Paths.System32, "whoami.exe"), "/priv /fo csv /nh", log);
            var held = Health.ParseWhoamiPrivileges(r.Output);
            return r.ExitCode == 0 && held.Count > 0 ? Health.MissingPrivileges(held) : null;
        }

        /// <summary>Drives on USB disks and removable drives, except the one the tool runs from (an upgrade stick).</summary>
        private static List<string> ExternalDrives()
        {
            var letters = UsbDriveLetters();
            foreach (var drive in DriveInfo.GetDrives().Where(v => v.DriveType == DriveType.Removable && v.IsReady))
                letters.Add(drive.Name.TrimEnd('\\'));
            letters.Remove(Path.GetPathRoot(Paths.RunningExe).TrimEnd('\\'));
            return letters.OrderBy(l => l).ToList();
        }

        /// <summary>
        /// The drive for Setup's temporary files when C: is short (Health.ChooseTempDrive), or null. A USB disk that can't be
        /// told apart counts as external.
        /// </summary>
        public static string AutoTempDrive(Logger log)
        {
            var system = new DriveInfo(Paths.SystemDriveRoot);
            if (system.AvailableFreeSpace >= Thresholds.IsoLaneFreeBytes) return null;
            var usb = Read("USB drives", log, UsbDriveLetters);
            if (usb == null) return null;
            var candidates = new List<DriveSpace>();
            foreach (var v in DriveInfo.GetDrives())
            {
                try
                {
                    if (!v.IsReady || string.Equals(v.Name, system.Name, StringComparison.OrdinalIgnoreCase)) continue;
                    candidates.Add(new DriveSpace
                    {
                        Letter = v.Name.Substring(0, 1),
                        FreeBytes = v.AvailableFreeSpace,
                        Fixed = v.DriveType == DriveType.Fixed,
                        External = usb.Contains(v.Name.TrimEnd('\\')),
                    });
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                }
            }
            return Health.ChooseTempDrive(system.AvailableFreeSpace, candidates);
        }

        /// <summary>Letters of the volumes on USB disks.</summary>
        private static HashSet<string> UsbDriveLetters()
        {
            var letters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var disks = new ManagementObjectSearcher("SELECT DeviceID FROM Win32_DiskDrive WHERE InterfaceType = 'USB'"))
            using (var diskResults = disks.Get())
            {
                foreach (ManagementObject disk in diskResults)
                {
                    using (disk)
                    {
                        var diskId = ((string)disk["DeviceID"]).Replace(@"\", @"\\");
                        using (var parts = new ManagementObjectSearcher($"ASSOCIATORS OF {{Win32_DiskDrive.DeviceID='{diskId}'}} WHERE AssocClass = Win32_DiskDriveToDiskPartition"))
                        using (var partResults = parts.Get())
                        foreach (ManagementObject part in partResults)
                        using (part)
                        using (var volumes = new ManagementObjectSearcher($"ASSOCIATORS OF {{Win32_DiskPartition.DeviceID='{part["DeviceID"]}'}} WHERE AssocClass = Win32_LogicalDiskToPartition"))
                        using (var volumeResults = volumes.Get())
                        foreach (ManagementObject volume in volumeResults)
                        using (volume)
                            letters.Add((string)volume["DeviceID"]);
                    }
                }
            }
            return letters;
        }

        private static List<string> ProfileProblems()
        {
            using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var list = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList"))
            {
                if (list == null) return null;
                var entries = new List<ProfileEntry>();
                foreach (var sid in list.GetSubKeyNames())
                {
                    using (var key = list.OpenSubKey(sid))
                    {
                        var path = key?.GetValue("ProfileImagePath") as string;
                        if (path == null) continue;
                        entries.Add(new ProfileEntry { Sid = sid, Path = path, PathExists = Directory.Exists(path) });
                    }
                }
                string Raw(string name) => list.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                return Health.ProfileProblems(entries, Raw("ProfilesDirectory"), Raw("ProgramData"), Paths.SystemDriveRoot);
            }
        }

        private static List<string> DisabledServices() =>
            Health.RequiredServices.Select(s => s.Key).Where(name => StartValue(name) == Health.Disabled).ToList();

        /// <summary>How a service starts, as the registry has it; null when it isn't installed.</summary>
        public static int? StartValue(string service)
        {
            using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var key = hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + service))
                return key?.GetValue("Start") as int?;
        }

        /// <summary>Present devices whose driver reports a problem; disabled ones (22) and disconnected ones (24, 45) aren't.</summary>
        private static List<string> DriverProblems()
        {
            var found = new HashSet<string>(StringComparer.Ordinal);
            using (var searcher = new ManagementObjectSearcher("SELECT Name, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE ConfigManagerErrorCode <> 0"))
            using (var results = searcher.Get())
            {
                foreach (ManagementObject p in results)
                {
                    using (p)
                    {
                        var code = p["ConfigManagerErrorCode"] as uint?;
                        if (code == 22 || code == 24 || code == 45) continue;
                        found.Add($"{p["Name"] as string ?? "Unknown device"} (code {code})");
                    }
                }
            }
            return found.ToList();
        }
    }
}
