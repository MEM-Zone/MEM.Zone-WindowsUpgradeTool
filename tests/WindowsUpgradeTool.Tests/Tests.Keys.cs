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
    // Keys and ESU blob
    public static partial class Tests
    {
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
            Assert.Equal("old-lcu.msu", string.Join(",", EsuRefresh.ReplacedFiles(dropped, swapped)), "the replaced download goes");
            Assert.Equal(0, EsuRefresh.ReplacedFiles(onMedia.Packages, swapped).Count(f => f != "old-lcu.msu"), "a file the ISO still carries stays");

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
    }
}
