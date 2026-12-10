using System;
using System.Collections.Generic;
using System.Linq;

namespace WindowsUpgradeTool.Core
{
    /// <summary>What a share or a stick must be before the tool writes to it. Null means fine.</summary>
    public static class DeploymentRules
    {
        public const long Fat32MaxFileBytes = uint.MaxValue;
        /// <summary>A bootable stick is formatted FAT32 so UEFI firmware with Secure Boot can start it; Windows formats FAT32 up to 32 GB.</summary>
        /// <summary>Windows formats FAT32 up to 32 GB; one GiB under it leaves no doubt at the boundary.</summary>
        public const long BootPartitionMaxBytes = 31L * Thresholds.GiB;
        /// <summary>A stick sold as 8 GB holds 7.45 GiB.</summary>
        public const long BootStickMinBytes = 7L * Thresholds.GiB;

        public static string ShareNameProblem(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "Enter a share name.";
            if (name.Length > 80) return "Share names are at most 80 characters.";
            if (name.IndexOfAny("\\/[]:|<>+=;,?*\"".ToCharArray()) >= 0) return "A share name can't contain \\ / [ ] : | < > + = ; , ? * or \".";
            return null;
        }

        /// <summary>
        /// The share's folder gets its permissions replaced (and its contents inherit them): only a new folder, an empty one, or
        /// one this tool shared before. Never a drive root or a Windows, program or profile folder.
        /// </summary>
        public static string ShareFolderProblem(string path, bool emptyOrOurs)
        {
            // Plain text rules (no Path calls), so they hold the same wherever they're tested.
            var full = (path ?? "").Trim().TrimEnd('\\');
            if (!System.Text.RegularExpressions.Regex.IsMatch(full, @"^[A-Za-z]:(?:\\[^<>:""/|?*\x00-\x1F]+)*$")
                || full.Contains("\\\\") || full.Contains("\\..") || full.Contains("/"))
                return "Enter a full folder path on this computer, such as C:\\WindowsUpgradeTool.";
            if (full.Length <= 2) return "A drive's root can't be the shared folder: its permissions would change for the whole drive.";
            var top = full.Substring(3).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            if (new[] { "Windows", "Program Files", "Program Files (x86)", "ProgramData", "Users", "Documents and Settings", "Recovery", "System Volume Information" }
                    .Any(p => string.Equals(p, top, StringComparison.OrdinalIgnoreCase)))
                return $"{full} is inside {top}: its permissions mustn't change. Choose a folder of its own, such as C:\\WindowsUpgradeTool.";
            if (!emptyOrOurs) return $"{full} already holds other files, whose permissions would change. Choose a new or empty folder.";
            return null;
        }

