using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;

namespace Win10Upgrade.Core
{
    public sealed class CatalogEntry
    {
        public string UpdateId { get; set; }
        public string Title { get; set; }
        public DateTime LastUpdated { get; set; }
        public string Kb { get; set; }

        public override string ToString() => $"{Title} [{LastUpdated:yyyy-MM-dd}]";
    }

    /// <summary>Parses Microsoft Update Catalog HTML. The Catalog has no API, so this follows the page markup and may break.</summary>
    public static class CatalogParser
    {
        private static readonly Regex Link = new Regex(
            @"<a id='(?<id>[0-9a-f\-]{36})_link'[^>]*>\s*(?<title>.*?)\s*</a>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex KbNumber = new Regex(@"\(KB(?<kb>\d+)\)", RegexOptions.CultureInvariant);

        private static readonly Regex DownloadUrl = new Regex(
            @"downloadInformation\[\d+\]\.files\[\d+\]\.url\s*=\s*'(?<url>[^']+)'",
            RegexOptions.CultureInvariant);

        public static List<CatalogEntry> ParseSearch(string html)
        {
            var entries = new List<CatalogEntry>();
            foreach (Match m in Link.Matches(html ?? ""))
            {
                var id = m.Groups["id"].Value;
                var title = WebUtility.HtmlDecode(m.Groups["title"].Value).Trim();
                var dateMatch = Regex.Match(html, Regex.Escape(id) + @"_C4_R\d+"">\s*(?<d>[0-9/]+)\s*</td>");
                var kb = KbNumber.Match(title);
                entries.Add(new CatalogEntry
                {
                    UpdateId = id,
                    Title = title,
                    LastUpdated = dateMatch.Success
                        ? DateTime.ParseExact(dateMatch.Groups["d"].Value, "M/d/yyyy", CultureInfo.InvariantCulture)
                        : DateTime.MinValue,
                    Kb = kb.Success ? kb.Groups["kb"].Value : null,
                });
            }
            return entries;
        }

        public static List<string> ParseDownloadUrls(string html) =>
            DownloadUrl.Matches(html ?? "").Cast<Match>().Select(m => m.Groups["url"].Value).Distinct().ToList();

        public static string DownloadRequestBody(string updateId) =>
            "updateIDs=" + Uri.EscapeDataString(
                "[{\"size\":0,\"languages\":\"\",\"uidInfo\":\"" + updateId + "\",\"updateID\":\"" + updateId + "\"}]");
    }

    public static class UpdatePicker
    {
        public static string LcuQuery(DateTime month, string arch) =>
            $"{month:yyyy-MM} Cumulative Update for Windows 10 Version 22H2 for {arch}";

        public static string DotNetQuery(DateTime month, string arch) =>
            $"{month:yyyy-MM} Cumulative Update for .NET Framework 3.5, 4.8 and 4.8.1 for Windows 10 Version 22H2 for {arch}";

        /// <summary>Monthly or out-of-band LCU; excludes Dynamic, Preview and .NET titles.</summary>
        public static CatalogEntry LatestLcu(IEnumerable<CatalogEntry> entries, string arch)
        {
            var pattern = new Regex(@"^\d{4}-\d{2} Cumulative Update for Windows 10 Version 22H2 for " + Regex.Escape(arch) + @"-based Systems \(KB\d+\)$",
                RegexOptions.CultureInvariant);
            return entries.Where(e => pattern.IsMatch(e.Title)).OrderByDescending(e => e.LastUpdated).FirstOrDefault();
        }

        public static CatalogEntry LatestDotNet(IEnumerable<CatalogEntry> entries, string arch)
        {
            var pattern = new Regex(@"^\d{4}-\d{2} Cumulative Update for \.NET Framework 3\.5, 4\.8 and 4\.8\.1 for Windows 10 Version 22H2 for " + Regex.Escape(arch) + @" \(KB\d+\)$",
                RegexOptions.CultureInvariant);
            return entries.Where(e => pattern.IsMatch(e.Title)).OrderByDescending(e => e.LastUpdated).FirstOrDefault();
        }

        /// <summary>A specific KB for Windows 10 22H2 on this architecture, never the "Dynamic" variant.</summary>
        public static CatalogEntry ByKb(IEnumerable<CatalogEntry> entries, string kb, string arch) =>
            entries.Where(e => e.Kb == kb
                               && e.Title.IndexOf("Windows 10 Version 22H2 for " + arch + "-based Systems", StringComparison.Ordinal) >= 0
                               && e.Title.IndexOf("Dynamic", StringComparison.Ordinal) < 0)
                   .OrderByDescending(e => e.LastUpdated)
                   .FirstOrDefault();

        /// <summary>Entries of <paramref name="found"/> whose role <paramref name="index"/> doesn't have yet; a role can have several files.</summary>
        public static List<PackageEntry> MissingRoles(PackageIndex index, PackageIndex found, bool noDotNet)
        {
            var present = new HashSet<string>(index.Packages.Select(p => p.Role));
            return found.Packages.Where(e => !present.Contains(e.Role) && !(noDotNet && e.Role == PackageRoles.DotNet)).ToList();
        }

        private static readonly Regex KbInFileName = new Regex(@"kb(?<kb>\d{6,8})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static string KbFromFileName(string fileName)
        {
            var m = KbInFileName.Match(fileName ?? "");
            return m.Success ? m.Groups["kb"].Value : null;
        }

        /// <summary>
        /// Folder fallback without updates.json: fixed roles by KB, .NET packages by "ndp" in the name, and the largest
        /// remaining windows10.0 MSU as the latest LCU.
        /// </summary>
        public static PackageIndex ClassifyFolder(IEnumerable<KeyValuePair<string, long>> msuFilesWithSize)
        {
            var index = new PackageIndex();
            var rest = new List<KeyValuePair<string, long>>();
            foreach (var file in msuFilesWithSize)
            {
                var name = System.IO.Path.GetFileName(file.Key);
                var kb = KbFromFileName(name);
                string role = null;
                if (kb == Thresholds.BaseLcuKb) role = PackageRoles.BaseLcu;
                else if (kb == Thresholds.EsuPrepKb) role = PackageRoles.EsuPrep;
                else if (kb == Thresholds.EnablementKb) role = PackageRoles.Enablement;
                else if (name.IndexOf("ndp", StringComparison.OrdinalIgnoreCase) >= 0) role = PackageRoles.DotNet;
                if (role != null) index.Packages.Add(new PackageEntry { Role = role, Kb = kb, File = name, Title = name });
                else if (name.StartsWith("windows10.0-kb", StringComparison.OrdinalIgnoreCase)) rest.Add(file);
            }
            var latest = rest.OrderByDescending(f => f.Value).FirstOrDefault();
            if (latest.Key != null)
            {
                var name = System.IO.Path.GetFileName(latest.Key);
                index.Packages.Add(new PackageEntry { Role = PackageRoles.LatestLcu, Kb = KbFromFileName(name), File = name, Title = name });
            }
            return index;
        }
    }
}
