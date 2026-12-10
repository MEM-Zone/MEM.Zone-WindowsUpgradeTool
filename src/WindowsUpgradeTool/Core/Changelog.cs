using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace WindowsUpgradeTool.Core
{
    public sealed class ChangelogGroup
    {
        /// <summary>"Added", "Changed", "Fixed"; empty for what stands before the first heading.</summary>
        public string Title { get; set; }
        public List<string> Items { get; set; } = new List<string>();
    }

    public sealed class ChangelogVersion
    {
        public string Version { get; set; }
        /// <summary>"2026-12-10"; empty without one.</summary>
        public string Date { get; set; }
        public List<ChangelogGroup> Groups { get; set; } = new List<ChangelogGroup>();
    }

    /// <summary>
    /// CHANGELOG.md (Keep a Changelog) as the window shows it: the one compiled into the tool for About, and the one in a
    /// release's signed manifest before an update.
    /// </summary>
    public static class Changelog
    {
        /// <summary>Newest first, as written. Unreleased changes and link definitions are left out.</summary>
        public static List<ChangelogVersion> Parse(string markdown)
        {
            var versions = new List<ChangelogVersion>();
            ChangelogVersion version = null;
            ChangelogGroup group = null;
            bool inItem = false;
            foreach (var raw in (markdown ?? "").Replace("\r", "").Split('\n'))
            {
                var line = raw.TrimEnd();
                if (line.StartsWith("## ", StringComparison.Ordinal))
                {
                    var heading = Regex.Match(line, @"^## \[?v?(\d+\.\d+\.\d+)\]?(?:\s+[-–—]\s+(\d{4}-\d{2}-\d{2}))?");
                    version = heading.Success ? new ChangelogVersion { Version = heading.Groups[1].Value, Date = heading.Groups[2].Value } : null;
                    group = null;
                    if (version != null) versions.Add(version);
                }
                else if (version == null || Regex.IsMatch(line, @"^\[[^\]]+\]:\s")) inItem = false;
                else if (line.StartsWith("### ", StringComparison.Ordinal)) version.Groups.Add(group = new ChangelogGroup { Title = line.Substring(4).Trim() });
                else if (line.Trim().Length == 0) inItem = false;
                else
                {
                    if (group == null) version.Groups.Add(group = new ChangelogGroup { Title = "" });
                    bool starts = line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal);
                    var text = Plain(starts ? line.Substring(2) : line.Trim());
                    // A wrapped line belongs to the item above it.
                    if (!starts && inItem) group.Items[group.Items.Count - 1] += " " + text;
                    else group.Items.Add(text);
                    inItem = true;
                }
            }
            return versions.Where(v => v.Groups.Any(g => g.Items.Count > 0)).ToList();
        }

        /// <summary>What an update brings: every version newer than the installed one, up to the release itself.</summary>
        public static List<ChangelogVersion> Between(IEnumerable<ChangelogVersion> versions, string installed, string release) =>
            versions.Where(v => Updates.Newer(v.Version, installed) && !Updates.Newer(v.Version, release)).ToList();

        /// <summary>The changelog this tool was built with.</summary>
        public static List<ChangelogVersion> Own()
        {
            using (var stream = typeof(Changelog).Assembly.GetManifestResourceStream("CHANGELOG.md"))
            using (var reader = new StreamReader(stream))
                return Parse(reader.ReadToEnd());
        }

        private static string Plain(string text) =>
            Regex.Replace(Regex.Replace(text, @"\[([^\]]+)\]\([^)]+\)", "$1"), @"\*\*|`", "").Trim();
    }
}
