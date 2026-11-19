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

        /// <summary>What the progress bar says DISM is doing, from its arguments.</summary>
        public static string Label(string arguments)
        {
            bool Has(string option) => arguments.IndexOf(option, StringComparison.OrdinalIgnoreCase) >= 0;
            if (Has("/Add-Package")) return "DISM: adding a package";
            if (Has("/Export-Image")) return "DISM: exporting an image";
            if (Has("/Apply-Image")) return "DISM: applying the image";
            if (Has("/Mount-Image")) return "DISM: mounting the image";
            if (Has("/Unmount-Image")) return Has("/Commit") ? "DISM: saving the image" : "DISM: unmounting the image";
            if (Has("/RestoreHealth")) return "DISM: repairing the component store";
            if (Has("/StartComponentCleanup")) return "DISM: cleaning up the component store";
            if (Has("/Remove-OSUninstall")) return "DISM: removing the rollback files";
            if (Has("/Initiate-OSUninstall")) return "DISM: preparing to go back";
            return "DISM";
        }
    }
}
