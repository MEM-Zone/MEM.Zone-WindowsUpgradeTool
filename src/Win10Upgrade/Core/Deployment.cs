using System;
using System.Linq;

namespace Win10Upgrade.Core
{
    /// <summary>What a share or a stick must be before the tool writes to it. Null means fine.</summary>
    public static class DeploymentRules
    {
        public const long Fat32MaxFileBytes = uint.MaxValue;
        /// <summary>A bootable stick is formatted FAT32 so UEFI firmware with Secure Boot can start it; Windows formats FAT32 up to 32 GB.</summary>
        public const long BootPartitionMaxBytes = 32L * Thresholds.GiB;
        public const long BootStickMinBytes = 8L * Thresholds.GiB;

        public static string ShareNameProblem(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "Enter a share name.";
            if (name.Length > 80) return "Share names are at most 80 characters.";
            if (name.IndexOfAny("\\/[]:|<>+=;,?*\"".ToCharArray()) >= 0) return "A share name can't contain \\ / [ ] : | < > + = ; , ? * or \".";
            return null;
        }

        /// <summary>The upgrade stick holds the ISO as a file, so FAT32's 4 GB file limit rules it out.</summary>
        public static string UpgradeStickProblem(string fileSystem, long freeBytes, long largestFileBytes, long totalBytes)
        {
            if (string.Equals(fileSystem, "FAT32", StringComparison.OrdinalIgnoreCase) && largestFileBytes > Fat32MaxFileBytes)
                return $"FAT32 can't hold the {Text.Gb(largestFileBytes)} ISO. Format the stick as exFAT or NTFS, or choose another.";
            if (freeBytes < totalBytes) return $"Needs {Text.Gb(totalBytes)} free; the stick has {Text.Gb(freeBytes)}.";
            return null;
        }

        /// <summary>Only a USB disk that isn't the one Windows runs from may be erased.</summary>
        public static string BootStickProblem(string busType, bool isSystemOrBoot, long diskBytes)
        {
            if (isSystemOrBoot) return "That disk holds the running Windows.";
            if (!string.Equals(busType, "USB", StringComparison.OrdinalIgnoreCase)) return $"Only a USB stick can be made bootable; that disk is on {busType}.";
            if (diskBytes < BootStickMinBytes) return $"Needs a stick of at least {Text.Gb(BootStickMinBytes)}.";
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
