using System.Collections.Generic;

namespace WindowsUpgradeTool.Core
{
    public sealed class Win11Verdict
    {
        public bool LikelyEligible => Missing.Count == 0;
        public List<string> Missing { get; } = new List<string>();
    }

    /// <summary>
    /// Microsoft's Hardware Readiness script (HardwareReadiness.ps1): the CPU rule is its family/model rule rather than the
    /// per-release supported-processor lists (the 26H2 list isn't published). Drives a warning for the Windows 10 target
    /// and the hardware stops for the Windows 11 target.
    /// </summary>
    public static class Win11Rules
    {
        public const long MinRamBytes = 4 * Thresholds.GiB;
        /// <summary>
        /// Windows 11's documented minimum, 64 GB, read as decimal (59.6 GiB). This is the size of C:, which on a disk sold as
        /// "64 GB" is smaller still once the boot and recovery partitions are taken, so such a disk doesn't reach it.
        /// </summary>
        public const long MinSystemDriveBytes = 64_000_000_000L;
        /// <summary>Microsoft's Hardware Readiness script wants C: at 64 GB counted in GiB ($MinOSDiskSizeGB = 64, Size / 1GB).</summary>
        public const long ReadinessSystemDriveBytes = 64 * Thresholds.GiB;

        public static Win11Verdict Evaluate(Win11Facts f)
        {
            var v = new Win11Verdict();
            if (!f.Is64Bit) v.Missing.Add("64-bit OS");
            if (f.TpmMajorVersion < 2) v.Missing.Add(f.TpmMajorVersion == 0 ? "TPM 2.0 (no TPM)" : $"TPM 2.0 (has {f.TpmMajorVersion}.x)");
            if (!f.Uefi) v.Missing.Add("UEFI firmware");
            else if (!f.SecureBootCapable) v.Missing.Add("Secure Boot");
            if (f.InstalledRamBytes < MinRamBytes) v.Missing.Add($"4 GB RAM (has {Text.Gb(f.InstalledRamBytes)})");
            if (f.SystemDriveBytes < MinSystemDriveBytes) v.Missing.Add($"64 GB disk (C: is {Text.Gb(f.SystemDriveBytes)})");
            if (f.LogicalProcessors < 2 || f.ClockMhz < 1000) v.Missing.Add("2 cores at 1 GHz");
            if (f.Sse42 == false) v.Missing.Add("SSE4.2 and POPCNT instructions");
            if (!CpuSupported(f.CpuVendor, f.CpuFamily, f.CpuModel, f.CpuStepping)) v.Missing.Add("supported CPU generation");
            return v;
        }

