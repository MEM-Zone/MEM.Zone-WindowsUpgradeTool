using System;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>
    /// Software Licensing WMI provider. Keys go through InstallProductKey rather than slmgr so they never appear on a command line.
    /// </summary>
    internal static class Licensing
    {
        private const string WindowsApplicationId = "55c92734-d682-4d71-983e-d6ec3f16059f";
        private const string Scope = @"root\cimv2";

        public static string WindowsChannel(Logger log)
        {
            try
            {
                using (var product = WindowsProduct())
                    return product?["ProductKeyChannel"] as string ?? "None";
            }
            catch (Exception ex) when (IsWmiError(ex))
            {
                log.Detail("Licence channel unavailable: " + Describe(ex));
                return "Unknown";
            }
        }

        internal sealed class LicenceInfo
        {
            public uint? Status { get; set; }
            public string PartialKey { get; set; }
            /// <summary>For phone activation: the number the activation line asks for.</summary>
            public string InstallationId { get; set; }
        }

        /// <summary>One licence's state, its key's last five characters and its Installation ID; null when it isn't on this device.</summary>
        public static LicenceInfo Info(string activationId)
        {
            if (!Guid.TryParse(activationId, out _)) throw new ArgumentException("Not an activation ID: " + activationId);
            using (var searcher = new ManagementObjectSearcher(Scope,
                       $"SELECT LicenseStatus, PartialProductKey, OfflineInstallationId FROM SoftwareLicensingProduct WHERE ID='{activationId}'"))
            {
                foreach (ManagementObject mo in searcher.Get())
                    using (mo)
                        return new LicenceInfo
                        {
                            Status = mo["LicenseStatus"] == null ? (uint?)null : Convert.ToUInt32(mo["LicenseStatus"]),
                            PartialKey = mo["PartialProductKey"] as string,
                            InstallationId = mo["OfflineInstallationId"] as string,
                        };
            }
            return null;
        }

        /// <summary>Windows' own licence state; null when no Windows key is installed.</summary>
        public static uint? WindowsStatus()
        {
            using (var product = WindowsProduct())
                return product == null ? (uint?)null : Convert.ToUInt32(product["LicenseStatus"]);
        }

        public static bool WindowsActivated()
        {
            using (var product = WindowsProduct())
                return product != null && Convert.ToUInt32(product["LicenseStatus"]) == 1;
        }

        public static void ActivateWindows()
        {
            using (var product = WindowsProduct())
            {
                if (product == null) throw new ToolException("No Windows product key is installed.");
                product.InvokeMethod("Activate", null);
            }
        }

        public static void InstallProductKey(string key)
        {
            using (var service = Service())
            {
                service.InvokeMethod("InstallProductKey", new object[] { key });
                service.InvokeMethod("RefreshLicenseStatus", null);
            }
        }

        public static bool HasKey(string activationId)
        {
            using (var product = Product(activationId))
                return product != null && !string.IsNullOrEmpty(product["PartialProductKey"] as string);
        }

        public static bool IsLicensed(string activationId)
        {
            using (var product = Product(activationId))
                return product != null && Convert.ToUInt32(product["LicenseStatus"]) == 1;
        }

        public static bool IsEsuYearActive(int year) =>
            year >= 1 && year <= 3 && IsLicensed(Keys.EsuActivationId(year));

        public static int[] ActiveEsuYears(int upToYear)
        {
            int max = Math.Min(3, Math.Max(0, upToYear));
            return max == 0 ? new int[0] : Enumerable.Range(1, max).Where(IsEsuYearActive).ToArray();
        }

        /// <summary>Every ESU year up to the one in effect is activated: the device has ESU and needs no keys.</summary>
        public static bool EsuActive() =>
            Enumerable.Range(1, Math.Max(1, Keys.EsuYearFor(DateTime.Today))).All(IsEsuYearActive);

        public static void Activate(string activationId)
        {
            using (var product = Product(activationId))
            {
                if (product == null) throw new ToolException($"Licence {activationId} isn't present on this device.");
                product.InvokeMethod("Activate", null);
            }
        }

        /// <summary>Same as slmgr /cpky: removes the key from the registry so it can't be read back.</summary>
        public static void ClearKeyFromRegistry()
        {
            using (var service = Service()) service.InvokeMethod("ClearProductKeyFromRegistry", null);
        }

        public static bool IsWmiError(Exception ex) => ex is ManagementException || ex is COMException;

        public static string Describe(Exception ex) =>
            ex is COMException com ? $"0x{unchecked((uint)com.ErrorCode):X8} {com.Message}" : ex.Message;

        private static ManagementObject WindowsProduct()
        {
            var query = "SELECT ID, LicenseStatus, ProductKeyChannel, LicenseDependsOn, PartialProductKey FROM SoftwareLicensingProduct " +
                        $"WHERE ApplicationID='{WindowsApplicationId}' AND PartialProductKey IS NOT NULL";
            using (var searcher = new ManagementObjectSearcher(Scope, query))
            {
                foreach (ManagementObject mo in searcher.Get())
                {
                    if (string.IsNullOrEmpty(mo["LicenseDependsOn"] as string)) return mo;
                    mo.Dispose();
                }
            }
            return null;
        }

        private static ManagementObject Product(string activationId)
        {
            if (!Guid.TryParse(activationId, out _)) throw new ArgumentException("Not an activation ID: " + activationId);
            using (var searcher = new ManagementObjectSearcher(Scope,
                       $"SELECT ID, LicenseStatus, PartialProductKey FROM SoftwareLicensingProduct WHERE ID='{activationId}'"))
            {
                foreach (ManagementObject mo in searcher.Get()) return mo;
            }
            return null;
        }

        private static ManagementObject Service()
        {
            using (var searcher = new ManagementObjectSearcher(Scope, "SELECT * FROM SoftwareLicensingService"))
            {
                foreach (ManagementObject mo in searcher.Get()) return mo;
            }
            throw new ToolException("SoftwareLicensingService is unavailable.");
        }

        /// <summary>
        /// The update is on Windows: in its list of updates (Win32_QuickFixEngineering), or in component servicing, which
        /// also knows the packages that list leaves out (one installed with DISM, or one a later cumulative update replaced).
        /// </summary>
        public static bool HotfixInstalled(string kb)
        {
            using (var searcher = new ManagementObjectSearcher(Scope, $"SELECT HotFixID FROM Win32_QuickFixEngineering WHERE HotFixID='KB{kb}'"))
            using (var results = searcher.Get())
                if (results.Count > 0) return true;
            return ServicingInstalled(kb);
        }

        private static bool ServicingInstalled(string kb)
        {
            try
            {
                using (var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64))
                using (var packages = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\Packages"))
                {
                    foreach (var name in packages?.GetSubKeyNames() ?? new string[0])
                    {
                        if (!CbsPackages.IsFor(name, kb)) continue;
                        using (var package = packages.OpenSubKey(name))
                            if (package?.GetValue("CurrentState") is int state && CbsPackages.Installed(state)) return true;
                    }
                }
            }
            catch (Exception ex) when (ex is System.Security.SecurityException || ex is UnauthorizedAccessException || ex is System.IO.IOException)
            {
                // Without access the list of updates is all there is.
            }
            return false;
        }
    }
}
