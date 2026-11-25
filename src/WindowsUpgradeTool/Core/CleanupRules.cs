using System;
using System.Linq;

namespace WindowsUpgradeTool.Core
{
    /// <summary>The decisions of the cleanup, after Start-WindowsCleanup (MEM.Zone), Windows 10 "Recommended" profile.</summary>
    public static class CleanupRules
    {
        /// <summary>
        /// Disk Cleanup handlers that run (subkeys of HKLM\...\Explorer\VolumeCaches); missing ones are skipped.
        /// Recycle Bin, Windows ESD installation files, DownloadsFolder and User file versions are deliberately absent: they
        /// destroy user data or Reset this PC. Previous Installations only runs once an operator confirms the upgrade.
        /// </summary>
        public static readonly string[] VolumeCacheHandlers =
        {
            "Active Setup Temp Folders",
            "BranchCache",
            "D3D Shader Cache",
            "Delivery Optimization Files",
            "Device Driver Packages",
            "Diagnostic Data Viewer database files",
            "Downloaded Program Files",
            "Internet Cache Files",
            "Offline Pages Files",
            "Old ChkDsk Files",
            "Setup Log Files",
            "System error memory dump files",
            "System error minidump files",
            "Temporary Files",
            "Temporary Setup Files",
            "Thumbnail Cache",
            "Update Cleanup",
            "Upgrade Discarded Files",
            "Windows Defender",
            "Windows Error Reporting Files",
            "Windows Upgrade Log Files",
        };

        /// <summary>Windows.old and the Setup files around it: kept while the previous Windows can still be restored.</summary>
        public static readonly string[] RollbackHandlers =
        {
            "Previous Installations",
            "Temporary Setup Files",
            "Upgrade Discarded Files",
            "Windows Upgrade Log Files",
        };

        /// <summary>The cleanup's handlers: without the rollback ones while Windows.old exists and the upgrade isn't confirmed.</summary>
        public static string[] HandlersFor(bool rollbackPresent) =>
            rollbackPresent ? VolumeCacheHandlers.Except(RollbackHandlers).ToArray() : VolumeCacheHandlers;

        /// <summary>Orphaned ConfigMgr cache folders newer than this may be downloads in progress.</summary>
        public const int CcmOrphanMinAgeHours = 24;

        /// <summary>Disk Cleanup profile for StateFlags&lt;nnnn&gt; and cleanmgr /sagerun (the fallback for the previous Windows).</summary>
        public const int SageSet = 5432;

        /// <summary>cleanmgr pads the profile to four digits: /sageset:1 writes StateFlags0001.</summary>
        public static string StateFlagsName(int sageSet) => "StateFlags" + sageSet.ToString("D4", System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>
        /// The ConfigMgr client's own rule for letting a cache item go: unreferenced once unused for its TombStoneDuration,
        /// referenced once unused for its MaxCacheDuration. The client reports the last use without saying whether it's local
        /// time or UTC (on a test device it was two hours from WMI's), so the shorter of the two ages counts. Anything
        /// unknown keeps the item: leaving content is safer than pulling it from under a deployment.
        /// </summary>
        public static bool CcmEligible(int? referenceCount, DateTime? lastReferenced, DateTime nowLocal, DateTime nowUtc,
            TimeSpan? tombStone, TimeSpan? maxCache)
        {
            if (referenceCount == null || lastReferenced == null || tombStone == null || maxCache == null) return false;
            var last = lastReferenced.Value;
            var age = new[] { nowLocal - last, nowUtc - last }.Min();
            return age >= (referenceCount == 0 ? tombStone.Value : maxCache.Value);
        }

        /// <summary>The client's durations are minutes (1440 and 43200 by default); a missing or non-positive one is unknown.</summary>
        public static TimeSpan? CcmMinutes(object value)
        {
            if (value == null) return null;
            double minutes;
            try { minutes = Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture); }
            catch (Exception ex) when (ex is FormatException || ex is InvalidCastException || ex is OverflowException) { return null; }
            return minutes > 0 ? TimeSpan.FromMinutes(minutes) : (TimeSpan?)null;
        }
    }
}
