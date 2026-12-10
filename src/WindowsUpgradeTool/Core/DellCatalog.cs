using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace WindowsUpgradeTool.Core
{
    public sealed class DellPackage
    {
        public string Url { get; set; }
        public string FileName { get; set; }
        /// <summary>The only hash Dell's catalog gives (hashMD5), lowercase.</summary>
        public string Md5 { get; set; }
        public Version Version { get; set; }
        public long Size { get; set; }
        /// <summary>The package lists this device's system ID; false means the newest package was taken without that match.</summary>
        public bool ListsThisSystem { get; set; }
    }

    /// <summary>
    /// Dell's update catalog (downloads.dell.com/catalog/CatalogPC.cab → CatalogPC.xml, about 57 MB of UTF-16): a Manifest
    /// with baseLocation and one SoftwareComponent per package (path, hashMD5, vendorVersion, packageType, Name, and the
    /// supported systems by system ID). Read as a stream; only Dell Command | Configure is picked.
    /// </summary>
    public static class DellCatalog
    {
        public static DellPackage FindCommandConfigure(Stream xml, string systemId, bool x64)
        {
            string baseLocation = null;
            var candidates = new List<DellPackage>();
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreComments = true, IgnoreWhitespace = true };
            using (var reader = XmlReader.Create(xml, settings))
            {
                while (!reader.EOF)
                {
                    if (reader.NodeType != XmlNodeType.Element) { reader.Read(); continue; }
                    if (reader.LocalName == "Manifest")
                    {
                        baseLocation = reader.GetAttribute("baseLocation");
                        reader.Read();
                        continue;
                    }
                    if (reader.LocalName != "SoftwareComponent") { reader.Read(); continue; }
                    // ReadFrom moves past the element, so the loop doesn't Read() again.
                    var component = (XElement)XNode.ReadFrom(reader);
                    var package = CommandConfigure(component, systemId, x64);
                    if (package != null) candidates.Add(package);
                }
            }
            if (string.IsNullOrWhiteSpace(baseLocation)) throw new FormatException("Dell's catalog has no baseLocation.");
            var best = candidates.Where(c => c.ListsThisSystem).OrderByDescending(c => c.Version).FirstOrDefault()
                       ?? candidates.OrderByDescending(c => c.Version).FirstOrDefault();
            if (best != null) best.Url = "https://" + baseLocation.Trim('/') + "/" + best.Url.TrimStart('/');
            return best;
        }

        private static DellPackage CommandConfigure(XElement component, string systemId, bool x64)
        {
            var name = component.Element("Name")?.Elements("Display").FirstOrDefault()?.Value ?? "";
            // "Dell Command | Configure Application,5.2.2.292,A00", "Dell Command | Configure,4.6.0.277,A00",
            // "Dell Command Configure,4.2.1.568,A00": the product name before the first comma.
            var product = name.Split(',')[0].Replace("|", " ");
            product = string.Join(" ", product.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));
            if (product != "Dell Command Configure" && product != "Dell Command Configure Application") return null;

            var type = (string)component.Attribute("packageType") ?? "";
            // LW64: 64-bit Windows only; LWXP: the older packages for 32- and 64-bit Windows.
            if (type != "LWXP" && !(x64 && type == "LW64")) return null;
            var path = (string)component.Attribute("path");
            var md5 = (string)component.Attribute("hashMD5");
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(md5) || md5.Length != 32) return null;
            if (!Version.TryParse((string)component.Attribute("vendorVersion") ?? "", out var version)) return null;
            long.TryParse((string)component.Attribute("size"), out var size);

            var systems = component.Descendants("Model").Select(m => (string)m.Attribute("systemID")).Where(s => s != null);
            return new DellPackage
            {
                Url = path,
                FileName = path.Split('/').Last(),
                Md5 = md5.ToLowerInvariant(),
                Version = version,
                Size = size,
                ListsThisSystem = !string.IsNullOrEmpty(systemId) && systems.Any(s => string.Equals(s, systemId, StringComparison.OrdinalIgnoreCase)),
            };
        }
    }
}
