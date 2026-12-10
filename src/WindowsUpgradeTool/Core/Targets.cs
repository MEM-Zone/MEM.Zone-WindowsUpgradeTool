using System;
using System.Collections.Generic;
using System.Linq;

namespace WindowsUpgradeTool.Core
{
    /// <summary>The Windows a device is upgraded to, chosen per device by the operator.</summary>
    public enum Target { Win10, Win11 }

    /// <summary>What each target means. Stored values ("Win10", "Win11") match the /Target switch.</summary>
    public static class Targets
    {
        /// <summary>The Windows 11 24H2 platform, whose DISM services 26H2 images.</summary>
        public const int Win11FirstBuild = 26100;
        /// <summary>Windows 11 26H2, the release Build ISO makes. Upgrades take any Windows 11 media.</summary>
        public const int Win11Build = 26300;

        /// <summary>
        /// Microsoft's minimum source for Windows 11: Windows 10 2004 or later with the September 14, 2021 security update.
        /// KB5005565 is "OS Builds 19041.1237, 19042.1237, and 19043.1237"; 21H1, 21H2 and 22H2 share that servicing branch
        /// and its UBR numbering, so the same UBR is the floor for 19041 to 19045.
        /// </summary>
        public const int Win11SourceFirstBuild = 19041;
        /// <summary>Windows 11 21H2, the first Windows 11 build: a device from this build on already runs Windows 11.</summary>
        public const int Win11DeviceFirstBuild = 22000;
        public const int Win11SourceMinUbr = 1237;
        public const string Win11SourceMinKb = "5005565";

        public static int Build(Target target) => target == Target.Win11 ? Win11Build : Thresholds.TargetBuild;

        public static string Release(Target target) => target == Target.Win11 ? "26H2" : "22H2";

        /// <summary>Without the media's build known: Windows 11 may be any of its releases.</summary>
        public static string Name(Target target) => target == Target.Win11 ? "Windows 11" : "Windows 10 22H2";

        /// <summary>The release an upgrade landed on or goes to: by its build when it's known ("26100.4349" counts too).</summary>
        public static string Name(Target target, string build) =>
            int.TryParse((build ?? "").Split('.')[0], out var number) && number >= 10240 ? WindowsReleases.Name(number) : Name(target);

        public static string Windows(Target target) => target == Target.Win11 ? "Windows 11" : "Windows 10";

        /// <summary>ESU exists for Windows 10 only: no ESU checks, keys or activation for Windows 11.</summary>
        public static bool HasEsu(Target target) => target == Target.Win10;

        /// <summary>
        /// The separate compatibility scan is for Windows 10 → Windows 11 only. A Windows 10 upgrade runs the same check when
        /// Setup starts and stops before the first restart if anything blocks it; Windows 11 sources are refused outright.
        /// </summary>
        public static bool HasScan(Target target) => target == Target.Win11;

        /// <summary>For a known device: one already on Windows 11 isn't a Windows 10 source.</summary>
        public static bool HasScan(Target target, int deviceBuild) => HasScan(target) && deviceBuild < Win11DeviceFirstBuild;

        /// <summary>Media declares what it is: any Windows 11 image makes it Windows 11 media.</summary>
        public static Target OfImages(IEnumerable<ImageInfo> images) =>
            (images ?? Enumerable.Empty<ImageInfo>()).Any(i => i.Build >= Win11DeviceFirstBuild) ? Target.Win11 : Target.Win10;

        /// <summary>"Win10" or "Win11", case-insensitive; null when it's neither.</summary>
        public static Target? Parse(string value)
        {
            switch ((value ?? "").Trim().ToLowerInvariant())
            {
                case "win10": return Target.Win10;
                case "win11": return Target.Win11;
                default: return null;
            }
        }

        /// <summary>A target read from JSON or the registry: files written before 2.1.0 have none and mean Windows 10.</summary>
        public static Target FromStored(string value) => Parse(value) ?? Target.Win10;

        public static string ProductName(Target target, string editionId) =>
            Windows(target) + " " + (editionId == "Professional" ? "Pro" : editionId);
    }
}
