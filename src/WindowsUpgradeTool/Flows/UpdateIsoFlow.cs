using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Flows
{
    /// <summary>
    /// update-iso: a built Windows 10 ISO's ESU keys and ESU updates brought up to date without building it again. The keys sit
    /// beside the ISO, so adding a year rewrites &lt;iso&gt;.esu.dat only. The ESU updates never go into the image: devices install
    /// them from WindowsUpgradeTool\Packages once ESU is activated, so newer ones are swapped in there and the ISO is written
    /// again. The Windows images aren't serviced.
    /// </summary>
    internal static class UpdateIsoFlow
    {
        public static int Run(Options o, Logger log)
        {
            var iso = Path.GetFullPath(o.Iso);
            if (Directory.Exists(iso))
                throw new ToolException("update-iso takes a built ISO. For a media folder a build kept, run write-iso on it first, then update-iso on the ISO.");
            if (!File.Exists(iso)) throw new ToolException($"ISO not found: {iso}");
            var manifestPath = iso + PackageIndex.ManifestSuffix;
            if (!File.Exists(manifestPath))
                throw new ToolException($"{Path.GetFileName(iso)} has no {Path.GetFileName(manifestPath)} beside it: update-iso takes an ISO this tool built.");
            var manifest = Json.ReadFile<MediaManifest>(manifestPath);
            if (!Targets.HasEsu(Targets.FromStored(manifest.Target)))
                throw new ToolException("update-iso is for Windows 10 ISOs. Windows 11 has no ESU, and its cumulative update goes into the image: build it again.");

            // Asked for before the long part, so nobody waits for the ISO to be written to type them.
            var keysPath = iso + PackageIndex.EsuSuffix;
            var keys = o.Esu ? NewKeys(keysPath, o, log) : null;

            var steps = new List<string>();
            if (keys != null) steps.Add("Add the ESU keys");
            if (o.Updates) steps.AddRange(new[] { "Find the newest ESU updates", "Copy the ISO", "Write the ISO", "Verify the ISO" });
            log.Plan(steps);

            if (keys != null)
            {
                log.Step("Add the ESU keys");
                File.WriteAllText(keysPath, EsuBlob.Protect(keys));
                manifest.EsuKeyIncluded = true;
                manifest.EsuYear = keys.Count;
                Json.WriteFile(manifestPath, manifest);
                log.Success($"ESU keys beside the ISO in {Path.GetFileName(keysPath)}: {string.Join(", ", keys.Select((k, i) => $"Year {i + 1} {Keys.Mask(k)}"))}.");
            }
            if (o.Updates) RefreshUpdates(o, iso, manifestPath, manifest, log);

            log.Info("Shares and sticks made from it before still hold the earlier " + (o.Updates ? "ISO and keys" : "keys") +
                     ": update them. Devices already upgraded take the new ones when the tool runs on them again.");
            return ExitCode.Ok;
        }

        /// <summary>The stored keys plus the years after them: from the window, or asked for (hidden) up to /EsuYear or the year in effect.</summary>
        private static List<string> NewKeys(string keysPath, Options o, Logger log)
        {
            List<string> stored;
            try
            {
                stored = File.Exists(keysPath) ? EsuBlob.Unprotect(File.ReadAllText(keysPath)).OrderBy(k => k.Year).Select(k => k.Mak).ToList() : new List<string>();
            }
            catch (Exception ex) when (ex is IOException || ex is FormatException || ex is System.Security.Cryptography.CryptographicException
                                       || ex is System.Runtime.Serialization.SerializationException)
            {
                throw new ToolException($"{Path.GetFileName(keysPath)} can't be read ({ex.Message}). Build the ISO again with every year's key.", ex);
            }
            int upTo = o.EsuYear != 0 ? o.EsuYear : Keys.EsuYearFor(DateTime.Today);
            // Replacing starts over at Year 1: the way out when a key went into the wrong year.
            int first = o.ReplaceKeys ? 1 : stored.Count + 1;
            var added = o.EsuMaks ?? Enumerable.Range(first, Math.Max(0, upTo - first + 1))
                .Select(year => Ui.ReadSecret($"ESU MAK for Year {year}: ")).ToList();
            if (o.ReplaceKeys)
            {
                var replaced = added.Select(Keys.Normalize).ToList();
                var bad = EsuBlob.Problem(replaced);
                if (bad != null) throw new ToolException(bad);
                log.Info($"The keys beside the ISO are replaced: Year 1–{replaced.Count}.");
                return replaced;
            }
            if (added.Count == 0 && o.Updates)
            {
                log.Info($"The keys beside the ISO already cover Year 1–{stored.Count}; only the updates change.");
                return null;
            }
            var all = EsuRefresh.AddKeys(stored, added, out var problem);
            if (problem != null) throw new ToolException(problem + " To start over, replace the keys (/ReplaceKeys, or Replace all keys in the window).");
            return all;
        }

        private static void RefreshUpdates(Options o, string iso, string manifestPath, MediaManifest manifest, Logger log)
        {
            var outDir = Path.GetDirectoryName(iso);
            // The build's lock: a build into this folder would share the downloads and the ISO.
            using var buildLock = PatchIsoFlow.LockOutputFolder(outDir);
            // Before the long part: the ISO is replaced at the end, which a mounted or open ISO prevents.
            try
            {
                using (new FileStream(iso, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            }
            catch (IOException ex)
            {
                throw new ToolException($"{Path.GetFileName(iso)} is in use ({ex.Message}). Eject it if it's mounted and close what has it open, then try again.", ex);
            }

            log.Step("Find the newest ESU updates");
            // The build's download folder: what it already holds isn't downloaded again.
            var updates = Path.Combine(outDir, "updates");
            Directory.CreateDirectory(updates);
            var found = new PackageIndex();
            if (!o.NoCatalog)
            {
                try
                {
                    var catalog = new CatalogClient(log);
                    if (UpdatePicker.TryParseMonth(o.UpdateMonth, out var pinned))
                    {
                        log.Info("Restricting Windows 10 updates to " + UpdatePicker.FormatReleaseShort(o.UpdateMonth));
                        UpdateResolver.AddPinnedLcu(found, catalog, manifest.Architecture, pinned, o.UpdateMonth, updates, log);
                        if (!o.NoDotNet) UpdateResolver.AddPinnedDotNet(found, catalog, manifest.Architecture, pinned, null, updates, log);
                    }
                    else
                    {
                        UpdateResolver.AddLatestLcu(found, catalog, manifest.Architecture, updates, log);
                        if (!o.NoDotNet) UpdateResolver.AddLatestDotNet(found, catalog, manifest.Architecture, null, updates, log);
                    }
                }
                catch (WebException ex)
                {
                    if (string.IsNullOrWhiteSpace(o.MsuFolder)) throw new ToolException("Microsoft Update Catalog unreachable and no /MsuFolder given: " + ex.Message);
                    log.Warn("Microsoft Update Catalog unreachable (" + ex.Message + "); using /MsuFolder.");
                }
            }
            if (!string.IsNullOrWhiteSpace(o.MsuFolder))
                UpdateResolver.FromFolder(found, Path.GetFullPath(o.MsuFolder), updates, o.NoDotNet, Target.Win10, manifest.Architecture, o.NoCatalog ? null : new CatalogClient(log), log);
            found.Packages.RemoveAll(p => !EsuRefresh.IsEsuUpdate(p));

            long need = new FileInfo(iso).Length * 2 + Thresholds.GiB;
            var free = new DriveInfo(Path.GetPathRoot(outDir)).AvailableFreeSpace;
            if (free < need) throw new ToolException($"{outDir} has {Text.Gb(free)} free; writing the ISO again needs {Text.Gb(need)}.");

            // Its own folder inside the build's: a cancelled build's kept copy and export stay for the next build.
            var work = Path.Combine(outDir, "WindowsUpgradeTool-build");
            var media = Path.Combine(work, "update", "media");
            try
            {
                PackageIndex onMedia, swapped;
                List<PackageEntry> dropped;
                using (var mounted = MediaAccess.Mount(iso, log))
                {
                    var onIso = Path.Combine(mounted.Root, Paths.MediaToolFolder, "packages.json");
                    onMedia = File.Exists(onIso) ? Json.ReadFile<PackageIndex>(onIso) : new PackageIndex();
                    swapped = EsuRefresh.Swap(onMedia, found, out dropped);
                    if (dropped.Count == 0 && swapped.Packages.Count == onMedia.Packages.Count)
                    {
                        if (manifest.EsuUpdates == null)
                        {
                            manifest.EsuUpdates = onMedia.Packages.Where(EsuRefresh.IsEsuUpdate).ToList();
                            Json.WriteFile(manifestPath, manifest);
                        }
                        var carried = onMedia.Packages.Where(EsuRefresh.IsEsuUpdate).Select(p => "KB" + p.Kb).ToList();
                        log.Success(carried.Count > 0 ? $"The ISO already carries the newest ESU updates ({string.Join(", ", carried)}); it isn't written again."
                            : "No ESU updates found to add; the ISO isn't written again.");
                        return;
                    }
                    log.Step("Copy the ISO");
                    Fs.DeleteDirectoryIfExists(Path.GetDirectoryName(media));
                    Fs.CopyDirectory(mounted.Root, media, cancellable: true);
                }
                var toolDir = Path.Combine(media, Paths.MediaToolFolder);
                var packagesJson = Path.Combine(toolDir, "packages.json");
                var packageDir = Path.Combine(toolDir, "Packages");
                foreach (var entry in dropped.Where(d => !swapped.Packages.Any(p => string.Equals(p.File, d.File, StringComparison.OrdinalIgnoreCase))))
                {
                    Fs.DeleteFileIfExists(Path.Combine(packageDir, entry.File));
                    log.Info($"  removed {entry.Describe()}");
                }
                foreach (var entry in swapped.Packages.Except(onMedia.Packages))
                {
                    var destination = Path.Combine(packageDir, entry.File);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination));
                    File.Copy(Path.Combine(updates, entry.File), destination, true);
                    log.Info($"  added {entry.Describe()}");
                }
                Json.WriteFile(packagesJson, swapped);

                manifest.Sha256 = PatchIsoFlow.WriteVerifiedIso(media, iso, manifest.Architecture, Target.Win10, log);
                manifest.EsuUpdates = swapped.Packages.Where(EsuRefresh.IsEsuUpdate).ToList();
                Json.WriteFile(manifestPath, manifest);
                log.Success($"ESU updates in {Path.GetFileName(iso)}: {string.Join(", ", swapped.Packages.Where(EsuRefresh.IsEsuUpdate).Select(p => p.Title))}.");

                // As a build does: the replaced updates' downloads go, about 1 GB a month. An operator's own package folder is theirs to tidy.
                if (o.MsuFolder != null && Fs.SamePath(Path.GetFullPath(o.MsuFolder), updates))
                    log.Info("The replaced downloads are kept: the package folder is the updates folder.");
                else RemoveReplaced(updates, EsuRefresh.ReplacedFiles(dropped, swapped), log);
            }
            finally
            {
                // However it ended: nothing resumes from the copy, and it's the size of the ISO.
                try
                {
                    Fs.DeleteDirectoryIfExists(Path.GetDirectoryName(media));
                    if (Directory.Exists(work) && !Directory.EnumerateFiles(work, "*", SearchOption.AllDirectories).Any()) Fs.DeleteDirectoryIfExists(work);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    log.Warn($"The work folder {Path.GetDirectoryName(media)} couldn't be removed yet ({ex.Message}); the next build clears it.");
                }
            }
        }
    
        private static void RemoveReplaced(string updates, List<string> files, Logger log)
        {
            var removed = new List<string>();
            foreach (var file in files)
            {
                var path = Path.Combine(updates, file);
                if (!File.Exists(path)) continue;
                try
                {
                    File.Delete(path);
                    removed.Add(file);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    log.Warn($"Couldn't remove {path}, which the ISO no longer carries ({ex.Message}); delete it once nothing uses it.");
                }
            }
            if (removed.Count > 0) log.Info($"Removed {removed.Count} download(s) the ISO no longer carries from {updates}: {string.Join(", ", removed)}");
        }
}
}
