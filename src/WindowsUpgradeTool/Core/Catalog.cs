using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;

namespace WindowsUpgradeTool.Core
{
    public sealed class CatalogEntry
    {
        public string UpdateId { get; set; }
        public string Title { get; set; }
        public DateTime LastUpdated { get; set; }
        public string Kb { get; set; }
        /// <summary>The Products column, which alone tells a Setup Dynamic Update from a Safe OS one.</summary>
        public string Products { get; set; }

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
                var products = Regex.Match(html, Regex.Escape(id) + @"_C2_R\d+"">\s*(?<p>[^<]*?)\s*</td>");
                var kb = KbNumber.Match(title);
                entries.Add(new CatalogEntry
                {
                    UpdateId = id,
                    Title = title,
                    LastUpdated = dateMatch.Success && DateTime.TryParseExact(dateMatch.Groups["d"].Value, "M/d/yyyy",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var updated)
                        ? updated
                        : DateTime.MinValue,
                    Kb = kb.Success ? kb.Groups["kb"].Value : null,
                    Products = products.Success ? WebUtility.HtmlDecode(products.Groups["p"].Value) : "",
                });
            }
            return entries;
        }

        /// <summary>An update's Description on its details page (ScopedViewInline.aspx); null when the page has none.</summary>
        public static string ParseDescription(string html)
        {
            var m = Regex.Match(html ?? "", @"id=""ScopedViewHandler_desc"">(?<d>.*?)</span>", RegexOptions.Singleline | RegexOptions.CultureInvariant);
            return m.Success ? System.Net.WebUtility.HtmlDecode(m.Groups["d"].Value).Trim() : null;
        }

        public static List<string> ParseDownloadUrls(string html) =>
            DownloadUrl.Matches(html ?? "").Cast<Match>().Select(m => m.Groups["url"].Value).Distinct().ToList();

        public static string DownloadRequestBody(string updateId) =>
            "updateIDs=" + Uri.EscapeDataString(
                "[{\"size\":0,\"languages\":\"\",\"uidInfo\":\"" + updateId + "\",\"updateID\":\"" + updateId + "\"}]");
    }

    /// <summary>
    /// KB5015684 can't be found by searching the Catalog, but Microsoft's download server still serves its packages
    /// (published 25 July 2022). Like every download, it's checked against the SHA-1 in its file name.
    /// </summary>
    public static class EnablementPackage
    {
        public const string Title = "Feature update to Windows 10 22H2 via enablement package (KB5015684)";

        /// <summary>Null for ARM64: no Microsoft download is known, so its MSU comes from a folder.</summary>
        public static string Url(string arch)
        {
            switch (arch)
            {
                case "x64": return "https://catalog.s.download.windowsupdate.com/c/upgr/2022/07/windows10.0-kb5015684-x64_523c039b86ca98f2d818c4e6706e2cc94b634c4a.msu";
                case "x86": return "https://catalog.s.download.windowsupdate.com/c/upgr/2022/07/windows10.0-kb5015684-x86_556015f4260dd75ca30b3e84484ea5b3ec97fa08.msu";
                default: return null;
            }
        }
    }

    public static class UpdatePicker
    {
        public const string ReleaseLatest = "";
        public const string ReleaseIsoOnly = "ISO";
        public static readonly DateTime EsuBaselineMonth = new DateTime(2025, 10, 1);

        /// <summary>Published Windows 10 22H2 monthly baseline and ESU OS build numbers, keyed by "yyyy-MM".</summary>
        public static readonly IReadOnlyDictionary<string, string> KnownWin10Builds =
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["2025-10"] = "19045.6456",
                ["2025-11"] = "19045.6575",
                ["2025-12"] = "19045.6691",
                ["2026-01"] = "19045.6812",
                ["2026-02"] = "19045.6937",
                ["2026-03"] = "19045.7058",
                ["2026-04"] = "19045.7184",
                ["2026-05"] = "19045.7291",
                ["2026-06"] = "19045.7417",
                ["2026-07"] = "19045.7548",
                ["2026-08"] = "19045.7663",
                ["2026-09"] = "19045.7727",
                ["2026-10"] = "19045.7811",
                ["2026-11"] = "19045.7850",
                ["2026-12"] = "19045.7943",
            };

        /// <summary>Official OS build string for a Windows 10 22H2 release month ("yyyy-MM"), or "19045" for unknown future months.</summary>
        public static string BuildForMonth(string yyyyMm) =>
            !string.IsNullOrEmpty(yyyyMm) && KnownWin10Builds.TryGetValue(yyyyMm, out var build) ? build : "19045";

        /// <summary>Parses an exact "yyyy-MM" month (2025-10 through 2035) into the first day of that month.</summary>
        public static bool TryParseMonth(string value, out DateTime month)
        {
            month = default;
            if (string.IsNullOrEmpty(value)) return false;
            if (!DateTime.TryParseExact(value, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                return false;
            var first = new DateTime(parsed.Year, parsed.Month, 1);
            if (first < EsuBaselineMonth || first.Year > 2035) return false;
            month = first;
            return true;
        }

        /// <summary>Target release options: Latest available, then each month from <paramref name="today"/> down to October 2025.</summary>
        public static List<KeyValuePair<string, string>> AvailableTargetReleases(DateTime today)
        {
            var list = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>(ReleaseLatest, "Latest available"),
            };
            var start = new DateTime(today.Year, today.Month, 1);
            for (var m = start; m >= EsuBaselineMonth; m = m.AddMonths(-1))
            {
                var key = m.ToString("yyyy-MM", CultureInfo.InvariantCulture);
                var label = $"{BuildForMonth(key)} · {key} {m.ToString("MMMM", CultureInfo.InvariantCulture)}";
                list.Add(new KeyValuePair<string, string>(key, label));
            }
            return list;
        }

        /// <summary>Short display label for a release setting ("", "ISO", or "yyyy-MM").</summary>
        public static string FormatReleaseShort(string value)
        {
            if (string.IsNullOrEmpty(value)) return "Latest available";
            if (string.Equals(value, ReleaseIsoOnly, StringComparison.OrdinalIgnoreCase)) return "Offline";
            if (TryParseMonth(value, out var m))
            {
                var key = m.ToString("yyyy-MM", CultureInfo.InvariantCulture);
                return $"{BuildForMonth(key)} · {key} {m.ToString("MMMM", CultureInfo.InvariantCulture)}";
            }
            return value;
        }

        public static string LcuQuery(DateTime month, string arch) =>
            $"{month:yyyy-MM} Cumulative Update for Windows 10 Version 22H2 for {arch}";

        public static string DotNetQuery(DateTime month, string arch) =>
            $"{month:yyyy-MM} Cumulative Update for .NET Framework 3.5, 4.8 and 4.8.1 for Windows 10 Version 22H2 for {arch}";

        /// <summary>Monthly or out-of-band LCU; excludes Dynamic, Preview and .NET titles.</summary>
        public static CatalogEntry LatestLcu(IEnumerable<CatalogEntry> entries, string arch)
        {
            var pattern = new Regex(@"^\d{4}-\d{2} Cumulative Update for Windows 10 Version 22H2 for " + Regex.Escape(arch) + @"-based Systems \(KB\d+\)$",
                RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
            return UpdatePicker.Newest(entries.Where(e => pattern.IsMatch(e.Title)));
        }

        /// <summary>"2026-11" from a title that starts with its release month; "" otherwise. Sorts newest first as text.</summary>
        public static string TitleMonth(CatalogEntry e) =>
            e.Title != null && e.Title.Length >= 7 && char.IsDigit(e.Title[0]) && e.Title[4] == '-' ? e.Title.Substring(0, 7) : "";

        /// <summary>
        /// Newest by the month in the title, then by KB: Patch Tuesday's update and an out-of-band one share a month, and the
        /// later release has the higher KB. LastUpdated comes last, because it moves whenever Microsoft re-publishes an entry.
        /// </summary>
        internal static CatalogEntry Newest(IEnumerable<CatalogEntry> entries) => NewestFirst(entries).FirstOrDefault();

        internal static IOrderedEnumerable<CatalogEntry> NewestFirst(IEnumerable<CatalogEntry> entries) =>
            entries.OrderByDescending(TitleMonth).ThenByDescending(KbNumber).ThenByDescending(e => e.LastUpdated);

        /// <summary>The KB as a number, so KB10000000 sorts after KB5000000; 0 when there's none.</summary>
        public static long KbNumber(CatalogEntry e) =>
            long.TryParse(e?.Kb, NumberStyles.None, CultureInfo.InvariantCulture, out var kb) ? kb : 0;

        public static string DynamicUpdateQuery(string arch) => $"Dynamic Update for Windows 10 Version 22H2 for {arch}";

        /// <summary>
        /// Newest Setup or Safe OS Dynamic Update. Both share one title; Safe OS lists "Windows Safe OS Dynamic Update" among its
        /// products. Microsoft: use the most recent published version of each, even when older than the cumulative update.
        /// </summary>
        public static CatalogEntry LatestDynamicUpdate(IEnumerable<CatalogEntry> entries, string arch, bool safeOs) =>
            DynamicUpdates(entries, arch, safeOs).FirstOrDefault();

        /// <summary>
        /// Windows 10's Setup and Safe OS Dynamic Updates share their title. Microsoft tells them apart by Title, Product and
        /// Description (Update Windows installation media with Dynamic Update): Setup is "Windows 10 and later Dynamic
        /// Update" with SetupUpdate, Safe OS is "Windows Safe OS Dynamic Update" with ComponentUpdate. These are the
        /// candidates by title and product, newest first; <see cref="DescribesDynamicUpdate"/> checks the description.
        /// </summary>
        public static List<CatalogEntry> DynamicUpdates(IEnumerable<CatalogEntry> entries, string arch, bool safeOs)
        {
            var pattern = new Regex(@"^\d{4}-\d{2} Dynamic Update for Windows 10 Version 22H2 for " + Regex.Escape(arch) + @"-based Systems \(KB\d+\)$",
                RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
            return UpdatePicker.NewestFirst(entries.Where(e => pattern.IsMatch(e.Title) && (e.Products ?? "").Contains("Safe OS") == safeOs)).ToList();
        }

        /// <summary>The Catalog's description starts with the kind: "SetupUpdate:" or "ComponentUpdate:" (Safe OS).</summary>
        public static bool DescribesDynamicUpdate(string description, bool safeOs) =>
            (description ?? "").TrimStart().StartsWith(safeOs ? "ComponentUpdate" : "SetupUpdate", StringComparison.OrdinalIgnoreCase);

        public static CatalogEntry LatestDotNet(IEnumerable<CatalogEntry> entries, string arch)
        {
            var pattern = new Regex(@"^\d{4}-\d{2} Cumulative Update for \.NET Framework 3\.5, 4\.8 and 4\.8\.1 for Windows 10 Version 22H2 for " + Regex.Escape(arch) + @" \(KB\d+\)$",
                RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
            return UpdatePicker.Newest(entries.Where(e => pattern.IsMatch(e.Title)));
        }

        /// <summary>A specific KB for Windows 10 22H2 on this architecture, never the "Dynamic" variant.</summary>
        public static CatalogEntry ByKb(IEnumerable<CatalogEntry> entries, string kb, string arch) =>
            entries.Where(e => e.Kb == kb
                               && e.Title.IndexOf("Windows 10 Version 22H2 for " + arch + "-based Systems", StringComparison.OrdinalIgnoreCase) >= 0
                               && e.Title.IndexOf("Dynamic", StringComparison.Ordinal) < 0)
                   .OrderByDescending(e => e.LastUpdated)
                   .FirstOrDefault();

        /// <summary>Entries of <paramref name="found"/> whose role <paramref name="index"/> doesn't have yet; a role can have several files.</summary>
        public static List<PackageEntry> MissingRoles(PackageIndex index, PackageIndex found, bool noDotNet)
        {
            var present = new HashSet<string>(index.Packages.Select(p => p.Role));
            // Checkpoints belong to the cumulative update they came with: never pair the Catalog's LCU with a folder's checkpoints.
            if (present.Contains(PackageRoles.LatestLcu)) present.Add(PackageRoles.Checkpoint);
            return found.Packages.Where(e => !present.Contains(e.Role) && !(noDotNet && (e.Role == PackageRoles.DotNet || e.Role == PackageRoles.LatestDotNet))).ToList();
        }

        /// <summary>
        /// Whether a package from /MsuFolder belongs to the media being built: a folder may hold the other Windows's updates
        /// (a shared download folder, an earlier build's updates.json).
        /// </summary>
        public static bool FitsTarget(PackageEntry entry, Target target)
        {
            var file = entry.File ?? "";
            var name = file.Substring(file.LastIndexOfAny(new[] { '\\', '/' }) + 1);
            if (target == Target.Win11)
                return entry.Role != PackageRoles.BaseLcu && entry.Role != PackageRoles.EsuPrep && entry.Role != PackageRoles.Enablement
                       && !name.StartsWith("windows10.0-", StringComparison.OrdinalIgnoreCase);
            return entry.Role != PackageRoles.Checkpoint && !name.StartsWith("windows11.0-", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Downloads a finished build didn't use, among <paramref name="files"/> (paths relative to the updates folder, as the
        /// index records them): only this Windows's (windows10.0-… or windows11.0-…) for this architecture (…-x64…), so
        /// the other Windows's and other architectures' downloads, updates.json and anything else stay.
        /// </summary>
        public static List<string> Unused(PackageIndex used, IEnumerable<string> files, Target target, string arch)
        {
            var prefix = target == Target.Win11 ? "windows11.0-" : "windows10.0-";
            var keep = new HashSet<string>(used.Packages.Where(p => p.File != null).Select(p => p.File), StringComparer.OrdinalIgnoreCase);
            return files.Where(f =>
            {
                // Split by hand: the files are Windows paths, which Path.GetFileName splits only on Windows.
                var name = f.Substring(f.LastIndexOfAny(new[] { '\\', '/' }) + 1);
                var fileArch = ArchInFileName.Match(name);
                return name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                       && fileArch.Success && fileArch.Groups["arch"].Value.Equals(arch, StringComparison.OrdinalIgnoreCase)
                       && !keep.Contains(f);
            }).ToList();
        }

        private static readonly Regex ArchInFileName = new Regex(@"-(?<arch>x64|x86|arm64)(?=[-_.])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex Sha1InFileName = new Regex(@"_(?<sha1>[0-9a-f]{40})\.(msu|cab)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Windows Update names its files after their SHA-1 (…-x64_&lt;sha1&gt;.msu); null when the name has none.</summary>
        public static string Sha1FromFileName(string fileName)
        {
            var m = Sha1InFileName.Match(fileName ?? "");
            return m.Success ? m.Groups["sha1"].Value.ToLowerInvariant() : null;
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

        /// <summary>
        /// Windows 11 folder fallback without updates.json: .NET packages by "ndp" in the name; of the windows11.0 MSUs, the
        /// highest KB is the cumulative update and the others are its checkpoints (KB numbers only grow, and a checkpoint is
        /// always older than the update that needs it). Size doesn't work here: a checkpoint is often the largest file.
        /// </summary>
        public static PackageIndex ClassifyFolderWin11(IEnumerable<string> msuFiles)
        {
            var index = new PackageIndex();
            var lcus = new List<KeyValuePair<long, string>>();
            foreach (var file in msuFiles)
            {
                var name = System.IO.Path.GetFileName(file);
                var kb = KbFromFileName(name);
                if (name.IndexOf("ndp", StringComparison.OrdinalIgnoreCase) >= 0)
                    index.Packages.Add(new PackageEntry { Role = PackageRoles.DotNet, Kb = kb, File = name, Title = name });
                else if (kb != null && name.StartsWith("windows11.0-kb", StringComparison.OrdinalIgnoreCase))
                    lcus.Add(new KeyValuePair<long, string>(long.Parse(kb, CultureInfo.InvariantCulture), name));
            }
            var ordered = lcus.OrderByDescending(l => l.Key).ToList();
            for (int i = 0; i < ordered.Count; i++)
            {
                var name = ordered[i].Value;
                index.Packages.Add(new PackageEntry
                {
                    Role = i == 0 ? PackageRoles.LatestLcu : PackageRoles.Checkpoint,
                    Kb = KbFromFileName(name),
                    File = name,
                    Title = name,
                });
            }
            return index;
        }
    }

    /// <summary>A cumulative update's download files, split into the update itself and the checkpoint updates it needs.</summary>
    public sealed class LcuFiles
    {
        public string Target { get; set; }
        public List<string> Checkpoints { get; set; } = new List<string>();
        public string Problem { get; set; }
    }

    /// <summary>
    /// Windows 11 24H2 and later cumulative updates can need checkpoint updates; the Catalog's download dialog lists them
    /// with the update. Microsoft: put the update and its checkpoints alone in one folder and add the update's .msu; DISM
    /// finds the checkpoints there.
    /// </summary>
    public static class Checkpoints
    {
        /// <summary>The update is the one file named for its KB; anything else ambiguous is refused, never guessed.</summary>
        public static LcuFiles Split(string kb, IEnumerable<string> fileNames)
        {
            var names = fileNames.ToList();
            var matching = names.Where(n => UpdatePicker.KbFromFileName(n) == kb).ToList();
            if (matching.Count != 1)
                return new LcuFiles { Problem = $"KB{kb} came with {names.Count} file(s), {matching.Count} of them named for it; can't tell the update from its checkpoints." };
            var others = names.Where(n => n != matching[0]).ToList();
            var unnamed = others.FirstOrDefault(n => UpdatePicker.KbFromFileName(n) == null || !n.EndsWith(".msu", StringComparison.OrdinalIgnoreCase));
            if (unnamed != null)
                return new LcuFiles { Problem = $"KB{kb} came with {unnamed}, which isn't a checkpoint update (.msu named for its KB)." };
            return new LcuFiles { Target = matching[0], Checkpoints = others };
        }

        /// <summary>The folder an update and its checkpoints share, alone, under the download and package folders.</summary>
        public static string Folder(string kb) => "KB" + kb;
    }

    /// <summary>
    /// Windows 11 26H2 updates in the Catalog. Titles read ", version 26H2" since May 2026 and " Version 24H2" before, so both
    /// forms match. LCU titles end with the OS build they bring, e.g. "(26300.9974)"; the older form doesn't, and then the
    /// support page or DISM tells.
    /// </summary>
    public static class Win11UpdatePicker
    {
        public const string Version = "26H2";

        private static string Product(string version) => @"Windows 11(?:, version| Version) " + Regex.Escape(version);

        public static string LcuQuery(DateTime month, string arch) =>
            $"{month:yyyy-MM} Cumulative Update for Windows 11, version {Version} for {arch}";

        public static string DotNetQuery(DateTime month, string arch) =>
            $"{month:yyyy-MM} Cumulative Update for .NET Framework 3.5 and 4.8.1 for Windows 11, version {Version} for {arch}";

        public static string DynamicUpdateQuery(string arch) => $"Dynamic Update for Windows 11, version {Version} for {arch}";

        private static Regex LcuTitle(string arch, string version) => new Regex(
            @"^\d{4}-\d{2} Cumulative Update for " + Product(version) + " for " + Regex.Escape(arch) +
            @"-based Systems \(KB\d+\)(?: \((?<build>\d{5})\.(?<ubr>\d+)\))?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        /// <summary>
        /// Monthly or out-of-band LCU, newest build first, then the higher KB (titles of the older form name no build);
        /// excludes Preview, Dynamic and .NET titles.
        /// </summary>
        public static CatalogEntry LatestLcu(IEnumerable<CatalogEntry> entries, string arch, string version = Version)
        {
            var pattern = LcuTitle(arch, version);
            return entries.Where(e => pattern.IsMatch(e.Title))
                .OrderByDescending(e => Ubr(e, arch, version))
                .ThenByDescending(UpdatePicker.KbNumber)
                .ThenByDescending(e => e.LastUpdated)
                .FirstOrDefault();
        }

        /// <summary>A Windows 11 cumulative update by its KB, the newest entry when the Catalog lists several.</summary>
        public static CatalogEntry ByKb(IEnumerable<CatalogEntry> entries, string kb, string arch, string version = Version)
        {
            var pattern = LcuTitle(arch, version);
            return UpdatePicker.Newest(entries.Where(e => e.Kb == kb && pattern.IsMatch(e.Title)));
        }

        /// <summary>
        /// The folder's other updates that aren't the target's checkpoints: those the target's own download list (the
        /// Catalog's dialog, which lists the target with every checkpoint it needs) doesn't name, compared by KB.
        /// </summary>
        public static List<PackageEntry> NotCheckpointsOf(IEnumerable<PackageEntry> others, IEnumerable<string> targetFiles)
        {
            var listed = new HashSet<string>(targetFiles.Select(f => UpdatePicker.KbFromFileName(f)).Where(k => k != null));
            return others.Where(o => !listed.Contains(o.Kb)).ToList();
        }

        /// <summary>The UBR an LCU's title says it brings; 0 when the title doesn't say.</summary>
        public static int Ubr(CatalogEntry entry, string arch, string version = Version)
        {
            var m = LcuTitle(arch, version).Match(entry?.Title ?? "");
            return m.Success && m.Groups["ubr"].Success ? int.Parse(m.Groups["ubr"].Value, CultureInfo.InvariantCulture) : 0;
        }

        /// <summary>
        /// Newest Setup or Safe OS Dynamic Update, told apart by title (Windows 11 names them). Microsoft: use the most recent
        /// published version of each, even when older than the cumulative update.
        /// </summary>
        public static CatalogEntry LatestDynamicUpdate(IEnumerable<CatalogEntry> entries, string arch, bool safeOs, string version = Version)
        {
            var pattern = new Regex(@"^\d{4}-\d{2} " + (safeOs ? "Safe OS" : "Setup") + " Dynamic Update for " + Product(version) + " for " +
                                    Regex.Escape(arch) + @"-based Systems \(KB\d+\)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
            return UpdatePicker.Newest(entries.Where(e => pattern.IsMatch(e.Title)));
        }

        /// <summary>Selected by title, not KB: the .NET title ends "for x64", without "-based Systems".</summary>
        public static CatalogEntry LatestDotNet(IEnumerable<CatalogEntry> entries, string arch, string version = Version)
        {
            var pattern = new Regex(@"^\d{4}-\d{2} Cumulative Update for \.NET Framework 3\.5 and 4\.8\.1 for " + Product(version) + " for " +
                                    Regex.Escape(arch) + @" \(KB\d+\)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
            return UpdatePicker.Newest(entries.Where(e => pattern.IsMatch(e.Title)));
        }
    }
}