        /// <summary>
        /// A folder whose entries are all this tool's: the tool, a Results folder, built ISOs with their manifest and keys, and
        /// half-copied files. Anything else would be shared with every device and lose its own permissions.
        /// </summary>
        public static bool OnlyOurs(IEnumerable<string> entryNames) =>
            entryNames.All(n =>
                string.Equals(n, "WindowsUpgradeTool.exe", StringComparison.OrdinalIgnoreCase)
                || string.Equals(n, "WindowsUpgradeTool.exe.config", StringComparison.OrdinalIgnoreCase)
                || string.Equals(n, Branding.FileName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(n, "Results", StringComparison.OrdinalIgnoreCase)
                || string.Equals(n, "desktop.ini", StringComparison.OrdinalIgnoreCase)
                || string.Equals(n, "Thumbs.db", StringComparison.OrdinalIgnoreCase)
                || n.EndsWith(".iso", StringComparison.OrdinalIgnoreCase)
                || n.EndsWith(".iso" + PackageIndex.ManifestSuffix, StringComparison.OrdinalIgnoreCase)
                || n.EndsWith(".iso" + PackageIndex.EsuSuffix, StringComparison.OrdinalIgnoreCase)
                || n.EndsWith(".partial", StringComparison.OrdinalIgnoreCase));

        /// <summary>The upgrade stick holds the ISO as a file, so FAT32's 4 GB file limit rules it out.</summary>
        public static string UpgradeStickProblem(string fileSystem, long freeBytes, long largestFileBytes, long totalBytes)
        {
            if (string.Equals(fileSystem, "FAT32", StringComparison.OrdinalIgnoreCase) && largestFileBytes > Fat32MaxFileBytes)
                return $"FAT32 can't hold the {Text.Gb(largestFileBytes)} ISO. Format the stick as exFAT or NTFS, or choose another.";
            if (freeBytes < totalBytes) return $"Needs {Text.Gb(totalBytes)} free; the stick has {Text.Gb(freeBytes)}.";
            return null;
        }

        /// <summary>Only a USB disk that isn't the one Windows runs from may be erased.</summary>
        public static string BootStickProblem(string busType, bool isSystemOrBoot, long diskBytes, bool holdsIso = false, long isoBytes = 0,
            IEnumerable<string> otherVolumes = null)
        {
            if (isSystemOrBoot) return "That disk holds the running Windows.";
            if (holdsIso) return "The ISO is on that stick, which gets erased. Copy the ISO to this computer first.";
            var others = (otherVolumes ?? Enumerable.Empty<string>()).Where(v => !string.IsNullOrEmpty(v)).ToList();
            if (others.Count > 0)
                return $"That disk also holds {string.Join(", ", others.Select(v => v + ":"))}, and the whole disk is erased. Use a stick with one volume.";
            if (!string.Equals(busType, "USB", StringComparison.OrdinalIgnoreCase)) return $"Only a USB stick can be made bootable; that disk is on {busType}.";
            if (diskBytes < BootStickMinBytes) return $"Needs a stick of at least {Text.Gb(BootStickMinBytes)}.";
            // FAT32 clusters and the split image take more room than the ISO: keep 512 MiB spare.
            long partition = Math.Min(diskBytes - 2 * 1024 * 1024, BootPartitionMaxBytes);
            if (isoBytes + 512L * 1024 * 1024 > partition) return $"Windows needs about {Text.Gb(isoBytes + 512L * 1024 * 1024)} on the stick; it holds {Text.Gb(partition)}.";
            return null;
        }
    }

    /// <summary>Security products Microsoft says to suspend (antivirus) or hand to Setup (disk encryption) for an upgrade.</summary>
    public static class SecurityProducts
    {
        /// <summary>Services of full-disk encryption products other than BitLocker, by service name.</summary>
        private static readonly string[][] Encryption =
        {
            new[] { "MfeEpePc", "McAfee/Trellix Drive Encryption" },
            new[] { "SGBootDrv", "Sophos SafeGuard" },
            new[] { "CPFDE", "Check Point Full Disk Encryption" },
            new[] { "PGPwded", "Symantec Endpoint Encryption" },
            new[] { "EedService", "Symantec Endpoint Encryption" },
            new[] { "veracrypt", "VeraCrypt" },
            new[] { "DCrypt", "DiskCryptor" },
            new[] { "BestCrypt", "Jetico BestCrypt Volume Encryption" },
        };

        public static string EncryptionProduct(System.Collections.Generic.IEnumerable<string> serviceNames) =>
            Encryption.FirstOrDefault(e => serviceNames.Any(s => string.Equals(s, e[0], StringComparison.OrdinalIgnoreCase)))?[1];

        /// <summary>Security Center's antivirus list without Microsoft Defender.</summary>
        public static System.Collections.Generic.List<string> ThirdPartyAntivirus(System.Collections.Generic.IEnumerable<string> displayNames) =>
            displayNames.Where(n => !string.IsNullOrWhiteSpace(n) && n.IndexOf("Defender", StringComparison.OrdinalIgnoreCase) < 0)
                .Select(n => n.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}
