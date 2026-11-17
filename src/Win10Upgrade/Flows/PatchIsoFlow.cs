using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using Win10Upgrade.Core;
using Win10Upgrade.Platform;

namespace Win10Upgrade.Flows
{
    /// <summary>
    /// Runs on a technician PC (Windows 10 2004+ or 11, elevated). Services the Pro and Enterprise images of a stock
    /// 22H2 ISO with KB5066791, KB5072653, the latest LCU and .NET CU, adds the update packages and the scrambled
    /// ESU key to the media, and writes the ISO plus &lt;iso&gt;.manifest.json.
    /// </summary>
    internal static class PatchIsoFlow
    {
        private const long WorkFreeBytes = 40 * Thresholds.GiB;

        public static int Run(Options o, Logger log)
        {
            if (!SystemProbe.IsAdmin())
            {
                log.Error("patch-iso needs an elevated prompt (DISM).");
                return ExitCode.Blocked;
            }
            var source = Path.GetFullPath(o.Iso);
            if (!File.Exists(source)) throw new ToolException($"ISO not found: {source}");

            string esuMak = null;
            int esuYear = 0;
            if (o.Esu)
            {
                esuYear = o.EsuYear != 0 ? o.EsuYear : Keys.EsuYearFor(DateTime.Today);
                esuMak = Keys.Normalize(ConsoleUi.ReadSecret($"ESU MAK for Year {esuYear}: "));
                if (!Keys.IsWellFormed(esuMak)) throw new ToolException("The ESU key must look like XXXXX-XXXXX-XXXXX-XXXXX-XXXXX.");
            }

            var outDir = Path.GetFullPath(o.Out);
            Directory.CreateDirectory(outDir);
            var free = new DriveInfo(Path.GetPathRoot(outDir)).AvailableFreeSpace;
            if (free < WorkFreeBytes) throw new ToolException($"{outDir} has {Text.Gb(free)} free; patch-iso needs {Text.Gb(WorkFreeBytes)}.");

            var work = Path.Combine(outDir, "work");
            var media = Path.Combine(work, "media");
            var mount = Path.Combine(work, "mount");
            var updates = Path.Combine(outDir, "updates");
            ResetWorkFolder(work, mount, log);
            Directory.CreateDirectory(updates);

            log.Info($"Copying {Path.GetFileName(source)}…");
            using (var iso = MediaAccess.Mount(source, log)) Fs.CopyDirectory(iso.Root, media);

            var installImage = MediaAccess.FindInstallImage(media);
            var images = MediaAccess.ReadImages(installImage, log);
            var selected = images.Where(i => i.EditionId == "Professional" || i.EditionId == "Enterprise").ToList();
            if (selected.Count == 0) throw new ToolException("The ISO has no Pro or Enterprise image; use the business (volume licensing) 22H2 ISO.");
            if (selected.Any(i => i.Build != Thresholds.TargetBuild)) throw new ToolException("The ISO isn't Windows 10 22H2 (build 19045).");
            var arch = selected[0].Architecture;
            var language = selected[0].Languages.FirstOrDefault() ?? "unknown";
            log.Info($"Images kept: {string.Join(", ", selected.Select(i => i.EditionId))} ({arch}, {language})");

            var packages = UpdateResolver.Resolve(o, arch, updates, log);
            var warnings = new List<string> { "WinRE not updated: no Windows 10 22H2 Safe OS Dynamic Update after October 2025." };
            var applied = new List<string>();

            var serviced = Path.Combine(work, "install.wim");
            using (new KeepAwake())
            {
                foreach (var image in selected)
                    Dism($"/Export-Image /SourceImageFile:\"{installImage}\" /SourceIndex:{image.Index} /DestinationImageFile:\"{serviced}\" /Compress:max /CheckIntegrity", log);

                for (int index = 1; index <= selected.Count; index++)
                    ServiceImage(serviced, index, selected[index - 1], packages, updates, mount, applied, warnings, log);
            }

            var final = Path.Combine(work, "install-final.wim");
            for (int index = 1; index <= selected.Count; index++)
                Dism($"/Export-Image /SourceImageFile:\"{serviced}\" /SourceIndex:{index} /DestinationImageFile:\"{final}\" /Compress:max /CheckIntegrity", log);
            var servicedImages = MediaAccess.ReadImages(final, log);
            int ubr = servicedImages.Min(i => i.SpBuild);
            Fs.DeleteFileIfExists(Path.Combine(media, @"sources\install.esd"));
            Fs.DeleteFileIfExists(Path.Combine(media, @"sources\install.wim"));
            File.Move(final, Path.Combine(media, @"sources\install.wim"));

            var toolDir = Path.Combine(media, Paths.MediaToolFolder);
            StageTools(toolDir, packages, updates, esuMak, esuYear, log);

            var isoName = $"Win10_22H2_{language}_{arch}_19045.{ubr}.iso";
            var isoPath = Path.Combine(outDir, isoName);
            var manifest = new MediaManifest
            {
                CreatedUtc = Json.UtcNow(),
                Architecture = arch,
                Language = language,
                ImageUbr = ubr,
                Images = servicedImages.Select(i => i.ToString()).ToList(),
                UpdatesApplied = applied.Distinct().ToList(),
                Warnings = warnings,
                EsuKeyIncluded = esuMak != null,
                EsuYear = esuYear,
                EnablementPackageIncluded = packages.Find(PackageRoles.Enablement) != null,
                ResultShare = o.ResultShare,
            };

            var oscdimg = FindOscdimg();
            if (oscdimg == null)
            {
                var folder = Path.Combine(outDir, Path.GetFileNameWithoutExtension(isoName));
                Fs.DeleteDirectoryIfExists(folder);
                Directory.Move(media, folder);
                manifest.IsoFile = Path.GetFileName(folder);
                manifest.Warnings.Add("ADK oscdimg.exe not found: produced a media folder instead of an ISO (not hash-checked).");
                Json.WriteFile(folder + PackageIndex.ManifestSuffix, manifest);
                log.Warn($"Windows ADK Deployment Tools (oscdimg.exe) not found. Patched media folder: {folder}");
            }
            else
            {
                BuildIso(oscdimg, media, isoPath, arch, log);
                log.Info("Hashing the ISO…");
                manifest.IsoFile = isoName;
                manifest.Sha256 = Fs.Sha256(isoPath, p => ConsoleUi.Progress("SHA-256", p));
                ConsoleUi.EndProgress();
                Json.WriteFile(isoPath + PackageIndex.ManifestSuffix, manifest);
                log.Success($"Patched ISO: {isoPath}");
            }

            Fs.DeleteDirectoryIfExists(work);
            foreach (var w in warnings) log.Warn(w);
            log.Success($"Image level 19045.{ubr}; updates: {string.Join(", ", manifest.UpdatesApplied)}; ESU key {(esuMak != null ? "included" : "not included")}.");
            return ExitCode.Ok;
        }

