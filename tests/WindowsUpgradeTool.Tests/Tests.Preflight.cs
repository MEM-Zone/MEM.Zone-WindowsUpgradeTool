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
    // Preflight
    public static partial class Tests
    {
        private static PreflightReport Evaluate(DeviceFacts d, MediaFacts m, PreflightOptions o = null) =>
            Preflight.Evaluate(d, m, o ?? new PreflightOptions());

        private static bool Has(PreflightReport r, string id, Severity s) => r.Checks.Any(c => c.Id == id && c.Severity == s);

        public static void UpgradeWithoutDiagnostics()
        {
            var device = Device("Professional", 17763);
            var media = Media();
            device.MissingPrivileges = new List<string> { "SeBackupPrivilege" };
            var options = new PreflightOptions();
            var report = Preflight.Evaluate(device, media, options, launchOnly: true);
            Assert.True(report.CanProceed && report.Image != null, "selects a usable Setup image");
            Assert.True(!report.Checks.Any(c => c.Id == "privileges" || c.Id == "kms"), "omits device diagnostics");
            device.SetupRunning = true;
            media.HasSetupExe = false;
            report = Preflight.Evaluate(device, media, options, launchOnly: true);
            Assert.True(Has(report, "setup", Severity.Stop) && Has(report, "setuprunning", Severity.Stop), "launch prerequisites still block");
        }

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
            Assert.True(Has(Evaluate(Device("Professional", 19045, 6600), empty), "lane", Severity.Stop), "latest LCU without ESU key stops");
            empty.EsuKeyOnMedia = true;
            Assert.True(empty.HasUpdatesFor(6600), "behind the media's LCU with ESU");
            Assert.True(!empty.HasUpdatesFor(7100), "already past it");
            Assert.True(!Has(Evaluate(Device("Professional", 19045, 6600), empty), "lane", Severity.Stop), "behind the media's LCU proceeds");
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
    }
}

namespace WindowsUpgradeTool.Tests
{
    public static partial class Tests
    {
        public static void DiskHealthWarnsFromSmart()
        {
            var ok = DiskHealth.Parse("MODEL=Samsung SSD 980\r\nBUS=NVMe\r\nHEALTH=Healthy\r\nOPS=OK\r\nWEAR=3\r\nUNCORRECTED=0\r\n");
            Assert.Equal("Samsung SSD 980 (NVMe)", DiskHealth.Name(ok));
            Assert.Equal(0, DiskHealth.Problems(ok).Count, "healthy");
            Assert.Equal(null, DiskHealth.Parse(""), "no disk found");
            var failing = DiskHealth.Parse("MODEL=WDC\nBUS=SATA\nHEALTH=Warning\nOPS=Predictive Failure\nWEAR=\nUNCORRECTED=12\n");
            Assert.Equal("its health is Warning (Predictive Failure); 12 read errors it couldn't correct", string.Join("; ", DiskHealth.Problems(failing)));
            Assert.Equal(null, failing.Wear, "not an SSD");
            Assert.Equal("it's 95% worn", string.Join("; ", DiskHealth.Problems(new DiskHealthFacts { Health = "Healthy", Wear = 95 })));

            var d = Device("Professional", 17763);
            d.SystemDisk = ok;
            var pass = Evaluate(d, Media()).Checks.Single(c => c.Id == "disk-health");
            Assert.Equal(Severity.Pass, pass.Severity, "a healthy disk shows as passed");
            d.SystemDisk = failing;
            var warn = Evaluate(d, Media()).Checks.Single(c => c.Id == "disk-health");
            Assert.Equal(Severity.Warn, warn.Severity, "a failing disk warns");
            Assert.True(warn.Detail.StartsWith("WDC (SATA): its health is Warning"), warn.Detail);
            Assert.True(Evaluate(d, Media()).CanProceed, "it warns, never stops");
        }

        public static void UpgradeAnywayIgnoresOnlyRisks()
        {
            var report = new PreflightReport
            {
                Checks =
                {
                    new CheckResult("disk", Severity.Stop, "Not enough free space on C:", "Run cleanup."),
                    new CheckResult("power", Severity.Stop, "Running on battery", ""),
                    new CheckResult("admin", Severity.Stop, "Not elevated", ""),
                    new CheckResult("image", Severity.Stop, "No matching Windows image", ""),
                    new CheckResult("kms", Severity.Warn, "No KMS host reachable", ""),
                },
            };
            Assert.Equal(2, report.IgnoreRisks(), "risks ignored");
            Assert.Equal(Severity.Warn, report.Checks.Single(c => c.Id == "disk").Severity, "free space is a risk");
            Assert.Equal("Ignored for this upgrade. Run cleanup.", report.Checks.Single(c => c.Id == "disk").Detail);
            Assert.Equal("Ignored for this upgrade.", report.Checks.Single(c => c.Id == "power").Detail);
            Assert.Equal(Severity.Stop, report.Checks.Single(c => c.Id == "admin").Severity, "rights are not optional");
            Assert.Equal(Severity.Stop, report.Checks.Single(c => c.Id == "image").Severity, "no image, no upgrade");
            Assert.Equal(Severity.Warn, report.Checks.Single(c => c.Id == "kms").Severity, "warnings stay");
            Assert.Equal(0, report.IgnoreRisks(), "nothing left to ignore");
        }

