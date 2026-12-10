using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace WindowsUpgradeTool.Core
{
    public sealed class CatalogImage
    {
        public string FileName { get; set; }
        public string Url { get; set; }
        public string Sha1 { get; set; }
        public long Size { get; set; }
        /// <summary>e.g. "19045.3803".</summary>
        public string Build { get; set; }
    }

    /// <summary>
    /// Microsoft's Media Creation Tool catalog (products.cab → products.xml), the last-resort source when no stock ISO is
    /// at hand. Its newest Windows 10 22H2 images are 19045.3803 (December 2023), so they are patched like any ISO.
    /// </summary>
    public static class MediaCatalog
    {
        public const string Url = "https://go.microsoft.com/fwlink/?LinkId=841361";

        /// <summary>The 22H2 business (volume licensing) image for a language and architecture, or null.</summary>
        public static CatalogImage BusinessImage(string productsXml, string language, string arch)
        {
            var file = XDocument.Parse(productsXml).Descendants("File").FirstOrDefault(f =>
                Eq((string)f.Element("LanguageCode"), language) && Eq((string)f.Element("Architecture"), arch)
                && ((string)f.Element("FileName") ?? "").StartsWith("19045.", StringComparison.Ordinal)
                && ((string)f.Element("FileName")).IndexOf("CLIENTBUSINESS_VOL", StringComparison.OrdinalIgnoreCase) >= 0);
            if (file == null) return null;
            var name = (string)file.Element("FileName");
            return new CatalogImage
            {
                FileName = name,
                Url = (string)file.Element("FilePath"),
                Sha1 = ((string)file.Element("Sha1") ?? "").ToLowerInvariant(),
                Size = long.Parse((string)file.Element("Size") ?? "0", CultureInfo.InvariantCulture),
                Build = string.Join(".", name.Split('.').Take(2)),
            };
        }

        private static bool Eq(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private static readonly Regex NameLine = new Regex(@"^NAME\|(?<index>\d+)\|(?<name>.*)$", RegexOptions.CultureInvariant);

        /// <summary>"NAME|index|name" lines from Get-WindowsImage: Media Creation Tool images mix setup files, WinPE and editions.</summary>
        public static Dictionary<int, string> ImageNames(string output)
        {
            var names = new Dictionary<int, string>();
            foreach (var line in (output ?? "").Split('\n'))
            {
                var m = NameLine.Match(line.Trim());
                if (m.Success) names[int.Parse(m.Groups["index"].Value, CultureInfo.InvariantCulture)] = m.Groups["name"].Value.Trim();
            }
            return names;
        }
    }
}