        private static void ServiceImage(string wim, int index, ImageInfo original, PackageIndex packages, string updates, string mount,
            List<string> applied, List<string> warnings, Logger log)
        {
            log.Info($"Servicing {original.EditionId} (index {index})…");
            Directory.CreateDirectory(mount);
            Dism($"/Mount-Image /ImageFile:\"{wim}\" /Index:{index} /MountDir:\"{mount}\"", log);
            bool committed = false;
            try
            {
                // KB5066791 is a public LCU and must apply; everything after it is ESU-era and unverified offline,
                // so a failure leaves a warning and the finish stage installs it on the device instead.
                if (original.SpBuild < Thresholds.EsuReadyUbr)
                    Add(mount, original.EditionId, packages.Find(PackageRoles.BaseLcu), updates, applied, log);
                foreach (var role in new[] { PackageRoles.EsuPrep, PackageRoles.LatestLcu, PackageRoles.DotNet })
                {
                    foreach (var entry in packages.FindAll(role))
                    {
                        try
                        {
                            Add(mount, original.EditionId, entry, updates, applied, log);
                        }
                        catch (ToolException ex)
                        {
                            var message = $"{entry.Title} not added to {original.EditionId}: {ex.Message}";
                            warnings.Add(message);
                            log.Warn("  " + message);
                        }
                    }
                }
                var cleanup = Proc.Dism($"/Image:\"{mount}\" /Cleanup-Image /StartComponentCleanup /ResetBase", log);
                if (cleanup.ExitCode != 0) warnings.Add($"Component cleanup on {original.EditionId} returned {cleanup.Hex}.");
                Dism($"/Unmount-Image /MountDir:\"{mount}\" /Commit", log);
                committed = true;
            }
            finally
            {
                if (!committed) Proc.Dism($"/Unmount-Image /MountDir:\"{mount}\" /Discard", log);
            }
        }

