using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Xml.Linq;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Tests
{
    // Edition routing (five-way table)
    public static partial class Tests
    {
        private static DeviceFacts Device(string edition = "Professional", int build = 19044, int ubr = 2006) => new DeviceFacts
        {
            ComputerName = "PC1", IsAdmin = true, InstallationType = "Client", EditionId = edition, Build = build, Ubr = ubr,
            Architecture = "x64", UiLanguage = "en-US", LicenseChannel = "Volume:GVLK", KmsHost = "kms.contoso.com:1688", KmsReachable = true,
            EsuEndpointReachable = true, SystemFreeBytes = 50 * Thresholds.GiB,
            Win11 = new Win11Facts { Is64Bit = true, TpmMajorVersion = 0 },
        };

        private static MediaFacts Media(bool enablement = false) => new MediaFacts
        {
            ManifestFound = true, HashMatches = true, HasSetupExe = true, EsuKeyOnMedia = true, EsuYears = 3, HasEnablementPackage = enablement,
            HasBaseLcuPackage = true, HasEsuPrepPackage = true,
            Images = new List<ImageInfo>
            {
                new ImageInfo { Index = 3, EditionId = "Enterprise", Architecture = "x64", Build = 19045, SpBuild = 6575, Languages = { "en-US" }, DefaultLanguage = "en-US" },
                new ImageInfo { Index = 5, EditionId = "Professional", Architecture = "x64", Build = 19045, SpBuild = 6575, Languages = { "en-US" }, DefaultLanguage = "en-US" },
            },
        };

        public static void RouteHomeTypedKeyIsoLane()
        {
            var r = Routing.Route(Device("Core", 18363), Media());
            Assert.Equal(Lane.Iso, r.Lane, "lane");
            Assert.Equal("Professional", r.TargetEdition, "target");
            Assert.True(r.NeedsTypedKey && r.VolumeKey == null, "Home needs a typed key");
        }

        public static void RouteProUsesProGvlk()
        {
            var r = Routing.Route(Device("Professional", 17763), Media());
            Assert.Equal(Lane.Iso, r.Lane, "lane");
            Assert.Equal(Keys.ProGvlk, r.VolumeKey, "key");
        }

        public static void RouteEnterpriseUsesEnterpriseGvlk()
        {
            var r = Routing.Route(Device("Enterprise", 18363), Media());
            Assert.Equal(Keys.EnterpriseGvlk, r.VolumeKey, "key");
            Assert.Equal("Enterprise", r.TargetEdition, "target");
        }

        public static void RouteLtscGoesToEnterpriseIsoLane()
        {
            var r = Routing.Route(Device("EnterpriseS", 19044, 5000), Media(enablement: true));
            Assert.Equal(Lane.Iso, r.Lane, "LTSC 2021 never takes the fast lane");
            Assert.Equal(Keys.EnterpriseGvlk, r.VolumeKey, "key");
        }

        public static void RouteOtherEditionsStop()
        {
            foreach (var edition in new[] { "Education", "CoreSingleLanguage", "ProfessionalN", "IoTEnterprise", "ServerStandard" })
                Assert.Equal(Lane.None, Routing.Route(Device(edition), Media()).Lane, edition);
        }

        public static void FastLaneGate()
        {
            Assert.Equal(Lane.Fast, Routing.Route(Device("Professional", 19044, 1865), Media(true)).Lane, "Pro 21H2 at 1865 with package");
            Assert.Equal(Lane.Fast, Routing.Route(Device("Enterprise", 19041, 2006), Media(true)).Lane, "Enterprise 2004");
            Assert.Equal(Lane.Iso, Routing.Route(Device("Professional", 19044, 1864), Media(true)).Lane, "UBR below KB5015878");
            Assert.Equal(Lane.Iso, Routing.Route(Device("Professional", 19044, 2006), Media(false)).Lane, "no enablement package");
            Assert.Equal(Lane.Iso, Routing.Route(Device("Core", 19044, 2006), Media(true)).Lane, "Home needs Setup for the edition change");
            Assert.Equal(Lane.Iso, Routing.Route(Device("Professional", 18363, 2006), Media(true)).Lane, "1909");
            Assert.Equal(Lane.FinishOnly, Routing.Route(Device("Professional", 19045, 2006), Media(true)).Lane, "already 22H2");
            Assert.Equal(Lane.Iso, Routing.Route(Device("Core", 19045, 2006), Media(true)).Lane, "Home 22H2 still needs Setup");
        }

        public static void SelectImageProblems()
        {
            var images = Media().Images;
            Assert.Equal(5, Routing.SelectImage(images, "Professional", "x64", "en-US", 19041).Image.Index, "match");
            Assert.True(Routing.SelectImage(images, "Professional", "x86", "en-US", 19041).Problem.Contains("architecture"), "arch");
            Assert.True(Routing.SelectImage(images, "Professional", "x64", "de-DE", 19041).Problem.Contains("language"), "language");
            Assert.True(Routing.SelectImage(images, "Education", "x64", "en-US", 19041).Problem.Contains("no Education image"), "edition");
        }

        public static void SelectImageNeedsTheDefaultLanguage()
        {
            var multi = new List<ImageInfo>
            {
                new ImageInfo { Index = 1, EditionId = "Professional", Architecture = "x64", Build = 19045, Languages = { "en-US", "de-DE" }, DefaultLanguage = "en-US" },
            };
            Assert.Equal(1, Routing.SelectImage(multi, "Professional", "x64", "en-US", 19041).Image?.Index ?? 0, "default language matches");
            var german = Routing.SelectImage(multi, "Professional", "x64", "de-DE", 19041);
            Assert.True(!german.Ok && german.Problem.Contains("default language en-US"), "a language the image only contains isn't enough: " + german.Problem);
            multi[0].DefaultLanguage = null;
            var unknown = Routing.SelectImage(multi, "Professional", "x64", "en-US", 19041);
            Assert.True(!unknown.Ok && unknown.Problem.Contains("don't say which is the default"), "no default reported: " + unknown.Problem);
        }
    }
}
