using System;
using System.Collections.Generic;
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
        private static readonly TimeSpan HotfixCacheTtl = TimeSpan.FromSeconds(15);
        private static readonly object HotfixCacheLock = new object();
        private static DateTime _hotfixCacheUtc = DateTime.MinValue;
        private static HashSet<string> _qfeCache;
        private static string[] _cbsNamesCache;

        public static void InvalidateHotfixCache()
        {
            lock (HotfixCacheLock)
            {
                _hotfixCacheUtc = DateTime.MinValue;
                _qfeCache = null;
                _cbsNamesCache = null;
            }
        }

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
            using (var results = searcher.Get())
            {
                foreach (ManagementObject mo in results)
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
            if (max == 0) return new int[0];
            var ids = Enumerable.Range(1, max).Select(y => new { Year = y, Id = Keys.EsuActivationId(y) }).ToList();
            var where = string.Join(" OR ", ids.Select(x => $"ID='{x.Id}'"));
            var active = new HashSet<int>();
            using (var searcher = new ManagementObjectSearcher(Scope, $"SELECT ID, LicenseStatus FROM SoftwareLicensingProduct WHERE {where}"))
            using (var results = searcher.Get())
            {
                foreach (ManagementObject mo in results)
                {
                    using (mo)
                    {
                        var id = mo["ID"] as string;
                        var status = mo["LicenseStatus"];
                        if (id == null || status == null || Convert.ToUInt32(status) != 1) continue;
                        var match = ids.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
                        if (match != null) active.Add(match.Year);
                    }
                }
            }
            return Enumerable.Range(1, max).Where(active.Contains).ToArray();
        }

        /// <summary>Every ESU year up to the one in effect is activated: the device has ESU and needs no keys.</summary>
        public static bool EsuActive()
        {
            int target = Math.Max(1, Keys.EsuYearFor(DateTime.Today));
            return ActiveEsuYears(target).Length == target;
        }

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
            using (var results = searcher.Get())
            {
                foreach (ManagementObject mo in results)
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
            using (var results = searcher.Get())
            {
                foreach (ManagementObject mo in results) return mo;
            }
            return null;
        }

        private static ManagementObject Service()
        {
            using (var searcher = new ManagementObjectSearcher(Scope, "SELECT * FROM SoftwareLicensingService"))
            using (var results = searcher.Get())
            {
                foreach (ManagementObject mo in results) return mo;
            }
            throw new ToolException("SoftwareLicensingService is unavailable.");
        }

        /// <summary>
        /// The update is on Windows: in its list of updates (Win32_QuickFixEngineering), or in component servicing, which
        /// also knows the packages that list leaves out (one installed with DISM, or one a later cumulative update replaced).
        /// Snapshotted briefly so repeated KB checks in a single run don't walk WMI/CBS over and over.
        /// </summary>
        public static bool HotfixInstalled(string kb)
        {
            if (string.IsNullOrWhiteSpace(kb)) return false;
            EnsureHotfixCache(out var qfe, out var cbsNames);
            if (qfe.Contains("KB" + kb)) return true;
            return ServicingInstalled(kb, cbsNames);
        }

        private static void EnsureHotfixCache(out HashSet<string> qfe, out string[] cbsNames)
        {
            lock (HotfixCacheLock)
            {
                if (_qfeCache != null && _cbsNamesCache != null && DateTime.UtcNow - _hotfixCacheUtc < HotfixCacheTtl)
                {
                    qfe = _qfeCache;
                    cbsNames = _cbsNamesCache;
                    return;
                }
                var loadedQfe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var searcher = new ManagementObjectSearcher(Scope, "SELECT HotFixID FROM Win32_QuickFixEngineering"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject mo in results)
                        using (mo)
                            if (mo["HotFixID"] is string id && id.Length > 0) loadedQfe.Add(id);
                }
                string[] loadedCbs = new string[0];
                try
                {
                    using (var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64))
                    using (var packages = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\Packages"))
                        loadedCbs = packages?.GetSubKeyNames() ?? new string[0];
                }
                catch (Exception ex) when (ex is System.Security.SecurityException || ex is UnauthorizedAccessException || ex is System.IO.IOException)
                {
                    // Without access the list of updates is all there is.
                }
                _qfeCache = qfe = loadedQfe;
                _cbsNamesCache = cbsNames = loadedCbs;
                _hotfixCacheUtc = DateTime.UtcNow;
            }
        }

        private static bool ServicingInstalled(string kb, string[] packageNames)
        {
            try
            {
                using (var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64))
                using (var packages = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\Packages"))
                {
                    if (packages == null) return false;
                    foreach (var name in packageNames)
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
