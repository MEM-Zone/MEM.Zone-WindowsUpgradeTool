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

        /// <summary>Disk Cleanup profile for StateFlags&lt;nnnn&gt; and cleanmgr /sagerun.</summary>
        public const int SageSet = 5432;

        public const int CcmCacheAgeDays = 7;

        /// <summary>Orphaned ConfigMgr cache folders newer than this may be downloads in progress.</summary>
        public const int CcmOrphanMinAgeHours = 24;

        /// <summary>cleanmgr pads the profile to four digits: /sageset:1 writes StateFlags0001.</summary>
        public static string StateFlagsName(int sageSet) => "StateFlags" + sageSet.ToString("D4", System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>
        /// A ConfigMgr cache item goes only when not persisted, not referenced and last referenced before the cutoff.
        /// Older clients lack some properties: missing persistence means not persisted, a missing reference count or
        /// date keeps the item, since leaving content is safer than pulling it from under a deployment.
        /// </summary>
        public static bool CcmItemRemovable(bool? persisted, long? referenceCount, DateTime? lastReferenced, DateTime cutoff) =>
            persisted != true && referenceCount == 0 && lastReferenced.HasValue && lastReferenced.Value <= cutoff;
    }
}