        private static void Add(string mount, string edition, PackageEntry entry, string updates, List<string> applied, Logger log)
        {
            var result = PackageInstaller.Offline(mount, Path.Combine(updates, entry.File), log, allowNotApplicable: true);
            if (result == PackageResult.NotApplicable)
            {
                log.Info($"  not applicable: {entry.Title}");
                return;
            }
            applied.Add($"{edition}:KB{entry.Kb}");
            log.Info($"  added {entry.Title}");
        }

        /// <summary>Win10Upgrade\ on the media: this exe, update packages for the fast lane and finish stage, esu.dat.</summary>
        private static void StageTools(string toolDir, PackageIndex packages, string updates, string esuMak, int esuYear, Logger log)
        {
            var packageDir = Path.Combine(toolDir, "Packages");
            Directory.CreateDirectory(packageDir);
            var onMedia = new PackageIndex();
            foreach (var role in new[] { PackageRoles.Enablement, PackageRoles.BaseLcu, PackageRoles.EsuPrep, PackageRoles.LatestLcu })
            {
                foreach (var entry in packages.FindAll(role))
                {
                    File.Copy(Path.Combine(updates, entry.File), Path.Combine(packageDir, entry.File), true);
                    onMedia.Packages.Add(entry);
                }
            }
            Json.WriteFile(Path.Combine(toolDir, "packages.json"), onMedia);
            File.Copy(Paths.RunningExe, Path.Combine(toolDir, "Win10Upgrade.exe"), true);
            if (esuMak != null)
            {
                File.WriteAllText(Path.Combine(toolDir, "esu.dat"), EsuBlob.Protect(esuMak, esuYear));
                log.Info($"ESU key {Keys.Mask(esuMak)} (Year {esuYear}) stored in the media.");
            }
        }

        private static string FindOscdimg()
        {
            var programFiles = Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? Environment.GetEnvironmentVariable("ProgramFiles");
            foreach (var arch in new[] { "amd64", "x86", "arm64" })
            {
                var path = Path.Combine(programFiles, @"Windows Kits\10\Assessment and Deployment Kit\Deployment Tools", arch, @"Oscdimg\oscdimg.exe");
                if (File.Exists(path)) return path;
            }
            return null;
        }

        private static void BuildIso(string oscdimg, string media, string isoPath, string arch, Logger log)
        {
            var etfs = Path.Combine(media, @"boot\etfsboot.com");
            var efi = Path.Combine(media, @"efi\microsoft\boot\efisys.bin");
            string boot = File.Exists(etfs) && File.Exists(efi)
                ? $"-bootdata:2#p0,e,b\"{etfs}\"#pEF,e,b\"{efi}\""
                : File.Exists(etfs) ? $"-b\"{etfs}\"" : "";
            Fs.DeleteFileIfExists(isoPath);
            log.Info("Writing the ISO…");
            var r = Proc.Run(oscdimg, $"-m -o -u2 -udfver102 -lW10_22H2_{arch.ToUpperInvariant()} {boot} \"{media}\" \"{isoPath}\"", log);
            if (r.ExitCode != 0) throw new ToolException($"oscdimg failed ({r.Hex}): {r.Tail()}");
        }

        private static void ResetWorkFolder(string work, string mount, Logger log)
        {
            if (Directory.Exists(mount) && Directory.EnumerateFileSystemEntries(mount).Any())
            {
                log.Warn("Discarding an image left mounted by an earlier run…");
                Proc.Dism($"/Unmount-Image /MountDir:\"{mount}\" /Discard", log);
            }
            Proc.Dism("/Cleanup-Wim", log);
            Fs.DeleteDirectoryIfExists(work);
            Directory.CreateDirectory(work);
        }

        private static void Dism(string arguments, Logger log)
        {
            var r = Proc.Dism(arguments, log);
            if (r.ExitCode != 0) throw new ToolException($"DISM failed ({r.Hex}): {r.Tail()}");
        }
    }

