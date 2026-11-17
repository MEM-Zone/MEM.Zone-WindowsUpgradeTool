using System.Collections.Generic;

namespace Win10Upgrade.Core
{
    public sealed class Win11Verdict
    {
        public bool LikelyEligible => Missing.Count == 0;
        public List<string> Missing { get; } = new List<string>();
    }

    /// <summary>
    /// Approximation of Microsoft's Hardware Readiness script. Only drives a warning, so the CPU rule is the
    /// family/model heuristic rather than the full supported-processor list.
    /// </summary>
    public static class Win11Rules
    {
        public static Win11Verdict Evaluate(Win11Facts f)
        {
            var v = new Win11Verdict();
            if (!f.Is64Bit) v.Missing.Add("64-bit OS");
            if (f.TpmMajorVersion < 2) v.Missing.Add(f.TpmMajorVersion == 0 ? "TPM 2.0 (no TPM)" : $"TPM 2.0 (has {f.TpmMajorVersion}.x)");
            if (!f.Uefi) v.Missing.Add("UEFI firmware");
            else if (!f.SecureBootCapable) v.Missing.Add("Secure Boot");
            if (f.InstalledRamBytes < 4 * Thresholds.GiB) v.Missing.Add($"4 GB RAM (has {Text.Gb(f.InstalledRamBytes)})");
            if (f.SystemDriveBytes < 60 * Thresholds.GiB) v.Missing.Add($"64 GB disk (C: is {Text.Gb(f.SystemDriveBytes)})");
            if (f.LogicalProcessors < 2 || f.ClockMhz < 1000) v.Missing.Add("2 cores at 1 GHz");
            if (!CpuSupported(f.CpuVendor, f.CpuFamily, f.CpuModel, f.CpuStepping)) v.Missing.Add("supported CPU generation");
            return v;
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
