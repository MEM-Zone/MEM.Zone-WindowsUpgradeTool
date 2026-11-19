using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Flows
{
    /// <summary>
    /// update-boot: a built ISO's boot image serviced on its own, as a build with /BootImage would have done it. The
    /// cumulative update the ISO carries for its devices (WindowsUpgradeTool\packages.json, the one its Windows images
    /// got) goes into boot.wim, and Setup's files and the boot manager come from it. install.wim isn't touched.
    /// </summary>
    internal static class BootImageFlow
    {
        public static int Run(Options o, Logger log)
        {
            if (!SystemProbe.IsAdmin())
            {
                log.Error("update-boot needs an elevated prompt (DISM).");
                return ExitCode.Blocked;
            }
            var iso = Path.GetFullPath(o.Iso);
            if (Directory.Exists(iso))
                throw new ToolException("update-boot rewrites an ISO; a media folder (built without the ADK's oscdimg.exe) can't be. Install the ADK's Deployment Tools and build again with the boot image option.");
            if (!File.Exists(iso)) throw new ToolException($"ISO not found: {iso}");
            var manifestPath = iso + PackageIndex.ManifestSuffix;
            if (!File.Exists(manifestPath))
                throw new ToolException($"{Path.GetFileName(iso)} has no {Path.GetFileName(manifestPath)} beside it: update-boot takes an ISO this tool built.");
            var manifest = Json.ReadFile<MediaManifest>(manifestPath);
            var target = Enum.TryParse(manifest.Target, out Target t) ? t : Target.Win10;
            var oscdimg = PatchIsoFlow.FindOscdimg()
                          ?? throw new ToolException("Windows ADK Deployment Tools (oscdimg.exe) not found: they write the ISO again. Install them, then try again.");

            var outDir = Path.GetDirectoryName(iso);
            // The build's lock: a build into this folder and this update would share its work folder.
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
            long need = new FileInfo(iso).Length * 2 + 4 * Thresholds.GiB;
            var free = new DriveInfo(Path.GetPathRoot(outDir)).AvailableFreeSpace;
            if (free < need) throw new ToolException($"{outDir} has {Text.Gb(free)} free; updating the boot image needs {Text.Gb(need)}.");

            var work = Path.Combine(outDir, "WindowsUpgradeTool-build");
            var mount = Path.Combine(work, "mount");
            // Its own folder inside the build's: a cancelled build's kept copy and export stay for the next build.
            var bootWork = Path.Combine(work, "boot");
            var media = Path.Combine(bootWork, "media");
            log.Plan(new[] { "Copy the ISO", "Update the boot image", "Write the ISO", "Verify the ISO" });
            PatchIsoFlow.ResetWorkFolder(work, mount, log);
            string partialIso = null;
            try
            {
                log.Step("Copy the ISO");
                Fs.DeleteDirectoryIfExists(bootWork);
                using (var mounted = MediaAccess.Mount(iso, log)) Fs.CopyDirectory(mounted.Root, media, cancellable: true);
                var toolDir = Path.Combine(media, Paths.MediaToolFolder);
                var packagesJson = Path.Combine(toolDir, "packages.json");
                var packages = File.Exists(packagesJson) ? Json.ReadFile<PackageIndex>(packagesJson) : null;
                var lcu = packages?.BootImageUpdate()
                          ?? throw new ToolException($"{Path.GetFileName(iso)} carries no cumulative update for its devices, so its boot image can't be updated from it. Build it again with the boot image option.");
                log.Info($"The ISO's cumulative update: {lcu.Title}");

                var applied = new List<string>();
                var warnings = new List<string>();
                PatchIsoFlow.UpdateBootImage(media, target, packages, Path.Combine(toolDir, "Packages"), bootWork, mount, applied, warnings, log);
                // A build carries on without it; here it's the whole point, and an unchanged ISO isn't written again.
                if (!applied.Any(a => a.StartsWith("WinPE:", StringComparison.Ordinal)))
                    throw new ToolException(warnings.LastOrDefault() ?? "The boot image wasn't updated.");

                log.Step("Write the ISO");
                partialIso = iso + ".partial";
                PatchIsoFlow.BuildIso(oscdimg, media, partialIso, bootWork, manifest.Architecture, target, warnings, log);
                log.Step("Verify the ISO");
                var sha = Fs.Sha256(partialIso, p => Ui.Progress("SHA-256", p));
                Ui.EndProgress();
                Fs.DeleteFileIfExists(iso);
                File.Move(partialIso, iso);
                partialIso = null;
                manifest.Sha256 = sha;
                manifest.UpdatesApplied = manifest.UpdatesApplied.Where(u => !u.StartsWith("WinPE:", StringComparison.Ordinal)).Concat(applied).Distinct().ToList();
                manifest.Warnings = manifest.Warnings.Where(w => !w.StartsWith("Boot image not updated", StringComparison.Ordinal)).Concat(warnings).ToList();
                Json.WriteFile(manifestPath, manifest);

                foreach (var w in warnings) log.Warn(w);
                log.Success($"Boot image updated with KB{lcu.Kb}: {iso}");
                log.Info("Shares and sticks made from it before still hold the earlier ISO: update them for the new one.");
                return ExitCode.Ok;
            }
            catch (OperationCanceledException)
            {
                using (Cancellation.Recovering())
                {
                    log.Warn("Cancelled: discarding the mounted image; the ISO is as it was.");
                    Proc.Dism($"/Unmount-Image /MountDir:\"{mount}\" /Discard", log);
                    Proc.Dism("/Cleanup-Mountpoints", log);
                    if (partialIso != null) Fs.DeleteFileIfExists(partialIso);
                }
                throw;
            }
            finally
            {
                // However it ended: nothing resumes from the copy, and it's the size of the ISO.
                if (partialIso != null) Fs.DeleteFileIfExists(partialIso);
                var left = new List<string>();
                RemoveBootWork(work, bootWork, left);
                foreach (var w in left) log.Warn(w);
            }
        }

        private static void RemoveBootWork(string work, string bootWork, List<string> warnings)
        {
            try
            {
                Fs.DeleteDirectoryIfExists(bootWork);
                // The build folder goes too when nothing but empty folders (the mount point) is left in it.
                if (Directory.Exists(work) && !Directory.EnumerateFiles(work, "*", SearchOption.AllDirectories).Any())
                    Fs.DeleteDirectoryIfExists(work);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                warnings.Add($"The work folder {bootWork} couldn't be removed yet ({ex.Message}); the next build clears it.");
            }
        }
    }
}
