using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace WindowsUpgradeTool.Core
{
    /// <summary>DISM draws its progress as "[=====      18.0%      ]" lines (with /English); this turns them into a percentage.</summary>
    public static class DismProgress
    {
        private static readonly Regex Bar = new Regex(@"^\[[=\s]*(?<pct>\d{1,3}(?:\.\d+)?)%[=\s]*\]$", RegexOptions.CultureInvariant);

        /// <summary>The percentage on a progress line; null for any other line.</summary>
        public static int? Parse(string line)
        {
            var m = Bar.Match((line ?? "").Trim());
            if (!m.Success) return null;
            return (int)Math.Min(100, double.Parse(m.Groups["pct"].Value, CultureInfo.InvariantCulture));
        }

        private static readonly Regex Percent = new Regex(@"(?<pct>\d{1,3})(?:[.,]\d+)?\s?%", RegexOptions.CultureInvariant);

        /// <summary>
        /// sfc's and chkdsk's progress, in any display language: the line's last percentage. sfc writes "Verification 45%
        /// complete."; chkdsk /scan "Progress: 1 of 9 done; Stage: 26%; Total: 10%; ETA: …", where the last one is the total.
        /// </summary>
        public static int? LastPercent(string line)
        {
            var all = Percent.Matches(line ?? "");
            if (all.Count == 0) return null;
            return Math.Min(100, int.Parse(all[all.Count - 1].Groups["pct"].Value, CultureInfo.InvariantCulture));
        }

        /// <summary>What DISM is doing, in words, from its arguments: the line under the step and the console's progress label.</summary>
        public static string Label(string arguments)
        {
            bool Has(string option) => arguments.IndexOf(option, StringComparison.OrdinalIgnoreCase) >= 0;
            string File(string option) => Leaf(Value(arguments, option));
            var index = Value(arguments, "/Index:") ?? Value(arguments, "/SourceIndex:");
            var image = index == null ? "" : $" (image {index})";
            if (Has("/Add-Package")) return "Adding " + Package(File("/PackagePath:"));
            if (Has("/Export-Image")) return $"Exporting {File("/SourceImageFile:")}{image} into {File("/DestinationImageFile:")}";
            if (Has("/Apply-Image")) return $"Applying {File("/ImageFile:")}{image}";
            if (Has("/Mount-Image")) return $"Mounting {File("/ImageFile:")}{image}" + (Has("/ReadOnly") ? ", read-only" : "");
            if (Has("/Unmount-Image")) return Has("/Commit") ? "Saving the changes and unmounting the image" : "Unmounting the image without saving";
            if (Has("/Split-Image")) return "Splitting the image for FAT32";
            if (Has("/RestoreHealth")) return "Repairing the component store";
            if (Has("/StartComponentCleanup")) return "Cleaning up the component store";
            if (Has("/Cleanup-Mountpoints") || Has("/Cleanup-Wim")) return "Cleaning up leftover mounts";
            if (Has("/Remove-OSUninstall")) return "Removing the rollback files";
            if (Has("/Initiate-OSUninstall")) return "Preparing to go back";
            if (Has("/Set-OSUninstallWindow")) return "Setting the rollback window";
            return "Running DISM";
        }

        /// <summary>"KB5136493"; the two .NET files share one KB, so they add ".NET 4.8" or ".NET 4.8.1".</summary>
        private static string Package(string file)
        {
            var kb = Regex.Match(file, @"kb(\d{6,8})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            var name = kb.Success ? "KB" + kb.Groups[1].Value : file;
            if (NetVersion(file) is string net) name += $" (.NET {net})";
            return name;
        }

        /// <summary>"4.8" or "4.8.1" from a .NET update's file name (…-ndp48_… or …-ndp481_…); null for any other file.</summary>
        public static string NetVersion(string file)
        {
            var ndp = Regex.Match(file ?? "", @"-ndp(\d)(\d)(\d?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return ndp.Success ? $"{ndp.Groups[1].Value}.{ndp.Groups[2].Value}{(ndp.Groups[3].Length > 0 ? "." + ndp.Groups[3].Value : "")}" : null;
        }

        private static string Value(string arguments, string option)
        {
            var m = Regex.Match(arguments, Regex.Escape(option) + @"(?:""(?<v>[^""]*)""|(?<v>\S+))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return m.Success ? m.Groups["v"].Value : null;
        }

        /// <summary>The file name of a Windows path, on any OS (the tests run off Windows).</summary>
        private static string Leaf(string path) =>
            path == null ? "" : path.Substring(Math.Max(path.LastIndexOf('\\'), path.LastIndexOf('/')) + 1);
    }
}
