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
    // Results, sticks and shares
    public static partial class Tests
    {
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

        public static void StatusTextUsesLaneAwareLabels()
        {
            Assert.True(StatusText.IsUpdateLane("FinishOnly"), "FinishOnly is update lane");
            Assert.True(StatusText.IsUpdateLane("finishonly"), "update lane check is case-insensitive");
            Assert.True(!StatusText.IsUpdateLane("Iso"), "Iso is upgrade lane");
            Assert.True(!StatusText.IsUpdateLane("Fast"), "Fast is upgrade lane");
            Assert.True(!StatusText.IsUpdateLane(null), "null lane is upgrade lane");

            Assert.Equal("Update", StatusText.ActionName("FinishOnly"), "update ActionName");
            Assert.Equal("Upgrade", StatusText.ActionName("Iso"), "Iso ActionName");
            Assert.Equal("Upgrade", StatusText.ActionName("Fast"), "Fast ActionName");

            Assert.Equal("Updated from", StatusText.FromLabel("FinishOnly"), "update FromLabel");
            Assert.Equal("Upgraded from", StatusText.FromLabel("Iso"), "Iso FromLabel");
            Assert.Equal("Upgraded from", StatusText.FromLabel("Fast"), "Fast FromLabel");

            Assert.Equal("Updated", StatusText.Label("Success", "FinishOnly"), "FinishOnly Success label");
            Assert.Equal("Updated, not finished", StatusText.Label("Partial", "FinishOnly"), "FinishOnly Partial label");
            Assert.Equal("Updating", StatusText.Label("InProgress", "FinishOnly"), "FinishOnly InProgress label");
            Assert.Equal("Updating", StatusText.Label("Upgrading", "FinishOnly"), "FinishOnly Upgrading label");
            Assert.Equal("Update failed", StatusText.Label("Failed", "FinishOnly"), "FinishOnly Failed label");
            Assert.Equal("Ready to update", StatusText.Label("Ready", "FinishOnly"), "FinishOnly Ready label");
            Assert.Equal("Can't update yet", StatusText.Label("Blocked", "FinishOnly"), "FinishOnly Blocked label");

            Assert.Equal("Upgraded", StatusText.Label("Success", "Iso"), "Iso Success label");
            Assert.Equal("Upgrading", StatusText.Label("InProgress", "Fast"), "Fast InProgress label");
            Assert.Equal("Failed", StatusText.Label("Failed", "Iso"), "Iso Failed label");

            Assert.Equal("Updated", StatusText.DetailTitle("Success", "FinishOnly"), "FinishOnly Success detail title");
            Assert.Equal("Updating", StatusText.DetailTitle("Running", "FinishOnly"), "FinishOnly Running detail title");
            Assert.Equal("Update failed", StatusText.DetailTitle("Failed", "FinishOnly"), "FinishOnly Failed detail title");
            Assert.Equal("Upgraded", StatusText.DetailTitle("Success", "Iso"), "Iso Success detail title");
            Assert.Equal("Upgrading", StatusText.DetailTitle("InProgress", "Fast"), "Fast InProgress detail title");
            Assert.Equal("The upgrade failed", StatusText.DetailTitle("Failed", "Iso"), "Iso Failed detail title");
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

        public static void NullSafetyForDeserializedCollections()
        {
            var now = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
            var emptyPending = new PendingDevices { Devices = null };
            Assert.True(emptyPending.Find("PC1") == null, "Find with null Devices");
            Assert.True(!emptyPending.Overdue("PC1", now), "Overdue with null Devices");
            emptyPending.Remove("PC1");
            emptyPending.DropOld(now);
            emptyPending.Add("PC1", null, now);
            Assert.True(emptyPending.Find("PC1") != null, "Add initializes null Devices");

            var sparsePending = new PendingDevices
            {
                Devices = new List<PendingDevice>
                {
                    null,
                    new PendingDevice { Computer = null, Name = "PC2", Offline = true, StartedUtc = "2026-12-20T00:00:00Z" },
                },
            };
            Assert.True(sparsePending.Find("PC1") == null, "Find skips null entry and null Computer");
            Assert.True(sparsePending.Find(null) == null, "Find does not match null against null Computer");
            Assert.True(!sparsePending.Overdue("PC1", now), "Overdue skips null entry and null Computer");
            Assert.True(!sparsePending.Overdue(null, now), "Overdue does not match null against null Computer");
            Assert.True(sparsePending.Overdue("PC2", now), "Overdue still matches Name when Computer is null");
            sparsePending.Remove("PC1");
            sparsePending.DropOld(now);
            Assert.Equal(1, sparsePending.Devices.Count, "DropOld removes null entry and keeps recent valid entry");

            var emptyDeleted = new DeletedDevices { Devices = null };
            Assert.True(!emptyDeleted.Covers("PC1", now), "Covers with null Devices");
            emptyDeleted.Take(null);
            emptyDeleted.Take(new DeletedDevices { Devices = null });
            Assert.True(!emptyDeleted.Covers(null, now), "Covers with null computer");
            emptyDeleted.Add("PC1", now);
            Assert.True(emptyDeleted.Covers("PC1", now), "Add initializes null Devices");

            var targetDeleted = new DeletedDevices { Devices = null };
            targetDeleted.Take(emptyDeleted);
            Assert.True(targetDeleted.Covers("PC1", now), "Take initializes null Devices");

            var manifest = new MediaManifest
            {
                EsuUpdates = new List<PackageEntry>
                {
                    null,
                    new PackageEntry { Role = PackageRoles.LatestLcu, Ubr = 6456 },
                },
            };
            Assert.Equal(6456, EsuStatus.NewestIn(manifest).Ubr, "NewestIn skips null entry in EsuUpdates");
        }
    }
}
