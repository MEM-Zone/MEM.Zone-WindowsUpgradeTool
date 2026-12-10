using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Tests
{
    public static partial class Tests
    {
        public static void ChangelogReadsKeepAChangelog()
        {
            var versions = Changelog.Parse("# Changelog\r\n\r\nIntro.\r\n\r\n## [Unreleased]\r\n\r\n- Not yet\r\n\r\n## [3.42.0] - 2026-12-12\r\n\r\n### Added\r\n\r\n" +
                                           "- One **bold** `code` [link](https://x.example)\r\n  that wraps\r\n- Two\r\n\r\n### Fixed\r\n\r\n- Three\r\n\r\n" +
                                           "## 3.41.0 — 2026-12-10\r\n\r\nFirst words.\r\n\r\n## [3.40.0]\r\n\r\n- Old\r\n\r\n[3.42.0]: https://x.example/compare\r\n");
            Assert.Equal("3.42.0,3.41.0,3.40.0", string.Join(",", versions.Select(v => v.Version)), "unreleased changes aren't a version");
            Assert.Equal("2026-12-12,2026-12-10,", string.Join(",", versions.Select(v => v.Date)));
            Assert.Equal("Added,Fixed", string.Join(",", versions[0].Groups.Select(g => g.Title)));
            Assert.Equal("One bold code link that wraps", versions[0].Groups[0].Items[0], "marks go, a wrapped line joins its item");
            Assert.Equal(2, versions[0].Groups[0].Items.Count);
            Assert.Equal("First words.", versions[1].Groups[0].Items[0], "text without a heading");
            Assert.Equal("Old", string.Join("|", versions[2].Groups.SelectMany(g => g.Items)), "link definitions aren't changes");
            Assert.Equal(0, Changelog.Parse(null).Count);

            Assert.Equal("3.42.0,3.41.0", string.Join(",", Changelog.Between(versions, "3.40.0", "3.42.0").Select(v => v.Version)), "every version skipped");
            Assert.Equal("3.41.0", string.Join(",", Changelog.Between(versions, "3.40.0", "3.41.0").Select(v => v.Version)), "nothing beyond the release");
        }

        /// <summary>A version without its changes can't be released: About and the update dialog show them.</summary>
        public static void ChangelogCoversTheVersion()
        {
            var root = RepositoryRoot();
            var version = Regex.Match(File.ReadAllText(Path.Combine(root, "src", "WindowsUpgradeTool", "WindowsUpgradeTool.csproj")), @"<Version>([^<]+)</Version>").Groups[1].Value;
            var versions = Changelog.Parse(File.ReadAllText(Path.Combine(root, "CHANGELOG.md")));
            Assert.Equal(version, versions[0].Version, "CHANGELOG.md starts with the project's version");
            Assert.True(versions[0].Date.Length > 0, "with its date");
            Assert.True(versions.Zip(versions.Skip(1), (a, b) => Updates.Newer(a.Version, b.Version)).All(newer => newer), "newest first");
        }
    }
}
