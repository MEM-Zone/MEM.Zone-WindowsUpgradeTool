using System;
using System.Collections.Generic;
using System.Globalization;

namespace WindowsUpgradeTool.Core
{
    /// <summary>Windows versions by build, and until when Microsoft updates them (Modern Lifecycle, by edition).</summary>
    public static class WindowsReleases
    {
        /// <summary>"24H2" for 26100; null for a build that isn't a release this tool knows.</summary>
        public static string Of(int build)
        {
            switch (build)
            {
                case 10240: return "1507";
                case 10586: return "1511";
                case 14393: return "1607";
                case 15063: return "1703";
                case 16299: return "1709";
                case 17134: return "1803";
                case 17763: return "1809";
                case 18362: return "1903";
                case 18363: return "1909";
                case 19041: return "2004";
                case 19042: return "20H2";
                case 19043: return "21H1";
                case 19044: return "21H2";
                case 19045: return "22H2";
                case 22000: return "21H2";
                case 22621: return "22H2";
                case 22631: return "23H2";
                case 26100: return "24H2";
                case 26200: return "25H2";
                case 26300: return "26H2";
                case 28000: return "26H1";
                default: return null;
            }
        }

        /// <summary>"Windows 11 24H2"; "Windows 11 (build 27000)" for one that's newer than this tool.</summary>
        public static string Name(int build) =>
            (build >= Targets.Win11DeviceFirstBuild ? "Windows 11 " : "Windows 10 ") + (Of(build) ?? $"(build {build})");

        /// <summary>The last day of updates for Windows 11; null when it isn't known. Windows 10's end and ESU have checks of their own.</summary>
        public static DateTime? UpdatesEnd(int build, string editionId)
        {
            bool enterprise = string.Equals(editionId, "Enterprise", StringComparison.OrdinalIgnoreCase);
            switch (build)
            {
                case 22000: return enterprise ? new DateTime(2024, 10, 8) : new DateTime(2023, 10, 10);
                case 22621: return enterprise ? new DateTime(2025, 10, 14) : new DateTime(2024, 10, 8);
                case 22631: return enterprise ? new DateTime(2026, 11, 10) : new DateTime(2025, 11, 11);
                case 26100: return enterprise ? new DateTime(2027, 10, 12) : new DateTime(2026, 10, 13);
                case 26200: return enterprise ? new DateTime(2028, 10, 10) : new DateTime(2027, 10, 12);
                case 28000: return enterprise ? new DateTime(2029, 3, 13) : new DateTime(2028, 3, 14);
                case 26300: return enterprise ? new DateTime(2029, 10, 9) : new DateTime(2028, 10, 10);
                default: return null;
            }
        }

        /// <summary>
        /// The safeguard IDs for a release. Windows names its records by codename and version (NI22H2, GE24H2); Windows 10's
        /// and Windows 11's 22H2 differ only in the codename.
        /// </summary>
        public static List<string> Holds(IDictionary<string, List<string>> byRelease, int build)
        {
            var key = Key(build);
            return key != null && byRelease != null && byRelease.TryGetValue(key, out var ids) ? ids : new List<string>();
        }

        private static string Key(int build)
        {
            switch (build)
            {
                case 19045: return "22H2";
                case 22000: return "CO21H2";
                case 22621: return "NI22H2";
                case 22631: return "NI23H2";
                case 26100: return "GE24H2";
                case 26200: return "GE25H2";
                case 26300: return "GE26H2";
                default: return null;
            }
        }

        public static string Day(DateTime date) => date.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);
    }
}
