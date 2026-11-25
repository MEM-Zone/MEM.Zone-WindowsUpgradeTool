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
    internal static class Program
    {
        private static int Main()
        {
            int passed = 0, failed = 0;
            foreach (var test in typeof(Tests).GetMethods(BindingFlags.Public | BindingFlags.Static).OrderBy(m => m.Name))
            {
                try
                {
                    test.Invoke(null, null);
                    passed++;
                    Console.WriteLine("PASS " + test.Name);
                }
                catch (TargetInvocationException ex)
                {
                    failed++;
                    Console.WriteLine("FAIL " + test.Name + ": " + ex.InnerException?.Message);
                }
            }
            Console.WriteLine($"{passed} passed, {failed} failed");
            return failed == 0 ? 0 : 1;
        }
    }

    internal static class Assert
    {
        public static void Equal<T>(T expected, T actual, string what = "value")
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
                throw new Exception($"{what}: expected <{expected}>, got <{actual}>");
        }

        public static void True(bool condition, string what)
        {
            if (!condition) throw new Exception(what);
        }

        public static void Throws<TException>(Action action, string what) where TException : Exception
        {
            try { action(); }
            catch (TException) { return; }
            throw new Exception($"{what}: expected {typeof(TException).Name}");
        }
    }

    public static class Tests
    {
        private const string WorkDir = @"C:\ProgramData\WindowsUpgradeTool";
        private const string HomeKey = "ABCDE-FGHIJ-KLMNO-PQRST-VWXYZ";

        private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

        // ---- Setup command lines (approved in the schema) ----

        public static void SetupUpgradeCommandIsPinned()
        {
            var args = SetupCommand.Upgrade(new SetupParameters { ImageIndex = 3, ProductKey = Keys.ProGvlk, WorkDir = WorkDir });
            Assert.Equal(
                @"/Auto Upgrade /Quiet /NoReboot /DynamicUpdate Disable /ImageIndex 3 /PKey W269N-WFGWX-YVC9B-4J6C9-T83GX " +
                @"/BitLocker AlwaysSuspend /ShowOOBE None /Telemetry Disable /PostOOBE C:\ProgramData\WindowsUpgradeTool\PostOOBE " +
                @"/PostRollback C:\ProgramData\WindowsUpgradeTool\Rollback /PostRollbackContext System /CopyLogs C:\ProgramData\WindowsUpgradeTool\Logs\Setup",
                args, "upgrade command");
        }

        public static void SetupUpgradeCommandWithOptions()
        {
            var args = SetupCommand.Upgrade(new SetupParameters
                { ImageIndex = 1, ProductKey = HomeKey.ToLowerInvariant(), WorkDir = WorkDir, IgnoreWarnings = true, TempDrive = "d:" });
            Assert.True(args.Contains("/PKey " + HomeKey + " /Compat IgnoreWarning /BitLocker"), "key normalised, IgnoreWarning after /PKey: " + args);
            Assert.True(args.EndsWith(" /TempDrive D"), "TempDrive letter: " + args);
        }

        public static void SetupScanCommandIsPinned()
        {
            var args = SetupCommand.ScanOnly(new SetupParameters { ImageIndex = 3, ProductKey = Keys.EnterpriseGvlk, WorkDir = WorkDir });
            Assert.Equal(
                @"/Auto Upgrade /Quiet /Compat ScanOnly /NoReboot /DynamicUpdate Disable /ImageIndex 3 /PKey NPPR9-FWDCX-D2C8J-H872K-2YT43 " +
                @"/Telemetry Disable /CopyLogs C:\ProgramData\WindowsUpgradeTool\Logs\Setup",
                args, "scan command");
        }

        public static void SetupCommandMaskHidesKey()
        {
            var args = SetupCommand.Upgrade(new SetupParameters { ImageIndex = 1, ProductKey = HomeKey, WorkDir = WorkDir });
            var masked = SetupCommand.Mask(args, HomeKey);
            Assert.True(!masked.Contains("ABCDE"), "key prefix must not survive masking");
            Assert.True(masked.Contains("XXXXX-XXXXX-XXXXX-XXXXX-VWXYZ"), "masked key: " + masked);
        }

        // ---- Edition routing (five-way table) ----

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
            Assert.Equal(5, Routing.SelectImage(images, "Professional", "x64", "en-US").Image.Index, "match");
            Assert.True(Routing.SelectImage(images, "Professional", "x86", "en-US").Problem.Contains("architecture"), "arch");
            Assert.True(Routing.SelectImage(images, "Professional", "x64", "de-DE").Problem.Contains("language"), "language");
            Assert.True(Routing.SelectImage(images, "Education", "x64", "en-US").Problem.Contains("no Education image"), "edition");
        }

        public static void SelectImageNeedsTheDefaultLanguage()
        {
            var multi = new List<ImageInfo>
            {
                new ImageInfo { Index = 1, EditionId = "Professional", Architecture = "x64", Build = 19045, Languages = { "en-US", "de-DE" }, DefaultLanguage = "en-US" },
            };
            Assert.Equal(1, Routing.SelectImage(multi, "Professional", "x64", "en-US").Image?.Index ?? 0, "default language matches");
            var german = Routing.SelectImage(multi, "Professional", "x64", "de-DE");
            Assert.True(!german.Ok && german.Problem.Contains("default language en-US"), "a language the image only contains isn't enough: " + german.Problem);
            multi[0].DefaultLanguage = null;
            var unknown = Routing.SelectImage(multi, "Professional", "x64", "en-US");
            Assert.True(!unknown.Ok && unknown.Problem.Contains("don't say which is the default"), "no default reported: " + unknown.Problem);
        }

        // ---- Preflight ----

        private static PreflightReport Evaluate(DeviceFacts d, MediaFacts m, PreflightOptions o = null) =>
            Preflight.Evaluate(d, m, o ?? new PreflightOptions());

        private static bool Has(PreflightReport r, string id, Severity s) => r.Checks.Any(c => c.Id == id && c.Severity == s);

        public static void PreflightHealthChecks()
        {
            var d = Device("Professional", 17763);
            d.MissingPrivileges = new List<string> { "SeBackupPrivilege" };
            d.DisabledServices = new List<string> { "TrustedInstaller" };
            d.UpgradeLeftovers = new List<string> { @"C:\$WINDOWS.~BT" };
            d.SystemPartitionFreeBytes = 8 * 1024 * 1024;
            d.SystemPartitionEfi = true;
            d.ExternalDrives = new List<string> { "E:" };
            d.DriverProblems = new List<string> { "a", "b", "c", "d", "e", "f" };
            d.ProfileProblems = new List<string> { "x" };
            d.DiskFailurePredicted = true;
            d.Uptime = System.TimeSpan.FromDays(9);
            var r = Evaluate(d, Media());
            foreach (var id in new[] { "privileges", "services", "syspart", "external", "drivers", "profiles", "disk-health", "uptime" })
                Assert.True(Has(r, id, Severity.Warn), id + " warns");
            Assert.True(Has(r, "leftovers", Severity.Info), "leftovers are removed, so only noted");
            Assert.True(r.Checks.Single(c => c.Id == "drivers").Title.EndsWith("and 1 more"), "driver list capped");
            Assert.True(r.CanProceed, "none of them stops the upgrade");
            var onStick = Media();
            onStick.SourcePath = @"E:\Kit\win10.iso";
            Assert.True(!Evaluate(d, onStick).Checks.Any(c => c.Id == "external"), "the drive holding the media isn't one to unplug");

            var unknown = Evaluate(Device("Professional", 17763), Media());
            Assert.True(!unknown.Checks.Any(c => new[] { "privileges", "services", "syspart", "external", "drivers", "profiles", "disk-health", "leftovers" }.Contains(c.Id)),
                "facts that couldn't be read add no checks");
        }

        public static void TempDriveChosenWhenShort()
        {
            var gb = Thresholds.GiB;
            var drives = new[]
            {
                new DriveSpace { Letter = "D:\\", FreeBytes = 60 * gb, Fixed = true },
                new DriveSpace { Letter = "E", FreeBytes = 200 * gb, Fixed = true, External = true },
                new DriveSpace { Letter = "F", FreeBytes = 90 * gb, Fixed = true },
                new DriveSpace { Letter = "G", FreeBytes = 500 * gb, Fixed = false },
            };
            Assert.True(Health.ChooseTempDrive(Thresholds.IsoLaneFreeBytes, drives) == null, "C: has enough: none");
            Assert.Equal("F", Health.ChooseTempDrive(5 * gb, drives), "internal fixed drive with the most room; USB and removable left out");
            Assert.True(Health.ChooseTempDrive(5 * gb, new[] { new DriveSpace { Letter = "D", FreeBytes = 10 * gb, Fixed = true } }) == null, "too little anywhere: none");
        }

        public static void HealthRules()
        {
            var csv = "\"SeShutdownPrivilege\",\"Herunterfahren des Systems\",\"Deaktiviert\"\r\n\"SeBackupPrivilege\",\"x\",\"y\"\r\n";
            Assert.Equal("SeShutdownPrivilege,SeBackupPrivilege", string.Join(",", Health.ParseWhoamiPrivileges(csv)), "names from a localized whoami");
            var missing = Health.MissingPrivileges(Health.ParseWhoamiPrivileges(csv));
            Assert.True(missing.Contains("SeRestorePrivilege") && !missing.Contains("SeBackupPrivilege"), "missing ones only");

            Assert.True(Health.RestartReason(true, false, System.TimeSpan.FromMinutes(20)) == null, "renames right after a restart don't loop");
            Assert.True(Health.RestartReason(true, false, System.TimeSpan.FromHours(3)).Contains("file replacements"), "stale renames");
            Assert.True(Health.RestartReason(false, false, System.TimeSpan.FromDays(8)) == null && Health.LongUptime(System.TimeSpan.FromDays(8)), "long uptime only warns");
            Assert.True(Health.RestartReason(false, true, System.TimeSpan.FromMinutes(1)).Contains("disk check"), "dirty volume");

            var now = new System.DateTime(2026, 11, 25, 12, 0, 0, System.DateTimeKind.Utc);
            var boot = now.AddHours(-5);
            Assert.True(Health.MayAskRestart(null, boot, now), "first time");
            var asked = new RepairMarker { RestartAskedUtc = "2026-11-25T08:00:00Z", RestartAskedBootUtc = "2026-11-25T07:00:00Z" };
            Assert.True(Health.MayAskRestart(asked, boot, now), "same boot: the same request again");
            Assert.True(!Health.MayAskRestart(asked, now.AddMinutes(-30), now), "after the restart it asked for: not again");
            Assert.True(Health.MayAskRestart(asked, now.AddMinutes(-30), now.AddDays(2)), "a day later it may");
            Assert.True(Health.ScansRecent(new RepairMarker { ScansUtc = "2026-11-25T08:00:00Z" }, now) && !Health.ScansRecent(null, now), "scans once a day");

            Assert.Equal(ComponentStore.Healthy, Health.ParseScanHealth("...\r\nNo component store corruption detected.\r\nThe operation completed successfully."), "healthy");
            Assert.Equal(ComponentStore.Repairable, Health.ParseScanHealth("The component store is repairable."), "repairable");
            Assert.Equal(ComponentStore.NotRepairable, Health.ParseScanHealth("The component store cannot be repaired."), "not repairable");
            Assert.Equal(ComponentStore.Unknown, Health.ParseScanHealth("Fehler: 87"), "anything else is unknown");

            var problems = Health.ProfileProblems(new[]
            {
                new ProfileEntry { Sid = "S-1-5-21-1-2-3-1001", Path = @"C:\Users\gone", PathExists = false },
                new ProfileEntry { Sid = "S-1-5-21-1-2-3-1002.bak", Path = @"C:\Users\dup", PathExists = true },
                new ProfileEntry { Sid = "S-1-5-18", Path = @"%systemroot%\x", PathExists = false },
            }, @"D:\Users", @"%SystemDrive%\ProgramData", @"C:\");
            Assert.Equal(3, problems.Count, "missing folder, .bak, Users moved; system accounts and %SystemDrive% paths are fine");
        }

        public static void PreflightCleanProDevice()
        {
            var r = Evaluate(Device(), Media());
            Assert.True(r.CanProceed, "should proceed: " + string.Join("; ", r.Checks.Where(c => c.Severity == Severity.Stop)));
            Assert.Equal(5, r.Image.Index, "image");
            Assert.Equal(Keys.ProGvlk, r.SetupKey(new PreflightOptions()), "setup key");
        }

        public static void PreflightHomeKey()
        {
            Assert.True(Has(Evaluate(Device("Core"), Media()), "prokey", Severity.Stop), "missing key stops");
            Assert.True(Has(Evaluate(Device("Core"), Media(), new PreflightOptions { HomeProKey = "ABC" }), "prokey", Severity.Stop), "malformed key stops");
            Assert.True(Has(Evaluate(Device("Core"), Media(), new PreflightOptions { CheckOnly = true }), "prokey", Severity.Warn),
                "a readiness check without the key warns: the key is needed at the upgrade");
            Assert.True(Has(Evaluate(Device("Core"), Media()), "prokey", Severity.Stop), "the upgrade itself stops without it");
            var options = new PreflightOptions { HomeProKey = " " + HomeKey.ToLowerInvariant() };
            var ok = Evaluate(Device("Core"), Media(), options);
            Assert.True(ok.CanProceed, "valid key proceeds");
            Assert.Equal(HomeKey, ok.SetupKey(options), "normalised key");
        }

        public static void PreflightOsGates()
        {
            Assert.True(Has(Evaluate(Device(build: 22631), Media()), "os", Severity.Stop), "Windows 11");
            Assert.True(Has(Evaluate(Device(build: 9600), Media()), "os", Severity.Stop), "8.1");
            var server = Device();
            server.InstallationType = "Server";
            Assert.True(Has(Evaluate(server, Media()), "os", Severity.Stop), "server");
            var user = Device();
            user.IsAdmin = false;
            Assert.True(Has(Evaluate(user, Media()), "admin", Severity.Stop), "not elevated");
        }

        public static void PreflightLtscWarnsWhileSupported()
        {
            var r = Evaluate(Device("EnterpriseS", 17763), Media());
            Assert.True(Has(r, "ltsc", Severity.Warn), "LTSC 2019 warning");
            Assert.True(r.CanProceed, "LTSC 2019 may proceed");
            Assert.Equal(3, r.Image.Index, "Enterprise image");
        }

        public static void PreflightLtsb2016NoWarning()
        {
            var r = Evaluate(Device("EnterpriseS", 14393), Media());
            Assert.True(!r.Checks.Any(c => c.Id == "ltsc"), "LTSB 2016 is out of support: no warning");
        }

        public static void PreflightMediaAndHash()
        {
            var tampered = Media();
            tampered.HashMatches = false;
            var r = Evaluate(Device(), tampered);
            Assert.True(Has(r, "hash", Severity.Stop), "hash mismatch stops");
            Assert.True(!r.Checks.Any(c => c.Id == "image"), "no image check on a tampered ISO");

            var unverified = Media();
            unverified.ManifestFound = false;
            unverified.HashMatches = null;
            Assert.True(Has(Evaluate(Device(), unverified), "hash", Severity.Warn), "missing manifest warns");

            var broken = new MediaFacts { LoadError = "boom" };
            Assert.True(Has(Evaluate(Device(), broken), "media", Severity.Stop), "load error stops");
        }

        public static void PreflightImageArchitecture()
        {
            var d = Device();
            d.Architecture = "x86";
            Assert.True(Has(Evaluate(d, Media()), "image", Severity.Stop), "x86 device, x64 media");

            var arm = Device();
            arm.Architecture = "arm64";
            Assert.True(Has(Evaluate(arm, Media()), "image", Severity.Stop), "ARM64 device, x64 media (ISO lane)");
            var armFinish = Device(build: 19045, ubr: 6456);
            armFinish.Architecture = "arm64";
            Assert.True(Has(Evaluate(armFinish, Media()), "arch", Severity.Stop), "ARM64 device, x64 media (finish lane)");
        }

        public static void OsArchitectureFromTheEnvironment()
        {
            Assert.Equal("arm64", Parsers.OsArchitecture("x86", "ARM64"), "emulated x86 process on Windows 10 on ARM");
            Assert.Equal("x64", Parsers.OsArchitecture("x86", "AMD64"), "32-bit process on x64 Windows");
            Assert.Equal("x64", Parsers.OsArchitecture("AMD64", null), "64-bit process on x64 Windows");
            Assert.Equal("arm64", Parsers.OsArchitecture("ARM64", ""), "native process on ARM64 Windows");
            Assert.Equal("x86", Parsers.OsArchitecture("x86", null), "32-bit Windows");
            Assert.True(Parsers.OsArchitecture(null, null) == null, "missing environment stays unknown");
        }

        public static void PreflightResourceGates()
        {
            var low = Device();
            low.SystemFreeBytes = 15 * Thresholds.GiB;
            Assert.True(Has(Evaluate(low, Media()), "disk", Severity.Stop), "15 GB is short for the ISO lane");
            var withTemp = new PreflightOptions { TempDrive = "D", TempDriveFreeBytes = 64 * Thresholds.GiB, TempDriveType = DriveType.Fixed };
            Assert.True(!Has(Evaluate(low, Media(), withTemp), "disk", Severity.Stop), "temp drive lowers the C: need");
            Assert.True(!Evaluate(low, Media(), withTemp).Checks.Any(c => c.Id == "tempdrive"), "a fixed temp drive with room passes");
            var small = Evaluate(low, Media(), new PreflightOptions { TempDrive = "D", TempDriveFreeBytes = Thresholds.GiB, TempDriveType = DriveType.Fixed });
            Assert.True(small.Checks.Any(c => c.Id == "tempdrive" && c.Severity == Severity.Stop && c.Title.Contains("free")), "small temp drive");

            var battery = Device();
            battery.HasBattery = true;
            battery.OnAc = false;
            Assert.True(Has(Evaluate(battery, Media()), "power", Severity.Stop), "battery");

            var pending = Device();
            pending.RebootPendingCbs = true;
            Assert.True(Has(Evaluate(pending, Media()), "reboot", Severity.Stop), "pending reboot");
        }

        public static void PreflightLicensingWarnings()
        {
            var oem = Device();
            oem.LicenseChannel = "OEM:DM";
            Assert.True(Has(Evaluate(oem, Media()), "licence", Severity.Warn), "OEM licence replaced");
            var noKms = Device();
            noKms.KmsReachable = false;
            Assert.True(Has(Evaluate(noKms, Media()), "kms", Severity.Warn), "no KMS");
            Assert.True(!Evaluate(Device("Core"), Media(), new PreflightOptions { HomeProKey = HomeKey }).Checks.Any(c => c.Id == "kms"), "Home doesn't need KMS");
        }

        public static void PreflightFinishOnly()
        {
            Assert.True(Evaluate(Device("Professional", 19045), Media()).CanProceed, "22H2 + ESU media proceeds");
            var empty = Media();
            empty.EsuKeyOnMedia = false;
            empty.HasBaseLcuPackage = false;
            empty.HasEsuPrepPackage = false;
            Assert.True(Has(Evaluate(Device("Professional", 19045), empty), "lane", Severity.Stop), "nothing to do");

            empty.HasLatestLcuPackage = true;
            empty.LatestLcuUbr = 7000;
            Assert.True(!Has(Evaluate(Device("Professional", 19045, 6600), empty), "lane", Severity.Stop), "behind the media's LCU");
            Assert.True(Has(Evaluate(Device("Professional", 19045, 7100), empty), "lane", Severity.Stop), "already past it");
        }

        public static void PreflightEsuReadiness()
        {
            var stock = Media();
            stock.HasBaseLcuPackage = false;
            foreach (var image in stock.Images) image.SpBuild = 2006;
            Assert.True(Has(Evaluate(Device(), stock), "esu", Severity.Warn), "stock image can't reach ESU level");
            Assert.True(Has(Evaluate(Device(), Media()), "esu", Severity.Pass), "patched image");

            var yearOneOnly = Media();
            yearOneOnly.EsuYears = 1;
            var inYearTwo = new PreflightOptions { Today = new DateTime(2026, 11, 18) };
            Assert.True(Has(Evaluate(Device(), yearOneOnly, inYearTwo), "esu", Severity.Warn), "keys stop before the year in effect");
            inYearTwo.Today = new DateTime(2026, 10, 1);
            Assert.True(Has(Evaluate(Device(), yearOneOnly, inYearTwo), "esu", Severity.Pass), "Year 1 key in Year 1");
        }

        public static void PreflightWin11Warning()
        {
            var d = Device();
            d.Win11 = new Win11Facts
            {
                Is64Bit = true, TpmMajorVersion = 2, Uefi = true, SecureBootCapable = true, InstalledRamBytes = 8 * Thresholds.GiB,
                SystemDriveBytes = 256 * Thresholds.GiB, LogicalProcessors = 4, ClockMhz = 2400, CpuVendor = "GenuineIntel",
                CpuFamily = 6, CpuModel = 158, CpuStepping = 10,
            };
            Assert.True(Has(Evaluate(d, Media()), "win11", Severity.Warn), "eligible device warns");
        }

        // ---- Exit codes ----

        public static void ExitCodeMapping()
        {
            Assert.True(SetupExitCodes.Describe(unchecked((int)0xC1900210), true).Success, "scan pass");
            var upgradeScan = SetupExitCodes.Describe(unchecked((int)0xC1900210), false);
            Assert.True(!upgradeScan.Success && upgradeScan.CompatPassed, "0xC1900210 from an upgrade run isn't success");
            Assert.True(SetupExitCodes.Describe(0, false).Success, "staged");
            Assert.True(SetupExitCodes.Describe(3, false).Success, "CONTINUE_REBOOT is staged");
            Assert.True(!SetupExitCodes.Describe(5, false).Success && SetupExitCodes.Describe(5, false).ShowCompatBlocks, "RESUME_AT_COMPAT_REPORT is a block");
            Assert.True(!SetupExitCodes.Describe(7, false).Success, "AUTO_INSTALL_FAIL isn't staged");
            Assert.True(!SetupExitCodes.Describe(2, false).Success, "unknown positive code isn't staged");
            Assert.True(!SetupExitCodes.Describe(0, true).Success, "scan with 0 is unexpected");
            Assert.True(SetupExitCodes.Describe(unchecked((int)0xC1900208), false).ShowCompatBlocks, "compat block");
            Assert.True(!SetupExitCodes.Describe(unchecked((int)0x80070005), false).Success, "access denied fails");
            Assert.Equal("0xC190020E", SetupExitCodes.Describe(unchecked((int)0xC190020E), false).Hex, "hex");
            Assert.Equal("A required privilege isn't held", SetupExitCodes.Describe(unchecked((int)0x80070522), true).Title, "privilege not held, in the scan too");
        }

        // ---- Parsers ----

        public static void ParseImageLines()
        {
            var images = Parsers.ParseImageLines(
                "noise\r\nIMG|3|Enterprise|9|10.0.19045.2006|2006|en-US\r\nIMG|5|Professional|x64|10.0.19045|6575|en-US (Default),de-DE\n");
            Assert.Equal(2, images.Count, "count");
            Assert.Equal("x64", images[0].Architecture, "numeric arch");
            Assert.Equal(19045, images[1].Build, "build");
            Assert.Equal(6575, images[1].SpBuild, "sp build");
            Assert.Equal("en-US|de-DE", string.Join("|", images[1].Languages), "languages");
            Assert.Equal("en-US", images[1].DefaultLanguage, "the language DISM marks");
            Assert.Equal("en-US", images[0].DefaultLanguage, "the only language");
            var more = Parsers.ParseImageLines("IMG|1|Professional|x64|10.0.19045|6575|de-DE,en-US (Default)\nIMG|2|Professional|x64|10.0.19045|6575|de-DE,en-US\n");
            Assert.Equal("en-US", more[0].DefaultLanguage, "marked, not first");
            Assert.True(more[1].DefaultLanguage == null, "several, none marked: unknown");
            var indexed = Parsers.ParseImageLines("IMG|1|Professional|x64|10.0.19045|6575|de-DE,en-US|1\nIMG|2|Professional|x64|10.0.19045|6575|de-DE,en-US (Default)|\nIMG|3|Professional|x64|10.0.19045|6575|de-DE,en-US|7\n");
            Assert.Equal("en-US", indexed[0].DefaultLanguage, "DefaultLanguageIndex");
            Assert.Equal("en-US", indexed[1].DefaultLanguage, "empty index: the marker");
            Assert.True(indexed[2].DefaultLanguage == null, "an index outside the list isn't trusted");
            Assert.Equal("x86", Parsers.NormalizeArchitecture("0"), "x86");
        }

        public static void ParseCompatData()
        {
            var blocks = Parsers.ParseCompatData(Fixture("compatdata-blocked.xml"));
            Assert.Equal(2, blocks.Count, "hard blocks only");
            Assert.Equal("Contoso Legacy GPU", blocks[0].Name, "device");
            Assert.Equal("Contoso Endpoint Agent 3.1", blocks[1].Name, "program");
        }

        public static void ParseSetupDiag()
        {
            var summary = Parsers.ParseSetupDiag(Fixture("setupdiag-results.xml"));
            Assert.Equal("FindSPFatalError", summary.Profile, "profile");
            Assert.True(summary.Details.StartsWith("Err = 0x00000057"), "details");
        }

        public static void SetupLogExcerptFindsFailure()
        {
            // setuperr.log as Setup left it: harmless errors only, ending long before the failure.
            var setuperr = new[]
            {
                "2026-11-24 16:43:23, Error                 CONX   0xd0000034 Failed to add user mode driver [%SystemRoot%\\system32\\DRIVERS\\UMDF\\uicciso.dll]",
                "",
                "2026-11-24 16:47:01, Error                 ITaskFolder::DeleteTask failed. hr = 0x80070002",
            };
            var setupact = new[]
            {
                "2026-11-24 17:53:37, Info                  MOUPG  one",
                "2026-11-24 17:53:38, Info                  MOUPG  two",
                "",
                "2026-11-24 17:53:39, Info                  MOUPG  three",
                "2026-11-24 17:53:39, Info                  MOUPG  four",
                "2026-11-24 17:53:40, Error                 MOUPG  CSetupManager::Execute: Result = 0X80070522",
                "2026-11-24 17:53:41, Error                 MOUPG  later = 0x80070522",
            };
            var excerpt = Parsers.SetupLogExcerpt(setuperr, setupact, "0x80070522", 10);
            Assert.Equal(4, excerpt.Failure.Count, "three lines before it, blanks skipped");
            Assert.Equal("2026-11-24 17:53:38, Info MOUPG two", excerpt.Failure[0], "whitespace collapsed");
            Assert.Equal("2026-11-24 17:53:40, Error MOUPG CSetupManager::Execute: Result = 0X80070522", excerpt.Failure[3], "first carrier, case-insensitive");
            Assert.Equal(2, excerpt.Errors.Count, "setuperr.log's errors, blanks left out");
            Assert.Equal("2026-11-24 16:47:01, Error ITaskFolder::DeleteTask failed. hr = 0x80070002", excerpt.Errors[1], "oldest first");

            var onlyErr = Parsers.SetupLogExcerpt(new[] { "a Error x", "b Error hr = 0x80070522" }, new[] { "nothing" }, "0x80070522", 10);
            Assert.Equal("b Error hr = 0x80070522", onlyErr.Failure.Single(), "setuperr.log when setupact.log has none");
            Assert.Equal("a Error x", onlyErr.Errors.Single(), "the failure line isn't repeated");
            Assert.Equal(1, Parsers.SetupLogExcerpt(setuperr, setupact, "0x80070522", 1).Errors.Count, "last errors capped");
            Assert.Equal(0, Parsers.SetupLogExcerpt(setuperr, new[] { "x 0x00000007" }, "0x00000007", 10).Failure.Count, "setup.exe's small codes aren't searched");
        }

        public static void ParseCpuIdentifier()
        {
            var id = Parsers.ParseCpuIdentifier("GenuineIntel", "Intel64 Family 6 Model 158 Stepping 10");
            Assert.Equal(158, id.Model, "model");
            Assert.Equal(10, id.Stepping, "stepping");
            Assert.True(Parsers.ParseCpuIdentifier("x", "garbage") == null, "unparseable");
        }

        public static void Win11CpuHeuristic()
        {
            Assert.True(!Win11Rules.CpuSupported("GenuineIntel", 6, 94, 3), "Skylake");
            Assert.True(!Win11Rules.CpuSupported("GenuineIntel", 6, 158, 9), "Kaby Lake");
            Assert.True(Win11Rules.CpuSupported("GenuineIntel", 6, 158, 10), "Coffee Lake");
            Assert.True(!Win11Rules.CpuSupported("AuthenticAMD", 23, 1, 1), "Zen 1");
            Assert.True(Win11Rules.CpuSupported("AuthenticAMD", 23, 8, 2), "Zen+");
            Assert.True(!Win11Rules.CpuSupported("AuthenticAMD", 21, 2, 0), "Bulldozer");
        }

        // ---- Catalog (real responses captured from catalog.update.microsoft.com) ----

        public static void CatalogPicksNonDynamicKb()
        {
            var rows = CatalogParser.ParseSearch(Fixture("catalog-search-kb5066791.html"));
            Assert.Equal(12, rows.Count, "rows");
            Assert.Equal("65f4045e-4767-4941-81b4-44280d8e54cc", UpdatePicker.ByKb(rows, "5066791", "x64").UpdateId, "x64");
            Assert.Equal("1415ab06-e42e-49a0-98e1-9a12d86d94dd", UpdatePicker.ByKb(rows, "5066791", "x86").UpdateId, "x86");
            Assert.Equal(new DateTime(2025, 10, 14), rows[0].LastUpdated, "date");
        }

        public static void CatalogEsuPrep()
        {
            var rows = CatalogParser.ParseSearch(Fixture("catalog-search-kb5072653.html"));
            Assert.Equal("775ac053-ca88-4d20-ba0a-0e7d3d0979bb", UpdatePicker.ByKb(rows, "5072653", "x64").UpdateId, "x64");
        }

        public static void CatalogLatestLcuAndDotNet()
        {
            var rows = CatalogParser.ParseSearch(Fixture("catalog-search-lcu.html"));
            var lcu = UpdatePicker.LatestLcu(rows, "x64");
            Assert.Equal("5136493", lcu.Kb, "latest LCU, out-of-band included");
            Assert.Equal("5128925", UpdatePicker.LatestDotNet(rows, "x64").Kb, ".NET 3.5/4.8/4.8.1");
            Assert.True(UpdatePicker.LatestLcu(rows, "x86") == null, "x64 query has no x86 rows");
        }

        public static void CatalogNoResults()
        {
            Assert.Equal(0, CatalogParser.ParseSearch(Fixture("catalog-search-noresults.html")).Count, "rows");
        }

        public static void CatalogDownloadUrl()
        {
            var urls = CatalogParser.ParseDownloadUrls(Fixture("catalog-download-dialog.html"));
            Assert.Equal(1, urls.Count, "urls");
            Assert.True(urls[0].EndsWith("windows10.0-kb5066791-x64_3210d264091be5effb3253d05397c4daefba44c8.msu"), urls[0]);
            Assert.True(CatalogParser.DownloadRequestBody("abc").StartsWith("updateIDs=%5B%7B"), "form body is URL-encoded");
        }

        public static void ClassifyMsuFolder()
        {
            // Bare names: the production caller passes Windows paths, which Path.GetFileName only splits on Windows.
            var files = new Dictionary<string, long>
            {
                ["windows10.0-kb5066791-x64_a.msu"] = 700,
                ["windows10.0-kb5072653-x64_b.msu"] = 1,
                ["windows10.0-kb5136493-x64_c.msu"] = 800,
                ["windows10.0-kb5131096-x64_d.msu"] = 790,
                ["windows10.0-kb5015684-x64_e.msu"] = 1,
                ["windows10.0-kb5128925-x64-ndp481_f.msu"] = 60,
            };
            var index = UpdatePicker.ClassifyFolder(files);
            Assert.Equal("5066791", index.Find(PackageRoles.BaseLcu).Kb, "base");
            Assert.Equal("5072653", index.Find(PackageRoles.EsuPrep).Kb, "prep");
            Assert.Equal("5015684", index.Find(PackageRoles.Enablement).Kb, "enablement");
            Assert.Equal("5128925", index.Find(PackageRoles.DotNet).Kb, ".NET");
            Assert.Equal("5136493", index.Find(PackageRoles.LatestLcu).Kb, "largest remaining LCU");
        }

        public static void EnablementPackageAndDownloadHashes()
        {
            var x64 = EnablementPackage.Url("x64");
            Assert.True(x64.StartsWith("https://catalog.s.download.windowsupdate.com/", StringComparison.Ordinal), "Microsoft's server");
            Assert.Equal("523c039b86ca98f2d818c4e6706e2cc94b634c4a", UpdatePicker.Sha1FromFileName(Path.GetFileName(new Uri(x64).LocalPath)), "x64 hash in name");
            Assert.Equal("5015684", UpdatePicker.KbFromFileName(Path.GetFileName(EnablementPackage.Url("x86"))), "x86 KB");
            Assert.True(EnablementPackage.Url("arm64") == null, "no ARM64 download");
            Assert.Equal("3210d264091be5effb3253d05397c4daefba44c8",
                UpdatePicker.Sha1FromFileName("windows10.0-kb5066791-x64_3210d264091be5effb3253d05397c4daefba44c8.msu"), "LCU hash");
            Assert.True(UpdatePicker.Sha1FromFileName("windows10.0-kb5066791-x64.msu") == null, "no hash, no check");
        }

        public static void FolderKeepsEveryFileOfAMissingRole()
        {
            var index = new PackageIndex { Packages = { new PackageEntry { Role = PackageRoles.BaseLcu, Kb = "5066791", File = "catalog.msu" } } };
            var folder = new PackageIndex
            {
                Packages =
                {
                    new PackageEntry { Role = PackageRoles.BaseLcu, Kb = "5066791", File = "folder.msu" },
                    new PackageEntry { Role = PackageRoles.DotNet, Kb = "5128925", File = "ndp481.msu" },
                    new PackageEntry { Role = PackageRoles.DotNet, Kb = "5128925", File = "ndp48.msu" },
                },
            };
            var added = UpdatePicker.MissingRoles(index, folder, noDotNet: false).Select(e => e.File).ToList();
            Assert.Equal("ndp481.msu,ndp48.msu", string.Join(",", added), "both .NET files, not the Catalog's base LCU again");
            Assert.Equal(0, UpdatePicker.MissingRoles(index, folder, noDotNet: true).Count, "/NoDotNet");
        }

        public static void StagingSkipsOnlyWhatTheImageCarries()
        {
            var media = new PackageIndex
            {
                Packages =
                {
                    new PackageEntry { Role = PackageRoles.Enablement, Kb = "5015684" },
                    new PackageEntry { Role = PackageRoles.BaseLcu, Kb = "5066791" },
                    new PackageEntry { Role = PackageRoles.EsuPrep, Kb = "5072653" },
                    new PackageEntry { Role = PackageRoles.LatestLcu, Kb = "5136493", Ubr = 7000 },
                },
            };
            var image = new ImageInfo { EditionId = "Professional", SpBuild = 6575 };
            var manifest = new MediaManifest { UpdatesApplied = { "Professional:KB5066791", "Professional:KB5072653", "Enterprise:KB5136493" } };
            string Kbs(IEnumerable<PackageEntry> entries) => string.Join(",", entries.Select(e => e.Kb));
            Func<string, bool> none = kb => false;

            Assert.Equal("5136493", Kbs(Staging.Select(media, Lane.Iso, image, manifest, 2006, true, none)), "latest LCU failed offline on Pro: staged");
            Assert.Equal("5066791,5072653,5136493", Kbs(Staging.Select(media, Lane.Fast, null, manifest, 2006, true, none)), "old 21H2 device needs all but enablement");
            image.SpBuild = 2006;
            Assert.Equal("5066791,5072653,5136493", Kbs(Staging.Select(media, Lane.Iso, image, null, 7500, true, none)), "stock image: the image's level counts, not the device's");

            Assert.Equal("5072653,5136493", Kbs(Staging.Select(media, Lane.FinishOnly, null, null, 6600, true, none)), "past KB5066791: no base");
            Assert.Equal("", Kbs(Staging.Select(media, Lane.FinishOnly, null, null, 7000, true, kb => kb == "5072653")), "up to date: nothing copied");
            Assert.Equal("", Kbs(Staging.Select(media, Lane.FinishOnly, null, null, 6600, false, none)), "no ESU: no prep package, no ESU update");
            Assert.Equal("5066791", Kbs(Staging.Select(media, Lane.FinishOnly, null, null, 2006, false, none)), "no ESU: only the public baseline");
            media.Packages[3].Ubr = 0;
            Func<string, bool> prepIn = kb => kb == "5072653";
            Assert.Equal("5136493", Kbs(Staging.Select(media, Lane.FinishOnly, null, null, 9000, true, prepIn)), "unknown level: staged, DISM decides");
            Assert.Equal("", Kbs(Staging.Select(media, Lane.FinishOnly, null, null, 9000, true, kb => prepIn(kb) || kb == "5136493")), "unknown level but installed");
            media.Packages.Add(new PackageEntry { Role = PackageRoles.LatestDotNet, Kb = "5135000", File = "ndp48" });
            media.Packages.Add(new PackageEntry { Role = PackageRoles.LatestDotNet, Kb = "5135000", File = "ndp481" });
            Assert.Equal("5135000,5135000", Kbs(Staging.Select(media, Lane.FinishOnly, null, null, 9000, true, kb => prepIn(kb) || kb == "5136493")), "newest .NET: both files, for ESU");
            Assert.Equal("", Kbs(Staging.Select(media, Lane.FinishOnly, null, null, 9000, false, none)), "newest .NET: not without ESU");
        }

        public static void CheckFixesMatchPreflightIds()
        {
            var device = Device("Core");
            device.SystemFreeBytes = Thresholds.GiB;
            device.RebootPendingCbs = true;
            device.HasBattery = true;
            var checks = Evaluate(device, new MediaFacts { LoadError = "no media" }).Checks;
            CheckFix FixFor(string id) => CheckFixes.For(checks.Single(c => c.Id == id));
            Assert.Equal(CheckFix.FreeUpSpace, FixFor("disk"), "disk");
            Assert.Equal(CheckFix.Restart, FixFor("reboot"), "reboot");
            Assert.Equal(CheckFix.CheckAgain, FixFor("power"), "power");
            Assert.Equal(CheckFix.ChooseMedia, FixFor("media"), "media");
            Assert.Equal(CheckFix.EnterKey, FixFor("prokey"), "pro key");
            Assert.True(checks.Where(c => c.Severity == Severity.Pass).All(c => CheckFixes.For(c) == CheckFix.None), "passing checks get no button");
        }

        public static void FleetResultsPickTheNewerRecord()
        {
            var failed = new UpgradeResult { Outcome = "Failed", Detail = "Driver error", FinalBuild = "19044.2006", FinishedUtc = "2026-11-10T10:00:00Z" };
            var blocked = ReadinessResult.From("PC1", "check", Evaluate(Device(), new MediaFacts { LoadError = "no media" }), Device(), null);
            blocked.CheckedUtc = "2026-11-12T10:00:00Z";
            var status = FleetResults.Of("PC1", failed, blocked);
            Assert.Equal("Blocked", status.Status, "a later check shows the device as it is now");
            Assert.True(status.Detail.Contains("not usable"), "stop titles as detail: " + status.Detail);
            blocked.CheckedUtc = "2026-11-01T10:00:00Z";
            Assert.Equal("Failed", FleetResults.Of("PC1", failed, blocked).Status, "the upgrade came after the check");

            var damaged = Json.Deserialize<ReadinessResult>("{\"Ready\":true,\"CheckedUtc\":\"not a date\"}");
            Assert.Equal("Ready", FleetResults.Of("PC2", null, damaged).Status, "missing lists and bad dates don't break a line");
            Assert.Equal("2 device(s): 1 Can't upgrade yet, 1 Ready to upgrade",
                FleetResults.Summary(new[] { FleetResults.Of("PC1", null, Json.Deserialize<ReadinessResult>(Json.Serialize(ReadinessResult.From("PC1", "check", Evaluate(Device(), new MediaFacts { LoadError = "x" }), Device(), null)))), FleetResults.Of("PC2", null, damaged) }),
                "summary");
        }

        public static void MicrosoftImageCatalog()
        {
            // Shape of products.xml from the Media Creation Tool catalog (2026-11-18), trimmed to two files.
            const string xml = @"<MCT><Catalogs><Catalog version=""1.4.1""><PublishedMedia id="""" release=""""><Files>
              <File id=""""><FileName>19045.3803.231204-0204.22h2_release_svc_refresh_CLIENTCONSUMER_RET_x64FRE_en-us.esd</FileName>
                <LanguageCode>en-us</LanguageCode><Edition>Professional</Edition><Architecture>x64</Architecture><Size>4164077935</Size>
                <Sha1>aaaa</Sha1><FilePath>http://dl.delivery.mp.microsoft.com/a/consumer.esd</FilePath></File>
              <File id=""""><FileName>19045.3803.231204-0204.22h2_release_svc_refresh_CLIENTBUSINESS_VOL_x64FRE_en-us.esd</FileName>
                <LanguageCode>en-us</LanguageCode><Edition>Enterprise</Edition><Architecture>x64</Architecture><Size>4042148073</Size>
                <Sha1>F25B51B55657C2117F9DF01D4C7F76D17061A401</Sha1>
                <FilePath>http://dl.delivery.mp.microsoft.com/filestreamingservice/files/455b6b1a/business.esd</FilePath></File>
            </Files></PublishedMedia></Catalog></Catalogs></MCT>";
            var image = MediaCatalog.BusinessImage(xml, "EN-US", "x64");
            Assert.True(image.FileName.Contains("CLIENTBUSINESS_VOL"), "business image, not consumer");
            Assert.Equal("19045.3803", image.Build, "build");
            Assert.Equal("f25b51b55657c2117f9df01d4c7f76d17061a401", image.Sha1, "SHA-1 lowercased");
            Assert.Equal(4042148073L, image.Size, "size");
            Assert.True(MediaCatalog.BusinessImage(xml, "de-de", "x64") == null, "no such language");

            var names = MediaCatalog.ImageNames("NAME|1|Windows Setup Media\r\nNAME|2|Microsoft Windows PE (x64)\r\nNAME|4|Windows 10 Pro\r\n");
            Assert.Equal("Windows 10 Pro", names[4], "edition");
            Assert.Equal(3, names.Count, "three images");

            Assert.True(CommandLine.Parse(new[] { "patch-iso", "/FromMicrosoft", "/Out", "o" }).Error == null, "no ISO needed");
            Assert.True(CommandLine.Parse(new[] { "patch-iso", "/FromMicrosoft", "/ISO", "a", "/Out", "o" }).Error.Contains("either"), "not both");
            Assert.True(CommandLine.Parse(new[] { "patch-iso", "/ISO", "a", "/Out", "o", "/Language", "de-de" }).Error.Contains("/FromMicrosoft"), "language needs it");
            Assert.True(CommandLine.Parse(new[] { "patch-iso", "/FromMicrosoft", "/Out", "o", "/Arch", "arm64" }).Error.Contains("/Arch"), "x64 or x86");
        }

        public static void MediaFolderBecomesItsIso()
        {
            Assert.Equal(@"D:\Out\Win10_22H2_en-us_x64_19045.6456.iso", BuiltMedia.IsoFor(@"D:\Out\Win10_22H2_en-us_x64_19045.6456\"),
                "the folder's name plus .iso, its UBR's dot kept");
            var manifest = new MediaManifest
            {
                IsoFile = "Win10_22H2_en-us_x64_19045.6456",
                Warnings = new List<string> { "WinRE not updated: no Safe OS Dynamic Update was found.", "ADK oscdimg.exe not found: produced a media folder instead of an ISO (not hash-checked)." },
            };
            BuiltMedia.AsIso(manifest, "Win10_22H2_en-us_x64_19045.6456.iso", "ABC");
            Assert.Equal("Win10_22H2_en-us_x64_19045.6456.iso|ABC|1", $"{manifest.IsoFile}|{manifest.Sha256}|{manifest.Warnings.Count}",
                "the ISO's name and hash; only the folder warning goes");
        }

        public static void BootImageTakesTheImagesUpdate()
        {
            var win10 = new PackageIndex();
            win10.Packages.Add(new PackageEntry { Role = PackageRoles.LatestLcu, Kb = "5136493" });
            win10.Packages.Add(new PackageEntry { Role = PackageRoles.BaseLcu, Kb = "5066791" });
            Assert.Equal("5066791", win10.BootImageUpdate().Kb, "Windows 10: the images' KB5066791, not the ESU update devices install later");
            var win11 = new PackageIndex();
            win11.Packages.Add(new PackageEntry { Role = PackageRoles.Checkpoint, Kb = "5043080" });
            win11.Packages.Add(new PackageEntry { Role = PackageRoles.LatestLcu, Kb = "5132061" });
            Assert.Equal("5132061", win11.BootImageUpdate().Kb, "Windows 11: the cumulative update, not its checkpoint");
            var manifest = new MediaManifest { UpdatesApplied = new List<string> { "Professional:KB5066791", "Setup:KB5066792" } };
            Assert.True(!manifest.BootImageUpdated(), "the Windows images and Setup aren't the boot image");
            manifest.UpdatesApplied.Add("WinPE:KB5066791");
            Assert.True(manifest.BootImageUpdated(), "the WinPE entry says so");
        }

        public static void FolderCheckpointsAreTheTargets()
        {
            var others = new List<PackageEntry>
            {
                new PackageEntry { Role = PackageRoles.Checkpoint, Kb = "5043080" },
                new PackageEntry { Role = PackageRoles.Checkpoint, Kb = "5128000" },
            };
            var dialog = new[] { "windows11.0-kb5043080-x64_953449672073f8fb99badb4cc6d5d7849b9c83e8.msu", "windows11.0-kb5132061-x64_b.msu" };
            Assert.Equal("5128000", string.Join(",", Win11UpdatePicker.NotCheckpointsOf(others, dialog).Select(p => p.Kb)),
                "last month's cumulative update isn't the target's checkpoint; the real checkpoint is");
            var entries = new[]
            {
                new CatalogEntry { Kb = "5132061", Title = "2026-11 Cumulative Update for Windows 11, version 26H2 for x64-based Systems (KB5132061) (26300.7462)" },
                new CatalogEntry { Kb = "5132061", Title = "2026-11 Cumulative Update for Windows 11, version 26H2 for arm64-based Systems (KB5132061) (26300.7462)" },
            };
            Assert.True(Win11UpdatePicker.ByKb(entries, "5132061", "x64").Title.Contains("x64"), "the KB for this architecture");
        }

        public static void DynamicUpdateDescriptions()
        {
            string Page(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));
            var setup = CatalogParser.ParseDescription(Page("catalog-details-setup-du.html"));
            var safeOs = CatalogParser.ParseDescription(Page("catalog-details-safeos-du.html"));
            Assert.True(setup.StartsWith("SetupUpdate", StringComparison.Ordinal), "2025-07 Dynamic Update for Windows 10: " + setup);
            Assert.True(safeOs.StartsWith("ComponentUpdate", StringComparison.Ordinal), "2025-10 Dynamic Update for Windows 10 (KB5067017): " + safeOs);
            Assert.True(UpdatePicker.DescribesDynamicUpdate(setup, safeOs: false) && !UpdatePicker.DescribesDynamicUpdate(setup, safeOs: true), "Setup is SetupUpdate");
            Assert.True(UpdatePicker.DescribesDynamicUpdate(safeOs, safeOs: true) && !UpdatePicker.DescribesDynamicUpdate(safeOs, safeOs: false), "Safe OS is ComponentUpdate");
            Assert.True(CatalogParser.ParseDescription("<html></html>") == null && !UpdatePicker.DescribesDynamicUpdate(null, false), "no description: no match");
        }

        public static void DismProgressLines()
        {
            Assert.Equal(18, DismProgress.Parse("[==========                 18.0%                          ]").Value, "partial bar");
            Assert.Equal(100, DismProgress.Parse("[==========================100.0%==========================] ").Value, "full bar");
            Assert.Equal(0, DismProgress.Parse("[                           0.0%                           ]").Value, "empty bar");
            Assert.True(DismProgress.Parse("The operation completed successfully.") == null, "ordinary line");
            Assert.True(DismProgress.Parse("Image Version: 10.0.19045.7850") == null, "version line");
            Assert.Equal(45, DismProgress.LastPercent("Verification 45% complete.").Value, "sfc");
            Assert.Equal(45, DismProgress.LastPercent("Überprüfung 45 % abgeschlossen.").Value, "sfc, German");
            Assert.Equal(10, DismProgress.LastPercent("Progress: 1234 of 9876 done; Stage: 26%; Total: 10%; ETA:   0:01:23").Value, "chkdsk total");
            Assert.True(DismProgress.LastPercent("Beginning verification phase of system scan.") == null, "sfc without progress");
            Assert.Equal("Adding KB5136493", DismProgress.Label("/Image:\"C:\\m\" /Add-Package /PackagePath:\"C:\\temp\\updates\\windows10.0-kb5136493-x64_11be8880831b3f254f40a9a917.msu\""), "add");
            Assert.Equal("Adding KB5066128 (.NET 4.8.1)", DismProgress.Label("/Image:\"m\" /Add-Package /PackagePath:\"C:\\u\\windows10.0-kb5066128-x64-ndp481_0a1b.msu\""), ".NET 4.8.1");
            Assert.Equal("Adding KB5066128 (.NET 4.8)", DismProgress.Label("/Image:\"m\" /Add-Package /PackagePath:\"C:\\u\\windows10.0-kb5066128-x64-ndp48_0a1b.msu\""), ".NET 4.8");
            Assert.Equal("Mounting install.wim (image 1), read-only", DismProgress.Label("/Mount-Image /ImageFile:\"C:\\w\\install.wim\" /Index:1 /MountDir:\"C:\\w\\m\" /ReadOnly"), "mount");
            Assert.Equal("Exporting install.wim (image 2) into install-final.wim",
                DismProgress.Label("/Export-Image /SourceImageFile:\"C:\\w\\install.wim\" /SourceIndex:2 /DestinationImageFile:\"C:\\w\\install-final.wim\" /Compress:max"), "export");
            Assert.Equal("Saving the changes and unmounting the image", DismProgress.Label("/Unmount-Image /MountDir:\"m\" /Commit"), "commit");
            Assert.Equal("Unmounting the image without saving", DismProgress.Label("/Unmount-Image /MountDir:\"m\" /Discard"), "discard");
            Assert.Equal("Repairing the component store", DismProgress.Label("/Online /Cleanup-Image /RestoreHealth"), "repair");
        }

        public static void DismActivityTellsWorkingFromStuck()
        {
            var start = new DateTime(2026, 11, 19, 14, 39, 37, DateTimeKind.Utc);
            var a = new DismActivity(start);
            a.Sample(start.AddSeconds(5), TimeSpan.FromSeconds(10), 1000);
            Assert.Equal(start, a.LastActiveUtc, "the first sample is only a baseline");
            a.Sample(start.AddSeconds(10), TimeSpan.FromSeconds(10), 1000);
            Assert.Equal(start, a.LastActiveUtc, "no CPU, no log: quiet");
            a.Sample(start.AddSeconds(15), TimeSpan.FromSeconds(10), 1200);
            Assert.Equal(start.AddSeconds(15), a.LastActiveUtc, "the log grew");
            a.Sample(start.AddSeconds(20), TimeSpan.FromSeconds(11), 1200);
            Assert.Equal(start.AddSeconds(20), a.LastActiveUtc, "CPU went up");
            a.Sample(start.AddSeconds(25), TimeSpan.FromSeconds(9), 1200);
            Assert.Equal(start.AddSeconds(20), a.LastActiveUtc, "a worker exiting lowers CPU: not activity");
            Assert.True(DismActivity.Describe(TimeSpan.FromSeconds(4)).StartsWith("DISM is working", StringComparison.Ordinal), "working");
            Assert.Equal("No DISM activity for 3 minutes", DismActivity.Describe(TimeSpan.FromMinutes(3.5)), "quiet");
            Assert.True(DismActivity.Describe(TimeSpan.FromMinutes(16)).Contains("may be stuck"), "stuck");
        }

        public static void StepPartsOnlyMoveForward()
        {
            var s = new StepParts(4);
            s.Start();
            Assert.Equal(0, s.Value, "the first part starts at 0");
            s.Progress(50);
            Assert.Equal(12, s.Value, "half of the first quarter");
            s.Progress(null);
            Assert.Equal(12, s.Value, "a full DISM bar holds");
            s.Progress(10);
            Assert.Equal(12, s.Value, "a second bar in the same run doesn't go back");
            s.Start();
            Assert.True(s.Number == 2 && s.Value == 25, "the next part starts at its slice");
            s.Start();
            s.Start();
            s.Progress(100);
            Assert.Equal(99, s.Value, "never 100 while a part runs");
            s.Start();
            Assert.True(s.Number == 4 && s.Value == 99, "a recovery run past the count stays on the last part");
        }

        public static void PatchLevelParsers()
        {
            const string dism = "Deployment Image Servicing and Management tool\r\n\r\n" +
                "Package Identity : Package_for_KB5072653~31bf3856ad364e35~amd64~~19041.6570.1.2\r\nState : Installed\r\n\r\n" +
                "Package Identity : Package_for_RollupFix~31bf3856ad364e35~amd64~~19041.6575.1.11\r\nState : Installed\r\n";
            var ids = Parsers.PackageIdentities(dism);
            Assert.Equal(2, ids.Count, "identities");
            Assert.True(PatchNeeds.HasKb(ids, "5072653"), "prep package installed");
            Assert.True(!PatchNeeds.HasKb(ids, "507265"), "no prefix match");
            // Titles as support.microsoft.com serves them (2026-11-18).
            Assert.Equal(6456, Parsers.OsBuildFromKbPage("<title>October 14, 2025&#x2014;KB5066791 (OS Builds 19044.6456 and 19045.6456) | Microsoft Support</title>"), "pre-ESU title");
            Assert.Equal(7850, Parsers.OsBuildFromKbPage("<title>November 13, 2026&#x2014;KB5136493 (OS Builds 19045.7850 and 19044.7850) Out-of-band | Microsoft Support</title>"), "ESU-era title, 22H2 listed first");
            Assert.Equal(0, Parsers.OsBuildFromKbPage("<title>Microsoft Support</title><p>19045.1234</p>"), "only the title counts");
        }

        public static void EsuReasonsSayWhy()
        {
            Assert.True(EsuStatus.WhyNotActive(2, null, null, null).StartsWith("No Year 2 key is installed."), "no key");
            var refused = EsuStatus.WhyNotActive(2, "ABCDE", 5, new List<EndpointResult> { new EndpointResult { Host = "a", Ok = true } });
            Assert.True(refused.StartsWith("Its key …ABCDE is installed but not activated, its grace period is over.") && refused.Contains("the log has the error"), "reachable, not activated: " + refused);
            var blocked = EsuStatus.WhyNotActive(2, "ABCDE", 0, new List<EndpointResult>
            {
                new EndpointResult { Host = "activation-v2.sls.microsoft.com", Ok = false, Status = "certificate not trusted" },
                new EndpointResult { Host = "go.microsoft.com", Ok = true },
            });
            Assert.True(blocked.Contains("can't reach 1 Microsoft address: activation-v2.sls.microsoft.com (certificate not trusted)"), "names the unreachable address: " + blocked);
            Assert.Equal("activated", EsuStatus.LicenceWords(1), "licensed");
            Assert.Equal("in an unknown state", EsuStatus.LicenceWords(null), "unknown");
            Assert.True(EsuStatus.HttpsEndpoints.Length == 12 && EsuStatus.CrlEndpoint == "crl.microsoft.com", "Set-WindowsESU's 13 addresses");
        }

        public static void CleanupRulesKeepWhatMayBeInUse()
        {
            // The test device's client: TombStoneDuration 1440, MaxCacheDuration 43200 (Int32 minutes).
            var tomb = CleanupRules.CcmMinutes(1440);
            var max = CleanupRules.CcmMinutes(43200);
            Assert.True(tomb == TimeSpan.FromDays(1) && max == TimeSpan.FromDays(30), "durations are minutes");
            Assert.True(CleanupRules.CcmMinutes(0) == null && CleanupRules.CcmMinutes(null) == null && CleanupRules.CcmMinutes("x") == null, "unknown duration");
            var local = new DateTime(2026, 11, 25, 12, 0, 0);
            var utc = local.AddHours(-2);
            Assert.True(CleanupRules.CcmEligible(0, local.AddHours(-27), local, utc, tomb, max), "unreferenced past the tombstone");
            Assert.True(!CleanupRules.CcmEligible(0, local.AddHours(-12), local, utc, tomb, max), "unreferenced, used today");
            Assert.True(!CleanupRules.CcmEligible(0, utc.AddHours(-23), local, utc, tomb, max), "a day old only if the time is local: the shorter age counts");
            Assert.True(!CleanupRules.CcmEligible(1, local.AddDays(-10), local, utc, tomb, max), "referenced, under the maximum");
            Assert.True(CleanupRules.CcmEligible(1, local.AddDays(-31), local, utc, tomb, max), "referenced past the maximum");
            Assert.True(!CleanupRules.CcmEligible(null, local.AddDays(-60), local, utc, tomb, max), "no reference count");
            Assert.True(!CleanupRules.CcmEligible(0, null, local, utc, tomb, max), "no last use");
            Assert.True(!CleanupRules.CcmEligible(0, local.AddDays(-60), local, utc, null, max), "no tombstone duration");
            Assert.True(!CleanupRules.HandlersFor(true).Contains("Temporary Setup Files"), "rollback kept until confirmed");
            Assert.True(CleanupRules.HandlersFor(false).Contains("Temporary Setup Files"), "no rollback: reference profile");
            Assert.True(CleanupRules.RollbackHandlers.Contains("Previous Installations"), "confirming removes Windows.old");
            Assert.True(CleanupRules.HandlersFor(true).Length + 3 == CleanupRules.VolumeCacheHandlers.Length, "only the rollback handlers drop");
            foreach (var unsafeHandler in new[] { "Recycle Bin", "Windows ESD installation files", "DownloadsFolder", "User file versions", "Previous Installations" })
                Assert.True(!CleanupRules.VolumeCacheHandlers.Contains(unsafeHandler), unsafeHandler + " must not run");
        }

        // ---- Keys and ESU blob ----

        public static void KeysBasics()
        {
            Assert.True(Keys.IsWellFormed(" w269n-wfgwx-yvc9b-4j6c9-t83gx "), "case and spaces");
            Assert.True(!Keys.IsWellFormed("W269N-WFGWX-YVC9B-4J6C9"), "four blocks");
            Assert.Equal("*****", Keys.Mask("nope"), "mask of garbage");
            Assert.Equal(1, Keys.EsuYearFor(new DateTime(2026, 10, 13)), "year 1");
            Assert.Equal(2, Keys.EsuYearFor(new DateTime(2026, 11, 17)), "year 2");
            Assert.Equal(3, Keys.EsuYearFor(new DateTime(2027, 10, 13)), "year 3");
            Assert.Equal("1043add5-23b1-4afb-9a0f-64343c8f3f8d", Keys.EsuActivationId(2), "year 2 id");
            Assert.Throws<ArgumentOutOfRangeException>(() => Keys.EsuActivationId(4), "year 4");
        }

        private const string YearTwoKey = "BCDEF-GHIJK-LMNOP-QRSTV-WXYZ2";

        public static void EsuBlobRoundTrip()
        {
            var json = EsuBlob.Protect(new List<string> { HomeKey.ToLowerInvariant(), YearTwoKey });
            Assert.True(!json.Contains("ABCDE") && !json.Contains("abcde") && !json.Contains("BCDEF"), "MAKs not visible in esu.dat");
            var keys = EsuBlob.Unprotect(json);
            Assert.Equal(2, keys.Count, "both years");
            Assert.Equal(HomeKey, keys[0].Mak, "year 1 mak, normalised");
            Assert.Equal(1, keys[0].Year, "year 1 first");
            Assert.Equal(Keys.EsuActivationId(2), keys[1].ActivationId, "year 2 activation id");
            Assert.Equal("1,2", string.Join(",", EsuBlob.Years(json)), "years readable without the key");
            Assert.True(EsuBlob.Protect(new List<string> { HomeKey }) != EsuBlob.Protect(new List<string> { HomeKey }), "random IV");
        }

        public static void EsuBlobDetectsTampering()
        {
            var file = Json.Deserialize<EsuBlobFile>(EsuBlob.Protect(new List<string> { HomeKey, YearTwoKey }));
            file.Years = new List<int> { 2, 3 };
            Assert.Throws<CryptographicException>(() => EsuBlob.Unprotect(Json.Serialize(file)), "years swapped");
            Assert.Throws<ArgumentException>(() => EsuBlob.Protect(new List<string> { "not-a-key" }), "bad MAK");
            Assert.True(EsuBlob.Problem(new List<string> { "", YearTwoKey }).Contains("cumulative"), "year 2 without year 1");
            Assert.True(EsuBlob.Problem(new List<string>()) != null, "no key");
        }

        public static void EsuRefreshAddsYears()
        {
            var all = EsuRefresh.AddKeys(new List<string> { HomeKey }, new List<string> { YearTwoKey.ToLowerInvariant() }, out var problem);
            Assert.True(problem == null, "Year 2 after a stored Year 1");
            Assert.Equal(YearTwoKey, all[1], "added key normalised, after the stored one");
            EsuRefresh.AddKeys(new List<string> { HomeKey }, new List<string>(), out problem);
            Assert.True(problem.Contains("already cover Year 1"), "nothing to add");
            EsuRefresh.AddKeys(new List<string>(), new List<string> { "", YearTwoKey }, out problem);
            Assert.True(problem.Contains("cumulative"), "no Year 1 at all");
        }

        public static void LogLinesReadBothFormats()
        {
            var entries = LogLines.Parse(new[]
            {
                "2026-11-24 16:27:15 [STEP] Run Setup",
                "2026-11-24 17:53:43 [ERROR] Setup failed (0x80070522) — A required privilege isn't held",
                "System.IO.IOException: boom",
                "   at X.Y()",
                "",
                "2026-11-24 17:52:53, Error                 SP     CMountWIM::DoExecute: Failed to mount WIM file C:\\$WINDOWS.~BT\\Sources\\SafeOS\\winre.wim. Error 0x80070522[gle=0x00000522]",
                "2019-05-29 07:53:19, Error      [0x0808fe] MIG    Plugin {0b23}: TableTextServiceMig!ApplySuccess() remove HKLM Registries error",
                "[1492] ImageUnmarshallHandle: Reconstituting wim at C:\\x.wim.",
                "2019-05-28 17:44:03, Info                  SP     Committing WIM changes",
                "2026-11-24 16:27:15 [DEBUG] > setup.exe /Auto Upgrade",
            });
            Assert.Equal(7, entries.Count, "a stack continues the tool's line; Setup's untimed line is its own");
            Assert.Equal(LogLevel.Step, entries[0].Level, "step");
            Assert.True(entries[1].Level == LogLevel.Error && entries[1].Message.Contains("at X.Y()"), "stack joined to the error");
            Assert.True(entries[2].Source == "SP" && entries[2].Message.StartsWith("CMountWIM::DoExecute"), "Setup's component and message");
            Assert.True(entries[3].Source == "MIG" && entries[3].Level == LogLevel.Error, "component after a hex tag");
            Assert.True(entries[4].Level == LogLevel.Detail && entries[4].Time == entries[3].Time, "untimed Setup line takes the time before it");
            Assert.Equal(LogLevel.Detail, entries[6].Level, "debug is detail");
            Assert.Equal(6, entries[2].Line, "line numbers count blank lines");
            Assert.Equal("80070522,00000522", string.Join(",", LogLines.Codes(entries[2].Message).Select(c => c.ToString("X8"))), "codes in a line, once each");
        }

        public static void EsuRefreshSaysWhatTheIsoCarries()
        {
            var carried = new List<PackageEntry>
            {
                new PackageEntry { Role = PackageRoles.LatestLcu, Kb = "5068781", Ubr = 6575 },
                new PackageEntry { Role = PackageRoles.LatestDotNet, Kb = "5066129" },
            };
            Assert.Equal("KB5068781 (19045.6575) and .NET KB5066129", EsuRefresh.Describe(carried), "both, with the level");
            Assert.Equal("None on the ISO", EsuRefresh.Describe(new List<PackageEntry>()), "none");
            Assert.Equal("Up to date", EsuRefresh.Status(carried, "5068781", "5066129"), "same KBs");
            Assert.Equal("Up to date", EsuRefresh.Status(carried, null, null), "nothing in the Catalog is nothing newer");
            Assert.Equal("Newer from Microsoft: KB5072653", EsuRefresh.Status(carried, "5072653", "5066129"), "newer cumulative");
            Assert.Equal("Newer from Microsoft: KB5072653 and .NET KB5070000", EsuRefresh.Status(new List<PackageEntry>(), "5072653", "5070000"), "an ISO without them");
        }

        public static void EsuKeysEachYearItsOwn()
        {
            Assert.True(EsuBlob.Problem(new List<string> { HomeKey, HomeKey.ToLowerInvariant() }).Contains("same as Year 1"), "a repeated key is refused, whatever the case");
            Assert.True(EsuBlob.Problem(new List<string> { HomeKey, YearTwoKey }) == null, "two different keys are fine");
            // The case seen on a built ISO: Year 1 typed again in Year 2's place, the real Year 2 pushed to a Year 3.
            var shifted = new List<string> { HomeKey, HomeKey, YearTwoKey };
            Assert.True(EsuRefresh.KeysProblem(shifted, 2).Contains("same as Year 1"), "the shifted file needs fixing");
            Assert.True(EsuRefresh.KeysProblem(new List<string> { HomeKey, YearTwoKey, "QQQQQ-WWWWW-EEEEE-RRRRR-TTTTT" }, 2).Contains("hasn't started"), "a key for a year not yet started");
            Assert.True(EsuRefresh.KeysProblem(new List<string> { HomeKey, YearTwoKey }, 2) == null, "right keys");
            EsuRefresh.AddKeys(new List<string> { HomeKey }, new List<string> { HomeKey }, out var problem);
            Assert.True(problem.Contains("same as Year 1"), "adding Year 1 again as Year 2 is refused");
            var replace = CommandLine.Parse(new[] { "update-iso", "/ISO", "a.iso", "/Esu", "/ReplaceKeys" });
            Assert.True(replace.Error == null && replace.ReplaceKeys, "replace the keys");
            Assert.True(CommandLine.Parse(new[] { "update-iso", "/ISO", "a.iso", "/Updates", "/ReplaceKeys" }).Error.Contains("/ReplaceKeys"), "only with /Esu");
        }

        public static void EsuRefreshSwapsNewerUpdates()
        {
            var onMedia = new PackageIndex
            {
                Packages =
                {
                    new PackageEntry { Role = PackageRoles.BaseLcu, Kb = "5066791", File = "base.msu" },
                    new PackageEntry { Role = PackageRoles.LatestLcu, Kb = "5072653", File = "old-lcu.msu", Ubr = 6575 },
                    new PackageEntry { Role = PackageRoles.LatestDotNet, Kb = "5070000", File = "old-ndp.msu" },
                },
            };
            var found = new PackageIndex
            {
                Packages =
                {
                    new PackageEntry { Role = PackageRoles.LatestLcu, Kb = "5080000", File = "new-lcu.msu", Ubr = 6700 },
                    new PackageEntry { Role = PackageRoles.LatestDotNet, Kb = "5070000", File = "old-ndp.msu" },
                },
            };
            var swapped = EsuRefresh.Swap(onMedia, found, out var dropped);
            Assert.Equal("old-lcu.msu", dropped.Single().File, "only the cumulative update is newer");
            Assert.Equal("new-lcu.msu", swapped.Find(PackageRoles.LatestLcu).File, "newer cumulative update in");
            Assert.Equal("base.msu", swapped.Find(PackageRoles.BaseLcu).File, "the image's updates stay");
            Assert.Equal(3, swapped.Packages.Count, "same .NET update kept once");

            var older = new PackageIndex { Packages = { new PackageEntry { Role = PackageRoles.LatestLcu, Kb = "5060000", File = "older.msu", Ubr = 6400 } } };
            EsuRefresh.Swap(onMedia, older, out dropped);
            Assert.Equal(0, dropped.Count, "an older level never replaces the ISO's");

            var none = new PackageIndex { Packages = { onMedia.Packages[0] } };
            Assert.Equal(2, EsuRefresh.Swap(none, found, out dropped).Packages.Count(EsuRefresh.IsEsuUpdate), "ESU updates added to an ISO without them");
            Assert.Equal(0, dropped.Count, "nothing to drop");
        }

        public static void LogNamesAreFlat()
        {
            Assert.Equal("setupact.log", LogNames.Setup(null, "Panther", "setupact.log"), "C:'s Panther keeps the name");
            Assert.Equal("UnattendGC_setupact.log", LogNames.Setup(null, "Panther", @"UnattendGC\setupact.log"), "subfolder prefixed");
            Assert.Equal("Rollback_setupact.log", LogNames.Setup(null, "Rollback", "setupact.log"), "rollback prefixed");
            Assert.Equal("D_Rollback_setuperr.log", LogNames.Setup("D", "Rollback", "setuperr.log"), "temp drive first");
            Assert.Equal("setupact.log", LogNames.Flat(@"SetupFailure\setupact.log"), "kept Setup logs keep their flat name");
            Assert.Equal("WindowsUpgradeTool.log", LogNames.Flat("WindowsUpgradeTool.log"), "tool log as it is");
            Assert.Equal("Rollback_Panther_setupact.log", LogNames.Flat(@"Rollback\Panther\setupact.log"), "other folders joined");
        }

        // ---- Command line ----

        public static void CommandLineParsing()
        {
            Assert.Equal(Command.Help, CommandLine.Parse(new string[0]).Command, "no args");
            var up = CommandLine.Parse(new[] { "upgrade", "/ISO", @"\\srv\share\w.iso", "/ProKey", HomeKey, "-Yes", "/TempDrive", "d:" });
            Assert.True(up.Error == null, "valid: " + up.Error);
            Assert.Equal(Command.Upgrade, up.Command, "command");
            Assert.Equal(@"\\srv\share\w.iso", up.Iso, "UNC iso");
            Assert.Equal("D", up.TempDrive, "temp drive");
            Assert.True(up.Yes, "yes");
            Assert.Equal(Command.Check, CommandLine.Parse(new[] { "/ISO", "w.iso" }).Command, "switches only → check");

            Assert.True(CommandLine.Parse(new[] { "check" }).Error.Contains("/ISO"), "ISO required");
            Assert.True(CommandLine.Parse(new[] { "upgrade", "/ISO" }).Error.Contains("needs a value"), "missing value");
            Assert.True(CommandLine.Parse(new[] { "upgrade", "/ISO", "a", "/TempDrive", "DD" }).Error != null, "bad drive");
            Assert.True(CommandLine.Parse(new[] { "bogus" }).Error.Contains("Unknown command"), "unknown command");
            Assert.True(CommandLine.Parse(new[] { "patch-iso", "/ISO", "a" }).Error.Contains("/Out"), "patch needs /Out");
            var refresh = CommandLine.Parse(new[] { "update-iso", "/ISO", "a.iso", "/Esu", "/EsuYear", "2", "/Updates" });
            Assert.True(refresh.Error == null && refresh.Command == Command.UpdateIso && refresh.Esu && refresh.Updates && refresh.EsuYear == 2, "update-iso with keys and updates");
            Assert.True(CommandLine.Parse(new[] { "update-iso", "/ISO", "a.iso" }).Error.Contains("/Esu, /Updates"), "update-iso needs something to do");
            Assert.True(CommandLine.Parse(new[] { "update-iso", "/Esu" }).Error.Contains("/ISO"), "update-iso needs /ISO");
            Assert.True(CommandLine.Parse(new[] { "update-iso", "/ISO", "a.iso", "/Esu", "/NoDotNet" }).Error.Contains("/Updates"), "update options need /Updates");
            Assert.True(CommandLine.Parse(new[] { "update-iso", "/ISO", "a.iso", "/Updates", "/NoCatalog" }).Error.Contains("/MsuFolder"), "no Catalog needs a folder");
            Assert.True(CommandLine.Parse(new[] { "patch-iso", "/ISO", "a", "/Out", "o", "/Updates" }).Error.Contains("update-iso"), "/Updates is update-iso's");
            var repair = CommandLine.Parse(new[] { "repair", "/TempDrive", "D", "/NoRestart" });
            Assert.True(repair.Error == null && repair.Command == Command.Repair && repair.TempDrive == "D", "repair on its own");
            Assert.True(CommandLine.Parse(new[] { "upgrade", "/ISO", "a.iso", "/SkipRepair" }).SkipRepair, "upgrade without the repair");
            Assert.True(CommandLine.Parse(new[] { "check", "/ISO", "a.iso", "/SkipRepair" }).Error.Contains("upgrade"), "/SkipRepair is upgrade's");
            var esu = CommandLine.Parse(new[] { "esu", "/EsuYear", "2", "/NoDotNet", "/Yes" });
            Assert.True(esu.Error == null && esu.Command == Command.Esu && esu.EsuYear == 2 && esu.NoDotNet, "esu needs no ISO and takes /EsuYear");
            Assert.True(CommandLine.Parse(new[] { "esu", "/ISO", "kit.iso" }).Error == null, "esu from a build");
            Assert.True(CommandLine.Parse(new[] { "patch-iso", "/ISO", "a", "/Out", "o", "/NoCatalog" }).Error.Contains("/MsuFolder"), "offline needs folder");
            Assert.True(CommandLine.Parse(new[] { "patch-iso", "/ISO", "a", "/Out", "o", "/EsuYear", "2" }).Error.Contains("/Esu"), "year needs /Esu");
            var patch = CommandLine.Parse(new[] { "patch-iso", "/ISO", "a", "/Out", "o", "/Esu", "/EsuYear", "3", "/ResultShare", @"\\srv\results" });
            Assert.True(patch.Error == null && patch.Esu && patch.EsuYear == 3, "patch options");

            Assert.Equal(Command.Confirm, CommandLine.Parse(new[] { "confirm", "/Yes" }).Command, "confirm");
            var goBack = CommandLine.Parse(new[] { "go-back", "/Yes" });
            Assert.True(goBack.Error == null && goBack.Command == Command.GoBack && goBack.Yes, "go-back is its own command, distinct from Setup's rollback hook");
            var enterpriseOnly = CommandLine.Parse(new[] { "patch-iso", "/ISO", "a", "/Out", "o", "/Editions", "enterprise" });
            Assert.Equal("Enterprise", string.Join(",", enterpriseOnly.Editions), "editions");
            Assert.True(CommandLine.Parse(new[] { "patch-iso", "/ISO", "a", "/Out", "o", "/Editions", "home" }).Error.Contains("/Editions"), "bad edition");
            Assert.Equal(RestartPolicy.AnyTime, CommandLine.Parse(new[] { "patch-iso", "/ISO", "a", "/Out", "o", "/Restarts", "anytime" }).Restarts, "restarts");
            Assert.True(CommandLine.Parse(new[] { "patch-iso", "/ISO", "a", "/Out", "o", "/Restarts", "later" }).Error.Contains("/Restarts"), "bad policy");
            var silent = CommandLine.Parse(new[] { "upgrade", "/ISO", "w.iso", "/Silent", "/Yes" });
            Assert.True(silent.Error == null && silent.Silent, "silent");
            Assert.True(CommandLine.Validate(new Options { Command = Command.PatchIso, Iso = "a" }).Contains("/Out"), "window shares the rules");
            Assert.True(CommandLine.Validate(new Options { Command = Command.Cleanup }) == null, "cleanup needs nothing");
        }

        // ---- Post-upgrade planner ----

        private static readonly DateTime Staged = new DateTime(2026, 11, 17, 10, 0, 0, DateTimeKind.Utc);

        private static FinishInputs Inputs(Lane lane = Lane.Iso, int build = 19045, int ubr = 7000, DateTime? boot = null) => new FinishInputs
        {
            Lane = lane, Build = build, Ubr = ubr, StagedUtc = Staged, LastBootUtc = boot ?? Staged.AddHours(1),
            EsuRequested = true, EsuPrepInstalled = true, HasBaseLcuPackage = true, HasEsuPrepPackage = true,
        };

        public static void PlannerFastLaneWaitsForRestartNotAttempts()
        {
            var waiting = FinishPlanner.Next(Inputs(Lane.Fast, 19044, 2006, boot: Staged.AddDays(-1)));
            Assert.Equal(FinishAction.WaitForRestart, waiting.Action, "no restart since staging");
            Assert.Equal(FinishAction.Fail, FinishPlanner.Next(Inputs(Lane.Fast, 19044, 2006, boot: Staged.AddMinutes(5))).Action,
                "restarted and still 21H2: the enablement package didn't apply");
        }

        public static void PlannerWaitsAfterRequestedRestart()
        {
            var i = Inputs(ubr: 2006);
            i.BaseLcuDone = true;
            i.RestartRequestedUtc = Staged.AddHours(2);
            Assert.Equal(FinishAction.WaitForRestart, FinishPlanner.Next(i).Action, "KB5072653 must not install before KB5066791's restart");
            i.LastBootUtc = Staged.AddHours(3);
            var after = FinishPlanner.Next(i);
            Assert.Equal(FinishAction.Activate, after.Action, "restarted but still low: activate Windows, block ESU");
            Assert.True(after.EsuBlockedReason.Contains("still"), "reason: " + after.EsuBlockedReason);
        }

        public static void PlannerOrder()
        {
            // Microsoft's ESU order: KB5066791, KB5072653 and a restart, activation, then the ESU-era cumulative update.
            var i = Inputs(ubr: 2006);
            i.EsuPrepInstalled = false;
            i.HasLatestLcuPackage = true;
            i.LatestLcuUbr = 7850;
            Assert.Equal(FinishAction.InstallBaseLcu, FinishPlanner.Next(i).Action, "KB5066791 first: the newer ones are ESU updates");
            i.BaseLcuDone = true;
            i.Ubr = 6456;
            Assert.Equal(FinishAction.InstallEsuPrep, FinishPlanner.Next(i).Action, "then the prep package");
            i.EsuPrepDone = true;
            Assert.Equal(FinishAction.Activate, FinishPlanner.Next(i).Action, "then activation, before the newest LCU");
            i.WindowsActivated = true;
            i.EsuActivated = true;
            Assert.Equal(FinishAction.InstallLatestLcu, FinishPlanner.Next(i).Action, "then the newest LCU, with the licence in place");
            i.LatestLcuDone = true;
            Assert.Equal(FinishAction.InstallLatestLcu, FinishPlanner.Next(i).Action, "DISM said yes but the build didn't move: once more");
            i.LatestLcuRetried = true;
            var end = FinishPlanner.Next(i);
            Assert.True(end.Action == FinishAction.Complete && end.Pending == null && end.Shortfall != null, "done, short of the newest: Partial");
            i.Ubr = 7850;
            end = FinishPlanner.Next(i);
            Assert.True(end.Action == FinishAction.Complete && end.Pending == null && end.Shortfall == null, "done");

            var noEsuYet = Inputs(ubr: 6456);
            noEsuYet.HasLatestLcuPackage = true;
            noEsuYet.WindowsActivated = true;
            noEsuYet.ActivationAttempted = true;
            Assert.Equal(FinishAction.Complete, FinishPlanner.Next(noEsuYet).Action, "no ESU licence yet: the newest LCU waits");
            Assert.True(FinishPlanner.Next(noEsuYet).Pending != null, "and it retries hourly");
            noEsuYet.HasLatestDotNetPackage = true;
            Assert.Equal(FinishAction.Complete, FinishPlanner.Next(noEsuYet).Action, "the newest .NET waits for ESU too");
            noEsuYet.EsuActivated = true;
            Assert.Equal(FinishAction.InstallLatestLcu, FinishPlanner.Next(noEsuYet).Action, "ESU activated: the newest LCU first");
            noEsuYet.LatestLcuDone = true;
            noEsuYet.Ubr = 7850;
            noEsuYet.LatestLcuUbr = 7850;
            Assert.Equal(FinishAction.InstallLatestDotNet, FinishPlanner.Next(noEsuYet).Action, "then the newest .NET");
            noEsuYet.LatestDotNetFailed = true;
            Assert.True(FinishPlanner.Next(noEsuYet).Pending.Contains(".NET"), "a failed .NET update is retried hourly");

            var withoutEsu = Inputs(ubr: 6456);
            withoutEsu.EsuRequested = false;
            withoutEsu.HasLatestLcuPackage = true;
            withoutEsu.HasLatestDotNetPackage = true;
            withoutEsu.WindowsActivated = true;
            withoutEsu.ActivationAttempted = true;
            var stops = FinishPlanner.Next(withoutEsu);
            Assert.True(stops.Action == FinishAction.Complete && stops.Pending == null, "no ESU: Windows 10 stops at KB5066791, no ESU updates");
        }

        public static void PlannerFailedPrerequisitesDontBlockActivation()
        {
            var i = Inputs(ubr: 2006);
            i.BaseLcuFailed = true;
            var d = FinishPlanner.Next(i);
            Assert.Equal(FinishAction.Activate, d.Action, "KB5066791 failed: Windows still gets activated");
            Assert.True(d.EsuBlockedReason.Contains("didn't install"), "ESU waits, saying why: " + d.EsuBlockedReason);
            var prep = Inputs(ubr: 6456);
            prep.EsuPrepInstalled = false;
            prep.EsuPrepFailed = true;
            Assert.Equal(FinishAction.Activate, FinishPlanner.Next(prep).Action, "KB5072653 failed: same");
            prep.WindowsActivated = true;
            prep.ActivationAttempted = true;
            var after = FinishPlanner.Next(prep);
            Assert.True(after.Action == FinishAction.Complete && after.Pending.Contains("KB5072653"), "pending, retried hourly, then Partial");

            var noEsu = Inputs(ubr: 2006);
            noEsu.EsuRequested = false;
            noEsu.BaseLcuFailed = true;
            noEsu.WindowsActivated = true;
            noEsu.ActivationAttempted = true;
            var baseFailed = FinishPlanner.Next(noEsu);
            Assert.True(baseFailed.Action == FinishAction.Complete && baseFailed.Pending != null, "without ESU a failed KB5066791 is still retried, not Success");

            var latest = Inputs(ubr: 6456);
            latest.EsuActivated = true;
            latest.WindowsActivated = true;
            latest.HasLatestLcuPackage = true;
            latest.LatestLcuUbr = 7850;
            latest.LatestLcuFailed = true;
            var latestFailed = FinishPlanner.Next(latest);
            Assert.True(latestFailed.Action == FinishAction.Complete && latestFailed.Pending != null, "a failed newest LCU waits for the next run, no retry in the same one");
        }

        public static void PlannerWithoutPackages()
        {
            var i = Inputs(ubr: 2006);
            i.HasBaseLcuPackage = false;
            var d = FinishPlanner.Next(i);
            Assert.Equal(FinishAction.Activate, d.Action, "Windows activation still runs");
            Assert.True(d.EsuBlockedReason.Contains("WSUS"), "ESU waits for updates");
            i.EsuRequested = false;
            Assert.True(FinishPlanner.Next(i).EsuBlockedReason == null, "no ESU requested, nothing blocked");
        }

        public static void PlannerIsoLaneWrongBuildFails()
        {
            Assert.Equal(FinishAction.Fail, FinishPlanner.Next(Inputs(Lane.Iso, 18363, 2006)).Action, "restarted and still 1909: Setup rolled back");
            Assert.Equal(FinishAction.WaitForRestart, FinishPlanner.Next(Inputs(Lane.Iso, 18363, 2006, boot: Staged.AddDays(-1))).Action,
                "'Run finish now' before the restart must not end a staged upgrade");
        }

        public static void PlannerWaitsForSetupBeforeAnything()
        {
            var staged = Inputs(Lane.Iso, 19044, 2006, boot: Staged.AddDays(-1));
            staged.SetupCompleted = false;
            Assert.Equal(FinishAction.WaitForRestart, FinishPlanner.Next(staged).Action, "staged, not restarted: may restart per policy");
            var finishing = Inputs(Lane.Iso, 19045, 2006);
            finishing.SetupCompleted = false;
            finishing.SetupIdle = false;
            Assert.Equal(FinishAction.WaitForSetup, FinishPlanner.Next(finishing).Action, "new Windows while Setup still runs: hands off");
            finishing.SetupIdle = true;
            Assert.Equal(FinishAction.InstallBaseLcu, FinishPlanner.Next(finishing).Action, "setupcomplete.cmd never ran but Setup is done: carry on");
            finishing.EditionMatches = false;
            Assert.Equal(FinishAction.Fail, FinishPlanner.Next(finishing).Action, "Home to Pro rolled back: same build, old edition");
            var rolledBack = Inputs(Lane.Iso, 19044, 2006);
            rolledBack.SetupCompleted = false;
            Assert.Equal(FinishAction.Fail, FinishPlanner.Next(rolledBack).Action, "restarted, old build: Setup rolled back");
        }

        public static void RestartPolicyRespectsSignedInUsers()
        {
            Assert.True(RestartPolicy.OperatorRun(isSystem: false, desktop: true), "technician's own /Yes restarts as asked");
            Assert.True(!RestartPolicy.OperatorRun(isSystem: true, desktop: true), "SYSTEM deployment follows the policy");
            Assert.True(!RestartPolicy.OperatorRun(isSystem: false, desktop: false), "no desktop follows the policy");
            Assert.True(!RestartPolicy.AllowsNow(null, someoneSignedIn: true), "default waits for sign-out");
            Assert.True(RestartPolicy.AllowsNow(null, someoneSignedIn: false), "default restarts an idle device");
            Assert.True(RestartPolicy.AllowsNow(RestartPolicy.AnyTime, someoneSignedIn: true), "any time");
            Assert.True(!RestartPolicy.AllowsNow(RestartPolicy.Never, someoneSignedIn: false), "never");
        }

        public static void TimestampsRoundTrip()
        {
            var text = FinishPlanner.FormatUtc(Staged);
            Assert.Equal("2026-11-17T10:00:00Z", text, "format");
            Assert.Equal(Staged, FinishPlanner.ParseUtc(text).Value, "parse");
            Assert.Equal(DateTimeKind.Utc, FinishPlanner.ParseUtc(text).Value.Kind, "kind");
        }

        // ---- Upgrade lock, timeline, security checks ----

        public static void UpgradeLockBlocksUntilRemoved()
        {
            var locked = new UpgradeLock { LockedUtc = "2026-11-16T11:46:05Z", Outcome = "RolledBack", Detail = "Setup rolled back." };
            var report = Evaluate(Device(), Media(), new PreflightOptions { Lock = locked });
            Assert.True(Has(report, "lock", Severity.Stop), "a lock stops check and upgrade");
            Assert.Equal(CheckFix.RemoveLock, CheckFixes.For(report.Checks.Single(c => c.Id == "lock")), "the fix removes it");
            Assert.True(!Has(Evaluate(Device(), Media()), "lock", Severity.Stop), "no lock, no stop");
            Assert.True(UpgradeLock.Locks("Failed") && UpgradeLock.Locks("RolledBack") && UpgradeLock.Locks("WentBack"), "failures lock");
            Assert.True(!UpgradeLock.Locks("Success") && !UpgradeLock.Locks("Partial"), "an upgraded device doesn't lock");
        }

        public static void TimelineSurvivesStateRoundTrip()
        {
            var state = new FinishState();
            state.Note(TimelineEntry.Done, "Readiness checks passed");
            state.Note(TimelineEntry.Failed, "A driver failed on first boot");
            var back = Json.Deserialize<FinishState>(Json.Serialize(state));
            Assert.Equal(2, back.Timeline.Count, "entries");
            Assert.Equal(TimelineEntry.Failed, back.Timeline[1].Kind, "kind");
            Assert.True(FinishPlanner.ParseUtc(back.Timeline[0].Utc).HasValue, "timestamp");
            var old = Json.Deserialize<FinishState>("{\"Lane\":\"Iso\"}");
            old.Note(TimelineEntry.Info, "state.json from before the timeline");
            Assert.Equal(1, old.Timeline.Count, "an older state.json gains a timeline");
        }

        public static void ThirdPartySecurityWarns()
        {
            var d = Device();
            d.ThirdPartyAntivirus = SecurityProducts.ThirdPartyAntivirus(new[] { "Windows Defender", "Microsoft Defender Antivirus", "Contoso AV", "Contoso AV" });
            d.ThirdPartyEncryption = SecurityProducts.EncryptionProduct(new[] { "Spooler", "SGBOOTDRV" });
            Assert.Equal(1, d.ThirdPartyAntivirus.Count, "Defender isn't third-party");
            Assert.Equal("Sophos SafeGuard", d.ThirdPartyEncryption, "service names match case-insensitively");
            Assert.True(SecurityProducts.EncryptionProduct(new[] { "Spooler" }) == null, "no product");
            var report = Evaluate(d, Media());
            Assert.True(Has(report, "antivirus", Severity.Warn), "antivirus warns");
            Assert.True(Has(report, "encryption", Severity.Warn), "encryption warns");
            Assert.Equal(CheckFix.ChooseDrivers, CheckFixes.For(report.Checks.Single(c => c.Id == "encryption")), "fix picks the driver folder");
            Assert.True(Has(Evaluate(d, Media(), new PreflightOptions { ReflectDrivers = @"D:\Drivers" }), "encryption", Severity.Pass), "driver given");
            var args = SetupCommand.Upgrade(new SetupParameters { ImageIndex = 1, ProductKey = Keys.ProGvlk, WorkDir = WorkDir, ReflectDrivers = @"D:\Enc Drivers" });
            Assert.True(args.EndsWith(" /ReflectDrivers \"D:\\Enc Drivers\""), "reflect drivers: " + args);
        }

        public static void SecondRunAndUnsafeOptionsStop()
        {
            Assert.True(Has(Evaluate(Device(), Media(), new PreflightOptions { InProgress = "Started 2026-11-18 (Iso lane)." }), "inprogress", Severity.Stop),
                "an unfinished upgrade stops a second one");
            Assert.True(Has(Evaluate(Device(), Media(), new PreflightOptions { TempDrive = "E", TempDriveFreeBytes = 100L * Thresholds.GiB, TempDriveType = DriveType.Removable }),
                "tempdrive", Severity.Stop), "Setup's files can't live on a removable drive");
            var network = Evaluate(Device(), Media(), new PreflightOptions { TempDrive = "Z", TempDriveFreeBytes = 100L * Thresholds.GiB, TempDriveType = DriveType.Network })
                .Checks.Single(c => c.Id == "tempdrive");
            Assert.True(network.Severity == Severity.Stop && network.Detail.Contains("network drive"), "a network drive isn't local: " + network.Detail);
            var unseen = Evaluate(Device(), Media(), new PreflightOptions { TempDrive = "Z", TempDriveType = DriveType.NoRootDirectory })
                .Checks.Single(c => c.Id == "tempdrive");
            Assert.True(unseen.Severity == Severity.Stop && unseen.Detail.Contains("can see"), "a letter this run can't see: " + unseen.Detail);
            var x86 = Device(build: 19045, ubr: 6456);
            x86.Architecture = "x86";
            Assert.True(Has(Evaluate(x86, Media()), "arch", Severity.Stop), "x64 media on an x86 device, whatever the lane");
            Assert.True(!Has(Evaluate(Device(build: 19045, ubr: 6456), Media()), "arch", Severity.Stop), "matching architecture");
        }

        public static void SetupPathsAndScanOptions()
        {
            var upgrade = SetupCommand.Upgrade(new SetupParameters { ImageIndex = 1, ProductKey = Keys.ProGvlk, WorkDir = WorkDir, ReflectDrivers = @"D:\Enc Drivers\" });
            Assert.True(upgrade.EndsWith(" /ReflectDrivers \"D:\\Enc Drivers\""), "no backslash escaping the closing quote: " + upgrade);
            var scan = SetupCommand.ScanOnly(new SetupParameters { ImageIndex = 1, ProductKey = Keys.ProGvlk, WorkDir = WorkDir, IgnoreWarnings = true, TempDrive = "d" });
            Assert.True(scan.Contains("/Compat ScanOnly /NoReboot") && scan.Contains("/Compat IgnoreWarning") && scan.EndsWith(" /TempDrive D"), "scan like the upgrade: " + scan);
        }

        // ---- Results, sticks and shares ----

        public static void StatusWordsAndGroups()
        {
            Assert.Equal("Upgraded", StatusText.Label("Success"), "success");
            Assert.Equal("Can't upgrade yet", StatusText.Label("Blocked"), "blocked");
            Assert.Equal("Unknown", StatusText.Label("Garbage"), "anything else");
            foreach (var attention in new[] { "Failed", "RolledBack", "WentBack", "Partial", "Blocked", "Unknown" })
                Assert.Equal(StatusGroup.Attention, StatusText.Group(attention), attention);
            Assert.Equal(StatusGroup.Other, StatusText.Group("InProgress"), "in progress waits");
            Assert.Equal("Enablement package", StatusText.Method("Fast"), "fast lane");
            var status = FleetResults.Of("PC1", new UpgradeResult { Outcome = "Success", Lane = "Iso", FinishedUtc = "2026-11-10T10:00:00Z" }, null);
            Assert.Equal("Windows Setup", status.Method, "method from the result's lane");
        }

        public static void CheckKeepsTheLastScan()
        {
            var scan = ReadinessResult.From("PC1", "scan", Evaluate(Device(), Media()), Device(), "Passed: no issues");
            Assert.True(scan.ScanUtc != null, "a scan is timed");
            var check = ReadinessResult.From("PC1", "check", Evaluate(Device(), Media()), Device(), null);
            check.KeepScan(Json.Deserialize<ReadinessResult>(Json.Serialize(scan)));
            Assert.Equal("Passed: no issues", check.ScanResult, "scan carried");
            Assert.Equal(scan.ScanUtc, check.ScanUtc, "its time too");
            var rescan = ReadinessResult.From("PC1", "scan", Evaluate(Device(), Media()), Device(), "Failed: blocked");
            rescan.KeepScan(scan);
            Assert.Equal("Failed: blocked", rescan.ScanResult, "a new scan wins");
            var win11Check = ReadinessResult.From("PC1", "check", Evaluate(Device(), Media()), Device(), null, Target.Win11);
            win11Check.KeepScan(scan);
            Assert.True(win11Check.ScanResult == null && win11Check.ScanUtc == null, "a scan for the other target isn't carried");
        }

        public static void StickAndShareRules()
        {
            long iso = 5_400_000_000;
            Assert.True(DeploymentRules.UpgradeStickProblem("FAT32", 30L * Thresholds.GiB, iso, iso + 1000).Contains("exFAT"), "FAT32 can't hold the ISO");
            Assert.True(DeploymentRules.UpgradeStickProblem("exFAT", 30L * Thresholds.GiB, iso, iso + 1000) == null, "exFAT is fine");
            Assert.True(DeploymentRules.UpgradeStickProblem("NTFS", 2L * Thresholds.GiB, iso, iso).StartsWith("Needs"), "too small");
            Assert.True(DeploymentRules.BootStickProblem("USB", false, 16L * Thresholds.GiB) == null, "USB stick");
            Assert.True(DeploymentRules.BootStickProblem("USB", false, 16L * Thresholds.GiB, false, 5L * Thresholds.GiB, new[] { "F" }) != null, "never a disk with other volumes");
            Assert.True(DeploymentRules.BootStickProblem("USB", false, 16L * Thresholds.GiB, false, 5L * Thresholds.GiB, new[] { "" }) == null, "an empty list from the probe");
            Assert.True(DeploymentRules.OnlyOurs(new[] { "WindowsUpgradeTool.exe", "Results", "w10.iso", "w10.iso.manifest.json", "w10.iso.esu.dat" }), "a folder shared before");
            Assert.True(DeploymentRules.OnlyOurs(new string[0]), "an empty folder");
            Assert.Equal("\"a\\b\"", SetupCommand.Argument(@"a\b"), "a backslash stays single");
            Assert.Equal("\"a b\\\"c\"", SetupCommand.Argument("a b\"c"), "a quote is escaped");
            Assert.Equal("\"x\\\\\"", SetupCommand.Argument(@"x\"), "a trailing backslash is doubled before the closing quote");
            Assert.Equal("\"p\\\\\\\"q\"", SetupCommand.Argument("p\\\"q"), "backslashes before a quote are doubled, plus one");
            Assert.True(!DeploymentRules.OnlyOurs(new[] { "Results", "Projects" }), "a Results folder among other things");
            Assert.True(!DeploymentRules.OnlyOurs(new[] { "WindowsUpgradeTool.exe", "patch-iso.log", "updates" }), "a build folder");
            Assert.True(DeploymentRules.BootStickProblem("USB", true, 16L * Thresholds.GiB) != null, "never the Windows disk");
            Assert.True(DeploymentRules.BootStickProblem("NVMe", false, 512L * Thresholds.GiB) != null, "never an internal disk");
            Assert.True(DeploymentRules.BootStickProblem("USB", false, 4L * Thresholds.GiB) != null, "too small to boot Windows from");
            Assert.True(DeploymentRules.BootStickProblem("USB", false, 8_000_000_000L, false, 5L * Thresholds.GiB) == null, "a stick sold as 8 GB");
            Assert.True(DeploymentRules.BootStickProblem("USB", false, 16L * Thresholds.GiB, true, 5L * Thresholds.GiB) != null, "never the stick the ISO is on");
            Assert.True(DeploymentRules.BootStickProblem("USB", false, 8_000_000_000L, false, 7L * Thresholds.GiB) != null, "an ISO the stick can't hold");
            Assert.True(DeploymentRules.ShareFolderProblem(@"C:\WindowsUpgradeTool", true) == null, "the default folder");
            Assert.True(DeploymentRules.ShareFolderProblem(@"D:\", true) != null, "never a drive root");
            Assert.True(DeploymentRules.ShareFolderProblem(@"C:\Users\Public\Kit", true) != null, "never under Users");
            Assert.True(DeploymentRules.ShareFolderProblem(@"c:\windows\temp\kit", true) != null, "never under Windows, any case");
            Assert.True(DeploymentRules.ShareFolderProblem(@"C:\Kit\..\Windows", true) != null, "no way round it with ..");
            Assert.True(DeploymentRules.ShareFolderProblem(@"\\server\share", true) != null, "on this computer");
            Assert.True(DeploymentRules.ShareFolderProblem(@"E:\Data", false) != null, "a folder holding other files");
            Assert.True(DeploymentRules.ShareNameProblem("WindowsUpgradeTool$") == null, "hidden share");
            Assert.True(DeploymentRules.ShareNameProblem("a/b") != null, "slash");
            Assert.True(DeploymentRules.ShareNameProblem(" ") != null, "empty");
        }

        public static void CatalogDynamicUpdates()
        {
            var entries = CatalogParser.ParseSearch(Fixture("catalog-search-du.html"));
            Assert.True(entries.Any(e => !string.IsNullOrEmpty(e.Products)), "products column read");
            Assert.Equal("5067017", UpdatePicker.LatestDynamicUpdate(entries, "x64", safeOs: true).Kb, "newest Safe OS DU (2025-10)");
            Assert.Equal("5062682", UpdatePicker.LatestDynamicUpdate(entries, "x64", safeOs: false).Kb, "newest Setup DU (2025-07)");
            Assert.True(UpdatePicker.LatestDynamicUpdate(entries, "arm64", safeOs: false) == null, "no other architecture");
        }

        /// <summary>A Catalog row whose title ends with its KB; LastUpdated as yyyy-MM-dd.</summary>
        private static CatalogEntry Row(string title, string kb, string updated, string products = "") => new CatalogEntry
        {
            Title = $"{title} (KB{kb})",
            Kb = kb,
            LastUpdated = DateTime.ParseExact(updated, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            Products = products,
        };

        public static void CatalogSameMonthGoesToTheHigherKb()
        {
            // Patch Tuesday's update re-published after the out-of-band one: its LastUpdated is later, but the out-of-band one is newer.
            const string lcu = "2025-10 Cumulative Update for Windows 10 Version 22H2 for x64-based Systems";
            Assert.Equal("5070773", UpdatePicker.LatestLcu(new[] { Row(lcu, "5066791", "2025-11-04"), Row(lcu, "5070773", "2025-10-20") }, "x64").Kb, "LCU");
            const string du = "2025-10 Dynamic Update for Windows 10 Version 22H2 for x64-based Systems";
            var dus = new[]
            {
                Row(du, "5067017", "2025-11-04", "Windows Safe OS Dynamic Update"), Row(du, "5070500", "2025-10-21", "Windows Safe OS Dynamic Update"),
                Row(du, "5067018", "2025-11-04", "Windows 10 GDR-DU"), Row(du, "5070501", "2025-10-21", "Windows 10 GDR-DU"),
            };
            Assert.Equal("5070500", UpdatePicker.LatestDynamicUpdate(dus, "x64", safeOs: true).Kb, "Safe OS DU");
            Assert.Equal("5070501", UpdatePicker.LatestDynamicUpdate(dus, "x64", safeOs: false).Kb, "Setup DU");
            const string dotNet = "2025-10 Cumulative Update for .NET Framework 3.5, 4.8 and 4.8.1 for Windows 10 Version 22H2 for x64";
            Assert.Equal("5070600", UpdatePicker.LatestDotNet(new[] { Row(dotNet, "5066131", "2025-11-04"), Row(dotNet, "5070600", "2025-10-22") }, "x64").Kb, ".NET");
            // Compared as numbers: as text, "5999999" would beat "10000001".
            Assert.Equal("10000001", UpdatePicker.LatestLcu(new[] { Row(lcu, "5999999", "2025-11-04"), Row(lcu, "10000001", "2025-10-20") }, "x64").Kb, "an eight-digit KB");
            // A month still outranks the KB.
            const string september = "2025-09 Cumulative Update for Windows 10 Version 22H2 for x64-based Systems";
            Assert.Equal("5066791", UpdatePicker.LatestLcu(new[] { Row(lcu, "5066791", "2025-10-14"), Row(september, "5070000", "2025-11-04") }, "x64").Kb, "the newer month");
        }

        public static void CatalogWin11SameMonthGoesToTheHigherKb()
        {
            // The older title form names no build, so the LCU picker's UBR ties at 0 there.
            const string lcu = "2025-10 Cumulative Update for Windows 11 Version 24H2 for x64-based Systems";
            Assert.Equal("5070773", Win11UpdatePicker.LatestLcu(new[] { Row(lcu, "5066835", "2025-11-04"), Row(lcu, "5070773", "2025-10-20") }, "x64", "24H2").Kb, "LCU");
            const string safeOs = "2026-11 Safe OS Dynamic Update for Windows 11, version 26H2 for x64-based Systems";
            const string setup = "2026-11 Setup Dynamic Update for Windows 11, version 26H2 for x64-based Systems";
            var dus = new[] { Row(safeOs, "5132060", "2026-12-01"), Row(safeOs, "5134500", "2026-11-20"), Row(setup, "5132059", "2026-12-01"), Row(setup, "5134501", "2026-11-20") };
            Assert.Equal("5134500", Win11UpdatePicker.LatestDynamicUpdate(dus, "x64", safeOs: true).Kb, "Safe OS DU");
            Assert.Equal("5134501", Win11UpdatePicker.LatestDynamicUpdate(dus, "x64", safeOs: false).Kb, "Setup DU");
            const string dotNet = "2026-11 Cumulative Update for .NET Framework 3.5 and 4.8.1 for Windows 11, version 26H2 for x64";
            Assert.Equal("5134600", Win11UpdatePicker.LatestDotNet(new[] { Row(dotNet, "5127694", "2026-12-01"), Row(dotNet, "5134600", "2026-11-21") }, "x64").Kb, ".NET");
        }

        // ---- Contracts and task XML ----

        public static void ManifestRoundTrip()
        {
            var manifest = new MediaManifest { IsoFile = "a.iso", Sha256 = "ab", ImageUbr = 7000, UpdatesApplied = { "KB5066791", "KB5072653" }, EsuKeyIncluded = true };
            var back = Json.Deserialize<MediaManifest>(Json.Serialize(manifest));
            Assert.Equal("a.iso", back.IsoFile, "iso");
            Assert.Equal(2, back.UpdatesApplied.Count, "updates");
            Assert.True(back.EsuKeyIncluded, "esu flag");
        }

        // ---- Windows 11 target: routing, preflight, hardware ----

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

        public static void SelectImageWin11NeedsThe26H2Build()
        {
            var images = Win11Media().Images;
            Assert.Equal(2, Routing.SelectImage(images, "Professional", "x64", "en-US", Target.Win11).Image.Index, "26H2 Pro");
            foreach (var image in images) image.Build = 26100;
            Assert.True(Routing.SelectImage(images, "Professional", "x64", "en-US", Target.Win11).Problem.Contains("26300"), "24H2 media isn't 26H2");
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
            Assert.True(r.Checks.Single(c => c.Id == "edition").Title.EndsWith("26H2"), "edition line names 26H2");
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

        // ---- Windows 11 Catalog and media (real responses captured from catalog.update.microsoft.com, 2026-11-18) ----

        public static void CatalogWin11LcuDotNet()
        {
            var rows = CatalogParser.ParseSearch(Fixture("catalog-search-win11-lcu.html"));
            Assert.Equal(18, rows.Count, "rows");
            var lcu = Win11UpdatePicker.LatestLcu(rows, "x64");
            Assert.Equal("5132061", lcu.Kb, "November LCU");
            Assert.Equal(9974, Win11UpdatePicker.Ubr(lcu, "x64"), "UBR from the title's (26300.9974)");
            var withoutNovember = rows.Where(r => r.Kb != "5132061").ToList();
            Assert.Equal("5134133", Win11UpdatePicker.LatestLcu(withoutNovember, "x64").Kb, "out-of-band 26300.9725, never the 26300.9818 Preview");
            Assert.Equal("5127694", Win11UpdatePicker.LatestDotNet(rows, "x64").Kb, ".NET 3.5 and 4.8.1, title ends 'for x64'");
            Assert.True(Win11UpdatePicker.LatestLcu(rows, "arm64") == null, "no other architecture");
            Assert.True(UpdatePicker.LatestLcu(rows, "x64") == null, "the Windows 10 picker ignores Windows 11 titles");
        }

        public static void CatalogWin11DynamicUpdatesByTitle()
        {
            var rows = CatalogParser.ParseSearch(Fixture("catalog-search-win11-du.html"));
            Assert.Equal("5128977", Win11UpdatePicker.LatestDynamicUpdate(rows, "x64", safeOs: false).Kb, "newest Setup DU (2026-10)");
            Assert.Equal("5132060", Win11UpdatePicker.LatestDynamicUpdate(rows, "x64", safeOs: true).Kb, "newest Safe OS DU (2026-11)");
            Assert.True(UpdatePicker.LatestDynamicUpdate(rows, "x64", safeOs: false) == null, "Windows 10 DU picker unaffected");
        }

        public static void CatalogWin11OlderTitleForm()
        {
            // Before May 2026 LCU titles read "Windows 11 Version 24H2" and carried no build.
            var rows = CatalogParser.ParseSearch(Fixture("catalog-search-win11-oldform.html"));
            var lcu = Win11UpdatePicker.LatestLcu(rows, "x64", "24H2");
            Assert.Equal("5055523", lcu.Kb, "old form matched, Previews excluded");
            Assert.Equal(0, Win11UpdatePicker.Ubr(lcu, "x64", "24H2"), "no build in the title: the support page or DISM tells");
            Assert.Equal("5054979", Win11UpdatePicker.LatestDotNet(rows, "x64", "24H2").Kb, ".NET, comma form");
            Assert.True(Win11UpdatePicker.LatestLcu(rows, "x64") == null, "24H2 titles aren't 26H2");
            Assert.Equal(9974, Parsers.OsBuildFromKbPage("<title>November 10, 2026&#x2014;KB5132061 (OS Builds 26300.9974, 26200.9974 and 26100.9974)  | Microsoft Support</title>", 26300), "support page");
            Assert.Equal(0, Parsers.OsBuildFromKbPage("<title>April 8, 2025&#x2014;KB5055523 (OS Build 26100.3775) for Windows | Microsoft Support</title>", 26300), "another build");
        }

        public static void CheckpointsShareTheLcuFolder()
        {
            var urls = CatalogParser.ParseDownloadUrls(Fixture("catalog-download-dialog-win11.html"));
            Assert.Equal(2, urls.Count, "update and checkpoint");
            var names = urls.Select(u => Path.GetFileName(new Uri(u).LocalPath)).ToList();
            var files = Checkpoints.Split("5132061", names);
            Assert.True(files.Problem == null, files.Problem);
            Assert.Equal("windows11.0-kb5132061-x64_aedc878e9e078df2ec7e2cfb98dd5b21831cdbcc.msu", files.Target, "the update, though listed second");
            Assert.Equal("windows11.0-kb5043080-x64_953449672073f8fb99badb4cc6d5d7849b9c83e8.msu", files.Checkpoints.Single(), "checkpoint KB5043080");
            Assert.True(Checkpoints.Split("5132061", new[] { names[0] }).Problem != null, "no file named for the update");
            Assert.True(Checkpoints.Split("5132061", new[] { names[1], "windows11.0-kb5132061-x64_b.msu" }).Problem != null, "two candidates");
            Assert.True(Checkpoints.Split("5132061", new[] { names[1], "readme.txt" }).Problem != null, "a stray file isn't a checkpoint");
            Assert.Equal("KB5132061", Checkpoints.Folder("5132061"), "folder name");
        }

        public static void Win11FolderAndTargetFilters()
        {
            var index = UpdatePicker.ClassifyFolderWin11(new[]
            {
                "windows11.0-kb5043080-x64_a.msu", "windows11.0-kb5132061-x64_b.msu", "windows11.0-kb5127694-x64-ndp481_c.msu", "notes.msu",
            });
            Assert.Equal("5132061", index.Find(PackageRoles.LatestLcu).Kb, "highest KB is the update");
            Assert.Equal("5043080", index.Find(PackageRoles.Checkpoint).Kb, "the rest are checkpoints");
            Assert.Equal("5127694", index.Find(PackageRoles.DotNet).Kb, ".NET");
            Assert.Equal(3, index.Packages.Count, "unrelated files ignored");

            Assert.True(!UpdatePicker.FitsTarget(new PackageEntry { Role = PackageRoles.BaseLcu, File = "windows10.0-kb5066791-x64_a.msu" }, Target.Win11), "ESU baseline isn't Windows 11's");
            Assert.True(!UpdatePicker.FitsTarget(new PackageEntry { Role = PackageRoles.LatestLcu, File = "windows10.0-kb5136493-x64_a.msu" }, Target.Win11), "Windows 10 LCU");
            Assert.True(UpdatePicker.FitsTarget(new PackageEntry { Role = PackageRoles.Checkpoint, File = "windows11.0-kb5043080-x64_a.msu" }, Target.Win11), "checkpoint");
            Assert.True(!UpdatePicker.FitsTarget(new PackageEntry { Role = PackageRoles.LatestLcu, File = "windows11.0-kb5132061-x64_b.msu" }, Target.Win10), "Windows 11 LCU on Windows 10 media");
            Assert.True(UpdatePicker.FitsTarget(new PackageEntry { Role = PackageRoles.EsuPrep, File = "windows10.0-kb5072653-x64_b.msu" }, Target.Win10), "Windows 10 unchanged");

            var catalog = new PackageIndex { Packages = { new PackageEntry { Role = PackageRoles.LatestLcu, Kb = "5132061" } } };
            Assert.Equal(1, UpdatePicker.MissingRoles(catalog, index, noDotNet: false).Count, "the folder's checkpoints never pair with the Catalog's LCU");
        }

        public static void UnusedDownloadsAreTheSameWindowsOnly()
        {
            var files = new[]
            {
                @"KB5132061\windows11.0-kb5132061-x64_b.msu", @"KB5132061\WINDOWS11.0-KB5043080-X64_A.MSU", @"KB5128000\windows11.0-kb5128000-x64_d.msu",
                "windows11.0-kb5127694-x64-ndp481_c.msu", "Windows11.0-kb5120000-x64-ndp481_e.msu",
                "windows10.0-kb5066791-x64_f.msu", "windows10.0-kb5072653-x64_g.msu", "windows10.0-kb5131096-x64_h.msu", "windows10.0-kb5136493-x64_i.msu.partial",
                "updates.json", "19045.2006.220908-0225.22h2_release_svc_refresh_CLIENTBUSINESS_VOL_x64FRE_en-us.esd", "notes.txt",
            };
            var win11 = new PackageIndex
            {
                Packages =
                {
                    new PackageEntry { Role = PackageRoles.LatestLcu, File = @"KB5132061\windows11.0-kb5132061-x64_b.msu" },
                    new PackageEntry { Role = PackageRoles.Checkpoint, File = @"KB5132061\windows11.0-kb5043080-x64_a.msu" },
                    new PackageEntry { Role = PackageRoles.DotNet, File = "windows11.0-kb5127694-x64-ndp481_c.msu" },
                },
            };
            Assert.Equal(@"KB5128000\windows11.0-kb5128000-x64_d.msu|Windows11.0-kb5120000-x64-ndp481_e.msu",
                string.Join("|", UpdatePicker.Unused(win11, files, Target.Win11, "x64")), "last month's LCU and .NET go, matched in any case; Windows 10's and the rest stay");

            var win10 = new PackageIndex
            {
                Packages =
                {
                    new PackageEntry { Role = PackageRoles.BaseLcu, File = "windows10.0-kb5066791-x64_f.msu" },
                    new PackageEntry { Role = PackageRoles.EsuPrep, File = "windows10.0-kb5072653-x64_g.msu" },
                },
            };
            Assert.Equal("windows10.0-kb5131096-x64_h.msu|windows10.0-kb5136493-x64_i.msu.partial",
                string.Join("|", UpdatePicker.Unused(win10, files, Target.Win10, "x64")), "an older LCU and a half copy go; Windows 11's and the rest stay");
            Assert.Equal("", string.Join("|", UpdatePicker.Unused(win10, files.Concat(new[] { "windows10.0-kb5015684-arm64_j.cab" }).Where(f => f.Contains("arm64")), Target.Win10, "x64")),
                "another architecture's packages stay, such as the ARM64 enablement package");
        }

        public static void StagingWin11CarriesCheckpointsNoEsu()
        {
            var media = new PackageIndex
            {
                Packages =
                {
                    new PackageEntry { Role = PackageRoles.LatestLcu, Kb = "5132061", Ubr = 9974, File = @"KB5132061\windows11.0-kb5132061-x64_b.msu" },
                    new PackageEntry { Role = PackageRoles.Checkpoint, Kb = "5043080", File = @"KB5132061\windows11.0-kb5043080-x64_a.msu" },
                    new PackageEntry { Role = PackageRoles.BaseLcu, Kb = "5066791" },
                },
            };
            string Kbs(IEnumerable<PackageEntry> entries) => string.Join(",", entries.Select(e => e.Kb));
            var image = new ImageInfo { EditionId = "Professional", Build = 26300, SpBuild = 9457 };
            Assert.Equal("5132061,5043080", Kbs(Staging.Select(media, Lane.Iso, image, null, 2006, false, kb => false, Target.Win11)), "LCU with its checkpoint, no ESU baseline");
            var applied = new MediaManifest { UpdatesApplied = { "Professional:KB5132061" } };
            Assert.Equal("", Kbs(Staging.Select(media, Lane.Iso, image, applied, 2006, false, kb => false, Target.Win11)), "in the image: nothing, checkpoint included");
            image.SpBuild = 9974;
            Assert.Equal("", Kbs(Staging.Select(media, Lane.Iso, image, null, 2006, false, kb => false, Target.Win11)), "image already at its level");
        }

        public static void Win11ManifestAndOldJson()
        {
            var manifest = Json.Deserialize<MediaManifest>(Json.Serialize(new MediaManifest { ImageUbr = 9974, Target = Target.Win11.ToString(), CreatedUtc = "x" }));
            Assert.Equal("Win11", manifest.Target, "target recorded");
            Assert.True(manifest.Summary().StartsWith("26300.9974"), manifest.Summary());
            var old = Json.Deserialize<MediaManifest>("{\"ImageUbr\":7000,\"CreatedUtc\":\"x\",\"UpdatesApplied\":[]}");
            Assert.True(old.Target == null && old.Summary().StartsWith("19045.7000"), "manifest from 2.0.0 is Windows 10");
        }

        // ---- Windows 11 finish stage and stored records ----

        private static FinishInputs Win11Inputs(int build = 26300, int ubr = 9457)
        {
            var i = Inputs(Lane.Iso, build, ubr);
            i.Target = Target.Win11;
            i.EsuRequested = false;
            i.EsuPrepInstalled = false;
            i.HasBaseLcuPackage = false;
            i.HasEsuPrepPackage = false;
            return i;
        }

        public static void PlannerWin11NoEsuNoBaseLcu()
        {
            var i = Win11Inputs();
            i.HasLatestLcuPackage = true;
            var first = FinishPlanner.Next(i);
            Assert.True(first.Action == FinishAction.Activate && first.EsuBlockedReason == null, "activation first, nothing ESU");
            i.WindowsActivated = true;
            Assert.Equal(FinishAction.InstallLatestLcu, FinishPlanner.Next(i).Action, "then the newest LCU the image lacked");
            i.LatestLcuDone = true;
            Assert.Equal(FinishAction.Complete, FinishPlanner.Next(i).Action, "done");

            var stale = Win11Inputs(ubr: 100);
            stale.HasBaseLcuPackage = true;
            stale.EsuRequested = true;
            Assert.Equal(FinishAction.Activate, FinishPlanner.Next(stale).Action, "a low UBR isn't Windows 10's KB5066791 gate");
            Assert.True(FinishPlanner.Next(stale).EsuBlockedReason == null, "no ESU reason for Windows 11");

            var rolledBack = Win11Inputs(19045, 6456);
            rolledBack.SetupCompleted = false;
            Assert.Equal(FinishAction.Fail, FinishPlanner.Next(rolledBack).Action, "back on Windows 10 after the restart: rolled back");
            var landed = Win11Inputs(26300, 9457);
            landed.SetupCompleted = false;
            landed.SetupIdle = false;
            Assert.Equal(FinishAction.WaitForSetup, FinishPlanner.Next(landed).Action, "on 26300 while Setup still runs");
            var recorded = Win11Inputs(26200, 9457);
            recorded.TargetBuild = 26200;
            Assert.Equal(FinishAction.Activate, FinishPlanner.Next(recorded).Action, "the recorded image build wins over the target's");
            Assert.True(FinishPlanner.Next(Win11Inputs(26100, 9457)).Reason.Contains("not 26300"), "wrong build fails with the target's");
        }

        public static void StoredRecordsCarryTheTargetAndOldOnesStayWindows10()
        {
            var state = Json.Deserialize<FinishState>(Json.Serialize(new FinishState { Lane = "Iso", Target = "Win11", TargetBuild = 26300 }));
            Assert.True(state.Target == "Win11" && state.TargetBuild == 26300, "state round trip");
            var oldState = Json.Deserialize<FinishState>("{\"Lane\":\"Iso\",\"EsuRequested\":true}");
            Assert.True(Targets.FromStored(oldState.Target) == Target.Win10 && oldState.TargetBuild == 0, "2.0.0 state.json is Windows 10");

            var result = Json.Deserialize<UpgradeResult>(Json.Serialize(new UpgradeResult { Outcome = "Success", Target = "Win11" }));
            Assert.Equal("Win11", result.Target, "result round trip");
            Assert.Equal(Target.Win10, Targets.FromStored(Json.Deserialize<UpgradeResult>("{\"Outcome\":\"Success\"}").Target), "2.0.0 result.json");

            var readiness = ReadinessResult.From("PC1", "check", Evaluate(Win11Device(), Win11Media(), ToWin11), Win11Device(), null, Target.Win11);
            Assert.Equal("Win11", Json.Deserialize<ReadinessResult>(Json.Serialize(readiness)).Target, "readiness round trip");
            Assert.Equal("Win10", ReadinessResult.From("PC1", "check", Evaluate(Device(), Media()), Device(), null).Target, "Windows 10 checks say so");
            Assert.True(Json.Deserialize<ReadinessResult>("{\"Ready\":true}").Target == null, "2.0.0 readiness.json reads");
        }

        // ---- prepare-win11: firmware rules and the prerequisite planner ----

        private static FirmwareSetting Setting(string name, string current, params string[] allowed) =>
            new FirmwareSetting { Name = name, Current = current, Allowed = allowed.ToList() };

        private static FirmwareSnapshot Firmware(Vendor vendor, bool? passwordSet, params FirmwareSetting[] settings)
        {
            var fw = new FirmwareSnapshot { Vendor = vendor, Reachable = true, PasswordSet = passwordSet };
            foreach (var s in settings) fw.Settings[s.Name] = s;
            return fw;
        }

        private static Win11Facts Mbr() => Tweak(f => { f.Uefi = false; f.SystemDiskGpt = false; f.SecureBootCapable = false; f.SecureBootOn = null; });

        private static string Kinds(PrereqPlan plan) => string.Join(",", plan.Steps.Select(s => s.Kind));

        public static void VendorsAndFirmwareRules()
        {
            Assert.Equal(Vendor.Dell, Vendors.FromManufacturer("Dell Inc."), "Dell");
            Assert.Equal(Vendor.Hp, Vendors.FromManufacturer("Hewlett-Packard"), "HP old");
            Assert.Equal(Vendor.Hp, Vendors.FromManufacturer("HP"), "HP");
            Assert.Equal(Vendor.Lenovo, Vendors.FromManufacturer("LENOVO"), "Lenovo");
            Assert.Equal(Vendor.Unknown, Vendors.FromManufacturer("HPE-ish Contoso"), "not HP");

            var dell = Firmware(Vendor.Dell, false, Setting("TpmSecurity", "Disabled", "Disabled", "Enabled"), Setting("TpmActivation", "Disabled", "Disabled", "Enabled"));
            var first = FirmwareRules.Tpm(dell);
            Assert.True(first.Writes.Single().ToString() == "TpmSecurity = Enabled" && first.AgainAfterRestart, "Dell: security first, activation next run");
            dell.Settings["TpmSecurity"].Current = "Enabled";
            var second = FirmwareRules.Tpm(dell);
            Assert.True(second.Writes.Single().Name == "TpmActivation" && second.NeedsPasswordSet, "Dell activation needs an admin password set");

            var hp = Firmware(Vendor.Hp, false, Setting("TPM Device", "Hidden", "Hidden", "Available"), Setting("TPM State", "Disable", "Disable", "Enable"));
            Assert.Equal("TPM Device = Available|TPM State = Enable", string.Join("|", FirmwareRules.Tpm(hp).Writes), "HP: both in one run");
            var lenovo = Firmware(Vendor.Lenovo, false, Setting("SecurityChip", "Disable", "Disable", "Enable"));
            Assert.Equal("SecurityChip = Enable", FirmwareRules.Tpm(lenovo).Writes.Single().ToString(), "Lenovo fTPM picks Enable from what's allowed");
            Assert.True(!FirmwareRules.Tpm(Firmware(Vendor.Lenovo, false, Setting("SecurityChip", "Disable", "Disable"))).Ok, "no allowed on-value: refuse");

            var hpSecure = Firmware(Vendor.Hp, false, Setting(FirmwareRules.HpLegacyAndSecureBoot, "Legacy Support Enable and Secure Boot Disable",
                "Legacy Support Enable and Secure Boot Disable", FirmwareRules.HpUefiWithSecureBoot));
            Assert.Equal(FirmwareRules.HpUefiWithSecureBoot, FirmwareRules.HpUefi(hpSecure).Writes.Single().Value, "HP 2019 switch");
            Assert.True(!FirmwareRules.HpUefi(Firmware(Vendor.Hp, false, Setting("Secure Boot", "Disable", "Disable", "Enable"))).Ok, "2020+ HP has no legacy switch");
            var dellSecure = Firmware(Vendor.Dell, false, Setting("SecureBoot", "Disabled", "Disabled", "Enabled"), Setting("LegacyOrom", "Enabled", "Enabled", "Disabled"));
            Assert.Equal("LegacyOrom = Disabled|SecureBoot = Enabled", string.Join("|", FirmwareRules.SecureBoot(dellSecure).Writes), "Dell: legacy option ROMs off first");

            // The one write gate: only what the firmware reported, never read-only, only an allowed value.
            Assert.True(FirmwareRules.CheckWrite(hp, "TPM State", "Enable") == null, "allowed");
            Assert.True(FirmwareRules.CheckWrite(hp, "TPM State", "Enabled") != null, "unlisted value");
            Assert.True(FirmwareRules.CheckWrite(hp, "Secure Boot", "Enable") != null, "unreported name");
            hp.Settings["TPM State"].ReadOnly = true;
            Assert.True(FirmwareRules.CheckWrite(hp, "TPM State", "Enable").Contains("read-only"), "read-only");
            hp.SureAdmin = true;
            Assert.True(FirmwareRules.CheckWrite(hp, "TPM Device", "Available").Contains("Sure Admin"), "Sure Admin");

            Assert.Equal(WriteResult.AccessDenied, FirmwareRules.HpStatus(6), "HP access denied");
            Assert.Equal(WriteResult.AccessDenied, FirmwareRules.DellStatus(3), "Dell access denied");
            Assert.Equal(WriteResult.Ok, FirmwareRules.LenovoStatus("Success"), "Lenovo success");
            Assert.Equal(WriteResult.Failed, FirmwareRules.LenovoStatus("success"), "Lenovo is case-sensitive");
        }

        public static void ParsersForLenovoAndCctk()
        {
            var chip = FirmwareRules.ParseLenovo("SecurityChip,Inactive;[Optional:Disable,Active,Inactive]");
            Assert.True(chip.Name == "SecurityChip" && chip.Current == "Inactive", "name and value");
            Assert.Equal("Disable,Active,Inactive", string.Join(",", chip.Allowed), "allowed from the Optional list");
            Assert.Equal(0, FirmwareRules.ParseLenovo("SecureBoot,Disable").Allowed.Count, "no list: asked with GetBiosSelections");
            Assert.True(FirmwareRules.ParseLenovo("") == null, "empty");
            Assert.Equal("Enable,Disable", string.Join(",", FirmwareRules.ParseLenovoSelections("Enable,Disable")), "selections");
            Assert.Equal("legacy", FirmwareRules.ParseActiveBootList("ActiveBootList=Legacy\r\n"), "legacy");
            Assert.True(FirmwareRules.ParseActiveBootList("Error: option not supported") == null, "unparseable answer refuses");
            Assert.True(FirmwareRules.CctkAnswered("LegacyOrom=Enabled", "LegacyOrom") && !FirmwareRules.CctkAnswered("Unknown option", "LegacyOrom"), "option read");
        }

        public static void PlannerGptGatesOnTheFirmwareSwitch()
        {
            var hp = Firmware(Vendor.Hp, false, Setting(FirmwareRules.HpLegacyAndSecureBoot, "Legacy Support Enable and Secure Boot Disable",
                "Legacy Support Enable and Secure Boot Disable", FirmwareRules.HpUefiWithSecureBoot));
            var plan = PrereqPlanner.Plan(new PrereqInputs { Hardware = Mbr(), Firmware = hp, Fix = PrereqFix.Gpt, BitLockerOn = true });
            Assert.Equal("Mbr2GptValidate,ProveFirmwareWrite,SuspendBitLocker,Mbr2GptConvert,SwitchToUefi,Restart", Kinds(plan),
                "validate, prove a write with the password while still MBR, suspend, convert, switch, restart");
            Assert.True(plan.Converts && plan.Outcome == PrereqOutcome.Planned, "planned");
            var prove = plan.Steps.Single(s => s.Kind == StepKind.ProveFirmwareWrite);
            Assert.Equal("Legacy Support Enable and Secure Boot Disable", prove.Value, "the current value is written back");
            var oddCurrent = Firmware(Vendor.Hp, false, Setting(FirmwareRules.HpLegacyAndSecureBoot, "Custom", "Legacy Support Enable and Secure Boot Disable", FirmwareRules.HpUefiWithSecureBoot));
            Assert.True(!PrereqPlanner.Plan(new PrereqInputs { Hardware = Mbr(), Firmware = oddCurrent, Fix = PrereqFix.Gpt }).Converts, "a write that can't be proven refuses");

            var lenovo = PrereqPlanner.Plan(new PrereqInputs { Hardware = Mbr(), Firmware = Firmware(Vendor.Lenovo, false), Fix = PrereqFix.Gpt });
            Assert.True(lenovo.Steps.Count == 0 && lenovo.Refusals.Single().Contains("Lenovo"), "Lenovo: refused with the manual way");
            Assert.True(lenovo.Refusals.Single().Contains("MBR2GPT /convert"), "manual guidance");

            hp.PasswordSet = null;
            Assert.True(PrereqPlanner.Plan(new PrereqInputs { Hardware = Mbr(), Firmware = hp, Fix = PrereqFix.Gpt }).Refusals.Single().Contains("password"),
                "unknown password state can't be proven: refused before converting");
            hp.PasswordSet = true;
            var locked = PrereqPlanner.Plan(new PrereqInputs { Hardware = Mbr(), Firmware = hp, Fix = PrereqFix.Gpt });
            Assert.True(locked.Outcome == PrereqOutcome.PasswordNeeded && locked.Steps.Count == 0, "password set, none given: nothing at all");
            Assert.True(PrereqPlanner.Plan(new PrereqInputs { Hardware = Mbr(), Firmware = hp, Fix = PrereqFix.Gpt, PasswordGiven = true }).Converts, "with the password");
            hp.SureAdmin = true;
            Assert.True(!PrereqPlanner.Plan(new PrereqInputs { Hardware = Mbr(), Firmware = hp, Fix = PrereqFix.Gpt, PasswordGiven = true }).Converts, "Sure Admin refused");

            var dell = Firmware(Vendor.Dell, false);
            Assert.True(PrereqPlanner.Plan(new PrereqInputs { Hardware = Mbr(), Firmware = dell, Fix = PrereqFix.Gpt }).Refusals.Single().Contains("Dell Command | Configure isn't installed"), "no cctk");
            dell.CctkPresent = true;
            Assert.True(!PrereqPlanner.Plan(new PrereqInputs { Hardware = Mbr(), Firmware = dell, Fix = PrereqFix.Gpt }).Converts, "cctk's boot list unread: fail closed");
            dell.DellActiveBootList = "legacy";
            dell.CctkOptions.Add("LegacyOrom");
            var dellPlan = PrereqPlanner.Plan(new PrereqInputs { Hardware = Mbr(), Firmware = dell, Fix = PrereqFix.Gpt });
            Assert.Equal("BootOrder --ActiveBootList=uefi|--LegacyOrom=Disabled|--SecureBoot=Enabled",
                string.Join("|", dellPlan.Steps.Where(s => s.Kind == StepKind.SwitchToUefi).Select(s => s.Value)), "Dell commands, only options read on this model");
            Assert.Equal("BootOrder --ActiveBootList=legacy", dellPlan.Steps.Single(s => s.Kind == StepKind.ProveFirmwareWrite).Value, "Dell proves with the list it has");
            Assert.True(!dellPlan.Steps.Any(s => s.Kind == StepKind.SuspendBitLocker), "no BitLocker, no suspend");

            Assert.True(PrereqPlanner.Plan(new PrereqInputs { Hardware = Tweak(f => f.SystemDiskGpt = null), Firmware = hp, Fix = PrereqFix.Gpt }).Refusals.Any(), "unknown disk is never converted");
            Assert.Equal(PrereqOutcome.NothingToDo, PrereqPlanner.Plan(new PrereqInputs { Hardware = CapableHardware(), Firmware = hp, Fix = PrereqFix.All }).Outcome, "capable device: nothing");

            Assert.True(!PrereqPlanner.AfterConversion(false).RestartAllowed, "converted but not switched: never restart by itself");
            Assert.True(PrereqPlanner.AfterConversion(false).Message.Contains("UEFI"), "tells how to switch");
            Assert.True(PrereqPlanner.AfterConversion(true).RestartAllowed, "switched: restart");
            Assert.True(Mbr2GptCodes.Describe(6).Contains("encrypted"), "MBR2GPT code 6");
        }

        public static void PlannerTpmAndSecureBoot()
        {
            var hidden = Tweak(f => { f.TpmFound = false; f.TpmMajorVersion = 0; f.TpmEnabled = null; f.TpmActivated = null; f.TpmReady = null; });
            var hp = Firmware(Vendor.Hp, false, Setting("TPM Device", "Hidden", "Hidden", "Available"), Setting("TPM State", "Disable", "Disable", "Enable"));
            Assert.Equal("VendorSet,VendorSet,Restart", Kinds(PrereqPlanner.Plan(new PrereqInputs { Hardware = hidden, Firmware = hp, Fix = PrereqFix.Tpm })), "HP turns a hidden TPM on");
            var noVendor = PrereqPlanner.Plan(new PrereqInputs { Hardware = hidden, Firmware = new FirmwareSnapshot(), Fix = PrereqFix.Tpm });
            Assert.True(noVendor.Steps.Count == 0 && noVendor.Refusals.Single().Contains("firmware settings"), "hidden TPM without vendor tools: by hand");

            var off = Tweak(f => f.TpmEnabled = false);
            Assert.Equal("TpmPhysicalPresence,Restart", Kinds(PrereqPlanner.Plan(new PrereqInputs { Hardware = off, Firmware = new FirmwareSnapshot(), Fix = PrereqFix.Tpm })),
                "Windows sees it off: physical presence request, the logged fallback");
            Assert.Equal("TpmInitialize", Kinds(PrereqPlanner.Plan(new PrereqInputs { Hardware = Tweak(f => f.TpmReady = false), Firmware = new FirmwareSnapshot(), Fix = PrereqFix.Tpm })), "provision only");
            Assert.True(PrereqPlanner.Plan(new PrereqInputs { Hardware = Tweak(f => f.TpmMajorVersion = 1), Firmware = hp, Fix = PrereqFix.Tpm }).Refusals.Single().Contains("1.2"), "TPM 1.2");

            var dell = Firmware(Vendor.Dell, false, Setting("TpmSecurity", "Enabled", "Disabled", "Enabled"), Setting("TpmActivation", "Disabled", "Disabled", "Enabled"));
            Assert.True(PrereqPlanner.Plan(new PrereqInputs { Hardware = off, Firmware = dell, Fix = PrereqFix.Tpm }).Refusals.Single().Contains("admin password"), "Dell activation without a password set");

            var sbOff = Tweak(f => f.SecureBootOn = false);
            var lenovo = Firmware(Vendor.Lenovo, true, Setting("SecureBoot", "Disable", "Disable", "Enable"));
            Assert.Equal(PrereqOutcome.PasswordNeeded, PrereqPlanner.Plan(new PrereqInputs { Hardware = sbOff, Firmware = lenovo, Fix = PrereqFix.SecureBoot }).Outcome, "supervisor password set");
            Assert.Equal("VendorSet,VendorSave,Restart", Kinds(PrereqPlanner.Plan(new PrereqInputs { Hardware = sbOff, Firmware = lenovo, Fix = PrereqFix.SecureBoot, PasswordGiven = true })),
                "Lenovo saves once after the writes");
            Assert.Equal("OfferFirmwareSetup", Kinds(PrereqPlanner.Plan(new PrereqInputs { Hardware = sbOff, Firmware = new FirmwareSnapshot(), Fix = PrereqFix.SecureBoot })),
                "no vendor setting: the firmware screen, as the operator's choice");
            Assert.True(PrereqPlanner.Plan(new PrereqInputs { Hardware = Mbr(), Firmware = lenovo, Fix = PrereqFix.SecureBoot }).Refusals.Single().Contains("UEFI"), "legacy boot first");

            var pending = Firmware(Vendor.Hp, false, Setting("TPM Device", "Available", "Hidden", "Available"), Setting("TPM State", "Enable", "Disable", "Enable"));
            var waiting = PrereqPlanner.Plan(new PrereqInputs { Hardware = hidden, Firmware = pending, Fix = PrereqFix.Tpm });
            Assert.True(waiting.Steps.Count == 0 && waiting.Notes.Any(n => n.Contains("next restart")), "already on in the firmware: a note, no restart every run");
            Assert.Equal(Severity.Warn, Win11Rules.Checks(Tweak(f => f.TpmMajorVersion = 0)).Single(c => c.Id == "tpm").Severity, "found but no version: unknown");

            var converted = PrereqPlanner.Plan(new PrereqInputs { Hardware = CapableHardware(), Firmware = new FirmwareSnapshot(), Fix = PrereqFix.Gpt, ConvertedEarlier = true });
            Assert.Equal("ResumeBitLocker", Kinds(converted), "after the conversion boots UEFI: BitLocker's protector for the new boot");
        }

        public static void PlannerCombinesFirmwareChangesInOneRun()
        {
            // Prepare for Windows 11 sends every change the check asked for at once: one restart at the end.
            var bare = Tweak(f =>
            {
                f.Uefi = false; f.SystemDiskGpt = false; f.SecureBootCapable = false; f.SecureBootOn = null;
                f.TpmFound = false; f.TpmMajorVersion = 0; f.TpmEnabled = null; f.TpmActivated = null; f.TpmReady = null;
            });
            var hp = Firmware(Vendor.Hp, false,
                Setting("TPM Device", "Hidden", "Hidden", "Available"), Setting("TPM State", "Disable", "Disable", "Enable"),
                Setting(FirmwareRules.HpLegacyAndSecureBoot, "Legacy Support Enable and Secure Boot Disable", "Legacy Support Enable and Secure Boot Disable", FirmwareRules.HpUefiWithSecureBoot));
            var all = PrereqPlanner.Plan(new PrereqInputs { Hardware = bare, Firmware = hp, Fix = PrereqFix.Tpm | PrereqFix.Gpt | PrereqFix.SecureBoot });
            Assert.True(all.Converts && all.Steps.Count(s => s.Kind == StepKind.Restart) == 1 && all.Steps.Last().Kind == StepKind.Restart,
                "TPM, GPT and Secure Boot: converted, one restart, last: " + Kinds(all));

            var uefiNoTpm = Tweak(f => { f.SecureBootOn = false; f.TpmFound = false; f.TpmMajorVersion = 0; f.TpmEnabled = null; f.TpmActivated = null; f.TpmReady = null; });
            var hpUefi = Firmware(Vendor.Hp, false,
                Setting("TPM Device", "Hidden", "Hidden", "Available"), Setting("TPM State", "Disable", "Disable", "Enable"), Setting("Secure Boot", "Disable", "Disable", "Enable"));
            var two = PrereqPlanner.Plan(new PrereqInputs { Hardware = uefiNoTpm, Firmware = hpUefi, Fix = PrereqFix.Tpm | PrereqFix.SecureBoot });
            Assert.Equal("VendorSet,VendorSet,VendorSet,Restart", Kinds(two), "TPM and Secure Boot: three writes, one restart");
        }

        public static void DellCatalogPicksCommandConfigure()
        {
            Stream Open() => File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "dell-catalog-trimmed.xml"));
            using (var s = Open())
            {
                var listed = DellCatalog.FindCommandConfigure(s, "0BCC", x64: true);
                Assert.Equal("5.2.2.292", listed.Version.ToString(), "newest listing this system");
                Assert.Equal("https://downloads.dell.com/FOLDER14333137M/1/Dell-Command-Configure-Application_F2V9N_WIN64_5.2.2.292_A00.EXE", listed.Url, "baseLocation + path");
                Assert.Equal("d2f66423d2d29c887f7b84b30f9fd40e", listed.Md5, "catalog MD5");
                Assert.True(listed.ListsThisSystem, "matched");
            }
            using (var s = Open())
                Assert.Equal("4.6.0.277", DellCatalog.FindCommandConfigure(s, "07A8", x64: true).Version.ToString(), "the package that lists an older system");
            using (var s = Open())
            {
                var unlisted = DellCatalog.FindCommandConfigure(s, "FFFF", x64: true);
                Assert.True(unlisted.Version.ToString() == "5.2.2.292" && !unlisted.ListsThisSystem, "unlisted: newest, flagged for the log");
            }
            using (var s = Open())
                Assert.Equal("4.6.0.277", DellCatalog.FindCommandConfigure(s, "0BCC", x64: false).Version.ToString(), "32-bit Windows: LWXP only");
        }

        public static void SecretsNeverReachTheLog()
        {
            var masked = Secrets.MaskArgs(new[] { "prepare-win11", "/Fix", "All", "/BiosPassword", "Hunter2!", "/ProKey", HomeKey });
            Assert.True(!string.Join(" ", masked).Contains("Hunter2!"), "BIOS password hidden");
            Assert.True(!string.Join(" ", masked).Contains("ABCDE"), "Pro key masked as before");
            Assert.Equal("BootOrder --ActiveBootList=uefi --ValSetupPwd=********", Secrets.Mask("BootOrder --ActiveBootList=uefi --ValSetupPwd=Hunter2!", "Hunter2!"), "cctk line");
        }

        public static void CommandLineTargetAndPrepare()
        {
            Assert.True(CommandLine.Parse(new[] { "upgrade", "/ISO", "w.iso" }).Target == null, "no /Target: Windows 10 as before");
            var win11 = CommandLine.Parse(new[] { "check", "/ISO", "w.iso", "/Target", "win11" });
            Assert.True(win11.Error == null && win11.Target == Target.Win11, "check /Target Win11");
            Assert.True(CommandLine.Parse(new[] { "scan", "/ISO", "w.iso", "/Target", "Win12" }).Error.Contains("/Target"), "bad target");
            Assert.True(CommandLine.Parse(new[] { "scan", "/ISO", "w.iso" }).Error.Contains("Windows 11"), "no scan for Windows 10 → Windows 10");
            Assert.True(CommandLine.Parse(new[] { "scan", "/ISO", "w.iso", "/Target", "Win10" }).Error.Contains("Windows 11"), "nor with /Target Win10");
            Assert.True(CommandLine.Parse(new[] { "scan", "/ISO", "w.iso", "/Target", "Win11" }).Error == null, "scan for Windows 11");
            Assert.True(Targets.HasScan(Target.Win11, 19045), "Windows 10 → Windows 11 scans");
            Assert.True(!Targets.HasScan(Target.Win11, 26100) && !Targets.HasScan(Target.Win10, 19045), "same Windows doesn't");
            Assert.True(CommandLine.Parse(new[] { "cleanup", "/Target", "Win11" }).Error.Contains("/Target applies"), "only where it means something");
            Assert.True(CommandLine.Parse(new[] { "patch-iso", "/FromMicrosoft", "/Out", "o", "/Target", "Win11" }).Error.Contains("Windows 10 only"), "no Microsoft image for Windows 11");
            Assert.True(CommandLine.Parse(new[] { "patch-iso", "/ISO", "a", "/Out", "o", "/Target", "Win11", "/Esu" }).Error.Contains("no ESU"), "no ESU for Windows 11");
            Assert.True(CommandLine.Parse(new[] { "patch-iso", "/ISO", "a", "/Out", "o", "/Target", "Win11" }).Error == null, "patch-iso asserts the target");

            var prepare = CommandLine.Parse(new[] { "prepare-win11", "/Fix", "Tpm,SecureBoot", "/BiosPassword", "pw", "/Yes" });
            Assert.True(prepare.Error == null && prepare.Command == Command.PrepareWin11, "prepare-win11: " + prepare.Error);
            Assert.Equal(PrereqFix.Tpm | PrereqFix.SecureBoot, prepare.Fix, "two fixes");
            Assert.Equal(PrereqFix.All, CommandLine.Parse(new[] { "prepare-win11", "/Fix", "all" }).Fix, "all");
            Assert.Equal(PrereqFix.None, CommandLine.Parse(new[] { "prepare-win11" }).Fix, "report only");
            Assert.True(CommandLine.Parse(new[] { "prepare-win11", "/Fix", "bios" }).Error.Contains("/Fix"), "bad fix");
            Assert.True(CommandLine.Parse(new[] { "upgrade", "/ISO", "w.iso", "/BiosPassword", "pw" }).Error.Contains("prepare-win11"), "password only for prepare-win11");
            Assert.True(CommandLine.Usage.Contains("/Target") && CommandLine.Usage.Contains("prepare-win11") && CommandLine.Usage.Contains("/BiosPassword") && CommandLine.Usage.Contains("/Fix"), "documented");
        }

        public static void FinishTaskXml()
        {
            var xml = XDocument.Parse(TaskXml.FinishTask(@"C:\ProgramData\WindowsUpgradeTool\WindowsUpgradeTool.exe", new DateTime(2026, 11, 17, 10, 0, 0)));
            XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
            Assert.Equal("finish /Yes", xml.Descendants(ns + "Arguments").Single().Value, "unattended arguments");
            Assert.Equal("S-1-5-18", xml.Descendants(ns + "UserId").Single().Value, "SYSTEM");
            Assert.Equal("2026-11-17T10:00:00", xml.Descendants(ns + "StartBoundary").Single().Value, "start");
            Assert.True(TaskXml.SetupCompleteCmd(@"C:\x.exe").Contains("\"C:\\x.exe\" register-finish"), "setupcomplete");

            var confirm = XDocument.Parse(TaskXml.ConfirmTask(@"C:\ProgramData\WindowsUpgradeTool\WindowsUpgradeTool.exe"));
            Assert.Equal("confirm", confirm.Descendants(ns + "Arguments").Single().Value, "confirm arguments");
            Assert.Equal("S-1-5-32-544", confirm.Descendants(ns + "GroupId").Single().Value, "administrators only");
            Assert.Equal(1, confirm.Descendants(ns + "LogonTrigger").Count(), "at logon");
        }

        public static void SetupTaskRunsSetupAsSystem()
        {
            XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
            var task = XDocument.Parse(TaskXml.SetupTask(@"C:\Windows\System32\cmd.exe", @"C:\ProgramData\WindowsUpgradeTool\SetupTask\setup.cmd"));
            Assert.Equal("S-1-5-18", task.Descendants(ns + "UserId").Single().Value, "SYSTEM");
            Assert.Equal("/c \"C:\\ProgramData\\WindowsUpgradeTool\\SetupTask\\setup.cmd\"", task.Descendants(ns + "Arguments").Single().Value, "runs the script");
            Assert.Equal("false", task.Descendants(ns + "StopIfGoingOnBatteries").Single().Value, "not stopped on battery");
            Assert.Equal("PT0S", task.Descendants(ns + "ExecutionTimeLimit").Single().Value, "no time limit");
            Assert.Equal("4", task.Descendants(ns + "Priority").Single().Value, "normal priority");
            Assert.Equal(0, task.Descendants(ns + "Triggers").Single().Elements().Count(), "on demand only");

            var cmd = TaskXml.SetupCmd(@"E:\setup.exe", "/Auto Upgrade /PostOOBE \"C:\\100%\\x\"", @"E:\", @"C:\t\exitcode.txt");
            Assert.True(cmd.Contains("\"E:\\setup.exe\" /Auto Upgrade /PostOOBE \"C:\\100%%\\x\""), "setup with its arguments, % kept");
            Assert.True(cmd.Contains(">\"C:\\t\\exitcode.txt\" echo %errorlevel%"), "exit code written, redirect first");
            Assert.True(cmd.Contains("if not exist \"E:\\setup.exe\"") && cmd.Contains("echo missing"), "SYSTEM without the media says so");
            Assert.True(cmd.IndexOf("cd /d \"E:\\\"", System.StringComparison.Ordinal) > 0, "runs from the media");
        }

        // ---- Window wording for checks ----

        private static readonly string[] CheckWordsBanned =
            { "WindowsUpgradeTool ", "prepare-win11", "patch-iso", "cleanup'", "MBR2GPT", "GVLK", "LCU", "SafeOS", "DISM", "KMS", "GiB", "SYSTEM", " lane" };

        /// <summary>Every variant of every check Preflight and Win11Rules emit.</summary>
        private static List<CheckResult> CheckWordsSamples()
        {
            var all = new List<CheckResult>();
            var today = new DateTime(2026, 11, 18);
            void Add(DeviceFacts d, MediaFacts m, PreflightOptions o = null)
            {
                o = o ?? new PreflightOptions();
                o.Today = today;
                all.AddRange(Preflight.Evaluate(d, m, o).Checks);
            }
            DeviceFacts Tweaked(Action<DeviceFacts> change, string edition = "Professional", int build = 19044, int ubr = 2006)
            {
                var d = Device(edition, build, ubr);
                change(d);
                return d;
            }
            MediaFacts TweakedMedia(Action<MediaFacts> change)
            {
                var m = Media();
                change(m);
                return m;
            }
            PreflightOptions Win11(string key = null) => new PreflightOptions { Target = Target.Win11, HomeProKey = key };

            Add(Device(), Media());
            Add(Tweaked(d => d.IsAdmin = false), Media());
            Add(Device(), Media(), new PreflightOptions { InProgress = "Started 2026-11-18T10:00:00Z (Iso lane)." });
            Add(Device(), Media(), new PreflightOptions { Lock = new UpgradeLock { LockedUtc = "2026-11-16T11:46:05Z", Outcome = "RolledBack", Detail = "Setup rolled back." } });
            Add(Tweaked(d => d.InstallationType = "Server"), Media());
            Add(Device(build: 22631), Media());
            Add(Win11Device(build: 22631), Win11Media(), Win11());
            Add(Device(build: 9600), Media());
            Add(Device(build: 19046), Media());
            Add(Win11Device(build: 18363), Win11Media(), Win11());
            Add(Win11Device(build: 19044, ubr: 1000), Win11Media(), Win11());

            // Editions and lanes, both targets.
            Add(Device("Education"), Media());
            Add(Device("Core"), Media(), new PreflightOptions { HomeProKey = HomeKey });
            Add(Device("Enterprise", 18363), Media());
            Add(Device("EnterpriseS", 19044, 5000), Media());
            Add(Device("Professional", 19044, 2006), Media(enablement: true));
            Add(Tweaked(d => d.PendingFileRename = true, build: 19045, ubr: 6575), TweakedMedia(m => m.EsuKeyOnMedia = false));
            Add(Win11Device("Core"), Win11Media(), Win11(HomeKey));
            Add(Win11Device("Professional"), Win11Media(), Win11());
            Add(Win11Device("Enterprise"), Win11Media(), Win11());
            Add(Win11Device("EnterpriseS", 19044, 6456), Win11Media(), Win11());

            // Media.
            Add(Device(), null);
            Add(Device(), new MediaFacts { LoadError = "The file isn't an ISO." });
            Add(Device(), TweakedMedia(m => m.ManifestSummary = "19045.6575, built 2026-11-18T10:00:00Z, 3 updates"));
            Add(Device(), TweakedMedia(m => m.HashMatches = false));
            Add(Device(), TweakedMedia(m => { m.HashMatches = null; m.IsFolder = true; }));
            Add(Device(), TweakedMedia(m => { m.HashMatches = null; m.ManifestSummary = null; }));
            Add(Device(), Win11Media());
            Add(Tweaked(d => d.Architecture = "x86", build: 19045, ubr: 6456), Media());
            Add(Device(), TweakedMedia(m => m.HasSetupExe = false));
            Add(Device(), TweakedMedia(m => m.Images.RemoveAll(i => i.EditionId == "Professional")));
            Add(Tweaked(d => d.Architecture = "x86"), Media());
            Add(Device(), TweakedMedia(m => m.Images.ForEach(i => i.Build = 19044)));
            Add(Tweaked(d => d.UiLanguage = "de-DE"), Media());
            Add(Device(), TweakedMedia(m => m.Images.ForEach(i => i.DefaultLanguage = null)));
            var older = Win11Media();
            older.Images.ForEach(i => i.Build = 26100);
            Add(Win11Device(), older, Win11());

            // ESU.
            Add(Device(), TweakedMedia(m => m.EsuKeyOnMedia = false));
            Add(Device(), TweakedMedia(m => { m.HasBaseLcuPackage = false; m.Images.ForEach(i => i.SpBuild = 5000); }));
            Add(Tweaked(d => d.EsuEndpointReachable = false), Media());
            Add(Device(), TweakedMedia(m => m.EsuYears = 1));

            // Keys and activation.
            Add(Device("Core"), Media(), new PreflightOptions { CheckOnly = true });
            Add(Device("Core"), Media());
            Add(Device("Core"), Media(), new PreflightOptions { HomeProKey = "ABC" });
            Add(Tweaked(d => { d.LicenseChannel = "Retail"; d.KmsReachable = false; }), Media());

            // Space, temporary files, restarts, power, security products.
            Add(Tweaked(d => d.SystemFreeBytes = Thresholds.GiB), Media());
            Add(Device(), Media(), new PreflightOptions { TempDrive = "E", TempDriveFreeBytes = 100L * Thresholds.GiB, TempDriveType = DriveType.Removable });
            Add(Device(), Media(), new PreflightOptions { TempDrive = "Z", TempDriveFreeBytes = 100L * Thresholds.GiB, TempDriveType = DriveType.Network });
            Add(Device(), Media(), new PreflightOptions { TempDrive = "D", TempDriveFreeBytes = Thresholds.GiB, TempDriveType = DriveType.Fixed });
            Add(Tweaked(d => d.RebootPendingCbs = true), Media());
            Add(Tweaked(d => { d.PendingFileRename = true; d.Uptime = TimeSpan.FromHours(2); }), Media());
            Add(Tweaked(d => { d.VolumeDirty = true; d.Uptime = TimeSpan.FromDays(40); }), Media());
            Add(Tweaked(d => d.PendingFileRename = true), Media());
            Add(Tweaked(d => { d.SetupRunning = true; d.HasBattery = true; d.OnAc = false; d.BitLockerOn = true; }), Media());
            Add(Tweaked(d => { d.ThirdPartyAntivirus = new List<string> { "Contoso AV" }; d.ThirdPartyEncryption = "Sophos SafeGuard"; }), Media());
            Add(Tweaked(d => d.ThirdPartyEncryption = "Sophos SafeGuard"), Media(), new PreflightOptions { ReflectDrivers = @"D:\Drivers" });

            // What can make Setup fail.
            Add(Tweaked(d =>
            {
                d.MissingPrivileges = new List<string> { "SeBackupPrivilege" };
                d.DisabledServices = new List<string> { "WIMMount" };
                d.UpgradeLeftovers = new List<string> { @"C:\$WINDOWS.~BT" };
                d.SystemPartitionFreeBytes = 5L * 1024 * 1024;
                d.SystemPartitionEfi = true;
                d.ExternalDrives = new List<string> { "F:" };
                d.DriverProblems = Enumerable.Range(1, 7).Select(i => "Device " + i).ToList();
                d.ProfileProblems = new List<string> { "S-1-5-21-1 has no profile folder" };
                d.DiskFailurePredicted = true;
            }), Media());
            Add(Tweaked(d => { d.SystemPartitionFreeBytes = 5L * 1024 * 1024; d.SystemPartitionEfi = false; }), Media());

            // Windows 11 hardware.
            Add(Tweaked(d => d.Win11 = null, build: 19045, ubr: 6456), Win11Media(), Win11());
            Add(Tweaked(d => d.Win11 = CapableHardware()), Media());
            foreach (var change in new Action<Win11Facts>[]
            {
                f => { },
                f => f.TpmFound = null,
                f => f.TpmFound = false,
                f => f.TpmMajorVersion = 0,
                f => f.TpmMajorVersion = 1,
                f => f.TpmEnabled = false,
                f => f.TpmReady = false,
                f => { f.Uefi = false; f.SystemDiskGpt = false; },
                f => f.SecureBootCapable = false,
                f => f.SecureBootOn = false,
                f => { f.SecureBootOn = null; f.SystemDiskGpt = null; f.Sse42 = null; },
                f => { f.Is64Bit = false; f.LogicalProcessors = 1; f.CpuModel = 60; f.Sse42 = false; },
                f => { f.InstalledRamBytes = 2 * Thresholds.GiB; f.SystemDriveBytes = 50 * Thresholds.GiB; },
                f => f.SystemDriveBytes = 64 * Thresholds.GiB - 1,
            })
                all.AddRange(Win11Rules.Checks(Tweak(change)));
            return all;
        }

        public static void CheckWordsCoverEveryIdInTheSource()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "src", "WindowsUpgradeTool", "Core", "Preflight.cs"))) dir = dir.Parent;
            Assert.True(dir != null, "the sources are found above " + AppContext.BaseDirectory);
            var core = Path.Combine(dir.FullName, "src", "WindowsUpgradeTool", "Core");
            var ids = new[] { "Preflight.cs", "Win11Rules.cs" }
                .SelectMany(f => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(Path.Combine(core, f)), "(?<![.\\w])[Aa]dd\\(\"([a-z0-9-]+)\",")
                    .Cast<System.Text.RegularExpressions.Match>().Select(m => m.Groups[1].Value))
                .Distinct().OrderBy(i => i, StringComparer.Ordinal).ToList();
            Assert.Equal(string.Join(",", CheckWords.Ids.OrderBy(i => i, StringComparer.Ordinal)), string.Join(",", ids), "ids with window wording");
        }

        public static void CheckWordsSamplesReachEveryId()
        {
            var seen = CheckWordsSamples().Select(c => c.Id).Distinct().ToList();
            var missing = CheckWords.Ids.Except(seen).ToList();
            Assert.True(missing.Count == 0, "ids without a sample: " + string.Join(", ", missing));
            var unknown = seen.Except(CheckWords.Ids).ToList();
            Assert.True(unknown.Count == 0, "ids CheckWords doesn't list: " + string.Join(", ", unknown));
        }

        public static void CheckWordsAreFreeOfCommandsAndJargon()
        {
            foreach (var check in CheckWordsSamples())
            {
                var words = CheckWords.For(check);
                var text = words.Title + "\n" + words.Detail;
                var at = $"{check.Id} '{check.Title}' -> '{words.Title}' / '{words.Detail}'";
                Assert.True(words.Id == check.Id && words.Severity == check.Severity, "id and severity kept, so the fix stays: " + at);
                Assert.True(!string.IsNullOrWhiteSpace(words.Title), "a title: " + at);
                Assert.True(!words.Title.EndsWith(".", StringComparison.Ordinal), "the title is a heading (the main card adds the full stop): " + at);
                Assert.True(!System.Text.RegularExpressions.Regex.IsMatch(text, @"(^|\s|\()/[A-Za-z]"), "no command-line switch: " + at);
                Assert.True(!System.Text.RegularExpressions.Regex.IsMatch(text, @"KB\d"), "no KB numbers: " + at);
                foreach (var banned in CheckWordsBanned)
                    Assert.True(text.IndexOf(banned, StringComparison.Ordinal) < 0, $"no '{banned.Trim()}': " + at);
                Assert.True(text.IndexOf("ESU", StringComparison.Ordinal) < 0 || text.IndexOf("Extended Security Updates", StringComparison.Ordinal) >= 0,
                    "ESU is spelled out: " + at);
            }
        }

        public static void CheckWordsPinTheExamples()
        {
            CheckResult Words(string id, DeviceFacts d, MediaFacts m, PreflightOptions o = null) => CheckWords.For(Evaluate(d, m, o).Checks.Single(c => c.Id == id));
            var low = Device();
            low.SystemFreeBytes = Thresholds.GiB;
            var disk = Words("disk", low, Media());
            Assert.Equal($"Use {CheckFixes.Label(CheckFix.FreeUpSpace)} to make room on C:. Setup's temporary files go on another drive inside this device by themselves once one has 20 GB free.", disk.Detail, "disk");
            Assert.True(disk.Title.StartsWith("Not enough free space on C: (1.0 GB free", StringComparison.Ordinal), "sizes kept: " + disk.Title);
            Assert.Equal(CheckFix.FreeUpSpace, CheckFixes.For(disk), "the fix stays");

            var off = CheckWords.For(Win11Rules.Checks(Tweak(f => f.TpmEnabled = false)).Single(c => c.Id == "tpm"));
            Assert.Equal($"{CheckFixes.Label(CheckFix.EnableTpm)} switches it on; someone may need to confirm at the next start.", off.Detail, "TPM off");

            var encrypted = Device();
            encrypted.ThirdPartyEncryption = "Sophos SafeGuard";
            var encryption = Words("encryption", encrypted, Media());
            Assert.True(encryption.Detail.EndsWith($"{CheckFixes.Label(CheckFix.ChooseDrivers)} with the vendor's driver folder, or decrypt the disk first.", StringComparison.Ordinal),
                "encryption: " + encryption.Detail);
            Assert.Equal("Disk encrypted by Sophos SafeGuard", encryption.Title, "names kept");

            Assert.Equal("Home becomes Pro 22H2", Words("edition", Device("Core"), Media(), new PreflightOptions { HomeProKey = HomeKey }).Title, "Home");
            Assert.Equal("Pro stays Pro, moves to 22H2", Words("edition", Device(), Media()).Title, "Pro");
            Assert.Equal("Quick upgrade, one restart", Words("lane", Device("Professional", 19044, 2006), Media(enablement: true)).Title, "fast lane");

            var offline = Device();
            offline.KmsReachable = false;
            var kms = Words("kms", offline, Media());
            Assert.Equal("Can't reach the activation server", kms.Title, "activation server");
            Assert.Equal("Windows activates once on the company network or VPN.", kms.Detail, "activation server detail");

            var running = Words("inprogress", Device(), Media(), new PreflightOptions { InProgress = "Started 2026-11-18T10:00:00Z (Iso lane): Setup failed." });
            Assert.True(running.Detail.StartsWith("Started 2026-11-18T10:00:00Z: Setup failed. Let it finish", StringComparison.Ordinal), "when it started is kept: " + running.Detail);
        }

        public static void CheckWordsKeepTextTheyDontKnow()
        {
            var future = new CheckResult("future", Severity.Warn, "Something new", "Run /Fix later.");
            Assert.True(ReferenceEquals(future, CheckWords.For(future)), "an unknown id keeps its words");
            var older = new CheckResult("disk", Severity.Stop, "Low disk", "Older wording.");
            Assert.Equal("Low disk", CheckWords.For(older).Title, "older wording kept");
            var renamed = new CheckResult("uefi", Severity.Stop, "Boot mode is legacy", "Older wording.");
            Assert.True(ReferenceEquals(renamed, CheckWords.For(renamed)), "a known id with another title keeps its words");
            Assert.Equal(null, CheckWords.For(new CheckResult("os", Severity.Stop, null, null)).Title, "no title, no crash");
            Assert.Equal("Not running as administrator", CheckWords.For(new CheckResult("admin", Severity.Stop, "Not elevated", "")).Title, "admin");

            var stored = CheckWords.For(new ReadinessCheck { Id = "kms", Severity = "Warn", Title = "No KMS host reachable", Detail = "No answer." });
            Assert.True(stored.Severity == Severity.Warn && stored.Title == "Can't reach the activation server", "from readiness.json: " + stored.Title);
            Assert.Equal("", CheckWords.For(new ReadinessCheck()).Detail, "an empty record");
        }
    }
}
