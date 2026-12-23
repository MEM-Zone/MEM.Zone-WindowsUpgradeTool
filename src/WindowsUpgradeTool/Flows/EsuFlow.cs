using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Flows
{
    /// <summary>Latest Windows 10 ESU cumulative and .NET updates found in the Microsoft Update Catalog.</summary>
    internal sealed class EsuCatalogTarget
    {
        public int Build { get; set; }
        public int Ubr { get; set; }
        public string Kb { get; set; }
        public string Month { get; set; }
        public string DotNetKb { get; set; }
        public bool DotNetMissing { get; set; }
        public string Title { get; set; }
    }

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
        private static string DownloadRoot => Paths.EsuDownload;
        private static string TypedKeys => Path.Combine(Paths.WorkDir, "esu-typed.dat");
        private static readonly byte[] PartialEncKey = DerivePartialKey("enc/v3");
        private static readonly byte[] PartialMacKey = DerivePartialKey("mac/v3");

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
            if (UpdatePicker.TryParseMonth(o.UpdateMonth, out _))
                log.Info("Restricting Windows 10 updates to " + UpdatePicker.FormatReleaseShort(o.UpdateMonth));
            bool esuActive = Licensing.EsuActive();
            if (esuActive) log.Info("ESU is already active: no keys needed, only the updates.");
            Fs.EnsureSecureDir(Paths.WorkDir);
            var iso = !string.IsNullOrWhiteSpace(o.Iso) ? Path.GetFullPath(o.Iso) : KitIso();
            if (iso == null && o.NoCatalog) throw new ToolException("There's no Windows 10 media to take the updates from, and downloading them from Microsoft is off. Choose media, or allow the download.");
            MediaSession media = null;
            try
            {
                if (iso != null)
                {
                    log.Info("Keys and updates from the media " + iso);
                    media = MediaAccess.Open(iso, log);
                    if (media.Facts.LoadError != null) throw new ToolException(media.Facts.LoadError);
                    if (media.Facts.HashMatches == false)
                        throw new ToolException($"{Path.GetFileName(iso)} doesn't match its fingerprint: it was changed or copied incompletely. Copy it again.");
                    if (media.Facts.Target != Target.Win10) throw new ToolException($"{Path.GetFileName(iso)} is Windows 11 media: ESU is for Windows 10.");
                    if (media.Facts.Images.Count > 0 && !media.Facts.Images.Any(i => string.Equals(i.Architecture, d.Architecture, StringComparison.OrdinalIgnoreCase)))
                        throw new ToolException($"{Path.GetFileName(iso)} is {media.Facts.Images[0].Architecture}; this device is {d.Architecture}.");
                    if (!esuActive && (!media.Facts.EsuKeyOnMedia || (o.EsuMaks != null && o.EsuMaks.Any(k => !string.IsNullOrWhiteSpace(k)))))
                        UseTypedKeys(media, o);
                    // A build's updates are those of the month it was made: Microsoft's newer ones are downloaded, and the
                    // build still gives the keys and its settings.
                    if (o.NoCatalog) log.Info("Downloading from Microsoft is off: the media's updates are used.");
                    else if (CatalogIsNewer(media, d, o, log, out var pinnedTarget))
                    {
                        var build = media;
                        try
                        {
                            media = Download(o, d, log, pinnedTarget);
                            media.Manifest = build.Manifest;
                            media.EsuPath = build.EsuPath;
                            media.Facts.EsuKeyOnMedia = build.Facts.EsuKeyOnMedia;
                            media.Facts.EsuYears = build.Facts.EsuYears;
                            build.Dispose();
                        }
                        catch (Exception ex) when (pinnedTarget == null && (ex is WebException || ex is ToolException))
                        {
                            log.Warn($"Couldn't download newer updates from Microsoft ({ex.Message}); continuing with the media's own updates.");
                            media = build;
                        }
                    }
                }
                else
                {
                    log.Info("No Windows 10 media beside the tool: the updates come from the Microsoft Update Catalog" + (esuActive ? "." : ", and the keys are typed here."));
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
            try
            {
                var dir = Path.GetDirectoryName(Paths.RunningExe);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
                return Directory.GetFiles(dir, "*.iso")
                    .Where(f => File.Exists(f + PackageIndex.ManifestSuffix) && IsWin10Build(f + PackageIndex.ManifestSuffix))
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
            {
                return null;
            }
        }

        /// <summary>A damaged manifest isn't a build to use: the keys are typed and the updates downloaded instead.</summary>
        private static bool IsWin10Build(string manifest)
        {
            try
            {
                return Targets.FromStored(Json.ReadFile<MediaManifest>(manifest).Target) == Target.Win10;
            }
            catch (Exception ex) when (ex is System.Runtime.Serialization.SerializationException || ex is IOException || ex is UnauthorizedAccessException)
            {
                return false;
            }
        }

        private sealed class PinnedTarget
        {
            public DateTime Month;
            public CatalogEntry Lcu;
            public int Ubr;
            public CatalogEntry DotNet;
            public bool SkipLcu;
        }

        private static PinnedTarget ResolvePinned(CatalogClient catalog, DeviceFacts d, Options o, Logger log)
        {
            UpdatePicker.TryParseMonth(o.UpdateMonth, out var pinned);
            var target = new PinnedTarget { Month = pinned };
            if (pinned == UpdatePicker.EsuBaselineMonth)
            {
                target.Ubr = Thresholds.EsuReadyUbr;
            }
            else
            {
                target.Lcu = UpdateResolver.LcuForMonth(catalog, d.Architecture, pinned);
                if (target.Lcu == null)
                    throw new ToolException($"No Windows 10 22H2 cumulative update was found in the Microsoft Update Catalog for {o.UpdateMonth}. Pick an earlier month or Latest.");
                target.Ubr = catalog.OsBuild(target.Lcu.Kb, d.Build);
            }
            if (target.Ubr > 0 && d.Ubr >= target.Ubr)
            {
                target.SkipLcu = true;
                log.Info($"Windows is already at {d.Build}.{d.Ubr}, which is at or newer than {o.UpdateMonth} ({d.Build}.{target.Ubr}); skipping the cumulative update.");
            }
            if (!o.NoDotNet)
                target.DotNet = UpdateResolver.DotNetForMonth(catalog, d.Architecture, pinned);
            return target;
        }

        private static bool BuildMatchesPinned(MediaSession build, DeviceFacts d, Options o, PinnedTarget target, Logger log)
        {
            var buildLcuKb = build.Packages?.Find(PackageRoles.LatestLcu)?.Kb ?? EsuStatus.NewestIn(build.Manifest)?.Kb;
            bool lcuOk;
            if (target.SkipLcu)
                lcuOk = string.IsNullOrEmpty(buildLcuKb);
            else if (target.Month == UpdatePicker.EsuBaselineMonth)
                lcuOk = string.IsNullOrEmpty(buildLcuKb) && (!PatchNeeds.BaseLcu(d.Ubr) || build.Packages?.Find(PackageRoles.BaseLcu) != null);
            else
                lcuOk = string.Equals(buildLcuKb, target.Lcu.Kb, StringComparison.OrdinalIgnoreCase)
                    && (!PatchNeeds.BaseLcu(d.Ubr) || build.Packages?.Find(PackageRoles.BaseLcu) != null);

            var buildDotNetKb = build.Packages?.Find(PackageRoles.LatestDotNet)?.Kb
                ?? build.Manifest?.EsuUpdates?.FirstOrDefault(u => u.Role == PackageRoles.LatestDotNet)?.Kb;
            bool dotNetOk = o.NoDotNet
                || (target.DotNet == null && string.IsNullOrEmpty(buildDotNetKb))
                || (target.DotNet != null && string.Equals(buildDotNetKb, target.DotNet.Kb, StringComparison.OrdinalIgnoreCase))
                || (target.DotNet != null && Licensing.HotfixInstalled(target.DotNet.Kb) && string.IsNullOrEmpty(buildDotNetKb));

            bool prepOk = Licensing.HotfixInstalled(Thresholds.EsuPrepKb) || build.Packages?.Find(PackageRoles.EsuPrep) != null;

            if (lcuOk && dotNetOk && prepOk)
            {
                if (!target.SkipLcu && target.Month > UpdatePicker.EsuBaselineMonth && target.Ubr > 0
                    && build.Packages?.Find(PackageRoles.LatestLcu) is PackageEntry existingLcu && existingLcu.Ubr == 0)
                    existingLcu.Ubr = target.Ubr;
                return true;
            }

            log.Info($"The media's updates don't match {o.UpdateMonth}: downloading the {o.UpdateMonth} updates from the Microsoft Update Catalog.");
            return false;
        }

        /// <summary>Looks up the target Windows 10 cumulative and .NET ESU updates in the Catalog (latest, or pinned to <paramref name="updateMonth"/>).</summary>
        internal static EsuCatalogTarget CheckCatalog(CatalogClient catalog, string arch, int deviceBuild, bool checkDotNet, string updateMonth = null)
        {
            if (UpdatePicker.TryParseMonth(updateMonth, out var pinned))
            {
                var dotNet = checkDotNet ? UpdateResolver.DotNetForMonth(catalog, arch, pinned) : null;
                bool pinnedDotNetMissing = dotNet != null && !string.IsNullOrEmpty(dotNet.Kb) && !Licensing.HotfixInstalled(dotNet.Kb);
                if (pinned == UpdatePicker.EsuBaselineMonth)
                {
                    return new EsuCatalogTarget
                    {
                        Build = deviceBuild,
                        Ubr = Thresholds.EsuReadyUbr,
                        Kb = Thresholds.BaseLcuKb,
                        Month = "2025-10",
                        Title = "2025-10 Cumulative Update (Baseline)",
                        DotNetKb = dotNet?.Kb,
                        DotNetMissing = pinnedDotNetMissing,
                    };
                }
                var lcu = UpdateResolver.LcuForMonth(catalog, arch, pinned);
                int pinnedUbr = lcu == null ? 0 : catalog.OsBuild(lcu.Kb, deviceBuild);
                return new EsuCatalogTarget
                {
                    Build = deviceBuild,
                    Ubr = pinnedUbr,
                    Kb = lcu?.Kb,
                    Month = pinned.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                    Title = lcu?.Title,
                    DotNetKb = dotNet?.Kb,
                    DotNetMissing = pinnedDotNetMissing,
                };
            }
            var newest = UpdateResolver.NewestLcu(catalog, arch);
            var newestDotNet = checkDotNet ? UpdateResolver.NewestDotNet(catalog, arch) : null;
            int ubr = newest == null ? 0 : catalog.OsBuild(newest.Kb, deviceBuild);
            bool dotNetMissing = newestDotNet != null && !string.IsNullOrEmpty(newestDotNet.Kb) && !Licensing.HotfixInstalled(newestDotNet.Kb);
            return new EsuCatalogTarget
            {
                Build = deviceBuild,
                Ubr = ubr,
                Kb = newest?.Kb,
                Month = newest != null ? UpdatePicker.TitleMonth(newest) : "",
                Title = newest?.Title,
                DotNetKb = newestDotNet?.Kb,
                DotNetMissing = dotNetMissing,
            };
        }

        /// <summary>Microsoft's newest cumulative or .NET update is newer than the build's and this device's (or the build doesn't match /UpdateMonth); false when the Catalog can't say.</summary>
        private static bool CatalogIsNewer(MediaSession build, DeviceFacts d, Options o, Logger log, out PinnedTarget pinnedTarget)
        {
            pinnedTarget = null;
            if (UpdatePicker.TryParseMonth(o.UpdateMonth, out _))
            {
                try
                {
                    var catalog = new CatalogClient(log);
                    pinnedTarget = ResolvePinned(catalog, d, o, log);
                    return !BuildMatchesPinned(build, d, o, pinnedTarget, log);
                }
                catch (WebException ex)
                {
                    throw new ToolException($"Microsoft Update Catalog couldn't be reached to check {o.UpdateMonth}: {ex.Message}", ex);
                }
            }
            try
            {
                var catalog = new CatalogClient(log);
                var newest = UpdateResolver.NewestLcu(catalog, d.Architecture);
                int ubr = newest == null ? 0 : catalog.OsBuild(newest.Kb, d.Build);
                int have = Math.Max(build.Facts.LatestLcuUbr, d.Ubr);
                if (newest != null && ubr > have)
                {
                    log.Info($"Microsoft's newest update, KB{newest.Kb} ({d.Build}.{ubr}), is newer than the media's ({d.Build}.{have}): the updates are downloaded from the Microsoft Update Catalog.");
                    return true;
                }
                if (newest != null && ubr == 0 && !string.IsNullOrEmpty(newest.Kb))
                {
                    var buildLcuKb = build.Packages?.Find(PackageRoles.LatestLcu)?.Kb ?? EsuStatus.NewestIn(build.Manifest)?.Kb;
                    if (!string.Equals(newest.Kb, buildLcuKb, StringComparison.OrdinalIgnoreCase) && !Licensing.HotfixInstalled(newest.Kb))
                    {
                        log.Info($"Microsoft's newest update, KB{newest.Kb}, differs from the media's ({(string.IsNullOrEmpty(buildLcuKb) ? "none" : "KB" + buildLcuKb)}) and its build number couldn't be read: the updates are downloaded from the Microsoft Update Catalog.");
                        return true;
                    }
                }
                if (!o.NoDotNet)
                {
                    var newestDotNet = UpdateResolver.NewestDotNet(catalog, d.Architecture);
                    if (newestDotNet != null && !string.IsNullOrEmpty(newestDotNet.Kb) && !Licensing.HotfixInstalled(newestDotNet.Kb))
                    {
                        var buildDotNetKb = build.Packages?.Find(PackageRoles.LatestDotNet)?.Kb
                            ?? build.Manifest?.EsuUpdates?.FirstOrDefault(u => u.Role == PackageRoles.LatestDotNet)?.Kb;
                        bool buildIsNewer = !string.IsNullOrEmpty(buildDotNetKb)
                            && long.TryParse(buildDotNetKb, out var bKb)
                            && long.TryParse(newestDotNet.Kb, out var nKb)
                            && nKb < bKb;
                        if (!string.Equals(newestDotNet.Kb, buildDotNetKb, StringComparison.OrdinalIgnoreCase) && !buildIsNewer)
                        {
                            log.Info($"Microsoft's newest .NET Framework update, KB{newestDotNet.Kb}, is newer than the media's ({(string.IsNullOrEmpty(buildDotNetKb) ? "none" : "KB" + buildDotNetKb)}): the updates are downloaded from the Microsoft Update Catalog.");
                            return true;
                        }
                    }
                }
                return false;
            }
            catch (WebException ex)
            {
                log.Warn($"Microsoft's newest updates couldn't be checked ({ex.Message}); the media's updates are used.");
                return false;
            }
        }

        /// <summary>
        /// The updates this device lacks, from the Catalog into a media-like folder (WindowsUpgradeTool\Packages) the staging
        /// reads as it reads a build's.
        /// </summary>
        private static MediaSession Download(Options o, DeviceFacts d, Logger log, PinnedTarget pinned = null)
        {
            Fs.DeleteDirectoryIfExists(DownloadRoot);
            var media = new MediaSession { Root = DownloadRoot };
            var packages = Path.Combine(media.ToolDir, "Packages");
            Directory.CreateDirectory(packages);
            var catalog = new CatalogClient(log);
            var index = new PackageIndex();
            log.Info("Looking up the updates this device needs in the Microsoft Update Catalog…");
            if (UpdatePicker.TryParseMonth(o.UpdateMonth, out _))
            {
                var target = pinned ?? ResolvePinned(catalog, d, o, log);
                if (PatchNeeds.BaseLcu(d.Ubr)) UpdateResolver.AddByKb(index, catalog, PackageRoles.BaseLcu, Thresholds.BaseLcuKb, d.Architecture, packages, log);
                foreach (var entry in index.FindAll(PackageRoles.BaseLcu)) entry.Ubr = Thresholds.EsuReadyUbr;
                if (!Licensing.HotfixInstalled(Thresholds.EsuPrepKb)) UpdateResolver.AddByKb(index, catalog, PackageRoles.EsuPrep, Thresholds.EsuPrepKb, d.Architecture, packages, log);
                if (!target.SkipLcu && target.Month > UpdatePicker.EsuBaselineMonth && target.Lcu != null && !Licensing.HotfixInstalled(target.Lcu.Kb))
                    UpdateResolver.AddEntry(index, catalog, PackageRoles.LatestLcu, target.Lcu, packages, log, target.Ubr);
                if (!o.NoDotNet && target.DotNet != null && !Licensing.HotfixInstalled(target.DotNet.Kb))
                    UpdateResolver.AddEntry(index, catalog, PackageRoles.LatestDotNet, target.DotNet, packages, log);
            }
            else
            {
                if (PatchNeeds.BaseLcu(d.Ubr)) UpdateResolver.AddByKb(index, catalog, PackageRoles.BaseLcu, Thresholds.BaseLcuKb, d.Architecture, packages, log);
                foreach (var entry in index.FindAll(PackageRoles.BaseLcu)) entry.Ubr = Thresholds.EsuReadyUbr;
                if (!Licensing.HotfixInstalled(Thresholds.EsuPrepKb)) UpdateResolver.AddByKb(index, catalog, PackageRoles.EsuPrep, Thresholds.EsuPrepKb, d.Architecture, packages, log);
                UpdateResolver.AddLatestLcu(index, catalog, d.Architecture, packages, log);
                if (!o.NoDotNet) UpdateResolver.AddLatestDotNet(index, catalog, d.Architecture, null, packages, log);
            }
            Json.WriteFile(Path.Combine(media.ToolDir, "packages.json"), index);
            media.Packages = index;
            return media;
        }

        /// <summary>
        /// Validates typed ESU keys while allowing already-active years to be omitted.
        /// Accepts either year-indexed entries (with null/empty allowed for active years) or keys for only the missing years in order.
        /// </summary>
        internal static string ValidateTypedKeys(IList<string> maks, int upToYear, ICollection<int> activeYears) =>
            ValidateTypedKeys(maks, upToYear, activeYears, out _);

        internal static string ValidateTypedKeys(IList<string> maks, int upToYear, ICollection<int> activeYears, out List<EsuKey> keys)
        {
            keys = new List<EsuKey>();
            var active = new HashSet<int>(activeYears ?? new int[0]);
            int maxYear = Math.Min(3, Math.Max(1, upToYear));
            var missing = Enumerable.Range(1, maxYear).Where(y => !active.Contains(y)).ToList();
            if (missing.Count == 0) return null;
            if (maks == null || maks.Count == 0) return $"Enter the ESU MAK for Year {missing[0]}.";
            if (maks.Count > 3) return "ESU has three years.";

            var seen = new List<string>();
            if (maks.Count == missing.Count && maks.Count < maxYear && maks.All(m => !string.IsNullOrWhiteSpace(m)))
            {
                for (int i = 0; i < missing.Count; i++)
                {
                    var key = Keys.Normalize(maks[i]);
                    int year = missing[i];
                    if (!Keys.IsWellFormed(key)) return $"The Year {year} ESU key must look like XXXXX-XXXXX-XXXXX-XXXXX-XXXXX.";
                    if (seen.Contains(key)) return $"The Year {year} key duplicates another year's key: each year has its own key.";
                    seen.Add(key);
                    keys.Add(new EsuKey { Year = year, Mak = key, ActivationId = Keys.EsuActivationId(year) });
                }
                return null;
            }

            if (missing.Any(y => y > maks.Count))
                return $"Enter the ESU MAK for Year {missing.First(y => y > maks.Count)}.";

            for (int i = 0; i < maks.Count; i++)
            {
                int year = i + 1;
                var raw = maks[i];
                if (string.IsNullOrWhiteSpace(raw))
                {
                    if (active.Contains(year)) continue;
                    return active.Count == 0
                        ? $"ESU is cumulative: Year {maks.Count} needs the Year {year} key too."
                        : $"Enter the ESU MAK for Year {year}.";
                }
                var key = Keys.Normalize(raw);
                if (!Keys.IsWellFormed(key)) return $"The Year {year} ESU key must look like XXXXX-XXXXX-XXXXX-XXXXX-XXXXX.";
                if (seen.Contains(key)) return $"The Year {year} key duplicates another year's key: each year has its own key.";
                seen.Add(key);
                keys.Add(new EsuKey { Year = year, Mak = key, ActivationId = Keys.EsuActivationId(year) });
            }
            return null;
        }

        /// <summary>Reads either the standard contiguous v2 ESU blob or a partial-year v3 blob created by EsuFlow.</summary>
        internal static List<EsuKey> ReadKeys(string json)
        {
            var header = Json.Deserialize<EsuBlobFile>(json);
            if (header == null) throw new FormatException("esu.dat is empty.");
            if (header.Version != 3) return EsuBlob.Unprotect(json);
            if (header.Years == null || header.Years.Count == 0) throw new FormatException("esu.dat has no years.");
            if (string.IsNullOrEmpty(header.Iv) || string.IsNullOrEmpty(header.Data) || string.IsNullOrEmpty(header.Mac))
                throw new FormatException("esu.dat is incomplete.");
            var iv = Convert.FromBase64String(header.Iv);
            var cipher = Convert.FromBase64String(header.Data);
            var expectedMac = ComputePartialMac(header.Years, iv, cipher);
            var actualMac = Convert.FromBase64String(header.Mac);
            if (!FixedTimeEquals(expectedMac, actualMac))
                throw new CryptographicException("esu.dat failed its integrity check.");
            string[] maks;
            using (var aes = CreatePartialAes(iv))
            using (var dec = aes.CreateDecryptor())
                maks = Encoding.UTF8.GetString(dec.TransformFinalBlock(cipher, 0, cipher.Length)).Split('|');
            if (maks.Length != header.Years.Count)
                throw new CryptographicException("esu.dat holds a different number of keys than years.");
            return header.Years.Select((year, i) => new EsuKey { Mak = maks[i], Year = year, ActivationId = Keys.EsuActivationId(year) }).ToList();
        }

        private static string WriteKeys(IList<EsuKey> keys)
        {
            var ordered = keys.OrderBy(k => k.Year).ToList();
            bool contiguous = ordered.Select(k => k.Year).SequenceEqual(Enumerable.Range(1, ordered.Count));
            if (contiguous) return EsuBlob.Protect(ordered.Select(k => k.Mak).ToList());

            var years = ordered.Select(k => k.Year).ToList();
            var iv = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(iv);
            byte[] cipher;
            using (var aes = CreatePartialAes(iv))
            using (var enc = aes.CreateEncryptor())
            {
                var plain = Encoding.UTF8.GetBytes(string.Join("|", ordered.Select(k => Keys.Normalize(k.Mak))));
                cipher = enc.TransformFinalBlock(plain, 0, plain.Length);
            }
            return Json.Serialize(new EsuBlobFile
            {
                Version = 3,
                Years = years,
                Iv = Convert.ToBase64String(iv),
                Data = Convert.ToBase64String(cipher),
                Mac = Convert.ToBase64String(ComputePartialMac(years, iv, cipher)),
            });
        }

        private static Aes CreatePartialAes(byte[] iv)
        {
            var aes = new AesCryptoServiceProvider { Key = PartialEncKey, IV = iv, Mode = CipherMode.CBC, Padding = PaddingMode.PKCS7 };
            return aes;
        }

        private static byte[] ComputePartialMac(IEnumerable<int> years, byte[] iv, byte[] cipher)
        {
            using (var hmac = new HMACSHA256(PartialMacKey))
            {
                var header = Encoding.UTF8.GetBytes("v3|" + string.Join(",", years) + "|");
                var buffer = new byte[header.Length + iv.Length + cipher.Length];
                Buffer.BlockCopy(header, 0, buffer, 0, header.Length);
                Buffer.BlockCopy(iv, 0, buffer, header.Length, iv.Length);
                Buffer.BlockCopy(cipher, 0, buffer, header.Length + iv.Length, cipher.Length);
                return hmac.ComputeHash(buffer);
            }
        }

        private static byte[] DerivePartialKey(string label)
        {
            using (var sha = new SHA256CryptoServiceProvider())
                return sha.ComputeHash(Encoding.UTF8.GetBytes("MEM.Zone-Windows-10-22H2-Upgrade:esu/" + label));
        }

        private static bool FixedTimeEquals(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        /// <summary>
        /// Keys typed in the window, or asked for (hidden) for years not already active up to /EsuYear or the year in effect,
        /// written scrambled to the work folder for the staging to copy.
        /// </summary>
        private static void UseTypedKeys(MediaSession media, Options o)
        {
            int upToYear = o.EsuYear != 0 ? o.EsuYear : Math.Max(1, Keys.EsuYearFor(DateTime.Today));
            var activeYears = Licensing.ActiveEsuYears(upToYear);
            var missingYears = Enumerable.Range(1, upToYear).Where(y => !activeYears.Contains(y)).ToList();
            if (missingYears.Count == 0) return;

            List<string> rawMaks;
            if (o.EsuMaks != null)
            {
                rawMaks = o.EsuMaks;
            }
            else
            {
                rawMaks = missingYears.Select(year => Ui.ReadSecret($"ESU MAK for Year {year}: ")).ToList();
            }
            var problem = ValidateTypedKeys(rawMaks, upToYear, activeYears, out var entries);
            if (problem != null) throw new ToolException(problem);
            if (entries.Count == 0) return;
            File.WriteAllText(TypedKeys, WriteKeys(entries));
            media.EsuPath = TypedKeys;
            media.Facts.EsuKeyOnMedia = true;
            media.Facts.EsuYears = entries.Max(k => k.Year);
        }

        private static bool Confirm(Options o, DeviceFacts d, MediaSession media, List<PackageEntry> plan, Logger log)
        {
            bool keys = media.Facts.EsuKeyOnMedia;
            string esuSummary = "ESU: already active";
            if (keys)
            {
                try
                {
                    esuSummary = "ESU keys: " + string.Join(", ", ReadKeys(File.ReadAllText(media.EsuPath)).OrderBy(k => k.Year).Select(k => $"Year {k.Year} {Keys.Mask(k.Mak)}"));
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is FormatException
                                           || ex is CryptographicException || ex is System.Runtime.Serialization.SerializationException)
                {
                    throw new ToolException($"The ESU keys file ({Path.GetFileName(media.EsuPath)}) can't be read: {ex.Message}", ex);
                }
            }
            var lines = new List<string>
            {
                $"Device: {d.ComputerName}, {d.EditionId} {d.Build}.{d.Ubr}",
                esuSummary,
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
