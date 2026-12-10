using System;
using System.Collections.Generic;
using System.Linq;

namespace WindowsUpgradeTool.Core
{
    public static class Routing
    {
        public static Family Classify(string editionId)
        {
            switch (editionId ?? "")
            {
                case "Core": return Family.Home;
                case "Professional": return Family.Pro;
                case "Enterprise": return Family.Enterprise;
                case "EnterpriseS": return Family.Ltsc;
                default: return Family.Other;
            }
        }

        public static string LtscRelease(int build)
        {
            switch (build)
            {
                case 10240: return "LTSB 2015";
                case 14393: return "LTSB 2016";
                case 17763: return "LTSC 2019";
                case 19044: return "LTSC 2021";
                default: return "LTSB/LTSC build " + build;
            }
        }

        /// <summary>LTSC 2019 (Jan 2029) and LTSC 2021 (Jan 2027) are still in their own lifecycle.</summary>
        public static string LtscSupportEnd(int build)
        {
            switch (build)
            {
                case 17763: return "January 2029";
                case 19044: return "January 2027";
                default: return null;
            }
        }

        public static RouteDecision Route(DeviceFacts device, MediaFacts media) => Route(device, media, Target.Win10);

        public static RouteDecision Route(DeviceFacts device, MediaFacts media, Target target)
        {
            var family = Classify(device.EditionId);
            var route = new RouteDecision { Family = family };
            if (family == Family.Other)
            {
                route.Lane = Lane.None;
                route.Summary = "Edition not in scope";
                return route;
            }
            if (target == Target.Win11) return RouteWin11(route);

            route.TargetEdition = family == Family.Enterprise || family == Family.Ltsc ? "Enterprise" : "Professional";
            bool proOrEnterprise = family == Family.Pro || family == Family.Enterprise;

            if (proOrEnterprise && device.Build == Thresholds.TargetBuild)
            {
                route.Lane = Lane.FinishOnly;
                route.Summary = "Already 22H2: updates and ESU only";
                return route;
            }

            bool enablementEligible = proOrEnterprise
                && device.Build >= Thresholds.FirstSharedBuild
                && device.Build <= Thresholds.LastEnablementBuild
                && device.Ubr >= Thresholds.EnablementMinUbr;
            if (enablementEligible && media != null && media.HasEnablementPackage)
            {
                route.Lane = Lane.Fast;
                route.Summary = "Fast lane: enablement package KB" + Thresholds.EnablementKb;
                return route;
            }

            route.Lane = Lane.Iso;
            switch (family)
            {
                case Family.Home:
                    route.NeedsTypedKey = true;
                    route.Summary = "ISO upgrade, Home → Pro with the technician's Pro key";
                    break;
                case Family.Pro:
                    route.VolumeKey = Keys.ProGvlk;
                    route.Summary = "ISO upgrade, Pro with the Pro KMS client key";
                    break;
                default:
                    route.VolumeKey = Keys.EnterpriseGvlk;
                    route.Summary = family == Family.Ltsc
                        ? $"ISO upgrade, {LtscRelease(device.Build)} → Enterprise 22H2 with the Enterprise KMS client key"
                        : "ISO upgrade, Enterprise with the Enterprise KMS client key";
                    break;
            }
            return route;
        }

        /// <summary>
        /// Every Windows 10 source takes the full-media lane: the 26H2 enablement package can't move Windows 10 to Windows 11,
        /// and a device already on 26H2 isn't a Windows 10 source. Home becomes Pro with a typed key. LTSC becomes Windows 11
        /// Enterprise: Microsoft supports LTSC to the General Availability channel in place "when upgrading to the same or a
        /// newer build", with setup.exe /pkey and a GA key so apps stay (Windows upgrade paths); Windows 11's minimum source,
        /// 2004, leaves LTSC 2021 the only one that qualifies.
        /// </summary>
        private static RouteDecision RouteWin11(RouteDecision route)
        {
            route.Lane = Lane.Iso;
            route.TargetEdition = route.Family == Family.Enterprise || route.Family == Family.Ltsc ? "Enterprise" : "Professional";
            switch (route.Family)
            {
                case Family.Home:
                    route.NeedsTypedKey = true;
                    route.Summary = "ISO upgrade to Windows 11 26H2, Home → Pro with the technician's Pro key";
                    break;
                case Family.Pro:
                    route.VolumeKey = Keys.ProGvlk;
                    route.Summary = "ISO upgrade to Windows 11 26H2, Pro with the Pro KMS client key";
                    break;
                case Family.Ltsc:
                    route.VolumeKey = Keys.EnterpriseGvlk;
                    route.Summary = "ISO upgrade to Windows 11 26H2, LTSC → Enterprise with the Enterprise KMS client key";
                    break;
                default:
                    route.VolumeKey = Keys.EnterpriseGvlk;
                    route.Summary = "ISO upgrade to Windows 11 26H2, Enterprise with the Enterprise KMS client key";
                    break;
            }
            return route;
        }

        public static ImageSelection SelectImage(IList<ImageInfo> images, string targetEdition, string deviceArchitecture, string uiLanguage) =>
            SelectImage(images, targetEdition, deviceArchitecture, uiLanguage, Target.Win10);

        public static ImageSelection SelectImage(IList<ImageInfo> images, string targetEdition, string deviceArchitecture, string uiLanguage,
            Target target)
        {
            var sameEdition = images.Where(i => Eq(i.EditionId, targetEdition)).ToList();
            if (sameEdition.Count == 0)
                return Fail($"Media has no {targetEdition} image (found: {Describe(images.Select(i => i.EditionId))}).");

            var sameArch = sameEdition.Where(i => Eq(i.Architecture, deviceArchitecture)).ToList();
            if (sameArch.Count == 0)
                return Fail($"Media is {Describe(sameEdition.Select(i => i.Architecture))}, the device is {deviceArchitecture}; in-place upgrade can't change architecture.");

            int build = Targets.Build(target);
            var sameBuild = sameArch.Where(i => i.Build == build).ToList();
            if (sameBuild.Count == 0)
                return Fail(target == Target.Win10
                    ? $"Media image is build {Describe(sameArch.Select(i => i.Build.ToString()))}, not {Thresholds.TargetBuild} (22H2)."
                    : $"Media image is build {Describe(sameArch.Select(i => i.Build.ToString()))}, not {build} ({Targets.Name(target)}).");

            // Setup keeps apps and settings only when the image's default language is the device's; one it merely contains doesn't count.
            var sameLanguage = sameBuild.Where(i => Eq(i.DefaultLanguage, uiLanguage)).ToList();
            var defaults = sameBuild.Select(i => i.DefaultLanguage).Where(l => l != null).ToList();
            if (sameLanguage.Count == 0)
                return Fail(defaults.Count == 0
                    ? $"Media languages {Describe(sameBuild.SelectMany(i => i.Languages))} don't say which is the default; Setup keeps apps and settings only when the default is the device UI language {uiLanguage}. Use media whose default language is {uiLanguage}."
                    : $"Media default language {Describe(defaults)} doesn't match the device UI language {uiLanguage}; apps and settings would be lost.");

            return new ImageSelection { Image = sameLanguage[0] };
        }

        private static ImageSelection Fail(string problem) => new ImageSelection { Problem = problem };

        private static bool Eq(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private static string Describe(IEnumerable<string> values)
        {
            var distinct = values.Where(v => !string.IsNullOrEmpty(v)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return distinct.Count == 0 ? "none" : string.Join(", ", distinct);
        }
    }
}
