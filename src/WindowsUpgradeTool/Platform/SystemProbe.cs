using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.ServiceProcess;
using System.Security.Principal;
using Microsoft.Win32;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    internal static class SystemProbe
    {
        public static bool IsAdmin() => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

        public static DeviceFacts Collect(Logger log, bool launchOnly = false)
        {
            var d = new DeviceFacts();
            ReadQuick(d);
            LogPendingReboot(d, log);
            if (launchOnly) return d;
            foreach (var group in new[] { ProbeGroup.Activation, ProbeGroup.Security, ProbeGroup.Win11, ProbeGroup.Health }) Probe(d, group, log);
            return d;
        }

        /// <summary>Some checks again: quick facts read fresh, <paramref name="groups"/> probed again, the rest kept from <paramref name="earlier"/>.</summary>
        public static DeviceFacts Recheck(DeviceFacts earlier, IEnumerable<ProbeGroup> groups, Logger log)
        {
            var d = earlier.Copy();
            ReadQuick(d);
            LogPendingReboot(d, log);
            d.Uptime = DateTime.UtcNow - (d.LastBootUtc ?? Native.LastBootUtc());
            foreach (var group in groups.Where(g => g != ProbeGroup.Quick).Distinct()) Probe(d, group, log);
            return d;
        }

        private static void LogPendingReboot(DeviceFacts d, Logger log)
        {
            if (!d.RebootPendingCbs && !d.RebootPendingWu) return;
            var flags = new List<string>();
            if (d.RebootPendingCbs) flags.Add(@"Component Based Servicing\RebootPending");
            if (d.RebootPendingWu) flags.Add(@"WindowsUpdate\Auto Update\RebootRequired");
            var lastBoot = d.LastBootUtc ?? Native.LastBootUtc();
            log.Info($"Pending restart: {string.Join(", ", flags)}; last boot {lastBoot.ToLocalTime():yyyy-MM-dd HH:mm}");
        }

        private static void ReadQuick(DeviceFacts d)
        {
            d.ComputerName = Environment.MachineName;
            d.IsAdmin = IsAdmin();
            ReadVersion(out var edition, out var installationType, out var build, out var ubr);
            d.EditionId = edition;
            d.InstallationType = installationType;
            d.Build = build;
            d.Ubr = ubr;
            d.Architecture = Architecture();
            d.UiLanguage = new CultureInfo(Native.GetSystemDefaultUILanguage()).Name;
            d.RebootPendingCbs = PendingRebootCbs();
            d.RebootPendingWu = PendingRebootWu();
            d.PendingFileRename = PendingFileRenameOps();
            d.LastBootUtc = Native.LastBootUtc();

            d.SetupRunning = Process.GetProcessesByName("SetupHost").Length > 0;

            d.HasBattery = false;
            d.OnAc = false;
            if (Native.GetSystemPowerStatus(out var power))
            {
                d.HasBattery = power.BatteryFlag != 255 && (power.BatteryFlag & 128) == 0;
                d.OnAc = power.ACLineStatus == 1;
            }

            d.SystemFreeBytes = new DriveInfo(Paths.SystemDriveRoot).AvailableFreeSpace;
        }

        private static void Probe(DeviceFacts d, ProbeGroup group, Logger log)
        {
            switch (group)
            {
                case ProbeGroup.Activation:
                    d.LicenseChannel = Licensing.WindowsChannel(log);
                    var kms = Network.FindKmsHost(log);
                    d.KmsHost = kms?.ToString();
                    d.KmsReachable = kms != null && Network.TcpReachable(kms, log);
                    d.EsuEndpointReachable = Network.HttpReachable("https://activation-v2.sls.microsoft.com/", log);
                    break;
                case ProbeGroup.Security:
                    d.BitLockerOn = BitLockerOn(log);
                    d.ThirdPartyAntivirus = SecurityProducts.ThirdPartyAntivirus(AntivirusNames(log));
                    d.ThirdPartyEncryption = SecurityProducts.EncryptionProduct(ServiceAndDeviceNames());
                    break;
                case ProbeGroup.Win11:
                    d.Win11 = Win11(log, new DriveInfo(Paths.SystemDriveRoot).TotalSize, Environment.Is64BitOperatingSystem);
                    break;
                case ProbeGroup.Health:
                    HealthProbe.Fill(d, log);
                    break;
            }
        }

        private static List<string> ServiceAndDeviceNames()
        {
            var controllers = new List<ServiceController>();
            try
            {
                controllers.AddRange(ServiceController.GetServices());
                controllers.AddRange(ServiceController.GetDevices());
                return controllers.Select(s => s.ServiceName).ToList();
            }
            finally
            {
                foreach (var controller in controllers) controller.Dispose();
            }
        }

        /// <summary>
        /// x86, x64 or arm64. Not Environment.Is64BitOperatingSystem: on Windows 10 on ARM this exe runs as emulated x86 and
        /// that reports 64-bit, which reads as x64 and lets x64 media through.
        /// </summary>
        public static string Architecture()
        {
            var arch = Parsers.OsArchitecture(Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE"),
                Environment.GetEnvironmentVariable("PROCESSOR_ARCHITEW6432"));
            if (string.IsNullOrWhiteSpace(arch))
                throw new ToolException("Windows' architecture is unknown: PROCESSOR_ARCHITECTURE is missing from this process's environment. Run the tool from a normal command prompt or session.");
            return arch;
        }

        /// <summary>The Windows 11 requirements alone, for prepare-win11.</summary>
        public static Win11Facts Hardware(Logger log) =>
            Win11(log, new DriveInfo(Paths.SystemDriveRoot).TotalSize, Environment.Is64BitOperatingSystem);

        public static void ReadVersion(out string edition, out string installationType, out int build, out int ubr) =>
            ReadVersion(out edition, out installationType, out build, out ubr, out _);

        public static void ReadVersion(out string edition, out string installationType, out int build, out int ubr, out string release)
        {
            using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var cv = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
            {
                if (cv == null) throw new ToolException("Can't read the Windows version from the registry.");
                release = cv.GetValue("DisplayVersion") as string;
                if (string.IsNullOrWhiteSpace(release)) release = cv.GetValue("ReleaseId") as string;
                edition = cv.GetValue("EditionID") as string;
                installationType = cv.GetValue("InstallationType") as string;
                int.TryParse(cv.GetValue("CurrentBuildNumber") as string ?? cv.GetValue("CurrentBuild") as string,
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out build);
                ubr = cv.GetValue("UBR") is int u ? u : 0;
            }
        }

        /// <summary>Windows' own setup flags are clear: Setup has handed the device over (SystemSetupInProgress, OOBEInProgress).</summary>
        public static bool SetupIdle()
        {
            using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var setup = hklm.OpenSubKey(@"SYSTEM\Setup"))
                return setup == null || (Convert.ToInt32(setup.GetValue("SystemSetupInProgress", 0)) == 0 && Convert.ToInt32(setup.GetValue("OOBEInProgress", 0)) == 0);
        }

        /// <summary>The running edition is <paramref name="editionId"/>; true when there's nothing to compare with.</summary>
        public static bool EditionIs(string editionId)
        {
            if (string.IsNullOrEmpty(editionId)) return true;
            ReadVersion(out var edition, out _, out _, out _);
            return string.Equals(edition, editionId, StringComparison.OrdinalIgnoreCase);
        }

        public static int CurrentBuild(out int ubr)
        {
            ReadVersion(out _, out _, out var build, out ubr);
            return build;
        }

        public static bool PendingReboot() => PendingRebootCbs() || PendingRebootWu();

        public static bool PendingFileRenameOps()
        {
            using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var sm = hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager"))
                return sm?.GetValue("PendingFileRenameOperations") is string[] ops && ops.Length > 0;
        }

        private static bool PendingRebootCbs()
        {
            using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                return KeyExists(hklm, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending");
        }

        private static bool PendingRebootWu()
        {
            using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                return KeyExists(hklm, @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired");
        }

        private static bool KeyExists(RegistryKey root, string path)
        {
            using (var k = root.OpenSubKey(path)) return k != null;
        }

        /// <summary>What Security Center lists; empty where it isn't available.</summary>
        private static List<string> AntivirusNames(Logger log)
        {
            var names = new List<string>();
            try
            {
                using (var searcher = new ManagementObjectSearcher(@"root\SecurityCenter2", "SELECT displayName FROM AntiVirusProduct"))
                    foreach (ManagementObject mo in searcher.Get())
                        using (mo) names.Add(mo["displayName"] as string);
            }
            catch (Exception ex) when (FirmwareAccess.IsWmiError(ex))
            {
                log.Detail("Security Center unavailable: " + ex.Message);
            }
            return names;
        }

        public static bool BitLockerOn(Logger log)
        {
            var drive = Paths.SystemDriveRoot.TrimEnd('\\');
            try
            {
                using (var searcher = new ManagementObjectSearcher(@"root\CIMV2\Security\MicrosoftVolumeEncryption",
                           $"SELECT ProtectionStatus FROM Win32_EncryptableVolume WHERE DriveLetter='{drive}'"))
                {
                    foreach (ManagementObject mo in searcher.Get())
                        using (mo) return Convert.ToUInt32(mo["ProtectionStatus"]) == 1;
                }
            }
            catch (Exception ex) when (FirmwareAccess.IsWmiError(ex))
            {
                log.Detail("BitLocker status unavailable: " + ex.Message);
            }
            return false;
        }

        private static Win11Facts Win11(Logger log, long systemDriveBytes, bool is64Bit)
        {
            var f = new Win11Facts
            {
                Is64Bit = is64Bit,
                SystemDriveBytes = systemDriveBytes,
                LogicalProcessors = Environment.ProcessorCount,
            };
            ReadTpm(f, log);
            f.SystemDiskGpt = SystemDiskGpt(log);
            // Windows reports SSE4.2 only from the kernels that know the SSE flags; SSSE3 (36) tells whether this one does.
            if (Native.IsProcessorFeaturePresent(Native.PfSse42)) f.Sse42 = true;
            else if (Native.IsProcessorFeaturePresent(Native.PfSsse3)) f.Sse42 = false;
            else log.Detail("This Windows doesn't report SSE features; the CPU generation decides.");
            if (Native.GetFirmwareType(out var firmware)) f.Uefi = firmware == 2;
            if (Native.GetPhysicallyInstalledSystemMemory(out var kb)) f.InstalledRamBytes = (long)kb * 1024;

            using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            {
                using (var sb = hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State"))
                {
                    var secureBoot = sb?.GetValue("UEFISecureBootEnabled");
                    f.SecureBootCapable = secureBoot != null;
                    f.SecureBootOn = secureBoot is int on ? on == 1 : (bool?)null;
                }
                using (var cpu = hklm.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
                {
                    f.ClockMhz = cpu?.GetValue("~MHz") is int mhz ? mhz : 0;
                    var id = Parsers.ParseCpuIdentifier(cpu?.GetValue("VendorIdentifier") as string, cpu?.GetValue("Identifier") as string);
                    if (id != null)
                    {
                        f.CpuVendor = id.Vendor;
                        f.CpuFamily = id.Family;
                        f.CpuModel = id.Model;
                        f.CpuStepping = id.Stepping;
                    }
                }
            }
            return f;
        }

        /// <summary>
        /// Win32_Tpm: no instance means Windows sees no TPM (absent, or hidden by the firmware). A failed query leaves every
        /// TPM fact unknown, never "missing".
        /// </summary>
        private static void ReadTpm(Win11Facts f, Logger log)
        {
            try
            {
                // Every property, so the instance carries the path IsReady is invoked on.
                using (var searcher = new ManagementObjectSearcher(@"root\CIMV2\Security\MicrosoftTpm", "SELECT * FROM Win32_Tpm"))
                using (var results = searcher.Get())
                {
                    f.TpmFound = false;
                    foreach (ManagementObject mo in results)
                    {
                        using (mo)
                        {
                            f.TpmFound = true;
                            var spec = (mo["SpecVersion"] as string ?? "").Split(',')[0].Trim();
                            f.TpmMajorVersion = int.TryParse(spec.Split('.')[0], out var major) ? major : 0;
                            f.TpmEnabled = mo["IsEnabled_InitialValue"] as bool?;
                            f.TpmActivated = mo["IsActivated_InitialValue"] as bool?;
                            f.TpmReady = TpmIsReady(mo, log);
                        }
                        break;
                    }
                }
            }
            catch (Exception ex) when (FirmwareAccess.IsWmiError(ex))
            {
                f.TpmFound = null;
                log.Detail("TPM query failed: " + ex.Message);
            }
        }

        private static bool? TpmIsReady(ManagementObject tpm, Logger log)
        {
            try
            {
                using (var result = tpm.InvokeMethod("IsReady", null, null))
                    return result != null && Convert.ToUInt32(result["ReturnValue"]) == 0 ? result["IsReady"] as bool? : null;
            }
            catch (Exception ex) when (FirmwareAccess.IsWmiError(ex))
            {
                log.Detail("TPM IsReady failed: " + ex.Message);
                return null;
            }
        }

        /// <summary>MSFT_Disk.PartitionStyle of the disk holding the system partition: 1 MBR, 2 GPT; null when it can't be read.</summary>
        private static bool? SystemDiskGpt(Logger log)
        {
            try
            {
                foreach (var filter in new[] { "IsSystem = TRUE", "IsBoot = TRUE" })
                {
                    using (var searcher = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT Number, PartitionStyle FROM MSFT_Disk WHERE " + filter))
                    using (var results = searcher.Get())
                    {
                        foreach (ManagementObject mo in results)
                        {
                            using (mo)
                            {
                                var style = Convert.ToUInt32(mo["PartitionStyle"]);
                                log.Detail($"System disk {mo["Number"]} partition style {style} ({filter})");
                                return style == 2 ? true : style == 1 ? false : (bool?)null;
                            }
                        }
                    }
                }
                log.Detail("No disk reports the system partition.");
            }
            catch (Exception ex) when (FirmwareAccess.IsWmiError(ex))
            {
                log.Detail("Disk query failed: " + ex.Message);
            }
            return null;
        }
    }
}