    /// <summary>Finds the update packages: Microsoft Update Catalog first, then /MsuFolder for anything missing.</summary>
    internal static class UpdateResolver
    {
        public static PackageIndex Resolve(Options o, string arch, string updates, Logger log)
        {
            var index = new PackageIndex();
            if (!o.NoCatalog)
            {
                try
                {
                    FromCatalog(index, o, arch, updates, log);
                }
                catch (WebException ex)
                {
                    if (string.IsNullOrWhiteSpace(o.MsuFolder)) throw new ToolException("Microsoft Update Catalog unreachable and no /MsuFolder given: " + ex.Message);
                    log.Warn("Microsoft Update Catalog unreachable (" + ex.Message + "); using /MsuFolder.");
                }
            }
            if (!string.IsNullOrWhiteSpace(o.MsuFolder)) FromFolder(index, Path.GetFullPath(o.MsuFolder), updates, o.NoDotNet, log);

            foreach (var required in new[] { PackageRoles.BaseLcu, PackageRoles.EsuPrep })
                if (index.Find(required) == null)
                    throw new ToolException($"Missing required update {required} (KB{(required == PackageRoles.BaseLcu ? Thresholds.BaseLcuKb : Thresholds.EsuPrepKb)}).");
            if (index.Find(PackageRoles.Enablement) == null)
                log.Warn($"KB{Thresholds.EnablementKb} (enablement package) isn't in the Catalog; put its MSU in /MsuFolder to enable the fast lane.");

            Json.WriteFile(Path.Combine(updates, "updates.json"), index);
            foreach (var p in index.Packages) log.Info($"  {p.Role}: {p.Title}");
            return index;
        }

        private static void FromCatalog(PackageIndex index, Options o, string arch, string updates, Logger log)
        {
            log.Info("Looking up updates in the Microsoft Update Catalog…");
            var catalog = new CatalogClient(log);
            Add(index, catalog, PackageRoles.BaseLcu, UpdatePicker.ByKb(catalog.Search("KB" + Thresholds.BaseLcuKb), Thresholds.BaseLcuKb, arch), updates, log);
            Add(index, catalog, PackageRoles.EsuPrep, UpdatePicker.ByKb(catalog.Search("KB" + Thresholds.EsuPrepKb), Thresholds.EsuPrepKb, arch), updates, log);

            var thisMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
            var lcuRows = catalog.Search(UpdatePicker.LcuQuery(thisMonth, arch)).Concat(catalog.Search(UpdatePicker.LcuQuery(thisMonth.AddMonths(-1), arch)));
            var latest = UpdatePicker.LatestLcu(lcuRows, arch);
            if (latest != null && latest.Kb != Thresholds.BaseLcuKb) Add(index, catalog, PackageRoles.LatestLcu, latest, updates, log);

            if (!o.NoDotNet)
            {
                var dotNetRows = catalog.Search(UpdatePicker.DotNetQuery(thisMonth, arch)).Concat(catalog.Search(UpdatePicker.DotNetQuery(thisMonth.AddMonths(-1), arch)));
                var dotNet = UpdatePicker.LatestDotNet(dotNetRows, arch);
                if (dotNet != null) Add(index, catalog, PackageRoles.DotNet, dotNet, updates, log);
            }
        }

        private static void Add(PackageIndex index, CatalogClient catalog, string role, CatalogEntry entry, string updates, Logger log)
        {
            if (entry == null)
            {
                log.Warn($"No Catalog entry for {role}.");
                return;
            }
            foreach (var url in catalog.DownloadUrls(entry))
            {
                var file = Path.GetFileName(new Uri(url).LocalPath);
                var target = Path.Combine(updates, file);
                if (File.Exists(target)) log.Detail("Already downloaded: " + file);
                else
                {
                    log.Info($"Downloading {entry.Title}");
                    catalog.Download(url, target);
                }
                index.Packages.Add(new PackageEntry { Role = role, Kb = entry.Kb, File = file, Title = entry.Title });
            }
        }

        private static void FromFolder(PackageIndex index, string folder, string updates, bool noDotNet, Logger log)
        {
            if (!Directory.Exists(folder)) throw new ToolException($"MSU folder not found: {folder}");
            var described = Path.Combine(folder, "updates.json");
            var found = File.Exists(described)
                ? Json.ReadFile<PackageIndex>(described)
                : UpdatePicker.ClassifyFolder(Directory.GetFiles(folder, "*.msu").Select(f => new KeyValuePair<string, long>(f, new FileInfo(f).Length)));
            foreach (var entry in found.Packages)
            {
                if (index.Find(entry.Role) != null || (noDotNet && entry.Role == PackageRoles.DotNet)) continue;
                var source = Path.Combine(folder, entry.File);
                if (!File.Exists(source)) throw new ToolException($"{described} lists {entry.File}, which isn't in the folder.");
                var target = Path.Combine(updates, entry.File);
                if (!Fs.SamePath(source, target)) File.Copy(source, target, true);
                index.Packages.Add(entry);
                log.Detail($"From folder: {entry.Role} {entry.File}");
            }
        }
    }
}