        /// <summary>
        /// The Windows 11 target's hardware checks, one per requirement Setup enforces (it reports every one of them as the
        /// same 0xC1900200, so the device is checked here first). Each failure that Windows or the firmware vendor's tools
        /// can fix has its own id, so the window offers exactly one fix for it (<see cref="CheckFixes"/>).
        /// </summary>
        public static List<CheckResult> Checks(Win11Facts f)
        {
            var checks = new List<CheckResult>();
            void Add(string id, Severity s, string title, string detail = "") => checks.Add(new CheckResult(id, s, title, detail));

            if (f.TpmFound == null)
                Add("tpm", Severity.Warn, "TPM state unknown", "Windows didn't answer the TPM query; Setup checks it and stops without TPM 2.0.");
            else if (f.TpmFound == false)
                Add("tpm", Severity.Stop, "No TPM found",
                    "Windows 11 needs TPM 2.0. Most devices from 2016 on have one turned off in the firmware (Intel PTT, AMD fTPM, Security Chip): 'prepare-win11 /Fix Tpm' turns it on where the vendor's tools allow, or turn it on in the firmware settings.");
            else if (f.TpmMajorVersion == 0)
                Add("tpm", Severity.Warn, "TPM version unknown", "Windows found a TPM but didn't report its version; Setup stops without TPM 2.0.");
            else if (f.TpmMajorVersion < 2)
                Add("tpmversion", Severity.Stop, $"TPM {f.TpmMajorVersion}.x, not 2.0",
                    "Windows 11 needs TPM 2.0. Some models can move their TPM to 2.0 with a firmware update from the vendor; otherwise this device stays on Windows 10.");
            else if (f.TpmEnabled == false || f.TpmActivated == false)
                Add("tpm", Severity.Stop, "TPM 2.0 is turned off",
                    "'prepare-win11 /Fix Tpm' turns it on: through the vendor's firmware settings, else by asking the firmware at the next restart (someone may have to confirm on screen).");
            else if (f.TpmReady == false)
                Add("tpm", Severity.Stop, "TPM 2.0 isn't ready", "Windows hasn't provisioned it yet; 'prepare-win11 /Fix Tpm' prepares it.");
            else
                Add("tpm", Severity.Pass, "TPM 2.0");

            if (!f.Uefi)
                Add("uefi", Severity.Stop, "Legacy BIOS boot",
                    "Windows 11 needs UEFI. 'prepare-win11 /Fix Gpt' converts the disk and switches the firmware to UEFI where the vendor's tools can (HP 2019 models, Dell with Dell Command | Configure); otherwise convert with MBR2GPT and switch in the firmware settings.");
            else if (!f.SecureBootCapable)
                Add("securebootsupport", Severity.Stop, "Firmware without Secure Boot",
                    "Windows 11 needs Secure Boot support. A firmware update from the vendor may add it.");
            else if (f.SecureBootOn == false)
                Add("secureboot", Severity.Warn, "Secure Boot is off",
                    "Windows 11 only needs it supported, which it is; turning it on is recommended ('prepare-win11 /Fix SecureBoot').");
            else
                Add("secureboot", Severity.Pass, f.SecureBootOn == true ? "UEFI, Secure Boot on" : "UEFI, Secure Boot supported");

            if (f.SystemDiskGpt == null)
                Add("gpt", Severity.Warn, "System disk partition style unknown", "Windows didn't answer the disk query; Windows 11 needs a GPT system disk.");
            else if (f.SystemDiskGpt == false)
                Add("gpt", Severity.Stop, "System disk is MBR",
                    "Windows 11 boots from GPT only. 'prepare-win11 /Fix Gpt' converts it with MBR2GPT, keeping the data, once it has proven the firmware can switch to UEFI.");
            else
                Add("gpt", Severity.Pass, "GPT system disk");

            var cpu = new List<string>();
            if (!f.Is64Bit) cpu.Add("64-bit Windows");
            if (f.LogicalProcessors < 2 || f.ClockMhz < 1000) cpu.Add($"2 cores at 1 GHz (has {f.LogicalProcessors} at {f.ClockMhz} MHz)");
            if (!CpuSupported(f.CpuVendor, f.CpuFamily, f.CpuModel, f.CpuStepping))
                cpu.Add($"a supported processor generation ({f.CpuVendor} family {f.CpuFamily} model {f.CpuModel})");
            // 24H2 and later need SSE4.2 and POPCNT. Windows reports no POPCNT flag; every x64 CPU with SSE4.2 has POPCNT
            // (Intel Nehalem, AMD Bulldozer on), so SSE4.2 stands for both.
            if (f.Sse42 == false) cpu.Add("SSE4.2 and POPCNT instructions");
            if (cpu.Count > 0)
                Add("cpu", Severity.Stop, "Processor doesn't meet Windows 11's requirements", "Needs " + string.Join("; ", cpu) + ". No setting changes this.");
            else
                Add("cpu", Severity.Pass, "Processor supported", f.Sse42 == null ? "SSE4.2 isn't reported by this Windows; the processor generation implies it." : "");

            if (f.InstalledRamBytes < MinRamBytes)
                Add("ram", Severity.Stop, $"{Text.Gb(f.InstalledRamBytes)} of memory", "Windows 11 needs 4 GB.");
            else
                Add("ram", Severity.Pass, $"{Text.Gb(f.InstalledRamBytes)} of memory");

            // Text.Gb counts in GiB; Windows 11's 64 GB is decimal, so the messages give C: in billions of bytes as well, rounded
            // down so a C: just short of 64 billion doesn't read as 64.0.
            var decimalGb = (System.Math.Floor(f.SystemDriveBytes / 1e8) / 10).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            if (f.SystemDriveBytes < MinSystemDriveBytes)
                Add("storage", Severity.Stop, $"C: is {Text.Gb(f.SystemDriveBytes)}",
                    $"Windows 11 needs a 64 GB system drive (64 billion bytes); C: has {decimalGb} billion. Extend C: if its disk has room; otherwise this device stays on Windows 10.");
            else if (f.SystemDriveBytes < ReadinessSystemDriveBytes)
                Add("storage", Severity.Warn, $"C: is {Text.Gb(f.SystemDriveBytes)}",
                    $"Above Windows 11's 64 GB minimum ({decimalGb} billion bytes), but under the 64 GiB (68.7 billion bytes) Microsoft's Hardware Readiness script checks for, so that script reports this device as not ready. If Setup stops on storage, extend C:.");
            else
                Add("storage", Severity.Pass, $"C: is {Text.Gb(f.SystemDriveBytes)}");

            return checks;
        }

        public static bool CpuSupported(string vendor, int family, int model, int stepping)
        {
            switch (vendor)
            {
                case "GenuineIntel":
                    if (family >= 6 && model <= 95 && model != 85) return false;
                    if (family == 6 && (model == 142 || model == 158) && stepping == 9) return false;
                    return true;
                case "AuthenticAMD":
                    if (family < 23) return false;
                    if (family == 23 && (model == 1 || model == 17)) return false;
                    return true;
                default:
                    return false;
            }
        }
    }
}
