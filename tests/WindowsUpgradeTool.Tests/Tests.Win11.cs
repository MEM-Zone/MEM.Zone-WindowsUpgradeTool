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
    // Windows 11 target: routing, preflight, hardware
    public static partial class Tests
    {
        private static Win11Facts CapableHardware() => new Win11Facts
        {
            Is64Bit = true, TpmMajorVersion = 2, TpmFound = true, TpmEnabled = true, TpmActivated = true, TpmReady = true, Uefi = true,
            SecureBootCapable = true, SecureBootOn = true, SystemDiskGpt = true, Sse42 = true, InstalledRamBytes = 8 * Thresholds.GiB,
            SystemDriveBytes = 256 * Thresholds.GiB, LogicalProcessors = 4, ClockMhz = 2400, CpuVendor = "GenuineIntel",
            CpuFamily = 6, CpuModel = 158, CpuStepping = 10,
        };

        private static DeviceFacts Win11Device(string edition = "Professional", int build = 19045, int ubr = 6456)
        {
            var d = Device(edition, build, ubr);
            d.Win11 = CapableHardware();
            return d;
        }

        private static MediaFacts Win11Media() => new MediaFacts
        {
            ManifestFound = true, HashMatches = true, HasSetupExe = true,
            Images = new List<ImageInfo>
            {
                new ImageInfo { Index = 1, EditionId = "Enterprise", Architecture = "x64", Build = 26300, SpBuild = 9974, Languages = { "en-US" }, DefaultLanguage = "en-US" },
                new ImageInfo { Index = 2, EditionId = "Professional", Architecture = "x64", Build = 26300, SpBuild = 9974, Languages = { "en-US" }, DefaultLanguage = "en-US" },
            },
        };

        private static readonly PreflightOptions ToWin11 = new PreflightOptions { Target = Target.Win11 };

        public static void TargetsParseStoreAndMedia()
        {
            Assert.Equal(Target.Win11, Targets.Parse(" WIN11 ").Value, "case-insensitive");
            Assert.True(Targets.Parse("11") == null && Targets.Parse(null) == null, "only Win10 and Win11");
            Assert.Equal(Target.Win10, Targets.FromStored(null), "files from before 2.1.0 mean Windows 10");
            Assert.Equal(Target.Win11, Win11Media().Target, "26300 images are Windows 11 media");
            Assert.Equal(Target.Win10, Media().Target, "19045 images are Windows 10 media");
            Assert.Equal(Target.Win11, Targets.OfImages(new[] { new ImageInfo { Build = 26100 } }), "24H2 platform counts as Windows 11");
            Assert.Equal("Windows 11 Pro", Targets.ProductName(Target.Win11, "Professional"), "product name");
        }

        public static void RouteWin11EverySourceTakesTheIsoLane()
        {
            var home = Routing.Route(Device("Core", 19045), Win11Media(), Target.Win11);
            Assert.True(home.Lane == Lane.Iso && home.NeedsTypedKey && home.TargetEdition == "Professional", "Home → Pro with a typed key");
            var pro = Routing.Route(Device("Professional", 19045, 6456), Media(enablement: true), Target.Win11);
            Assert.Equal(Lane.Iso, pro.Lane, "22H2 isn't FinishOnly for Windows 11, and no enablement package");
            Assert.Equal(Keys.ProGvlk, pro.VolumeKey, "same Pro KMS key");
            var enterprise = Routing.Route(Device("Enterprise", 19044, 2006), Win11Media(), Target.Win11);
            Assert.True(enterprise.Lane == Lane.Iso && enterprise.VolumeKey == Keys.EnterpriseGvlk && enterprise.TargetEdition == "Enterprise", "Enterprise stays");
            var ltsc = Routing.Route(Device("EnterpriseS", 19044, 5000), Win11Media(), Target.Win11);
            Assert.True(ltsc.Lane == Lane.Iso && ltsc.TargetEdition == "Enterprise", "LTSC goes to Windows 11 Enterprise, as Microsoft documents LTSC to GA");
            Assert.Equal(Lane.FinishOnly, Routing.Route(Device("Professional", 19045), Media()).Lane, "Windows 10 routing unchanged");
        }

        public static void AnyNewerWindowsIsTakenAndNoOlder()
        {
            var media = Win11Media();
            foreach (var build in new[] { 22000, 22621, 22631, 26100, 26200, 26300, 28000, 29000 })
            {
                media.Images.ForEach(i => i.Build = build);
                var report = Evaluate(Win11Device(), media, ToWin11);
                Assert.True(report.CanProceed && report.Image.Index == 2, "Windows 11 build " + build);
                Assert.True(report.Checks.Single(c => c.Id == "edition").Title.EndsWith(WindowsReleases.Name(build)), "the version is named: " + build);
            }
            media.Images.ForEach(i => i.Build = 26100);
            media.Images.Add(new ImageInfo { Index = 3, EditionId = "Professional", Architecture = "x64", Build = 26300, DefaultLanguage = "en-US" });
            Assert.Equal(3, Evaluate(Win11Device(), media, ToWin11).Image.Index, "the newest of several");

            var ten = Media();
            ten.Images.ForEach(i => i.Build = 19043);
            var up = Evaluate(Device("Professional", 18363, 2000), ten);
            Assert.True(up.CanProceed && Has(up, "release", Severity.Warn) && up.Checks.All(c => c.Id != "esu"), "Windows 10 21H1 on 1909: no updates, no ESU");
            var same = Evaluate(Device("Professional", 19043, 2000), ten);
            Assert.True(!same.CanProceed && Has(same, "release", Severity.Stop), "the version it already has");
            var down = Evaluate(Device("Professional", 19044, 2000), ten);
            Assert.True(!down.CanProceed && down.Checks.Single(c => c.Id == "image").Detail.Contains("can't be downgraded"), "21H1 on 21H2");
            Assert.True(!Evaluate(Win11Device(build: 26300), Win11Media(), ToWin11).CanProceed, "a Windows 11 device isn't a source");
        }

        public static void PreflightWarnsAboutReleaseAndSafeguard()
        {
            PreflightOptions On(int year, int month, int day) => new PreflightOptions { Target = Target.Win11, Today = new DateTime(year, month, day) };
            var media = Win11Media();
            media.Images.ForEach(i => i.Build = 26100);
            Assert.Equal(Target.Win11, media.Target, "24H2 is Windows 11 media");
            Assert.True(!Evaluate(Win11Device(), media, On(2026, 10, 13)).Checks.Any(c => c.Id == "release"), "24H2 Pro on its last day");
            var ended = Evaluate(Win11Device(), media, On(2026, 10, 14));
            Assert.True(Has(ended, "release", Severity.Warn) && ended.CanProceed, "24H2 Pro after it: a warning, not a stop");
            Assert.True(!Evaluate(Win11Device("Enterprise"), media, On(2026, 12, 10)).Checks.Any(c => c.Id == "release"), "24H2 Enterprise has a year more");

            var device = Win11Device();
            device.SafeguardHolds = new Dictionary<string, List<string>> { ["GE24H2"] = new List<string> { "52754008" } };
            var held = Evaluate(device, media, On(2026, 10, 1));
            Assert.True(Has(held, "safeguard", Severity.Warn) && held.CanProceed, "a hold warns");
            Assert.True(!Evaluate(device, Win11Media(), On(2026, 10, 1)).Checks.Any(c => c.Id == "safeguard"), "a hold on 24H2 says nothing about 26H2");
            Assert.Equal(0, WindowsReleases.Holds(new Dictionary<string, List<string>> { ["22H2"] = new List<string> { "1" } }, 22621).Count, "Windows 10's 22H2 isn't Windows 11's");
        }

        public static void LogTailReadsAGrowingLog()
        {
            var file = Path.GetTempFileName();
            try
            {
                using (var writer = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                {
                    void Write(string text)
                    {
                        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
                        writer.Write(bytes, 0, bytes.Length);
                        writer.Flush();
                    }
                    Write("before\r\n");
                    var tail = new LogTail(file, writer.Length);
                    Assert.Equal(0, tail.Read().Length, "nothing new");
                    Write("one\r\ntw");
                    Assert.Equal("one", string.Join("|", tail.Read()), "whole lines only");
                    Write("o\r\nthree\r\n");
                    Assert.Equal("two|three", string.Join("|", tail.Read()), "the rest of a line joins its start");
                    writer.SetLength(0);
                    writer.Position = 0;
                    Write("new\r\n");
                    Assert.Equal("new", string.Join("|", tail.Read()), "a log that started again");
                }
            }
            finally
            {
                File.Delete(file);
            }
        }

        public static void PreflightWin11CleanDevice()
        {
            var r = Evaluate(Win11Device(), Win11Media(), ToWin11);
            Assert.True(r.CanProceed, "should proceed: " + string.Join("; ", r.Checks.Where(c => c.Severity == Severity.Stop)));
            Assert.Equal(2, r.Image.Index, "Pro image");
            Assert.Equal(Keys.ProGvlk, r.SetupKey(ToWin11), "Pro KMS key");
            Assert.True(!r.Checks.Any(c => c.Id == "esu" || c.Id == "win11" || c.Id == "ltsc"), "no ESU, no advisory, no LTSC warning");
            foreach (var id in new[] { "tpm", "secureboot", "gpt", "cpu", "ram", "storage" })
                Assert.True(Has(r, id, Severity.Pass), id + " passes");
            Assert.True(r.Checks.Single(c => c.Id == "edition").Title.EndsWith("Windows 11 26H2"), "edition line names the version");
        }

        public static void PreflightWin11SourceFloor()
        {
            Assert.True(Has(Evaluate(Win11Device(build: 18363, ubr: 2212), Win11Media(), ToWin11), "oslevel", Severity.Stop), "1909 is older than 2004");
            Assert.True(Has(Evaluate(Win11Device(build: 19043, ubr: 1236), Win11Media(), ToWin11), "oslevel", Severity.Stop), "before KB5005565");
            Assert.True(!Has(Evaluate(Win11Device(build: 19041, ubr: 1237), Win11Media(), ToWin11), "oslevel", Severity.Stop), "19041.1237 is KB5005565");
            Assert.True(Evaluate(Win11Device(build: 19044, ubr: 1237), Win11Media(), ToWin11).CanProceed, "21H2 at the floor proceeds");
            Assert.True(!Evaluate(Device(build: 18363, ubr: 2212), Media()).Checks.Any(c => c.Id == "oslevel"), "no floor for Windows 10");
            var eleven = Evaluate(Win11Device(build: 22631), Win11Media(), ToWin11);
            Assert.True(eleven.Checks.Single(c => c.Id == "os").Detail.Contains("Windows Update"), "Windows 11 source still stops");
        }

        public static void PreflightTargetMustMatchMedia()
        {
            var r = Evaluate(Win11Device(), Media(), ToWin11);
            Assert.True(Has(r, "target", Severity.Stop), "Windows 10 media, Windows 11 target");
            Assert.True(!r.Checks.Any(c => c.Id == "image"), "the image check would only repeat it");
            Assert.Equal(CheckFix.ChooseMedia, CheckFixes.For(r.Checks.Single(c => c.Id == "target")), "fix picks media");
            Assert.True(Has(Evaluate(Device(), Win11Media()), "target", Severity.Stop), "Windows 11 media, Windows 10 target");
            Assert.True(!Evaluate(Device(), Media()).Checks.Any(c => c.Id == "target"), "matching media adds nothing");
        }

        public static void PreflightWin11LtscGoesToEnterprise()
        {
            // Microsoft: LTSC to the General Availability channel in place, to the same or a newer build, with /pkey.
            var r = Evaluate(Win11Device("EnterpriseS", 19044, 5000), Win11Media(), ToWin11);
            Assert.True(!Has(r, "edition", Severity.Stop), "LTSC 2021 can go to Windows 11");
            Assert.True(r.Route.Lane == Lane.Iso && r.Route.TargetEdition == "Enterprise" && r.Route.VolumeKey == Keys.EnterpriseGvlk,
                "as Enterprise, with the Enterprise KMS client key so apps stay: " + r.Route.Summary);
            Assert.True(Has(r, "ltsc", Severity.Warn), "says it leaves LTSC's lifecycle while LTSC 2021 is still supported");
            var older = Evaluate(Win11Device("EnterpriseS", 17763, 5000), Win11Media(), ToWin11);
            Assert.True(Has(older, "oslevel", Severity.Stop), "LTSC 2019 is below Windows 11's minimum source, 2004");
        }

        public static void Win11HardwareChecksAndFixes()
        {
            CheckResult Only(Action<Win11Facts> change, string id)
            {
                var f = CapableHardware();
                change(f);
                return Win11Rules.Checks(f).Single(c => c.Id == id);
            }
            CheckFix Fix(CheckResult c) => CheckFixes.For(c);

            var noTpm = Only(f => { f.TpmFound = false; f.TpmMajorVersion = 0; }, "tpm");
            Assert.True(noTpm.Severity == Severity.Stop && Fix(noTpm) == CheckFix.EnableTpm, "no TPM: stop, try the vendor");
            var old = Win11Rules.Checks(Tweak(f => f.TpmMajorVersion = 1)).Single(c => c.Id == "tpmversion");
            Assert.True(old.Severity == Severity.Stop && Fix(old) == CheckFix.None, "TPM 1.2: stop, nothing Windows can do");
            Assert.Equal(CheckFix.EnableTpm, Fix(Only(f => f.TpmEnabled = false, "tpm")), "disabled TPM");
            Assert.Equal(Severity.Stop, Only(f => f.TpmReady = false, "tpm").Severity, "not ready");
            var unknownTpm = Only(f => f.TpmFound = null, "tpm");
            Assert.True(unknownTpm.Severity == Severity.Warn && Fix(unknownTpm) == CheckFix.None, "unknown TPM: no fix offered");

            var legacy = Only(f => f.Uefi = false, "uefi");
            Assert.True(legacy.Severity == Severity.Stop && Fix(legacy) == CheckFix.ConvertToGpt, "legacy BIOS: the conversion fixes it");
            var off = Only(f => f.SecureBootOn = false, "secureboot");
            Assert.True(off.Severity == Severity.Warn && Fix(off) == CheckFix.EnableSecureBoot, "capable but off: warn, offer it");
            var unsupported = Win11Rules.Checks(Tweak(f => f.SecureBootCapable = false)).Single(c => c.Id == "securebootsupport");
            Assert.True(unsupported.Severity == Severity.Stop && Fix(unsupported) == CheckFix.None, "no Secure Boot support");
            var mbr = Only(f => f.SystemDiskGpt = false, "gpt");
            Assert.True(mbr.Severity == Severity.Stop && Fix(mbr) == CheckFix.ConvertToGpt, "MBR");
            Assert.Equal(CheckFix.None, Fix(Only(f => f.SystemDiskGpt = null, "gpt")), "unknown disk is never offered the conversion");

            Assert.Equal(Severity.Stop, Only(f => f.Sse42 = false, "cpu").Severity, "no SSE4.2/POPCNT");
            Assert.Equal(Severity.Pass, Only(f => f.Sse42 = null, "cpu").Severity, "unreported SSE4.2 falls back on the generation");
            Assert.Equal(Severity.Stop, Only(f => f.CpuModel = 94, "cpu").Severity, "Skylake");
            Assert.Equal(Severity.Stop, Only(f => f.InstalledRamBytes = 3 * Thresholds.GiB, "ram").Severity, "3 GB");
            Assert.Equal(Severity.Stop, Only(f => f.SystemDriveBytes = 32 * Thresholds.GiB, "storage").Severity, "32 GB");
            var short64 = Only(f => f.SystemDriveBytes = 64_000_000_000L - 1, "storage");
            Assert.True(short64.Severity == Severity.Stop && short64.Detail.Contains("C: has 63.9 billion"), "just under 64 GB: " + short64.Detail);
            var setupMinimum = Only(f => f.SystemDriveBytes = 64_000_000_000L, "storage");
            Assert.True(setupMinimum.Severity == Severity.Warn && setupMinimum.Detail.Contains("Hardware Readiness"), "64 GB: Setup's minimum, under the script's");
            Assert.Equal(Severity.Warn, Only(f => f.SystemDriveBytes = 64 * Thresholds.GiB - 1, "storage").Severity, "just under 64 GiB");
            Assert.Equal(Severity.Pass, Only(f => f.SystemDriveBytes = 64 * Thresholds.GiB, "storage").Severity, "64 GiB");
            Assert.True(Win11Rules.Evaluate(Tweak(f => f.SystemDriveBytes = 64_000_000_000L)).LikelyEligible, "the Windows 10 hint uses Setup's minimum");
            Assert.True(!Win11Rules.Evaluate(Tweak(f => f.SystemDriveBytes = 64_000_000_000L - 1)).LikelyEligible, "below it, missing");
        }

        private static Win11Facts Tweak(Action<Win11Facts> change)
        {
            var f = CapableHardware();
            change(f);
            return f;
        }

        public static void SetupCommandAcceptsTheEulaForWindows11Only()
        {
            var win11 = SetupCommand.Upgrade(new SetupParameters { ImageIndex = 2, ProductKey = Keys.ProGvlk, WorkDir = WorkDir, AcceptEula = true });
            Assert.True(win11.StartsWith("/Auto Upgrade /Quiet /NoReboot /DynamicUpdate Disable /EULA accept /ImageIndex 2"), win11);
            Assert.True(SetupCommand.ScanOnly(new SetupParameters { ImageIndex = 2, ProductKey = Keys.ProGvlk, WorkDir = WorkDir, AcceptEula = true }).Contains(" /EULA accept "), "scan too");
            Assert.True(!SetupCommand.Upgrade(new SetupParameters { ImageIndex = 2, ProductKey = Keys.ProGvlk, WorkDir = WorkDir }).Contains("EULA"), "Windows 10 unchanged");
        }
    }
}
