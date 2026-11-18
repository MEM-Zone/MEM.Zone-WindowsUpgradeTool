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
    /// Runs on a technician PC (Windows 10 2004+ or 11, elevated). Keeps the Pro and/or Enterprise images of a stock 22H2
    /// ISO and strips the others, services them with the newest LCU (KB5066791 only when it doesn't apply), KB5072653 and
    /// the .NET CU, adds the update packages and the scrambled ESU keys to the media, and writes the ISO plus
    /// &lt;iso&gt;.manifest.json.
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
            var source = o.FromMicrosoft ? null : Path.GetFullPath(o.Iso);
            if (source != null && !File.Exists(source)) throw new ToolException($"ISO not found: {source}");

            List<string> esuMaks = null;
            if (o.Esu)
            {
                // ESU is cumulative: Year 1 up to the last year bought.
                esuMaks = o.EsuMaks ?? Enumerable.Range(1, o.EsuYear != 0 ? o.EsuYear : Keys.EsuYearFor(DateTime.Today))
                    .Select(year => Ui.ReadSecret($"ESU MAK for Year {year}: ")).ToList();
                esuMaks = esuMaks.Select(Keys.Normalize).ToList();
                var problem = EsuBlob.Problem(esuMaks);
                if (problem != null) throw new ToolException(problem);
            }

            var outDir = Path.GetFullPath(o.Out);
            Directory.CreateDirectory(outDir);
            var free = new DriveInfo(Path.GetPathRoot(outDir)).AvailableFreeSpace;
            if (free < WorkFreeBytes) throw new ToolException($"{outDir} has {Text.Gb(free)} free; patch-iso needs {Text.Gb(WorkFreeBytes)}.");

            // A name only this tool creates: the folder is deleted at the start and the end of every build.
            var work = Path.Combine(outDir, "Win10Upgrade-build");
            var media = Path.Combine(work, "media");
            var mount = Path.Combine(work, "mount");
            var updates = Path.Combine(outDir, "updates");
            ResetWorkFolder(work, mount, log);
            Directory.CreateDirectory(updates);
            // Set once the ISO is being written and cleared once its manifest is: a cancel in between removes the partial ISO.
            string partialIso = null;
            try
            {

                if (source != null)
                {
                    log.Step($"Copy {Path.GetFileName(source)}");
                    using (var iso = MediaAccess.Mount(source, log)) Fs.CopyDirectory(iso.Root, media);
                }
                else
                {
                    // Last resort: Microsoft's public image, two years behind but patched below like any stock ISO.
                    var imageLanguage = (o.Language ?? new System.Globalization.CultureInfo(Native.GetSystemDefaultUILanguage()).Name).ToLowerInvariant();
                    var imageArch = o.Arch ?? (Environment.Is64BitOperatingSystem ? "x64" : "x86");
                    log.Step($"Download Microsoft's Windows 10 22H2 image ({imageLanguage}, {imageArch})");
                    var esd = MicrosoftImage.Get(imageLanguage, imageArch, updates, log);
                    log.Step("Lay out the media from it");
                    MicrosoftImage.BuildMedia(esd, media, log);
                }

                var installImage = MediaAccess.FindInstallImage(media);
                var images = MediaAccess.ReadImages(installImage, log);
                // Default: whichever of Pro and Enterprise the ISO has. Chosen editions must all be there.
                var editions = o.Editions ?? new List<string> { "Professional", "Enterprise" };
                var selected = images.Where(i => editions.Contains(i.EditionId)).ToList();
                var missing = editions.Where(e => selected.All(i => i.EditionId != e)).ToList();
                if (selected.Count == 0 || (o.Editions != null && missing.Count > 0))
                    throw new ToolException($"The ISO has no {string.Join(" or ", missing)} image; use the business (volume licensing) 22H2 ISO."); 
                if (selected.Any(i => i.Build != Thresholds.TargetBuild)) throw new ToolException("The ISO isn't Windows 10 22H2 (build 19045).");
                var arch = selected[0].Architecture;
                var language = selected[0].Languages.FirstOrDefault() ?? "unknown";
                log.Info($"Images kept: {string.Join(", ", selected.Select(i => i.EditionId))} ({arch}, {language}); " +
                         $"{images.Count - selected.Count} other index(es) stripped");

                log.Step("Download the updates");
                var packages = UpdateResolver.Resolve(o, arch, updates, log);
                var warnings = new List<string> { "WinRE not updated: no Windows 10 22H2 Safe OS Dynamic Update after October 2025." };
                var applied = new List<string>();

                var serviced = Path.Combine(work, "install.wim");
                using (new KeepAwake())
                {
                    log.Step("Export the kept images");
                    foreach (var image in selected)
                        Dism($"/Export-Image /SourceImageFile:\"{installImage}\" /SourceIndex:{image.Index} /DestinationImageFile:\"{serviced}\" /Compress:max /CheckIntegrity", log);

                    for (int index = 1; index <= selected.Count; index++)
                        ServiceImage(serviced, index, selected[index - 1], packages, updates, mount, applied, warnings, log);
                }

                log.Step("Recompress the images");
                var final = Path.Combine(work, "install-final.wim");
                for (int index = 1; index <= selected.Count; index++)
                    Dism($"/Export-Image /SourceImageFile:\"{serviced}\" /SourceIndex:{index} /DestinationImageFile:\"{final}\" /Compress:max /CheckIntegrity", log);
                var servicedImages = MediaAccess.ReadImages(final, log);
                // An LCU the support page didn't place: the image it went into now shows its level.
                foreach (var entry in packages.FindAll(PackageRoles.LatestLcu).Where(e => e.Ubr == 0))
                {
                    var image = servicedImages.FirstOrDefault(i => applied.Contains($"{i.EditionId}:KB{entry.Kb}"));
                    if (image != null) entry.Ubr = image.SpBuild;
                }
                Json.WriteFile(Path.Combine(updates, "updates.json"), packages);
                int ubr = servicedImages.Min(i => i.SpBuild);
                Fs.DeleteFileIfExists(Path.Combine(media, @"sources\install.esd"));
                Fs.DeleteFileIfExists(Path.Combine(media, @"sources\install.wim"));
                File.Move(final, Path.Combine(media, @"sources\install.wim"));

                var toolDir = Path.Combine(media, Paths.MediaToolFolder);
                log.Step("Add the tool, packages and keys to the media");
                StageTools(toolDir, packages, updates, esuMaks, log);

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
                    EsuKeyIncluded = esuMaks != null,
                    EsuYear = esuMaks?.Count ?? 0,
                    EnablementPackageIncluded = packages.Find(PackageRoles.Enablement) != null,
                    ResultShare = o.ResultShare,
                    UnattendedRestart = o.Restarts,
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
                    log.Step("Write the ISO");
                    partialIso = isoPath;
                    BuildIso(oscdimg, media, isoPath, arch, log);
                    log.Step("Hash the ISO");
                    manifest.IsoFile = isoName;
                    manifest.Sha256 = Fs.Sha256(isoPath, p => Ui.Progress("SHA-256", p));
                    Ui.EndProgress();
                    Json.WriteFile(isoPath + PackageIndex.ManifestSuffix, manifest);
                    partialIso = null;
                    log.Success($"Patched ISO: {isoPath}");
                }

                Fs.DeleteDirectoryIfExists(work);
                foreach (var w in warnings) log.Warn(w);
                log.Success($"Image level 19045.{ubr}; updates: {string.Join(", ", manifest.UpdatesApplied)}; ESU keys {(esuMaks != null ? $"Year 1–{esuMaks.Count}" : "not included")}.");
                return ExitCode.Ok;
            }
            catch (OperationCanceledException)
            {
                // Ready to start again: no image left mounted, no build folder, no half-written ISO. Downloads stay.
                using (Cancellation.Recovering())
                {
                    log.Warn("Cancelled: discarding the mounted image and the build folder…");
                    Proc.Dism($"/Unmount-Image /MountDir:\"{mount}\" /Discard", log);
                    Proc.Dism("/Cleanup-Mountpoints", log);
                    if (partialIso != null) Fs.DeleteFileIfExists(partialIso);
                    try
                    {
                        Fs.DeleteDirectoryIfExists(work);
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        log.Warn($"Couldn't remove {work} yet ({ex.Message}); the next build clears it.");
                    }
                }
                throw;
            }
        }

        private static void ServiceImage(string wim, int index, ImageInfo original, PackageIndex packages, string updates, string mount,
            List<string> applied, List<string> warnings, Logger log)
        {
            log.Step($"Service {original.EditionId}, now at 19045.{original.SpBuild}");
            Directory.CreateDirectory(mount);
            Dism($"/Mount-Image /ImageFile:\"{wim}\" /Index:{index} /MountDir:\"{mount}\"", log);
            bool committed = false;
            try
            {
                // Only what the image lacks, judged from its UBR and installed packages; DISM has the last word on the rest.
                var installed = Parsers.PackageIdentities(Proc.Dism($"/Image:\"{mount}\" /Get-Packages", log).Output);
                var latest = new List<PackageEntry>();
                foreach (var entry in packages.FindAll(PackageRoles.LatestLcu))
                {
                    if (PatchNeeds.Lcu(entry, original.SpBuild)) latest.Add(entry);
                    else log.Info($"  already at or past 19045.{entry.Ubr}: {entry.Title}");
                }

                // Superseded updates aren't applied: the newest LCU goes first, and KB5066791 (public, must apply) only when
                // it didn't. ESU-era packages are unverified offline: the newest LCU gets a second try after KB5072653,
                // which must follow an LCU at KB5066791 or later, and a final failure is installed on the device instead.
                bool lcuApplied = latest.Aggregate(false, (any, entry) => TryAdd(mount, original.EditionId, entry, updates, applied, null, log) | any);
                bool changed = lcuApplied;
                if (!lcuApplied && PatchNeeds.BaseLcu(original.SpBuild))
                    changed |= Add(mount, original.EditionId, packages.Find(PackageRoles.BaseLcu), updates, applied, log);
                foreach (var entry in packages.FindAll(PackageRoles.EsuPrep))
                {
                    if (PatchNeeds.HasKb(installed, entry.Kb)) log.Info($"  already installed: {entry.Title}");
                    else changed |= TryAdd(mount, original.EditionId, entry, updates, applied, warnings, log);
                }
                if (!lcuApplied)
                    foreach (var entry in latest)
                        changed |= TryAdd(mount, original.EditionId, entry, updates, applied, warnings, log);
                foreach (var entry in packages.FindAll(PackageRoles.DotNet))
                    changed |= TryAdd(mount, original.EditionId, entry, updates, applied, warnings, log);

                if (!changed)
                {
                    log.Info($"  {original.EditionId} needs nothing; left as it was.");
                    return;
                }
                var cleanup = Proc.Dism($"/Image:\"{mount}\" /Cleanup-Image /StartComponentCleanup /ResetBase", log);
                if (cleanup.ExitCode != 0) warnings.Add($"Component cleanup on {original.EditionId} returned {cleanup.Hex}.");
                Dism($"/Unmount-Image /MountDir:\"{mount}\" /Commit", log);
                committed = true;
            }
            finally
            {
                if (!committed)
                    using (Cancellation.Recovering())
                        Proc.Dism($"/Unmount-Image /MountDir:\"{mount}\" /Discard", log);
            }
        }

        /// <summary>True when the package went in; false when the image doesn't need it.</summary>
        private static bool Add(string mount, string edition, PackageEntry entry, string updates, List<string> applied, Logger log)
        {
            var result = PackageInstaller.Offline(mount, Path.Combine(updates, entry.File), log, allowNotApplicable: true);
            if (result == PackageResult.NotApplicable)
            {
                log.Info($"  not applicable: {entry.Title}");
                return false;
            }
            applied.Add($"{edition}:KB{entry.Kb}");
            log.Info($"  added {entry.Title}");
            return true;
        }

        /// <param name="warnings">Null for a first try that gets a second one: the failure is only logged.</param>
        private static bool TryAdd(string mount, string edition, PackageEntry entry, string updates, List<string> applied, List<string> warnings, Logger log)
        {
            try
            {
                return Add(mount, edition, entry, updates, applied, log);
            }
            catch (ToolException ex)
            {
                var message = $"{entry.Title} not added to {edition}: {ex.Message}";
                if (warnings == null)
                {
                    log.Detail(message + " Trying again after KB" + Thresholds.EsuPrepKb + ".");
                    return false;
                }
                warnings.Add(message);
                log.Warn("  " + message);
                return false;
            }
        }

        /// <summary>Win10Upgrade\ on the media: this exe, update packages for the fast lane and finish stage, esu.dat.</summary>
        private static void StageTools(string toolDir, PackageIndex packages, string updates, List<string> esuMaks, Logger log)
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
            if (esuMaks != null)
            {
                File.WriteAllText(Path.Combine(toolDir, "esu.dat"), EsuBlob.Protect(esuMaks));
                log.Info($"ESU keys stored in the media: {string.Join(", ", esuMaks.Select((k, i) => $"Year {i + 1} {Keys.Mask(k)}"))}.");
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
            // Whatever an interrupted or crashed run left behind: mount points first, then the folder.
            Proc.Dism("/Cleanup-Mountpoints", log);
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

            foreach (var entry in index.FindAll(PackageRoles.BaseLcu)) entry.Ubr = Thresholds.EsuReadyUbr;
            foreach (var required in new[] { PackageRoles.BaseLcu, PackageRoles.EsuPrep })
                if (index.Find(required) == null)
                    throw new ToolException($"Missing required update {required} (KB{(required == PackageRoles.BaseLcu ? Thresholds.BaseLcuKb : Thresholds.EsuPrepKb)}).");
            if (index.Find(PackageRoles.Enablement) == null)
                log.Warn($"No KB{Thresholds.EnablementKb} (enablement package) for {arch}; put its MSU in /MsuFolder to enable the fast lane.");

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
            if (latest != null && latest.Kb != Thresholds.BaseLcuKb)
            {
                Add(index, catalog, PackageRoles.LatestLcu, latest, updates, log);
                // Its level decides which images and devices need it; servicing fills it in when the page doesn't say.
                int ubr = catalog.OsBuild(latest.Kb);
                foreach (var entry in index.FindAll(PackageRoles.LatestLcu)) entry.Ubr = ubr;
                log.Detail($"KB{latest.Kb} brings 19045.{(ubr > 0 ? ubr.ToString(System.Globalization.CultureInfo.InvariantCulture) : "?")}");
            }

            if (!o.NoDotNet)
            {
                var dotNetRows = catalog.Search(UpdatePicker.DotNetQuery(thisMonth, arch)).Concat(catalog.Search(UpdatePicker.DotNetQuery(thisMonth.AddMonths(-1), arch)));
                var dotNet = UpdatePicker.LatestDotNet(dotNetRows, arch);
                if (dotNet != null) Add(index, catalog, PackageRoles.DotNet, dotNet, updates, log);
            }

            var enablement = EnablementPackage.Url(arch);
            if (enablement != null)
                Download(index, catalog, PackageRoles.Enablement, Thresholds.EnablementKb, EnablementPackage.Title, new[] { enablement }, updates, log);
        }

        private static void Add(PackageIndex index, CatalogClient catalog, string role, CatalogEntry entry, string updates, Logger log)
        {
            if (entry == null)
            {
                log.Warn($"No Catalog entry for {role}.");
                return;
            }
            Download(index, catalog, role, entry.Kb, entry.Title, catalog.DownloadUrls(entry), updates, log);
        }

        private static void Download(PackageIndex index, CatalogClient catalog, string role, string kb, string title, IEnumerable<string> urls, string updates, Logger log)
        {
            foreach (var url in urls)
            {
                var file = Path.GetFileName(new Uri(url).LocalPath);
                var target = Path.Combine(updates, file);
                if (File.Exists(target)) log.Detail("Already downloaded: " + file);
                else
                {
                    log.Info($"Downloading {title}");
                    catalog.Download(url, target);
                }
                index.Packages.Add(new PackageEntry { Role = role, Kb = kb, File = file, Title = title });
            }
        }

        private static void FromFolder(PackageIndex index, string folder, string updates, bool noDotNet, Logger log)
        {
            if (!Directory.Exists(folder)) throw new ToolException($"MSU folder not found: {folder}");
            var described = Path.Combine(folder, "updates.json");
            var found = File.Exists(described)
                ? Json.ReadFile<PackageIndex>(described)
                : UpdatePicker.ClassifyFolder(Directory.GetFiles(folder, "*.msu").Select(f => new KeyValuePair<string, long>(f, new FileInfo(f).Length)));
            foreach (var entry in UpdatePicker.MissingRoles(index, found, noDotNet))
            {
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
