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
    /// esu: ESU and the newest updates for a Pro or Enterprise device already on Windows 10 22H2, with no upgrade. It's the upgrade's "already
    /// 22H2" route: the October 2025 baseline update and ESU's preparation update when missing, the keys installed and
    /// activated, then the newest cumulative and .NET updates, with the restarts between them done by the post-upgrade stage.
    /// Keys and updates come from a built ISO's kit when there is one (/ISO, or a Windows 10 build beside the tool); otherwise
    /// the keys are typed and the updates downloaded from the Microsoft Update Catalog. With /NoCatalog nothing is downloaded:
    /// the updates are the build's, and there has to be one.
    /// </summary>
    internal static class EsuFlow
    {
        private static string DownloadRoot => Path.Combine(Paths.WorkDir, "EsuDownload");
        private static string TypedKeys => Path.Combine(Paths.WorkDir, "esu-typed.dat");

        public static int Run(Options o, Logger log)
        {
            if (!SystemProbe.IsAdmin())
            {
                log.Error("esu needs an elevated prompt.");
                return ExitCode.Blocked;
            }
            try
            {
                if (File.Exists(Paths.State) && !Json.ReadFile<FinishState>(Paths.State).Terminal)
                {
                    log.Error("An upgrade or ESU run started by this tool isn't finished. It continues automatically at startup and every hour; 'finish' runs it now.");
                    return ExitCode.Blocked;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.Serialization.SerializationException)
            {
                log.Error("An upgrade or ESU run started by this tool has an unreadable state.json. Run 'WindowsUpgradeTool unlock' if nothing is running.");
                return ExitCode.Blocked;
            }
            var mutex = UpgradeFlow.TakeLock();
            if (mutex == null)
            {
                log.Error("A check, scan, upgrade or ESU run is already running on this device. Wait for it to end, then try again.");
                return ExitCode.Blocked;
            }
            using (mutex)
            {
                try { return Install(o, log); }
                finally { mutex.ReleaseMutex(); }
            }
        }

        private static int Install(Options o, Logger log)
        {
            // The updates step drops out once the plan shows there's nothing to install.
            log.Plan(new[] { "Check the device", "Get the keys and updates", "Prepare the device", FinishSteps.Install, FinishSteps.Activate(true) });
            log.Step("Check the device");
            var d = SystemProbe.Collect(log);
            // The tool's editions on 22H2 (Pro, Enterprise) take the "already 22H2" route; others aren't in its scope.
            var route = Routing.Route(d, null, Target.Win10);
            if (d.Build != Thresholds.TargetBuild)
            {
                log.Error($"This device runs Windows 10 build {d.Build}. ESU is for Windows 10 22H2 (build {Thresholds.TargetBuild}): upgrade it first.");
                return ExitCode.Blocked;
            }
            if (route.Lane != Lane.FinishOnly)
            {
                log.Error($"This tool installs ESU on Windows 10 Pro and Enterprise; this device runs {d.EditionId}.");
                return ExitCode.Blocked;
            }
            if (d.RebootPendingCbs || d.RebootPendingWu)
            {
                var reasons = new List<string>();
                if (d.RebootPendingCbs) reasons.Add("Component Based Servicing (RebootPending)");
                if (d.RebootPendingWu) reasons.Add("Windows Update (RebootRequired)");
                var detail = string.Join(", ", reasons);
                log.Detail("Pending restart flag(s): " + detail);
                log.Error($"A restart is pending ({detail}). Restart the device, then run this again.");
                return ExitCode.Blocked;
            }
            if (d.HasBattery && !d.OnAc)
            {
                log.Error("The device runs on battery. Connect AC power, then run this again.");
                return ExitCode.Blocked;
            }
            if (d.SystemFreeBytes < Thresholds.ServicingFreeBytes)
            {
                log.Error($"C: has {Text.Gb(d.SystemFreeBytes)} free; the updates need {Text.Gb(Thresholds.ServicingFreeBytes)}. Free up space, then run this again.");
                return ExitCode.Blocked;
            }

            log.Step("Get the keys and updates");
            bool esuActive = Licensing.EsuActive();
            if (esuActive) log.Info("ESU is already active: no keys needed, only the updates.");
            Fs.EnsureSecureDir(Paths.WorkDir);
            var iso = !string.IsNullOrWhiteSpace(o.Iso) ? Path.GetFullPath(o.Iso) : KitIso();
            if (iso == null && o.NoCatalog) throw new ToolException("There's no Windows 10 build to take the updates from, and downloading them from Microsoft is off. Choose a build, or allow the download.");
            MediaSession media = null;
            try
            {
                if (iso != null)
                {
                    log.Info("Keys and updates from the build " + iso);
                    media = MediaAccess.Open(iso, log);
                    if (media.Facts.LoadError != null) throw new ToolException(media.Facts.LoadError);
                    if (media.Facts.HashMatches == false)
                        throw new ToolException($"{Path.GetFileName(iso)} doesn't match its fingerprint: it was changed or copied incompletely. Copy it again.");
                    if (media.Facts.Target != Target.Win10) throw new ToolException($"{Path.GetFileName(iso)} is Windows 11 media: ESU is for Windows 10.");
                    if (media.Facts.Images.Count > 0 && !media.Facts.Images.Any(i => string.Equals(i.Architecture, d.Architecture, StringComparison.OrdinalIgnoreCase)))
                        throw new ToolException($"{Path.GetFileName(iso)} is {media.Facts.Images[0].Architecture}; this device is {d.Architecture}.");
                    if (!media.Facts.EsuKeyOnMedia && !esuActive) UseTypedKeys(media, o);
                    // A build's updates are those of the month it was made: Microsoft's newer ones are downloaded, and the
                    // build still gives the keys and its settings.
                    if (o.NoCatalog) log.Info("Downloading from Microsoft is off: the build's updates are used.");
                    else if (CatalogIsNewer(media, d, log))
                    {
                        var build = media;
                        media = Download(o, d, log);
                        media.Manifest = build.Manifest;
                        media.EsuPath = build.EsuPath;
                        media.Facts.EsuKeyOnMedia = build.Facts.EsuKeyOnMedia;
                        media.Facts.EsuYears = build.Facts.EsuYears;
                        build.Dispose();
                    }
                }
                else
                {
                    log.Info("No Windows 10 build beside the tool: the updates come from the Microsoft Update Catalog" + (esuActive ? "." : ", and the keys are typed here."));
                    media = Download(o, d, log);
                    if (!esuActive) UseTypedKeys(media, o);
                }

                var plan = Staging.Select(media.Packages, Lane.FinishOnly, null, media.Manifest, d.Ubr, esuRequested: true,
                    kb => !string.IsNullOrEmpty(kb) && Licensing.HotfixInstalled(kb), Target.Win10);
                log.Plan(FinishSteps.Plan(new[] { "Check the device", "Get the keys and updates" }, plan.Count, esu: true));
                if (!Confirm(o, d, media, plan, log)) return ExitCode.Cancelled;
                return UpgradeFlow.FinishOnly(o, d, media, new PreflightReport { Route = route }, plan, log);
            }
            finally
            {
                media?.Dispose();
                // The stage has its own copies under the work folder by now; the typed keys and the downloads go.
                Fs.DeleteFileIfExists(TypedKeys);
                Fs.DeleteDirectoryIfExists(DownloadRoot);
            }
        }

        /// <summary>The newest Windows 10 build beside the tool (an ISO with its manifest), or null.</summary>
        internal static string KitIso()
        {
            var dir = Path.GetDirectoryName(Paths.RunningExe);
            return Directory.GetFiles(dir, "*.iso")
                .Where(f => File.Exists(f + PackageIndex.ManifestSuffix) && IsWin10Build(f + PackageIndex.ManifestSuffix))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }

        /// <summary>A damaged manifest isn't a build to use: the keys are typed and the updates downloaded instead.</summary>
        private static bool IsWin10Build(string manifest)
        {
            try
            {
                return Targets.FromStored(Json.ReadFile<MediaManifest>(manifest).Target) == Target.Win10;
            }
            catch (System.Runtime.Serialization.SerializationException)
            {
                return false;
            }
        }

        /// <summary>Microsoft's newest cumulative update is newer than the build's and this device's; false when the Catalog can't say.</summary>
        private static bool CatalogIsNewer(MediaSession build, DeviceFacts d, Logger log)
        {
            try
            {
                var catalog = new CatalogClient(log);
                var newest = UpdateResolver.NewestLcu(catalog, d.Architecture);
                int ubr = newest == null ? 0 : catalog.OsBuild(newest.Kb);
                int have = Math.Max(build.Facts.LatestLcuUbr, d.Ubr);
                if (ubr <= have) return false;
                log.Info($"Microsoft's newest update, KB{newest.Kb} ({d.Build}.{ubr}), is newer than the build's ({d.Build}.{have}): the updates are downloaded from the Microsoft Update Catalog.");
                return true;
            }
            catch (WebException ex)
            {
                log.Warn($"Microsoft's newest updates couldn't be checked ({ex.Message}); the build's updates are used.");
                return false;
            }
        }

        /// <summary>
        /// The updates this device lacks, from the Catalog into a media-like folder (WindowsUpgradeTool\Packages) the staging
        /// reads as it reads a build's.
        /// </summary>
        private static MediaSession Download(Options o, DeviceFacts d, Logger log)
        {
            Fs.DeleteDirectoryIfExists(DownloadRoot);
            var media = new MediaSession { Root = DownloadRoot };
            var packages = Path.Combine(media.ToolDir, "Packages");
            Directory.CreateDirectory(packages);
            var catalog = new CatalogClient(log);
            var index = new PackageIndex();
            log.Info("Looking up the updates this device needs in the Microsoft Update Catalog…");
            if (PatchNeeds.BaseLcu(d.Ubr)) UpdateResolver.AddByKb(index, catalog, PackageRoles.BaseLcu, Thresholds.BaseLcuKb, d.Architecture, packages, log);
            foreach (var entry in index.FindAll(PackageRoles.BaseLcu)) entry.Ubr = Thresholds.EsuReadyUbr;
            if (!Licensing.HotfixInstalled(Thresholds.EsuPrepKb)) UpdateResolver.AddByKb(index, catalog, PackageRoles.EsuPrep, Thresholds.EsuPrepKb, d.Architecture, packages, log);
            UpdateResolver.AddLatestLcu(index, catalog, d.Architecture, packages, log);
            if (!o.NoDotNet) UpdateResolver.AddLatestDotNet(index, catalog, d.Architecture, null, packages, log);
            Json.WriteFile(Path.Combine(media.ToolDir, "packages.json"), index);
            media.Packages = index;
            return media;
        }

        /// <summary>
        /// Keys typed in the window, or asked for (hidden) up to /EsuYear or the year in effect, written scrambled to the work
        /// folder for the staging to copy.
        /// </summary>
        private static void UseTypedKeys(MediaSession media, Options o)
        {
            var maks = (o.EsuMaks ?? Enumerable.Range(1, o.EsuYear != 0 ? o.EsuYear : Keys.EsuYearFor(DateTime.Today))
                .Select(year => Ui.ReadSecret($"ESU MAK for Year {year}: ")).ToList()).Select(Keys.Normalize).ToList();
            var problem = EsuBlob.Problem(maks);
            if (problem != null) throw new ToolException(problem);
            File.WriteAllText(TypedKeys, EsuBlob.Protect(maks));
            media.EsuPath = TypedKeys;
            media.Facts.EsuKeyOnMedia = true;
            media.Facts.EsuYears = maks.Count;
        }

        private static bool Confirm(Options o, DeviceFacts d, MediaSession media, List<PackageEntry> plan, Logger log)
        {
            bool keys = media.Facts.EsuKeyOnMedia;
            var lines = new List<string>
            {
                $"Device: {d.ComputerName}, {d.EditionId} {d.Build}.{d.Ubr}",
                keys ? "ESU keys: " + string.Join(", ", EsuBlob.Unprotect(File.ReadAllText(media.EsuPath)).OrderBy(k => k.Year).Select(k => $"Year {k.Year} {Keys.Mask(k.Mak)}"))
                    : "ESU: already active",
                "Updates: " + (plan.Count > 0 ? string.Join(", ", plan.Where(e => e.Role != PackageRoles.Checkpoint).Select(e => "KB" + e.Kb)) : "none needed"),
                "Restarts: as the updates need them; it continues automatically after each",
            };
            foreach (var line in lines) log.Info(line);
            if (o.Yes) return true;
            if (!Ui.Interactive)
            {
                log.Error("Unattended run: pass /Yes to confirm.");
                return false;
            }
            var go = Ui.Confirm(keys ? "Install ESU and the updates?" : "Install the updates?", string.Join("\n", lines));
            if (!go) log.Info("Cancelled.");
            return go;
        }
    }
}
