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
    // Upgrade lock, timeline, security checks
    public static partial class Tests
    {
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
    }
}
