using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Net;
using Microsoft.Win32;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Flows
{
    /// <summary>
    /// Runs on a technician PC (Windows 10 2004+ or 11, elevated). Keeps the Pro and/or Enterprise images of a stock 22H2
    /// ISO and strips the others, then follows Microsoft's media refresh: WinRE gets the LCU and the Safe OS Dynamic Update,
    /// each edition the newest LCU (KB5066791 only when it doesn't apply), clean-up and the .NET CU, and \sources the Setup
    /// Dynamic Update. The post-install updates go into the media; the ISO is written with &lt;iso&gt;.manifest.json, and
    /// the scrambled ESU keys (&lt;iso&gt;.esu.dat) and the tool beside it.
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
            // Before the build folder is touched, and held to the very end: a second build would share it and the downloads.
            using var buildLock = LockOutputFolder(outDir);
            var free = new DriveInfo(Path.GetPathRoot(outDir)).AvailableFreeSpace;
            if (free < WorkFreeBytes) throw new ToolException($"{outDir} has {Text.Gb(free)} free; patch-iso needs {Text.Gb(WorkFreeBytes)}.");

            // A name only this tool creates: the folder is deleted at the start and the end of every build.
            var work = Path.Combine(outDir, "WindowsUpgradeTool-build");
            var media = Path.Combine(work, "media");
            var mount = Path.Combine(work, "mount");
            var updates = Path.Combine(outDir, "updates");
            ResetWorkFolder(work, mount, log);
            Directory.CreateDirectory(updates);
            try
            {

                var plan = new List<string>();
                // Last resort without a stock ISO: Microsoft's public image, two years behind but patched below like any stock ISO.
                var imageLanguage = (o.Language ?? new System.Globalization.CultureInfo(Native.GetSystemDefaultUILanguage()).Name).ToLowerInvariant();
                var imageArch = o.Arch ?? SystemProbe.Architecture();
                if (source != null) plan.Add("Copy the stock ISO");
                else plan.AddRange(new[] { $"Download Microsoft's image ({imageLanguage}, {imageArch})", "Lay out the media" });
                // A first plan straight away, so the window lists every step from the start; it's refined once the
                // editions and the updates are known.
                log.Plan(plan.Concat(new[]
                {
                    "Download the updates", "Export the kept images", "Update the recovery environment", "Service the images",
                    "Recompress the images", "Update Setup", "Add the post-install updates", "Write the ISO", "Verify the ISO",
                }).ToList());
                string mediaKey;
                if (source != null)
                {
                    log.Step(plan[0]);
                    mediaKey = SourceKey(source);
                    if (Reusable(work, MediaMark, mediaKey) && Directory.Exists(media)) log.Info("Reusing the copy from the last build: the stock ISO hasn't changed.");
                    else
                    {
                        Invalidate(work, MediaMark);
                        ClearFromWork(media);
                        using (var iso = MediaAccess.Mount(source, log)) Fs.CopyDirectory(iso.Root, media, cancellable: true);
                        Mark(work, MediaMark, mediaKey);
                    }
                }
                else
                {
                    log.Step(plan[0]);
                    var esd = MicrosoftImage.Get(imageLanguage, imageArch, updates, log);
                    log.Step(plan[1]);
                    mediaKey = SourceKey(esd);
                    if (Reusable(work, MediaMark, mediaKey) && Directory.Exists(media)) log.Info("Reusing the media from the last build: the image hasn't changed.");
                    else
                    {
                        Invalidate(work, MediaMark);
                        ClearFromWork(media);
                        MicrosoftImage.BuildMedia(esd, media, log);
                        Mark(work, MediaMark, mediaKey);
                    }
                }

                var installImage = MediaAccess.FindInstallImage(media);
                var images = MediaAccess.ReadImages(installImage, log);
                // Default: whichever of Pro and Enterprise the ISO has. Chosen editions must all be there.
                var editions = o.Editions ?? new List<string> { "Professional", "Enterprise" };
                var selected = images.Where(i => editions.Contains(i.EditionId)).ToList();
                var missing = editions.Where(e => selected.All(i => i.EditionId != e)).ToList();
                // The media declares its target; /Target only asserts it.
                var target = Targets.OfImages(images);
                if (o.Target != null && o.Target != target)
                    throw new ToolException($"The ISO is {Targets.Name(target)}, not {Targets.Name(o.Target.Value)} as /Target says.");
                if (selected.Count == 0 || (o.Editions != null && missing.Count > 0))
                    throw new ToolException($"The ISO has no {string.Join(" or ", missing)} image; use the business (volume licensing) {Targets.Release(target)} ISO.");
                if (target == Target.Win11)
                {
                    // ESU is Windows 10's: refused before anything is serviced, and the keys typed are never written.
                    if (esuMaks != null) throw new ToolException("ESU is for Windows 10 only; build Windows 11 media without /Esu.");
                    // The Catalog titles and the ISO's name are 26H2's, so other Windows 11 releases aren't serviced as if they were.
                    if (selected.Any(i => i.Build != Targets.Win11Build))
                        throw new ToolException($"The ISO is Windows 11 build {string.Join(", ", selected.Select(i => i.Build).Distinct())}; this tool builds Windows 11 26H2 (build {Targets.Win11Build}) media only. Use this ISO for upgrades as it is.");
                    if (SystemProbe.CurrentBuild(out _) < Targets.Win11FirstBuild)
                        log.Warn($"This PC runs build {SystemProbe.CurrentBuild(out _)}: Microsoft services Windows 11 26H2 images with the DISM of Windows 11 24H2 or later. An update DISM can't add here is installed on the devices instead.");
                }
                else if (selected.Any(i => i.Build != Thresholds.TargetBuild)) throw new ToolException("The ISO isn't Windows 10 22H2 (build 19045).");
                var arch = selected[0].Architecture;
                var language = selected[0].DefaultLanguage ?? selected[0].Languages.FirstOrDefault() ?? "unknown";
                log.Info($"Images kept: {string.Join(", ", selected.Select(i => i.EditionId))} ({arch}, {language}); " +
                         $"{images.Count - selected.Count} other index(es) stripped");

                plan.Add("Download the updates");
                log.Step("Download the updates");
                var packages = UpdateResolver.Resolve(o, arch, updates, log, target);
                var warnings = new List<string>();
                var applied = new List<string>();
                bool updateWinRe = packages.Find(PackageRoles.SafeOsDu) != null;
                bool updateSetup = packages.Find(PackageRoles.SetupDu) != null;
                if (!updateWinRe) warnings.Add("WinRE not updated: no Safe OS Dynamic Update was found.");
                if (!updateSetup) warnings.Add("Setup not updated: no Setup Dynamic Update was found.");
                plan.Add("Export the kept images");
                if (updateWinRe) plan.Add("Update the recovery environment");
                plan.AddRange(selected.Select(i => "Service " + Targets.ProductName(target, i.EditionId)));
                plan.Add("Recompress the images");
                // Only for the bootable stick, so only when asked: in-place upgrades never start boot.wim.
                bool updateBoot = o.BootImage && packages.BootImageUpdate() != null;
                if (updateBoot) plan.Add("Update the boot image");
                if (updateSetup) plan.Add("Update Setup");
                plan.AddRange(new[] { "Add the post-install updates", "Write the ISO", "Verify the ISO" });
                log.Plan(plan);

                var serviced = Path.Combine(work, "install.wim");
                using (new KeepAwake())
                {
                    log.Step("Export the kept images", selected.Count);
                    var exportKey = mediaKey + "|" + string.Join(",", selected.Select(i => $"{i.Index}:{i.EditionId}"));
                    if (Reusable(work, ExportMark, exportKey) && File.Exists(serviced)) log.Info("Reusing the exported images from the last build.");
                    else
                    {
                        Invalidate(work, ExportMark);
                        ClearFromWork(serviced);
                        foreach (var image in selected)
                            Dism($"/Export-Image /SourceImageFile:\"{installImage}\" /SourceIndex:{image.Index} /DestinationImageFile:\"{serviced}\" /Compress:fast /CheckIntegrity", log);
                        Mark(work, ExportMark, exportKey);
                    }

                    var winre = updateWinRe ? UpdateWinRe(serviced, exportKey, packages, updates, work, mount, applied, warnings, log) : null;
                    // The first commit makes the export serviced: until then a failed build leaves it untouched and reusable.
                    for (int index = 1; index <= selected.Count; index++)
                        ServiceImage(serviced, index, selected[index - 1], target, packages, updates, mount, winre, applied, warnings,
                            () => Invalidate(work, ExportMark), log);
                }

                log.Step("Recompress the images", selected.Count);
                var final = Path.Combine(work, "install-final.wim");
                for (int index = 1; index <= selected.Count; index++)
                    Dism($"/Export-Image /SourceImageFile:\"{serviced}\" /SourceIndex:{index} /DestinationImageFile:\"{final}\" /Compress:max /CheckIntegrity", log);
                var servicedImages = MediaAccess.ReadImages(final, log);
                foreach (var entry in packages.Packages.Where(e => e.Role == PackageRoles.LatestLcu || e.Role == PackageRoles.BaseLcu))
                {
                    foreach (var image in servicedImages.Where(i => applied.Contains($"{i.EditionId}:KB{entry.Kb}")))
                    {
                        // An LCU the support page didn't place: the image it went into now shows its level.
                        if (entry.Ubr == 0) entry.Ubr = image.SpBuild;
                        // DISM's success isn't the last word: the image must be at the update's level.
                        else if (image.SpBuild < entry.Ubr)
                            throw new ToolException($"{image.EditionId} is at {image.Build}.{image.SpBuild} after KB{entry.Kb}, which brings {image.Build}.{entry.Ubr}; the image isn't distributed.");
                    }
                }
                Json.WriteFile(Path.Combine(updates, "updates.json"), packages);
                int ubr = servicedImages.Min(i => i.SpBuild);
                // The media stops being an untouched copy of the stock ISO here.
                Invalidate(work, MediaMark);
                Fs.DeleteFileIfExists(Path.Combine(media, @"sources\install.esd"));
                Fs.DeleteFileIfExists(Path.Combine(media, @"sources\install.wim"));
                File.Move(final, Path.Combine(media, @"sources\install.wim"));

                if (updateBoot) UpdateBootImage(media, target, packages, updates, work, mount, applied, warnings, log);
                if (updateSetup) UpdateSetup(media, target, packages, updates, work, applied, log);

                log.Step("Add the post-install updates");
                StageUpdates(Path.Combine(media, Paths.MediaToolFolder), packages, updates);

                var isoName = target == Target.Win11
                    ? $"Win11_26H2_{language}_{arch}_{Targets.Win11Build}.{ubr}.iso"
                    : $"Win10_22H2_{language}_{arch}_19045.{ubr}.iso";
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
                    Target = target.ToString(),
                    EsuUpdates = Targets.HasEsu(target) ? packages.Packages.Where(EsuRefresh.IsEsuUpdate).ToList() : null,
                };

                // The ADK's oscdimg.exe when it's installed, else Windows' own writer, whose ISO is checked against the media.
                bool adk = FindOscdimg() != null;
                string sha = null, notWritten = null;
                try
                {
                    sha = WriteVerifiedIso(media, isoPath, arch, target, log);
                }
                // Windows' writer failing after hours of servicing: the media is kept as a folder, which write-iso turns into the ISO.
                catch (ToolException ex) when (!adk)
                {
                    notWritten = ex.Message;
                }
                if (notWritten != null)
                {
                    var folder = Path.Combine(outDir, Path.GetFileNameWithoutExtension(isoName));
                    Fs.DeleteDirectoryIfExists(folder);
                    Directory.Move(media, folder);
                    manifest.IsoFile = Path.GetFileName(folder);
                    manifest.Warnings.Add($"{notWritten} Produced a media folder instead of an ISO (not hash-checked).");
                    Json.WriteFile(folder + PackageIndex.ManifestSuffix, manifest);
                    PlaceBeside(folder, outDir, esuMaks, log);
                    log.Warn($"{notWritten} Patched media folder: {folder}. To make the ISO without building again: WindowsUpgradeTool write-iso /ISO \"{folder}\"");
                }
                else
                {
                    manifest.IsoFile = isoName;
                    manifest.Sha256 = sha;
                    Json.WriteFile(isoPath + PackageIndex.ManifestSuffix, manifest);
                    PlaceBeside(isoPath, outDir, esuMaks, log);
                    log.Success($"Patched ISO: {isoPath}");
                }

                // An operator's own package folder is theirs to tidy, even when it is this updates folder.
                if (o.MsuFolder != null && Fs.SamePath(Path.GetFullPath(o.MsuFolder), updates))
                    log.Info("Unused downloads are kept: the package folder is the updates folder.");
                else RemoveUnusedDownloads(updates, packages, target, arch, warnings, log);
                try
                {
                    Fs.DeleteDirectoryIfExists(work);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    warnings.Add($"The build folder {work} couldn't be removed yet ({ex.Message}); the next build clears it.");
                }
                foreach (var w in warnings) log.Warn(w);
                log.Success(target == Target.Win11
                    ? $"Image level {Targets.Win11Build}.{ubr}; updates: {string.Join(", ", manifest.UpdatesApplied)}."
                    : $"Image level 19045.{ubr}; updates: {string.Join(", ", manifest.UpdatesApplied)}; ESU keys {(esuMaks != null ? $"Year 1–{esuMaks.Count}" : "not included")}.");
                return ExitCode.Ok;
            }
            catch (OperationCanceledException)
            {
                // Ready to start again: no image left mounted and no build folder (WriteVerifiedIso removes a half-written ISO). Downloads stay.
                using (Cancellation.Recovering())
                {
                    log.Warn("Cancelled: discarding the mounted image and what the build changed…");
                    Proc.Dism($"/Unmount-Image /MountDir:\"{mount}\" /Discard", log);
                    Proc.Dism("/Cleanup-Mountpoints", log);
                    try
                    {
                        if (KeepCheckpointsOnly(work)) log.Info("The finished copy, export and recovery environment are kept: the next build starts from them.");
                    }
                    catch (ToolException ex)
                    {
                        log.Warn(ex.Message);
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        log.Warn($"Couldn't remove {work} yet ({ex.Message}); the next build clears it.");
                    }
                }
                throw;
            }
        }

        /// <summary>
        /// Microsoft's order for each edition: the cumulative update (it carries the servicing stack), the refreshed WinRE,
        /// component clean-up, then the .NET update. The ESU preparation package isn't added: /Auto Upgrade supports only
        /// cumulative, servicing stack, Setup and Safe OS updates in the image, so the device installs it after the upgrade.
        /// </summary>
        private static void ServiceImage(string wim, int index, ImageInfo original, Target target, PackageIndex packages, string updates, string mount,
            string winre, List<string> applied, List<string> warnings, Action beforeCommit, Logger log)
        {
            // One part per DISM run: mount, the cumulative update(s), clean-up, the .NET files, save. A run that turns out
            // not to happen leaves the step short of its count, which is fine.
            // Windows 10's updates after October 2025 are ESU updates, and Microsoft doesn't support ESU updates in offline servicing
            // (they fail with 0x80073713): its images stop at KB5066791, the last public one, and devices install the newest
            // online once ESU is activated.
            var offlineLcus = target == Target.Win10 ? new List<PackageEntry>() : packages.FindAll(PackageRoles.LatestLcu);
            int lcus = offlineLcus.Count(e => PatchNeeds.Lcu(e, original.SpBuild));
            bool baseLcu = lcus == 0 && target == Target.Win10 && PatchNeeds.BaseLcu(original.SpBuild);
            bool cleansUp = lcus > 0 || baseLcu || winre != null;
            int parts = 1 + lcus + (baseLcu ? 1 : 0) + (cleansUp ? 1 : 0) + packages.FindAll(PackageRoles.DotNet).Count + 1;
            log.Step("Service " + Targets.ProductName(target, original.EditionId), parts);
            log.Info($"  {original.EditionId} is at {original.Build}.{original.SpBuild}");
            Directory.CreateDirectory(mount);
            Dism($"/Mount-Image /ImageFile:\"{wim}\" /Index:{index} /MountDir:\"{mount}\"", log);
            bool committed = false;
            try
            {
                // Only what the image lacks, judged from its UBR; DISM has the last word on the rest. Superseded updates aren't
                // applied: Windows 11's newest LCU, or Windows 10's KB5066791. A failed update stops the build: Microsoft says not
                // to distribute an image whose servicing failed, and a failed /Add-Package can leave pending operations in the mount.
                if (target == Target.Win10)
                    foreach (var esu in packages.FindAll(PackageRoles.LatestLcu))
                        log.Info($"  KB{esu.Kb} is an ESU update: it can't go into an image; devices install it once ESU is activated");
                var latest = new List<PackageEntry>();
                foreach (var entry in offlineLcus)
                {
                    if (PatchNeeds.Lcu(entry, original.SpBuild)) latest.Add(entry);
                    else log.Info($"  already at or past {original.Build}.{entry.Ubr}: {entry.Title}");
                }
                bool lcuApplied = latest.Aggregate(false, (any, entry) => Add(mount, original.EditionId, entry, updates, applied, log) | any);
                bool changed = lcuApplied;
                // KB5066791 is Windows 10's ESU baseline; Windows 11 has none.
                if (!lcuApplied && target == Target.Win10 && PatchNeeds.BaseLcu(original.SpBuild))
                    changed |= Add(mount, original.EditionId, packages.Find(PackageRoles.BaseLcu), updates, applied, log);
                if (winre != null)
                {
                    ReplaceWinRe(mount, winre);
                    log.Info("  updated the recovery environment");
                    changed = true;
                }
                if (changed)
                {
                    // Before .NET, as Microsoft does; without /ResetBase on the main OS.
                    var cleanup = Proc.Dism($"/Image:\"{mount}\" /Cleanup-Image /StartComponentCleanup", log);
                    if (cleanup.ExitCode != 0) warnings.Add($"Component clean-up on {original.EditionId} returned {cleanup.Hex}.");
                }
                foreach (var entry in packages.FindAll(PackageRoles.DotNet))
                    changed |= Add(mount, original.EditionId, entry, updates, applied, log);

                if (!changed)
                {
                    log.Info($"  {original.EditionId} needs nothing; left unchanged.");
                    return;
                }
                beforeCommit();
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

        private static void ReplaceWinRe(string mount, string winre)
        {
            var target = Path.Combine(mount, @"Windows\System32\Recovery\winre.wim");
            var attributes = File.Exists(target) ? File.GetAttributes(target) : FileAttributes.Hidden | FileAttributes.System;
            if (File.Exists(target)) File.SetAttributes(target, FileAttributes.Normal);
            File.Copy(winre, target, true);
            File.SetAttributes(target, attributes);
        }

        /// <summary>
        /// Microsoft's WinRE refresh, done once and copied into every edition: the cumulative update (for its servicing stack;
        /// 0x8007007E is a known, ignorable result), the newest Safe OS Dynamic Update, clean-up, export. Setup runs its SafeOS
        /// phase from WinRE. Returns the new winre.wim, or null when it failed and the images keep their own.
        /// </summary>
        private static string UpdateWinRe(string wim, string exportKey, PackageIndex packages, string updates, string work, string mount,
            List<string> applied, List<string> warnings, Logger log)
        {
            // The servicing stack comes with the cumulative update: Windows 10's KB5066791 (its newer ones are ESU updates, which
            // can't be serviced offline), Windows 11's newest.
            var lcu = packages.Find(PackageRoles.BaseLcu) ?? packages.FindAll(PackageRoles.LatestLcu).FirstOrDefault();
            var safeOs = packages.Find(PackageRoles.SafeOsDu);
            var original = Path.Combine(work, "winre.wim");
            var updated = Path.Combine(work, "winre-updated.wim");
            var reMount = Path.Combine(work, "winre-mount");
            // The same images and updates make the same WinRE: a build after a failed one starts from it.
            var key = $"{exportKey}|{lcu?.Kb}|{safeOs.Kb}";
            if (Reusable(work, WinReMark, key) && File.Exists(updated))
            {
                log.Step("Update the recovery environment");
                log.Info("Reusing the updated recovery environment from the last build.");
                applied.Add($"WinRE:KB{safeOs.Kb}");
                return updated;
            }
            Invalidate(work, WinReMark);
            // Mount and unmount Windows to copy WinRE out, mount WinRE, the updates, clean-up, save, export.
            log.Step("Update the recovery environment", lcu != null ? 8 : 7);
            Directory.CreateDirectory(mount);
            Dism($"/Mount-Image /ImageFile:\"{wim}\" /Index:1 /MountDir:\"{mount}\" /ReadOnly", log);
            try
            {
                var source = Path.Combine(mount, @"Windows\System32\Recovery\winre.wim");
                if (!File.Exists(source))
                {
                    warnings.Add("WinRE not updated: the image has no winre.wim.");
                    return null;
                }
                File.Copy(source, original, true);
                File.SetAttributes(original, FileAttributes.Normal);
            }
            finally
            {
                using (Cancellation.Recovering())
                    Proc.Dism($"/Unmount-Image /MountDir:\"{mount}\" /Discard", log);
            }

            Directory.CreateDirectory(reMount);
            Dism($"/Mount-Image /ImageFile:\"{original}\" /Index:1 /MountDir:\"{reMount}\"", log);
            bool committed = false;
            try
            {
                // Only its servicing stack is wanted here: Microsoft's script tolerates 0x8007007E, and 0x800F081E means it
                // doesn't apply. Any other failure leaves WinRE as it was rather than updating an image DISM gave up on.
                if (lcu != null)
                {
                    var r = Proc.Dism($"/Image:\"{reMount}\" /Add-Package /PackagePath:\"{Path.Combine(updates, lcu.File)}\"", log);
                    if (r.ExitCode != 0 && r.Code != 0x8007007E && r.Code != 0x800F081E)
                        throw new ToolException($"WinRE: {lcu.Title} failed ({r.Hex}): {r.Tail(2)}");
                }
                Dism($"/Image:\"{reMount}\" /Add-Package /PackagePath:\"{Path.Combine(updates, safeOs.File)}\"", log);
                var cleanup = Proc.Dism($"/Image:\"{reMount}\" /Cleanup-Image /StartComponentCleanup /ResetBase /Defer", log);
                if (cleanup.ExitCode != 0) warnings.Add($"WinRE clean-up returned {cleanup.Hex}.");
                Dism($"/Unmount-Image /MountDir:\"{reMount}\" /Commit", log);
                committed = true;
                Dism($"/Export-Image /SourceImageFile:\"{original}\" /SourceIndex:1 /DestinationImageFile:\"{updated}\"", log);
                Mark(work, WinReMark, key);
                applied.Add($"WinRE:KB{safeOs.Kb}");
                log.Info("  added " + safeOs.Title);
                return updated;
            }
            catch (ToolException ex)
            {
                warnings.Add("WinRE not updated: " + ex.Message);
                log.Warn("  WinRE not updated: " + ex.Message);
                return null;
            }
            finally
            {
                if (!committed)
                    using (Cancellation.Recovering())
                        Proc.Dism($"/Unmount-Image /MountDir:\"{reMount}\" /Discard", log);
            }
        }

        /// <summary>
        /// WinPE (boot.wim), as Microsoft's media script does: the cumulative update into each image (Windows 10's
        /// KB5066791, Windows 11's newest with its checkpoints), clean-up, export; then from the Setup image its setup.exe
        /// and setuphost.exe, which must match boot.wim, and the serviced boot manager, copied onto the media. An upgrade
        /// from the running Windows never starts boot.wim; the bootable stick does, and firmware with Secure Boot's boot
        /// manager revocations (KB5025885) refuses media built before the January 2025 updates. A copy is serviced, so a
        /// failure leaves the media's boot.wim and boot files as they were, with a warning.
        /// </summary>
        internal static void UpdateBootImage(string media, Target target, PackageIndex packages, string updates, string work, string mount,
            List<string> applied, List<string> warnings, Logger log)
        {
            var lcu = packages.BootImageUpdate();
            var bootWim = Path.Combine(media, @"sources\boot.wim");
            if (!File.Exists(bootWim))
            {
                log.Step("Update the boot image");
                warnings.Add(@"Boot image not updated: the media has no sources\boot.wim.");
                return;
            }
            int count = MediaAccess.ReadImages(bootWim, log).Count;
            // Each image: mount, the update, clean-up, save; then each one's export.
            log.Step("Update the boot image", count * 5);
            var copy = Path.Combine(work, "boot.wim");
            var updated = Path.Combine(work, "boot-updated.wim");
            var files = Path.Combine(work, "winpe-files");
            Fs.DeleteFileIfExists(updated);
            Fs.DeleteDirectoryIfExists(files);
            Directory.CreateDirectory(files);
            File.Copy(bootWim, copy, true);
            File.SetAttributes(copy, FileAttributes.Normal);
            try
            {
                for (int index = 1; index <= count; index++)
                {
                    Directory.CreateDirectory(mount);
                    Dism($"/Mount-Image /ImageFile:\"{copy}\" /Index:{index} /MountDir:\"{mount}\"", log);
                    bool committed = false;
                    try
                    {
                        var add = $"/Image:\"{mount}\" /Add-Package /PackagePath:\"{Path.Combine(updates, lcu.File)}\"";
                        var r = Proc.Dism(add, log);
                        // Microsoft's script meets 0x8007007E on WinPE's servicing-stack pass and adds the update once more.
                        if (r.Code == 0x8007007E) r = Proc.Dism(add, log);
                        if (r.ExitCode != 0 && r.ExitCode != 3010 && r.Code != 0x800F081E)
                            throw new ToolException($"image {index}: {lcu.Title} failed ({r.Hex}): {r.Tail(2)}");
                        var cleanup = Proc.Dism($"/Image:\"{mount}\" /Cleanup-Image /StartComponentCleanup /ResetBase /Defer", log);
                        if (cleanup.ExitCode != 0) warnings.Add($"Boot image {index}: clean-up returned {cleanup.Hex}.");
                        // The last image is Setup's: its Setup files and boot manager go onto the media.
                        if (index == count)
                            foreach (var name in new[] { @"sources\setup.exe", @"sources\setuphost.exe", @"Windows\Boot\EFI\bootmgfw.efi", @"Windows\Boot\EFI\bootmgr.efi", @"Windows\Boot\EFI\boot.stl" })
                            {
                                var file = Path.Combine(mount, name);
                                if (File.Exists(file)) File.Copy(file, Path.Combine(files, Path.GetFileName(file)), true);
                            }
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
                for (int index = 1; index <= count; index++)
                    Dism($"/Export-Image /SourceImageFile:\"{copy}\" /SourceIndex:{index} /DestinationImageFile:\"{updated}\"{(index == count ? " /Bootable" : "")}", log);
            }
            catch (ToolException ex)
            {
                warnings.Add("Boot image not updated: " + ex.Message);
                log.Warn("  Boot image not updated: " + ex.Message);
                return;
            }

            // What goes onto the media, as Microsoft's script copies it: boot.wim; setup.exe, and setuphost.exe from 24H2 on;
            // every bootmgfw / boot<arch>.efi gets the serviced bootmgfw.efi, bootmgr.efi its own; and boot.stl.
            var sources = Path.Combine(media, "sources");
            var swaps = new List<KeyValuePair<string, string>> { new KeyValuePair<string, string>(updated, bootWim) };
            foreach (var name in target == Target.Win11 ? new[] { "setup.exe", "setuphost.exe" } : new[] { "setup.exe" })
                if (File.Exists(Path.Combine(files, name)) && File.Exists(Path.Combine(sources, name)))
                    swaps.Add(new KeyValuePair<string, string>(Path.Combine(files, name), Path.Combine(sources, name)));
            foreach (var efi in Directory.GetFiles(media, "b*.efi", SearchOption.AllDirectories))
            {
                var name = Path.GetFileName(efi).ToLowerInvariant();
                var source = name == "bootmgr.efi" ? "bootmgr.efi"
                    : name == "bootmgfw.efi" || name == "bootx64.efi" || name == "bootia32.efi" || name == "bootaa64.efi" ? "bootmgfw.efi" : null;
                if (source != null && File.Exists(Path.Combine(files, source))) swaps.Add(new KeyValuePair<string, string>(Path.Combine(files, source), efi));
            }
            if (File.Exists(Path.Combine(files, "boot.stl")))
                swaps.Add(new KeyValuePair<string, string>(Path.Combine(files, "boot.stl"), Path.Combine(media, @"efi\microsoft\boot\boot.stl")));

            // All or nothing: boot.wim and its setup.exe must match, so a failed copy puts back everything already replaced.
            var backup = Path.Combine(work, "boot-backup");
            Fs.DeleteDirectoryIfExists(backup);
            Directory.CreateDirectory(backup);
            var done = new List<KeyValuePair<string, string>>();
            try
            {
                for (int i = 0; i < swaps.Count; i++)
                {
                    var destination = swaps[i].Value;
                    string saved = null;
                    if (File.Exists(destination))
                    {
                        saved = Path.Combine(backup, i.ToString(CultureInfo.InvariantCulture));
                        File.SetAttributes(destination, FileAttributes.Normal);
                        File.Copy(destination, saved, true);
                    }
                    else Directory.CreateDirectory(Path.GetDirectoryName(destination));
                    done.Add(new KeyValuePair<string, string>(saved, destination));
                    File.Copy(swaps[i].Key, destination, true);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                foreach (var undo in done)
                {
                    try
                    {
                        if (undo.Key != null) File.Copy(undo.Key, undo.Value, true);
                        else Fs.DeleteFileIfExists(undo.Value);
                    }
                    catch (Exception undoEx) when (undoEx is IOException || undoEx is UnauthorizedAccessException)
                    {
                        log.Warn($"  Couldn't restore {Path.GetFileName(undo.Value)}: {undoEx.Message}");
                    }
                }
                warnings.Add("Boot image not updated: " + ex.Message);
                log.Warn("  Boot image not updated, the media's own boot files kept: " + ex.Message);
                return;
            }
            applied.Add($"WinPE:KB{lcu.Kb}");
            log.Info($"  boot image, Setup files and boot manager updated with {lcu.Title}");
        }

        /// <summary>
        /// The Setup Dynamic Update brings newer Setup files and compatibility data into \sources. setup.exe (and from 24H2
        /// setuphost.exe) stay as they are, the copies from the serviced boot.wim when it was serviced: they must match the
        /// ones in boot.wim, which is why Microsoft copies them back after the Setup Dynamic Update too.
        /// </summary>
        private static void UpdateSetup(string media, Target target, PackageIndex packages, string updates, string work, List<string> applied, Logger log)
        {
            log.Step("Update Setup");
            var setupDu = packages.Find(PackageRoles.SetupDu);
            var sources = Path.Combine(media, "sources");
            if (!File.Exists(Path.Combine(sources, "setup.exe"))) throw new ToolException(@"The media has no sources\setup.exe.");
            var keep = target == Target.Win11 ? new[] { "setup.exe", "setuphost.exe" } : new[] { "setup.exe" };
            var kept = keep.Where(name => File.Exists(Path.Combine(sources, name))).ToList();
            foreach (var name in keep.Except(kept)) log.Warn($"The media has no sources\\{name}; the Setup Dynamic Update's copy is used.");
            foreach (var name in kept) File.Copy(Path.Combine(sources, name), Path.Combine(work, name), true);
            var r = Proc.Run(Path.Combine(Paths.System32, "expand.exe"), $"\"{Path.Combine(updates, setupDu.File)}\" -F:* \"{sources}\"", log);
            if (r.ExitCode != 0) throw new ToolException($"Couldn't expand {setupDu.Title} ({r.Hex}): {r.Tail(2)}");
            foreach (var name in kept) File.Copy(Path.Combine(work, name), Path.Combine(sources, name), true);
            applied.Add($"Setup:KB{setupDu.Kb}");
            log.Info("  added " + setupDu.Title);
        }

        /// <summary>True when the package went in; false when the image doesn't need it.</summary>
        private static bool Add(string mount, string edition, PackageEntry entry, string updates, List<string> applied, Logger log)
        {
            var result = PackageInstaller.Offline(mount, Path.Combine(updates, entry.File), log, allowNotApplicable: true);
            if (result == PackageResult.NotApplicable)
            {
                log.Info($"  not applicable: {entry.Describe()}");
                return false;
            }
            applied.Add($"{edition}:KB{entry.Kb}");
            log.Info($"  added {entry.Describe()}");
            return true;
        }

        /// <summary>
        /// WindowsUpgradeTool\ on the media: the updates the fast lane and the post-upgrade stage install on the device. A Windows 11
        /// LCU keeps its own folder with its checkpoints, so the device's DISM finds them beside it.
        /// </summary>
        private static void StageUpdates(string toolDir, PackageIndex packages, string updates)
        {
            var packageDir = Path.Combine(toolDir, "Packages");
            Directory.CreateDirectory(packageDir);
            var onMedia = new PackageIndex();
            foreach (var role in new[] { PackageRoles.Enablement, PackageRoles.BaseLcu, PackageRoles.EsuPrep, PackageRoles.LatestLcu, PackageRoles.Checkpoint, PackageRoles.LatestDotNet })
            {
                foreach (var entry in packages.FindAll(role))
                {
                    var destination = Path.Combine(packageDir, entry.File);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination));
                    File.Copy(Path.Combine(updates, entry.File), destination, true);
                    onMedia.Packages.Add(entry);
                }
            }
            Json.WriteFile(Path.Combine(toolDir, "packages.json"), onMedia);
        }

        /// <summary>
        /// After a good build: this Windows's downloads the build didn't use (last month's, superseded ones) go, so the updates
        /// folder doesn't grow build after build. One that can't go yet is a warning: the build itself is done.
        /// </summary>
        private static void RemoveUnusedDownloads(string updates, PackageIndex packages, Target target, string arch, List<string> warnings, Logger log)
        {
            var files = Directory.GetFiles(updates, "*", SearchOption.AllDirectories).Select(f => f.Substring(updates.Length + 1));
            var removed = new List<string>();
            foreach (var file in UpdatePicker.Unused(packages, files, target, arch))
            {
                var path = Path.Combine(updates, file);
                try
                {
                    File.Delete(path);
                    removed.Add(file);
                    // A Windows 11 cumulative update's own folder (KB…\) goes with its last file.
                    var folder = Path.GetDirectoryName(path);
                    if (!Fs.SamePath(folder, updates) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    warnings.Add($"Couldn't remove {path}, which this build didn't use ({ex.Message}); delete it once nothing uses it.");
                }
            }
            if (removed.Count > 0) log.Info($"Removed {removed.Count} download(s) this build didn't use from {updates}: {string.Join(", ", removed)}");
        }

        /// <summary>
        /// The ISO holds Windows and its updates only. The tool and the ESU keys sit beside it in the deployment folder, so a
        /// copied ISO carries no keys.
        /// </summary>
        private static void PlaceBeside(string media, string outDir, List<string> esuMaks, Logger log)
        {
            var keys = media.TrimEnd('\\') + PackageIndex.EsuSuffix;
            if (esuMaks != null)
            {
                File.WriteAllText(keys, EsuBlob.Protect(esuMaks));
                log.Info($"ESU keys saved beside the ISO in {Path.GetFileName(keys)}: {string.Join(", ", esuMaks.Select((k, i) => $"Year {i + 1} {Keys.Mask(k)}"))}.");
            }
            else Fs.DeleteFileIfExists(keys);
            var tool = Path.Combine(outDir, "WindowsUpgradeTool.exe");
            if (!Fs.SamePath(Paths.RunningExe, tool)) File.Copy(Paths.RunningExe, tool, true);
            BrandingFile.CopyTo(outDir);
        }

        /// <summary>The ADK's oscdimg.exe: where the ADK says it's installed (KitsRoot10), else its default folder; null without it.</summary>
        internal static string FindOscdimg()
        {
            var roots = new List<string>();
            foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
                using (var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                using (var key = machine.OpenSubKey(@"SOFTWARE\Microsoft\Windows Kits\Installed Roots"))
                    if (key?.GetValue("KitsRoot10") is string root && root.Length > 0) roots.Add(root);
            var programFiles = Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? Environment.GetEnvironmentVariable("ProgramFiles");
            roots.Add(Path.Combine(programFiles, @"Windows Kits\10"));
            foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
                foreach (var arch in new[] { "amd64", "x86", "arm64" })
                {
                    var path = Path.Combine(root, @"Assessment and Deployment Kit\Deployment Tools", arch, @"Oscdimg\oscdimg.exe");
                    if (File.Exists(path)) return path;
                }
            return null;
        }

        /// <summary>
        /// The media written as an ISO under another name, checked, hashed, then put in the ISO's place; the hash is returned.
        /// Written under another name so a failed write never leaves a half ISO under the real one, and an earlier good ISO
        /// keeps its name, manifest and keys until then. A failure leaves no partial file and the ISO as it was.
        /// </summary>
        internal static string WriteVerifiedIso(string media, string iso, string arch, Target target, Logger log)
        {
            var oscdimg = FindOscdimg();
            // Ending in .iso: the check mounts it.
            var partial = Path.Combine(Path.GetDirectoryName(iso), Path.GetFileNameWithoutExtension(iso) + ".partial.iso");
            try
            {
                log.Step("Write the ISO");
                BuildIso(oscdimg, media, partial, arch, target, log);
                log.Step("Verify the ISO");
                // Windows' writer has no exit code to go by: its ISO must mount and hold every file of the media at its size.
                if (oscdimg == null) CheckWritten(partial, media, log);
                var sha = Fs.Sha256(partial, p => Ui.Progress("SHA-256", p));
                Ui.EndProgress();
                Fs.DeleteFileIfExists(iso);
                File.Move(partial, iso);
                return sha;
            }
            finally
            {
                try
                {
                    Fs.DeleteFileIfExists(partial);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    log.Detail($"Couldn't remove {partial}: {ex.Message}");
                }
            }
        }

        private static void CheckWritten(string isoFile, string media, Logger log)
        {
            log.Info("Checking the written ISO against the media…");
            var source = media.TrimEnd('\\');
            using (var mounted = MediaAccess.Mount(isoFile, log))
            {
                var wrong = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
                    .Select(f => f.Substring(source.Length + 1))
                    .Where(name =>
                    {
                        var written = new FileInfo(Path.Combine(mounted.Root, name));
                        return !written.Exists || written.Length != new FileInfo(Path.Combine(source, name)).Length;
                    })
                    .ToList();
                if (wrong.Count > 0)
                    throw new ToolException($"The written ISO doesn't match the media: {wrong.Count} file(s) missing or of another size, such as {string.Join(", ", wrong.Take(3))}.");
            }
        }

        internal static void BuildIso(string oscdimg, string media, string isoPath, string arch, Target target, Logger log)
        {
            var etfs = Path.Combine(media, @"boot\etfsboot.com");
            var efi = Path.Combine(media, @"efi\microsoft\boot\efisys.bin");
            string boot = File.Exists(etfs) && File.Exists(efi) ? $"-bootdata:2#p0,e,b\"{etfs}\"#pEF,e,b\"{efi}\""
                : File.Exists(efi) ? $"-bootdata:1#pEF,e,b\"{efi}\""
                : File.Exists(etfs) ? $"-b\"{etfs}\"" : "";
            // No boot order file (-yo): only a DVD of an image over 4.5 GB needs one, and the ISOs go to shares and sticks.
            Fs.DeleteFileIfExists(isoPath);
            log.Info("Writing the ISO…");
            var label = target == Target.Win11 ? "W11_26H2_" : "W10_22H2_";
            if (oscdimg == null)
            {
                // No ADK: Windows' own writer.
                IsoWriter.Write(media, isoPath, label + arch.ToUpperInvariant(), File.Exists(etfs) ? etfs : null, File.Exists(efi) ? efi : null, log);
                return;
            }
            var r = Proc.Run(oscdimg, $"-m -o -u2 -udfver102 -l{label}{arch.ToUpperInvariant()} {boot} \"{media}\" \"{isoPath}\"", log);
            if (r.ExitCode != 0) throw new ToolException($"oscdimg failed ({r.Hex}): {r.Tail()}");
        }

        /// <summary>
        /// A file in the output folder, open with no sharing for the whole build: another build into the same folder can't open
        /// it and stops. Windows closes and deletes it when this build ends, however it ends.
        /// </summary>
        internal static FileStream LockOutputFolder(string outDir)
        {
            try
            {
                return new FileStream(Path.Combine(outDir, "WindowsUpgradeTool-build.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite,
                    FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            // ERROR_SHARING_VIOLATION: another build holds it. Any other failure is reported as it is.
            catch (IOException ex) when ((ex.HResult & 0xFFFF) == 32)
            {
                throw new ToolException($"Another build is already running into {outDir}. Wait for it to finish, or choose another output folder.");
            }
        }

        internal static void ResetWorkFolder(string work, string mount, Logger log)
        {
            // /Cleanup-Mountpoints doesn't unmount images still mounted: both of this tool's mount folders are discarded first.
            foreach (var dir in new[] { mount, Path.Combine(work, "winre-mount") })
            {
                if (!Directory.Exists(dir) || !Directory.EnumerateFileSystemEntries(dir).Any()) continue;
                log.Warn("Discarding an image left mounted by an earlier run…");
                Proc.Dism($"/Unmount-Image /MountDir:\"{dir}\" /Discard", log);
            }
            // Whatever an interrupted or crashed run left behind: mount points first, then the folder, except an untouched
            // copy of the source and an untouched export, which the build checks against its source before reusing.
            Proc.Dism("/Cleanup-Mountpoints", log);
            Proc.Dism("/Cleanup-Wim", log);
            Directory.CreateDirectory(work);
            if (KeepCheckpointsOnly(work)) log.Info("Found work from the last build; it's reused where the source is unchanged.");
        }

        private const string MediaMark = "media.key";
        private const string ExportMark = "export.key";
        private const string WinReMark = "winre.key";

        /// <summary>What a checkpoint was made from: a changed source (another file, or the same name rewritten) never matches.</summary>
        private static string SourceKey(string file)
        {
            var info = new FileInfo(file);
            return $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        }

        private static bool Reusable(string work, string mark, string key)
        {
            var path = Path.Combine(work, mark);
            return File.Exists(path) && File.ReadAllText(path) == key;
        }

        /// <summary>Written only after the step finished: a half-done copy or export never carries a mark.</summary>
        private static void Mark(string work, string mark, string key) => File.WriteAllText(Path.Combine(work, mark), key);

        private static void Invalidate(string work, string mark) => Fs.DeleteFileIfExists(Path.Combine(work, mark));

        /// <summary>Deletes everything in the build folder but marked checkpoints; true when one was kept.</summary>
        private static bool KeepCheckpointsOnly(string work)
        {
            if (!Directory.Exists(work)) return false;
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(Path.Combine(work, MediaMark))) keep.UnionWith(new[] { MediaMark, "media" });
            if (File.Exists(Path.Combine(work, ExportMark))) keep.UnionWith(new[] { ExportMark, "install.wim" });
            if (File.Exists(Path.Combine(work, WinReMark))) keep.UnionWith(new[] { WinReMark, "winre-updated.wim" });
            foreach (var entry in Directory.EnumerateFileSystemEntries(work).ToList())
            {
                if (!keep.Contains(Path.GetFileName(entry))) ClearFromWork(entry);
            }
            return keep.Count > 0;
        }

        /// <summary>A file or folder in the build folder, deleted.</summary>
        private static void ClearFromWork(string entry)
        {
            try
            {
                if (Directory.Exists(entry)) Fs.DeleteDirectoryIfExists(entry);
                else Fs.DeleteFileIfExists(entry);
            }
            // Named here: Windows's own message may name a file deep inside, or nothing. A still-mounted image is the usual cause.
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                throw new ToolException($"Couldn't delete {entry} from the build folder: {ex.Message} Close any program or Explorer window using it, " +
                                        "or restart Windows if an image is still mounted there, then build again.", ex);
            }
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
        public static PackageIndex Resolve(Options o, string arch, string updates, Logger log, Target target)
        {
            var index = new PackageIndex();
            bool catalogFailed = false;
            if (!o.NoCatalog)
            {
                try
                {
                    if (target == Target.Win11) FromCatalogWin11(index, o, arch, updates, log);
                    else FromCatalog(index, o, arch, updates, log);
                }
                catch (WebException ex)
                {
                    if (string.IsNullOrWhiteSpace(o.MsuFolder)) throw new ToolException("Microsoft Update Catalog unreachable and no /MsuFolder given: " + ex.Message);
                    catalogFailed = true;
                    log.Warn("Microsoft Update Catalog unreachable (" + ex.Message + "); using /MsuFolder.");
                }
            }
            if (!string.IsNullOrWhiteSpace(o.MsuFolder))
                FromFolder(index, Path.GetFullPath(o.MsuFolder), updates, o.NoDotNet, target, arch, (o.NoCatalog || catalogFailed) ? null : new CatalogClient(log), log);

            if (target == Target.Win11)
            {
                // No ESU baseline, ESU preparation or enablement package: only the LCU matters, and the devices install a
                // missing one from Windows Update or WSUS, so its absence warns.
                if (index.Find(PackageRoles.LatestLcu) == null)
                    log.Warn($"No Windows 11 26H2 cumulative update for {arch}: the image keeps its own level.");
                Json.WriteFile(Path.Combine(updates, "updates.json"), index);
                foreach (var p in index.Packages) log.Info($"  {p.Role}: {p.Describe()}");
                return index;
            }

            foreach (var entry in index.FindAll(PackageRoles.BaseLcu)) entry.Ubr = Thresholds.EsuReadyUbr;
            foreach (var required in new[] { PackageRoles.BaseLcu, PackageRoles.EsuPrep })
                if (index.Find(required) == null)
                    throw new ToolException($"Missing required update {required} (KB{(required == PackageRoles.BaseLcu ? Thresholds.BaseLcuKb : Thresholds.EsuPrepKb)}).");
            if (index.Find(PackageRoles.Enablement) == null)
                log.Warn($"No KB{Thresholds.EnablementKb} (enablement package) for {arch}; put its MSU in /MsuFolder to enable the fast lane.");

            Json.WriteFile(Path.Combine(updates, "updates.json"), index);
            foreach (var p in index.Packages) log.Info($"  {p.Role}: {p.Describe()}");
            return index;
        }

        private static void FromCatalog(PackageIndex index, Options o, string arch, string updates, Logger log)
        {
            log.Info("Looking up updates in the Microsoft Update Catalog…");
            var catalog = new CatalogClient(log);
            AddByKb(index, catalog, PackageRoles.BaseLcu, Thresholds.BaseLcuKb, arch, updates, log);
            AddByKb(index, catalog, PackageRoles.EsuPrep, Thresholds.EsuPrepKb, arch, updates, log);

            bool hasPinned = UpdatePicker.TryParseMonth(o.UpdateMonth, out var pinned);
            if (hasPinned)
            {
                log.Info("Restricting Windows 10 updates to " + UpdatePicker.FormatReleaseShort(o.UpdateMonth));
                AddPinnedLcu(index, catalog, arch, pinned, o.UpdateMonth, updates, log);
            }
            else
            {
                AddLatestLcu(index, catalog, arch, updates, log);
            }

            if (!o.NoDotNet)
            {
                // Windows 10's .NET updates after October 2025 are ESU updates too, which can't go into an image: the last public one.
                var lastPublic = new DateTime(2025, 10, 1);
                var dotNetRows = catalog.Search(UpdatePicker.DotNetQuery(lastPublic, arch)).Concat(catalog.Search(UpdatePicker.DotNetQuery(lastPublic.AddMonths(-1), arch)));
                var dotNet = UpdatePicker.LatestDotNet(dotNetRows, arch);
                if (dotNet != null) Add(index, catalog, PackageRoles.DotNet, dotNet, updates, log);
                else log.Warn("No public .NET Framework cumulative update (September or October 2025) in the catalog; the image keeps its own.");
                if (hasPinned) AddPinnedDotNet(index, catalog, arch, pinned, dotNet?.Kb, updates, log);
                else AddLatestDotNet(index, catalog, arch, dotNet?.Kb, updates, log);
            }

            var dynamicRows = catalog.Search(UpdatePicker.DynamicUpdateQuery(arch));
            foreach (var safeOs in new[] { false, true })
            {
                // Title and product narrow it down; the description on the update's page settles it, as Microsoft says.
                var du = UpdatePicker.DynamicUpdates(dynamicRows, arch, safeOs).FirstOrDefault(e => UpdatePicker.DescribesDynamicUpdate(catalog.Description(e), safeOs));
                if (du == null) log.Warn($"No {(safeOs ? "Safe OS" : "Setup")} Dynamic Update for {arch} in the Catalog whose description says {(safeOs ? "ComponentUpdate" : "SetupUpdate")}.");
                else Add(index, catalog, safeOs ? PackageRoles.SafeOsDu : PackageRoles.SetupDu, du, updates, log);
            }

            var enablement = EnablementPackage.Url(arch);
            if (enablement != null)
                Download(index, catalog, PackageRoles.Enablement, Thresholds.EnablementKb, EnablementPackage.Title, new[] { enablement }, updates, log);
        }

        /// <summary>One update by its KB, for this architecture, downloaded into <paramref name="updates"/>.</summary>
        internal static void AddByKb(PackageIndex index, CatalogClient catalog, string role, string kb, string arch, string updates, Logger log) =>
            Add(index, catalog, role, UpdatePicker.ByKb(catalog.Search("KB" + kb), kb, arch), updates, log);

        /// <summary>Windows 10's newest cumulative update in the Catalog, of this month or the last; null when there's none past the ESU baseline.</summary>
        internal static CatalogEntry NewestLcu(CatalogClient catalog, string arch)
        {
            var thisMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
            var lcuRows = catalog.Search(UpdatePicker.LcuQuery(thisMonth, arch)).Concat(catalog.Search(UpdatePicker.LcuQuery(thisMonth.AddMonths(-1), arch)));
            var latest = UpdatePicker.LatestLcu(lcuRows, arch);
            return latest == null || latest.Kb == Thresholds.BaseLcuKb ? null : latest;
        }

        /// <summary>Windows 10's newest .NET Framework update in the Catalog, of this month or the prior two months.</summary>
        internal static CatalogEntry NewestDotNet(CatalogClient catalog, string arch)
        {
            var thisMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
            var rows = catalog.Search(UpdatePicker.DotNetQuery(thisMonth, arch))
                .Concat(catalog.Search(UpdatePicker.DotNetQuery(thisMonth.AddMonths(-1), arch)))
                .Concat(catalog.Search(UpdatePicker.DotNetQuery(thisMonth.AddMonths(-2), arch)));
            return UpdatePicker.LatestDotNet(rows, arch);
        }

        /// <summary>Windows 10's cumulative update for a specific month; null for the 2025-10 baseline or when none is found.</summary>
        internal static CatalogEntry LcuForMonth(CatalogClient catalog, string arch, DateTime month)
        {
            if (month <= UpdatePicker.EsuBaselineMonth) return null;
            var key = month.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            var rows = catalog.Search(UpdatePicker.LcuQuery(month, arch))
                .Where(e => string.Equals(UpdatePicker.TitleMonth(e), key, StringComparison.Ordinal));
            var entry = UpdatePicker.LatestLcu(rows, arch);
            return entry == null || entry.Kb == Thresholds.BaseLcuKb ? null : entry;
        }

        /// <summary>Windows 10's .NET Framework update for <paramref name="month"/> or up to two months prior (never newer, never before 2025-10).</summary>
        internal static CatalogEntry DotNetForMonth(CatalogClient catalog, string arch, DateTime month)
        {
            for (int offset = 0; offset <= 2; offset++)
            {
                var m = month.AddMonths(-offset);
                if (m < UpdatePicker.EsuBaselineMonth) break;
                var key = m.ToString("yyyy-MM", CultureInfo.InvariantCulture);
                var rows = catalog.Search(UpdatePicker.DotNetQuery(m, arch))
                    .Where(e => string.Equals(UpdatePicker.TitleMonth(e), key, StringComparison.Ordinal));
                var entry = UpdatePicker.LatestDotNet(rows, arch);
                if (entry != null) return entry;
            }
            return null;
        }

        /// <summary>Windows 10's cumulative update for <paramref name="month"/> (skipped for 2025-10 baseline; throws if missing).</summary>
        internal static void AddPinnedLcu(PackageIndex index, CatalogClient catalog, string arch, DateTime month, string updateMonth, string updates, Logger log)
        {
            if (month <= UpdatePicker.EsuBaselineMonth) return;
            var latest = LcuForMonth(catalog, arch, month);
            if (latest == null)
                throw new ToolException($"No Windows 10 22H2 cumulative update was found in the Microsoft Update Catalog for {updateMonth}. Pick an earlier month or Latest.");
            Add(index, catalog, PackageRoles.LatestLcu, latest, updates, log);
            int ubr = catalog.OsBuild(latest.Kb);
            foreach (var entry in index.FindAll(PackageRoles.LatestLcu)) entry.Ubr = ubr;
            log.Detail($"KB{latest.Kb} brings 19045.{(ubr > 0 ? ubr.ToString(CultureInfo.InvariantCulture) : "?")}");
        }

        /// <summary>Windows 10's .NET Framework update for <paramref name="month"/> (or up to 2 months prior), unless it's the image's (<paramref name="imageKb"/>).</summary>
        internal static void AddPinnedDotNet(PackageIndex index, CatalogClient catalog, string arch, DateTime month, string imageKb, string updates, Logger log)
        {
            var newest = DotNetForMonth(catalog, arch, month);
            if (newest != null && newest.Kb != imageKb) Add(index, catalog, PackageRoles.LatestDotNet, newest, updates, log);
        }

        /// <summary>Adds an already-resolved Catalog entry and optionally stamps its UBR on matching role entries.</summary>
        internal static void AddEntry(PackageIndex index, CatalogClient catalog, string role, CatalogEntry entry, string updates, Logger log, int ubr = 0)
        {
            Add(index, catalog, role, entry, updates, log);
            if (ubr > 0)
            {
                foreach (var p in index.FindAll(role)) p.Ubr = ubr;
            }
        }

        /// <summary>Windows 10's newest cumulative update, of this month or the last: an ESU update, which devices install once ESU is activated.</summary>
        internal static void AddLatestLcu(PackageIndex index, CatalogClient catalog, string arch, string updates, Logger log)
        {
            var latest = NewestLcu(catalog, arch);
            if (latest == null) return;
            Add(index, catalog, PackageRoles.LatestLcu, latest, updates, log);
            // Its level decides which images and devices need it; servicing fills it in when the page doesn't say.
            int ubr = catalog.OsBuild(latest.Kb);
            foreach (var entry in index.FindAll(PackageRoles.LatestLcu)) entry.Ubr = ubr;
            log.Detail($"KB{latest.Kb} brings 19045.{(ubr > 0 ? ubr.ToString(System.Globalization.CultureInfo.InvariantCulture) : "?")}");
        }

        /// <summary>Windows 10's newest .NET Framework update, unless it's the image's (<paramref name="imageKb"/>): it goes beside the image, for devices to install once ESU is activated.</summary>
        internal static void AddLatestDotNet(PackageIndex index, CatalogClient catalog, string arch, string imageKb, string updates, Logger log)
        {
            var newest = NewestDotNet(catalog, arch);
            if (newest != null && newest.Kb != imageKb) Add(index, catalog, PackageRoles.LatestDotNet, newest, updates, log);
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
                if (File.Exists(target))
                {
                    var expectedSha1 = UpdatePicker.Sha1FromFileName(file);
                    if (!string.IsNullOrEmpty(expectedSha1) && !string.Equals(Fs.Sha1(target), expectedSha1, StringComparison.OrdinalIgnoreCase))
                    {
                        log.Warn($"Cached update {file} failed SHA-1 verification; downloading it again.");
                        Fs.DeleteFileIfExists(target);
                        catalog.Download(url, target);
                    }
                    else
                    {
                        log.Detail("Already downloaded: " + file);
                    }
                }
                else
                {
                    log.Info($"Downloading {title}");
                    catalog.Download(url, target);
                }
                index.Packages.Add(new PackageEntry { Role = role, Kb = kb, File = file, Title = title });
            }
        }

        /// <summary>
        /// Windows 11 26H2: the newest LCU of this month or the last (with its checkpoints), the .NET update, and the newest
        /// Setup and Safe OS Dynamic Updates. No ESU baseline, ESU preparation or enablement package exists for it.
        /// </summary>
        private static void FromCatalogWin11(PackageIndex index, Options o, string arch, string updates, Logger log)
        {
            log.Info("Looking up Windows 11 26H2 updates in the Microsoft Update Catalog…");
            var catalog = new CatalogClient(log);
            var thisMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
            var lcuRows = catalog.Search(Win11UpdatePicker.LcuQuery(thisMonth, arch)).Concat(catalog.Search(Win11UpdatePicker.LcuQuery(thisMonth.AddMonths(-1), arch))).ToList();
            var latest = Win11UpdatePicker.LatestLcu(lcuRows, arch);
            if (latest == null)
                latest = Win11UpdatePicker.LatestLcu(catalog.Search(Win11UpdatePicker.LcuQuery(thisMonth.AddMonths(-2), arch)), arch);
            if (latest == null) log.Warn($"No Windows 11 26H2 cumulative update for {arch} in the Catalog.");
            else
            {
                int ubr = Win11UpdatePicker.Ubr(latest, arch);
                if (ubr == 0)
                {
                    log.Detail($"KB{latest.Kb}'s title doesn't name its build; asking its support page.");
                    ubr = catalog.OsBuild(latest.Kb, Targets.Win11Build);
                }
                DownloadLcu(index, catalog, latest, ubr, updates, log);
                log.Detail($"KB{latest.Kb} brings {Targets.Win11Build}.{(ubr > 0 ? ubr.ToString(System.Globalization.CultureInfo.InvariantCulture) : "?")}");
            }

            if (!o.NoDotNet)
            {
                var dotNetRows = catalog.Search(Win11UpdatePicker.DotNetQuery(thisMonth, arch))
                    .Concat(catalog.Search(Win11UpdatePicker.DotNetQuery(thisMonth.AddMonths(-1), arch)))
                    .Concat(catalog.Search(Win11UpdatePicker.DotNetQuery(thisMonth.AddMonths(-2), arch)));
                var dotNet = Win11UpdatePicker.LatestDotNet(dotNetRows, arch);
                if (dotNet != null) Add(index, catalog, PackageRoles.DotNet, dotNet, updates, log);
                else log.Warn($"No .NET Framework cumulative update for Windows 11 26H2 {arch} in the Catalog.");
            }

            var dynamicRows = catalog.Search(Win11UpdatePicker.DynamicUpdateQuery(arch));
            foreach (var safeOs in new[] { false, true })
            {
                var du = Win11UpdatePicker.LatestDynamicUpdate(dynamicRows, arch, safeOs);
                if (du == null) log.Warn($"No {(safeOs ? "Safe OS" : "Setup")} Dynamic Update for Windows 11 26H2 {arch} in the Catalog.");
                else Add(index, catalog, safeOs ? PackageRoles.SafeOsDu : PackageRoles.SetupDu, du, updates, log);
            }
        }

        /// <summary>
        /// Every file of the LCU's download dialog goes into a folder of its own (updates\KB&lt;lcu&gt;\): the update and its
        /// checkpoints alone, so a single DISM /Add-Package of the update finds them, as Microsoft documents.
        /// </summary>
        internal static void DownloadLcu(PackageIndex index, CatalogClient catalog, CatalogEntry lcu, int ubr, string updates, Logger log)
        {
            var urls = catalog.DownloadUrls(lcu);
            var byName = urls.ToDictionary(u => Path.GetFileName(new Uri(u).LocalPath), u => u, StringComparer.OrdinalIgnoreCase);
            var files = Checkpoints.Split(lcu.Kb, byName.Keys);
            if (files.Problem != null) throw new ToolException(files.Problem);
            var folder = Checkpoints.Folder(lcu.Kb);
            Directory.CreateDirectory(Path.Combine(updates, folder));
            foreach (var name in new[] { files.Target }.Concat(files.Checkpoints))
            {
                var relative = Path.Combine(folder, name);
                var destination = Path.Combine(updates, relative);
                if (File.Exists(destination)) log.Detail("Already downloaded: " + relative);
                else
                {
                    log.Info(name == files.Target ? $"Downloading {lcu.Title}" : $"Downloading its checkpoint KB{UpdatePicker.KbFromFileName(name)}");
                    catalog.Download(byName[name], destination);
                }
                index.Packages.Add(name == files.Target
                    ? new PackageEntry { Role = PackageRoles.LatestLcu, Kb = lcu.Kb, File = relative, Title = lcu.Title, Ubr = ubr }
                    : new PackageEntry { Role = PackageRoles.Checkpoint, Kb = UpdatePicker.KbFromFileName(name), File = relative, Title = $"Checkpoint KB{UpdatePicker.KbFromFileName(name)} for KB{lcu.Kb}" });
            }
            if (files.Checkpoints.Count > 0) log.Info($"KB{lcu.Kb} needs checkpoint(s) {string.Join(", ", files.Checkpoints.Select(n => "KB" + UpdatePicker.KbFromFileName(n)))}; they share its folder.");
        }

        /// <summary>
        /// Microsoft: a package folder holds only the target cumulative update and its checkpoints, and DISM finds the
        /// checkpoints beside the target (Checkpoint cumulative updates and the Microsoft Update Catalog). The highest KB is
        /// the target only in such a folder, so the Catalog's download list for it, which names its checkpoints, settles the
        /// rest: another cumulative update stops the build instead of being installed as a checkpoint.
        /// </summary>
        private static void CheckFolderCheckpoints(PackageIndex found, string arch, CatalogClient catalog, Logger log)
        {
            var lcu = found.Find(PackageRoles.LatestLcu);
            var others = found.FindAll(PackageRoles.Checkpoint);
            if (lcu == null || others.Count == 0) return;
            const string rule = "Microsoft's rule for a package folder: one cumulative update with its checkpoints, nothing else.";
            var names = string.Join(", ", others.Select(c => "KB" + c.Kb));
            if (catalog == null)
            {
                log.Warn($"KB{lcu.Kb} is taken as the cumulative update and {names} as its checkpoints, unchecked without the Catalog. {rule}");
                return;
            }
            try
            {
                var entry = Win11UpdatePicker.ByKb(catalog.Search("KB" + lcu.Kb), lcu.Kb, arch);
                if (entry == null)
                {
                    log.Warn($"KB{lcu.Kb} isn't in the Catalog as a Windows 11 26H2 cumulative update, so {names} can't be checked. {rule}");
                    return;
                }
                var files = catalog.DownloadUrls(entry).Select(u => Path.GetFileName(new Uri(u).LocalPath));
                var strangers = Win11UpdatePicker.NotCheckpointsOf(others, files);
                if (strangers.Count > 0)
                    throw new ToolException($"The package folder has {string.Join(", ", strangers.Select(s => "KB" + s.Kb))}, which " +
                                            $"{(strangers.Count == 1 ? "isn't a checkpoint" : "aren't checkpoints")} of KB{lcu.Kb}, the newest cumulative update there. " +
                                            $"{rule} Keep KB{lcu.Kb} and its checkpoints only, or use a folder a build filled (it has updates.json).");
                log.Info($"The Catalog confirms {names} as KB{lcu.Kb}'s checkpoints.");
            }
            catch (WebException ex)
            {
                log.Warn($"The Catalog can't be reached to check KB{lcu.Kb}'s checkpoints ({ex.Message}). {rule}");
            }
        }

        internal static void FromFolder(PackageIndex index, string folder, string updates, bool noDotNet, Target target, string arch,
            CatalogClient catalog, Logger log)
        {
            if (!Directory.Exists(folder)) throw new ToolException($"MSU folder not found: {folder}");
            var described = Path.Combine(folder, "updates.json");
            PackageIndex found;
            if (File.Exists(described)) found = Json.ReadFile<PackageIndex>(described);
            else if (target == Target.Win11)
            {
                found = UpdatePicker.ClassifyFolderWin11(Directory.GetFiles(folder, "*.msu"));
                log.Info("No updates.json in the folder: the highest-numbered windows11.0 MSU is taken as the cumulative update, the others as its checkpoints.");
                // Only when the folder's update is the one used: the Catalog's, when it came first, makes the folder's moot.
                if (index.Find(PackageRoles.LatestLcu) == null) CheckFolderCheckpoints(found, arch, catalog, log);
            }
            else found = UpdatePicker.ClassifyFolder(Directory.GetFiles(folder, "*.msu").Select(f => new KeyValuePair<string, long>(f, new FileInfo(f).Length)));

            var lcuKb = index.Find(PackageRoles.LatestLcu)?.Kb ?? found.Find(PackageRoles.LatestLcu)?.Kb;
            foreach (var entry in UpdatePicker.MissingRoles(index, found, noDotNet))
            {
                if (!UpdatePicker.FitsTarget(entry, target))
                {
                    log.Warn($"Skipped {entry.File} from the folder: it isn't a {Targets.Name(target)} update ({entry.Role}).");
                    continue;
                }
                var source = Path.Combine(folder, entry.File);
                if (!File.Exists(source)) throw new ToolException($"{described} lists {entry.File}, which isn't in the folder.");
                // A loose Windows 11 LCU and its checkpoints move into their own folder, as the Catalog's do.
                if ((entry.Role == PackageRoles.LatestLcu || entry.Role == PackageRoles.Checkpoint) && target == Target.Win11
                    && Path.GetDirectoryName(entry.File).Length == 0 && lcuKb != null)
                    entry.File = Path.Combine(Checkpoints.Folder(lcuKb), entry.File);
                var destination = Path.Combine(updates, entry.File);
                Directory.CreateDirectory(Path.GetDirectoryName(destination));
                if (!Fs.SamePath(source, destination)) File.Copy(source, destination, true);
                index.Packages.Add(entry);
                log.Detail($"From folder: {entry.Role} {entry.File}");
            }
        }
    }
}
