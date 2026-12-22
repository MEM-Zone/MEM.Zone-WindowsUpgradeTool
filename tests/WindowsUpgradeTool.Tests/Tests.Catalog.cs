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
    // Catalog (real responses captured from catalog.update.microsoft.com)
    public static partial class Tests
    {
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
            Assert.Equal("4.8.1", DismProgress.NetVersion("windows10.0-kb5128925-x64-ndp481_0a1b.msu"), ".NET 4.8.1 file");
            Assert.Equal("4.8", DismProgress.NetVersion("windows10.0-kb5128925-x64-ndp48_9c8d.msu"), ".NET 4.8 file");
            Assert.True(DismProgress.NetVersion("windows10.0-kb5136493-x64_11be.msu") == null, "not a .NET file");
            var net = new PackageEntry { Title = "2026-10 Cumulative Update for .NET Framework (KB5128925)", File = "windows10.0-kb5128925-x64-ndp481_0a1b.msu" };
            Assert.Equal("2026-10 Cumulative Update for .NET Framework (KB5128925), the .NET 4.8.1 file", net.Describe(), "the log says which .NET file");
            Assert.Equal("2026-11 Cumulative Update (KB5136493)",
                new PackageEntry { Title = "2026-11 Cumulative Update for Windows 10 Version 22H2 for x64-based Systems (KB5136493)", File = "windows10.0-kb5136493-x64_11be.msu" }.ShortName(), "LCU short name");
            Assert.Equal("2026-10 Cumulative Update for .NET Framework 3.5, 4.8 and 4.8.1 (KB5128925), .NET 4.8",
                new PackageEntry { Title = "2026-10 Cumulative Update for .NET Framework 3.5, 4.8 and 4.8.1 for Windows 10 Version 22H2 for x64 (KB5128925)", File = "windows10.0-kb5128925-x64-ndp48_9c8d.msu" }.ShortName(), ".NET short name");
            Assert.Equal("2026-11 Cumulative Update (KB5139999)",
                new PackageEntry { Title = "2026-11 Cumulative Update for Windows 11, version 26H2 for x64-based Systems (KB5139999)" }.ShortName(), "Windows 11 short name");
            Assert.Equal("KB5072653", new PackageEntry { Kb = "5072653" }.ShortName(), "no title");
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

        public static void KeptChecksHoldUntilSomethingChanges()
        {
            var boot = new DateTime(2026, 11, 26, 8, 0, 0, DateTimeKind.Utc);
            var checkedAt = boot.AddHours(2);
            bool Holds(DateTime now, DateTime lastBoot, string version = "3.25.0", string windows = "19045.7807") =>
                CheckCache.Holds(checkedAt, "3.25.0", "19045.7807", now, lastBoot, version, windows);
            Assert.True(Holds(checkedAt.AddHours(3), boot), "same day, same Windows, no restart");
            Assert.True(!Holds(checkedAt.AddHours(3), checkedAt.AddHours(1)), "restarted since");
            Assert.True(!Holds(checkedAt.AddHours(3), boot, windows: "19045.7850"), "an update installed");
            Assert.True(!Holds(checkedAt.AddHours(3), boot, version: "3.26.0"), "a newer tool");
            Assert.True(!Holds(checkedAt.AddDays(1), boot), "a day old: Microsoft's newest update may have changed");
            Assert.True(!Holds(checkedAt.AddHours(-1), boot), "checked in the future: the clock moved");
        }

        public static void EsuReasonsSayWhy()
        {
            Assert.True(EsuStatus.WhyNotActive(2, null, null, null).StartsWith("No Year 2 key is installed."), "no key");
            var noKeyBlocked = EsuStatus.WhyNotActive(2, null, null, new List<EndpointResult> { new EndpointResult { Host = "licensing.mp.microsoft.com", Ok = false, Status = "port closed" } });
            Assert.True(noKeyBlocked.StartsWith("No Year 2 key is installed.") && noKeyBlocked.Contains("licensing.mp.microsoft.com (port closed)"), "no key, and the network named: " + noKeyBlocked);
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
            Assert.Equal("StateFlags5432", CleanupRules.StateFlagsName(CleanupRules.SageSet), "fallback profile value");
            Assert.Equal("StateFlags0001", CleanupRules.StateFlagsName(1), "padded");
            foreach (var unsafeHandler in new[] { "Recycle Bin", "Windows ESD installation files", "DownloadsFolder", "User file versions", "Previous Installations" })
                Assert.True(!CleanupRules.VolumeCacheHandlers.Contains(unsafeHandler), unsafeHandler + " must not run");
        }

        public static void UpdatePickerTargetReleasesAndMonths()
        {
            Assert.True(UpdatePicker.TryParseMonth("2025-10", out var baseline) && baseline == UpdatePicker.EsuBaselineMonth, "2025-10 baseline");
            Assert.True(UpdatePicker.TryParseMonth("2026-03", out var mar) && mar == new DateTime(2026, 3, 1), "2026-03 valid");
            Assert.True(!UpdatePicker.TryParseMonth("2025-09", out _), "pre-baseline rejected");
            Assert.True(!UpdatePicker.TryParseMonth("2026-13", out _), "invalid month rejected");
            Assert.True(!UpdatePicker.TryParseMonth("abc", out _), "non-date rejected");
            Assert.True(!UpdatePicker.TryParseMonth("", out _), "empty rejected");
            Assert.True(!UpdatePicker.TryParseMonth(null, out _), "null rejected");

            var releases = UpdatePicker.AvailableTargetReleases(new DateTime(2026, 12, 15));
            Assert.Equal(UpdatePicker.ReleaseLatest, releases[0].Key, "first entry key is Latest");
            Assert.Equal("Latest available", releases[0].Value, "first entry label is Latest available");
            Assert.True(!releases.Any(r => r.Key == UpdatePicker.ReleaseIsoOnly), "does not contain ReleaseIsoOnly");
            Assert.Equal(16, releases.Count, "Latest + 15 months (2026-12 down to 2025-10)");
            foreach (var r in releases)
            {
                Assert.True(!r.Value.Contains("(") && !r.Value.Contains(")"), "no brackets in label: " + r.Value);
                Assert.True(r.Value.IndexOf("Cumulative", StringComparison.OrdinalIgnoreCase) < 0, "no Cumulative in label: " + r.Value);
            }
            Assert.Equal("19045.6456 · 2025-10 October", releases.Single(r => r.Key == "2025-10").Value, "2025-10 build-first label");
            Assert.Equal("19045.7058 · 2026-03 March", releases.Single(r => r.Key == "2026-03").Value, "2026-03 build-first label");
            Assert.Equal("19045.7943 · 2026-12 December", releases.Single(r => r.Key == "2026-12").Value, "2026-12 build-first label");

            var future = UpdatePicker.AvailableTargetReleases(new DateTime(2027, 2, 15));
            Assert.Equal("19045 · 2027-01 January", future.Single(r => r.Key == "2027-01").Value, "unknown future month falls back to 19045");

            Assert.Equal("Latest available", UpdatePicker.FormatReleaseShort(""), "short Latest");
            Assert.Equal("Offline", UpdatePicker.FormatReleaseShort("ISO"), "short Offline");
            Assert.Equal("19045.7058 · 2026-03 March", UpdatePicker.FormatReleaseShort("2026-03"), "short month");
        }
    }
}
