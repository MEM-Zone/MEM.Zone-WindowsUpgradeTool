using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>The last-resort source: Microsoft's public Windows 10 22H2 business image, downloaded and verified.</summary>
    internal static class MicrosoftImage
    {
        /// <summary>Downloads the image into <paramref name="folder"/>, or reuses a copy whose SHA-1 still matches the catalog.</summary>
        public static string Get(string language, string arch, string folder, Logger log)
        {
            Directory.CreateDirectory(folder);
            var client = new CatalogClient(log);
            var cab = Path.Combine(folder, "products.cab");
            client.Download(MediaCatalog.Url, cab);
            var xml = Path.Combine(folder, "products.xml");
            Fs.DeleteFileIfExists(xml);
            var r = Proc.Run(Path.Combine(Paths.System32, "expand.exe"), $"\"{cab}\" -F:products.xml \"{folder}\"", log);
            if (r.ExitCode != 0 || !File.Exists(xml)) throw new ToolException($"Couldn't unpack Microsoft's image catalog ({r.Hex}): {r.Tail()}");

            var image = MediaCatalog.BusinessImage(File.ReadAllText(xml), language, arch)
                        ?? throw new ToolException($"Microsoft's catalog has no Windows 10 22H2 business image for {language} {arch}.");
            log.Info($"Microsoft's image: {image.FileName}, build {image.Build}, {Text.Gb(image.Size)}");
            var esd = Path.Combine(folder, image.FileName);
            if (File.Exists(esd) && new FileInfo(esd).Length == image.Size && Fs.Sha1(esd) == image.Sha1)
            {
                log.Detail("Already downloaded and verified: " + esd);
                return esd;
            }
            client.Download(image.Url, esd);
            var sha1 = Fs.Sha1(esd);
            if (sha1 != image.Sha1)
            {
                File.Delete(esd);
                throw new ToolException($"{image.FileName} arrived damaged (SHA-1 {sha1}, the catalog says {image.Sha1}). Run the build again.");
            }
            return esd;
        }

        /// <summary>
        /// Lays out media from a Media Creation Tool image: its "Windows Setup Media" index becomes the media folder, WinPE and
        /// Setup go into boot.wim, and the Pro and Enterprise indexes (every edition if neither is named so) into install.wim.
        /// </summary>
        public static void BuildMedia(string esd, string media, Logger log)
        {
            var names = MediaCatalog.ImageNames(Proc.PowerShell(
                $"Get-WindowsImage -ImagePath {Proc.Ps(esd)} | ForEach-Object {{ \"NAME|$($_.ImageIndex)|$($_.ImageName)\" }}", log));
            // Names can carry an architecture suffix, such as "Microsoft Windows PE (amd64)".
            int Find(string name) => names.FirstOrDefault(n => n.Value != null && n.Value.StartsWith(name, StringComparison.OrdinalIgnoreCase)).Key;
            int setupMedia = Find("Windows Setup Media"), pe = Find("Microsoft Windows PE"), setup = Find("Microsoft Windows Setup");
            if (setupMedia == 0 || pe == 0 || setup == 0)
                throw new ToolException("The downloaded image lacks its Setup Media, Windows PE or Windows Setup index; it isn't a Media Creation Tool image.");

            Directory.CreateDirectory(media);
            Dism($"/Apply-Image /ImageFile:\"{esd}\" /Index:{setupMedia} /ApplyDir:\"{media}\"", log);
            var sources = Path.Combine(media, "sources");
            Directory.CreateDirectory(sources);
            // boot.wim: Windows PE first, then Setup, the index that boots (/Bootable marks a Windows PE-based image).
            var bootWim = Path.Combine(sources, "boot.wim");
            Dism($"/Export-Image /SourceImageFile:\"{esd}\" /SourceIndex:{pe} /DestinationImageFile:\"{bootWim}\" /Compress:max", log);
            Dism($"/Export-Image /SourceImageFile:\"{esd}\" /SourceIndex:{setup} /DestinationImageFile:\"{bootWim}\" /Compress:max /Bootable", log);

            var editions = names.Where(n => n.Key != setupMedia && n.Key != pe && n.Key != setup).ToList();
            var wanted = editions.Where(n => n.Value == "Windows 10 Pro" || n.Value == "Windows 10 Enterprise").ToList();
            foreach (var edition in wanted.Count > 0 ? wanted : editions)
                Dism($"/Export-Image /SourceImageFile:\"{esd}\" /SourceIndex:{edition.Key} /DestinationImageFile:\"{Path.Combine(sources, "install.wim")}\" /Compress:max", log);
        }

        private static void Dism(string arguments, Logger log)
        {
            var r = Proc.Dism(arguments, log);
            if (r.ExitCode != 0) throw new ToolException($"DISM failed ({r.Hex}): {r.Tail()}");
        }
    }
}