        /// <summary>A new check id must say which probe Check Again runs for it; quick ones read fresh every time.</summary>
        public static void CheckAgainProbesTheCheckOwnGroup()
        {
            var quick = new HashSet<string>
            {
                "admin", "inprogress", "lock", "os", "oslevel", "edition", "ltsc", "media", "hash", "target", "arch", "setup", "image",
                "release", "lane", "prokey", "disk", "tempdrive", "setuprunning", "power",
            };
            foreach (var id in CheckWords.Ids)
                Assert.Equal(quick.Contains(id), CheckGroups.Of(id) == ProbeGroup.Quick, id + " is quick");
            Assert.Equal(ProbeGroup.Activation, CheckGroups.Of("kms"));
            Assert.Equal(ProbeGroup.Security, CheckGroups.Of("antivirus"));
            Assert.Equal(ProbeGroup.Health, CheckGroups.Of("reboot"));
            Assert.Equal(ProbeGroup.Win11, CheckGroups.Of("tpm"));
        }

        public static void PreflightPendingRebootShowsFlagsAndLastBoot()
        {
            var bootUtc = new DateTime(2026, 12, 20, 8, 15, 0, DateTimeKind.Utc);
            var expectedBoot = bootUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

            var cbs = Device();
            cbs.RebootPendingCbs = true;
            cbs.RebootPendingWu = false;
            cbs.LastBootUtc = bootUtc;
            var cbsCheck = Evaluate(cbs, Media()).Checks.Single(c => c.Id == "reboot");
            Assert.Equal(Severity.Stop, cbsCheck.Severity, "CBS pending reboot stops");
            Assert.True(cbsCheck.Detail.Contains("Windows servicing"), "CBS detail names Windows servicing: " + cbsCheck.Detail);
            Assert.True(!cbsCheck.Detail.Contains("Windows Update"), "CBS-only detail omits Windows Update: " + cbsCheck.Detail);
            Assert.True(cbsCheck.Detail.Contains(expectedBoot), "CBS detail includes formatted local boot time: " + cbsCheck.Detail);

            var cbsWords = CheckWords.For(cbsCheck);
            Assert.True(cbsWords.Detail.Contains("Windows servicing") && cbsWords.Detail.Contains(expectedBoot),
                "CheckWords preserves CBS reason and boot time: " + cbsWords.Detail);
            foreach (var banned in CheckWordsBanned)
                Assert.True(cbsWords.Title.IndexOf(banned, StringComparison.Ordinal) < 0 && cbsWords.Detail.IndexOf(banned, StringComparison.Ordinal) < 0,
                    $"no '{banned.Trim()}': {cbsWords.Title} / {cbsWords.Detail}");

            var both = Device();
            both.RebootPendingCbs = true;
            both.RebootPendingWu = true;
            both.LastBootUtc = bootUtc;
            var bothCheck = Evaluate(both, Media()).Checks.Single(c => c.Id == "reboot");
            Assert.Equal(Severity.Stop, bothCheck.Severity, "CBS and WU pending reboot stops");
            Assert.True(bothCheck.Detail.Contains("Windows servicing and Windows Update"), "both detail names both flags: " + bothCheck.Detail);
            Assert.True(bothCheck.Detail.Contains("require a restart"), "both detail uses plural verb: " + bothCheck.Detail);
            Assert.True(bothCheck.Detail.Contains(expectedBoot), "both detail includes formatted local boot time: " + bothCheck.Detail);

            var bothWords = CheckWords.For(bothCheck);
            Assert.True(bothWords.Detail.Contains("Windows servicing and Windows Update") && bothWords.Detail.Contains(expectedBoot),
                "CheckWords preserves both flags and boot time: " + bothWords.Detail);
            foreach (var banned in CheckWordsBanned)
                Assert.True(bothWords.Title.IndexOf(banned, StringComparison.Ordinal) < 0 && bothWords.Detail.IndexOf(banned, StringComparison.Ordinal) < 0,
                    $"no '{banned.Trim()}': {bothWords.Title} / {bothWords.Detail}");

            Assert.Equal("Windows Update", Preflight.PendingRebootFlags(new DeviceFacts { RebootPendingWu = true }), "WU-only flag text");
        }
    }
}
