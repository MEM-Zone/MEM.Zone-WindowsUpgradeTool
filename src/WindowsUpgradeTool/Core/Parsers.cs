using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace WindowsUpgradeTool.Core
{
    public sealed class CompatBlock
    {
        public string Kind { get; set; }
        public string Name { get; set; }
        public string Message { get; set; }

        public override string ToString() => $"{Kind}: {Name}{(string.IsNullOrEmpty(Message) ? "" : " — " + Message)}";
    }

    public sealed class SetupDiagSummary
    {
        public string Profile { get; set; }
        public string Details { get; set; }

        public override string ToString() => $"{Profile}: {Details}";
    }

    public sealed class CpuId
    {
        public string Vendor { get; set; }
        public int Family { get; set; }
        public int Model { get; set; }
        public int Stepping { get; set; }
    }

    public static class Parsers
    {
        /// <summary>
        /// Lines written by the Get-WindowsImage script: IMG|index|editionId|architecture|version|spBuild|lang1,lang2|defaultLanguageIndex.
        /// Architecture comes as the enum name or its number depending on the Dism module version. The default language
        /// index can be empty (unverified that every Dism module has DefaultLanguageIndex); then a language marked
        /// "(Default)" counts, or the only one.
        /// </summary>
        public static List<ImageInfo> ParseImageLines(string output)
        {
            var images = new List<ImageInfo>();
            foreach (var raw in (output ?? "").Split('\n'))
            {
                var line = raw.Trim();
                if (!line.StartsWith("IMG|", StringComparison.Ordinal)) continue;
                var f = line.Split('|');
                if (f.Length < 7) throw new FormatException("Malformed image line: " + line);
                var listed = f[6].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
                string Plain(string language) => language.Replace("(Default)", "").Trim();
                var marked = f.Length > 7 && int.TryParse(f[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) && index >= 0 && index < listed.Count
                    ? listed[index]
                    : listed.FirstOrDefault(l => l.Contains("(Default)"));
                images.Add(new ImageInfo
                {
                    Index = int.Parse(f[1], CultureInfo.InvariantCulture),
                    EditionId = f[2],
                    Architecture = NormalizeArchitecture(f[3]),
                    Build = BuildFromVersion(f[4]),
                    SpBuild = string.IsNullOrEmpty(f[5]) ? 0 : int.Parse(f[5], CultureInfo.InvariantCulture),
                    Languages = listed.Select(Plain).Where(l => l.Length > 0).ToList(),
                    // An image with one language can only default to it.
                    DefaultLanguage = marked != null ? Plain(marked) : listed.Count == 1 ? Plain(listed[0]) : null,
                });
            }
            return images;
        }

        public static string NormalizeArchitecture(string value)
        {
            switch ((value ?? "").Trim().ToLowerInvariant())
            {
                case "0": case "x86": return "x86";
                case "9": case "x64": case "amd64": return "x64";
                case "12": case "arm64": return "arm64";
                case "5": case "arm": return "arm";
                default: return value;
            }
        }

        /// <summary>
        /// Windows' own architecture from the process environment, null when it's missing. Under WOW64 (this exe runs as
        /// emulated x86 on Windows 10 on ARM) the native one is in PROCESSOR_ARCHITEW6432; a native process has it in
        /// PROCESSOR_ARCHITECTURE.
        /// </summary>
        public static string OsArchitecture(string processorArchitecture, string processorArchitew6432) =>
            NormalizeArchitecture(string.IsNullOrWhiteSpace(processorArchitew6432) ? processorArchitecture : processorArchitew6432);

        /// <summary>"10.0.19045" or "10.0.19045.2006" → 19045.</summary>
        public static int BuildFromVersion(string version)
        {
            var parts = (version ?? "").Split('.');
            if (parts.Length < 3 || !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var build))
                throw new FormatException("Unexpected image version: " + version);
            return build;
        }

        /// <summary>Hard blocks from $WINDOWS.~BT\Sources\Panther\CompatData_*.xml. Element names are matched without namespace.</summary>
        public static List<CompatBlock> ParseCompatData(string xml)
        {
            var doc = XDocument.Parse(xml);
            var blocks = new List<CompatBlock>();
            foreach (var info in doc.Descendants().Where(e => e.Name.LocalName == "CompatibilityInfo"))
            {
                if (!string.Equals((string)info.Attribute("BlockingType"), "Hard", StringComparison.OrdinalIgnoreCase)) continue;
                var owner = info.Parent;
                if (owner == null) continue;
                blocks.Add(new CompatBlock
                {
                    Kind = owner.Name.LocalName,
                    Name = FirstAttribute(owner, "Name", "Model", "HardwareType", "Inf", "Id") ?? owner.Name.LocalName,
                    Message = FirstAttribute(info, "Message", "Title", "StatusDetail"),
                });
            }
            return blocks;
        }

        /// <summary>%WinDir%\Logs\SetupDiag\SetupDiagResults.xml, written by Setup itself when an upgrade fails.</summary>
        public static SetupDiagSummary ParseSetupDiag(string xml)
        {
            var doc = XDocument.Parse(xml);
            string Value(string name) => doc.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim();
            var profile = Value("ProfileName");
            if (profile == null) return null;
            return new SetupDiagSummary { Profile = profile, Details = Value("FailureDetails") ?? "" };
        }

        /// <summary>"Package Identity : Package_for_KB5072653~31bf3856ad364e35~amd64~~19041.6570.1.2" lines of DISM /Get-Packages.</summary>
        public static List<string> PackageIdentities(string dismOutput) =>
            (dismOutput ?? "").Split('\n')
                .Select(l => l.Trim())
                .Where(l => l.StartsWith("Package Identity", StringComparison.OrdinalIgnoreCase) && l.Contains(":"))
                .Select(l => l.Substring(l.IndexOf(':') + 1).Trim())
                .ToList();

        private static readonly Regex KbPageBuild = new Regex(@"<title>[^<]*?\b19045\.(\d{3,5})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>
        /// The UBR a cumulative update brings 22H2 to, from its support page title, e.g. "October 14, 2025—KB5066791
        /// (OS Builds 19044.6456 and 19045.6456)". 0 when the page doesn't say.
        /// </summary>
        public static int OsBuildFromKbPage(string html)
        {
            var m = KbPageBuild.Match(html ?? "");
            return m.Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
        }

        /// <summary>
        /// The same for another build, e.g. 26300 from "November 10, 2026—KB5132061 (OS Builds 26300.9974, 26200.9974 and
        /// 26100.9974)".
        /// </summary>
        public static int OsBuildFromKbPage(string html, int build)
        {
            if (build == Thresholds.TargetBuild) return OsBuildFromKbPage(html);
            var m = Regex.Match(html ?? "", @"<title>[^<]*?\b" + build.ToString(CultureInfo.InvariantCulture) + @"\.(\d{3,5})",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return m.Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
        }

        private static readonly Regex CpuIdentifier = new Regex(@"Family\s+(\d+)\s+Model\s+(\d+)\s+Stepping\s+(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>HKLM\HARDWARE\DESCRIPTION\System\CentralProcessor\0 Identifier, e.g. "Intel64 Family 6 Model 158 Stepping 10".</summary>
        public static CpuId ParseCpuIdentifier(string vendor, string identifier)
        {
            var m = CpuIdentifier.Match(identifier ?? "");
            if (!m.Success) return null;
            return new CpuId
            {
                Vendor = vendor,
                Family = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
                Model = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                Stepping = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture),
            };
        }

        private static string FirstAttribute(XElement e, params string[] names) =>
            names.Select(n => (string)e.Attribute(n)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
    }
}
