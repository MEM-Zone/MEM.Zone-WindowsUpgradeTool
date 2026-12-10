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
    // Parsers
    public static partial class Tests
    {
        public static void ServicingLogShowsTheInstallsProgress()
        {
            const string at = "2026-11-26 10:02:33, Info                  CBS    ";
            Assert.Equal(54, ServicingLog.Percent(at + "Progress: UI message updated. Operation type: Update. Stage: 1 out of 1. Percent progress: 54.").Value, "one stage");
            Assert.Equal(75, ServicingLog.Percent(at + "Progress: UI message updated. Operation type: Update. Stage: 2 out of 2. Percent progress: 50.").Value, "second of two stages");
            Assert.Equal(20, ServicingLog.Percent(at + "Percent progress: 20.").Value, "no stage");
            Assert.True(ServicingLog.Percent(at + "Exec: Processing started.  Client: WusaSession") == null, "other lines");
            Assert.True(DismActivity.Describe(TimeSpan.FromSeconds(12), image: false) == "Windows is working · last activity 12 s ago", "this Windows");
            Assert.True(DismActivity.Describe(TimeSpan.FromMinutes(20), image: false).EndsWith("so let it finish"), "this Windows can't be stopped");
            Assert.True(DismActivity.Describe(TimeSpan.FromMinutes(20)).EndsWith("discards the mounted image"), "an image can be");
        }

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
    }
}
