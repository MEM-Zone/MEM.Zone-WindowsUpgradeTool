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
    // Windows 11 Catalog and media (real responses captured from catalog.update.microsoft.com, 2026-11-18)
    public static partial class Tests
    {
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
    }
}
