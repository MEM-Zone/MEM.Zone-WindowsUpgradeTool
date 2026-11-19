using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Flows
{
    /// <summary>
    /// write-iso: the media folder a build kept when it couldn't write its ISO, written as that ISO with its manifest and
    /// keys, as the build would have; no servicing again. The folder, its manifest and keys stay until the ISO is verified.
    /// </summary>
    internal static class WriteIsoFlow
    {
        public static int Run(Options o, Logger log)
        {
            if (!SystemProbe.IsAdmin())
            {
                log.Error("write-iso needs an elevated prompt: it mounts the ISO it writes to check it.");
                return ExitCode.Blocked;
            }
            var folder = Path.GetFullPath(o.Iso).TrimEnd('\\');
            if (!Directory.Exists(folder))
                throw new ToolException($"Not a media folder: {folder}. write-iso takes the folder a build kept when it couldn't write its ISO.");
            var folderManifest = folder + PackageIndex.ManifestSuffix;
            if (!File.Exists(folderManifest))
                throw new ToolException($"{Path.GetFileName(folder)} has no {Path.GetFileName(folderManifest)} beside it: write-iso takes a media folder this tool built.");
            var manifest = Json.ReadFile<MediaManifest>(folderManifest);
            var target = Enum.TryParse(manifest.Target, out Target t) ? t : Target.Win10;
            var outDir = Path.GetDirectoryName(folder);
            using var buildLock = PatchIsoFlow.LockOutputFolder(outDir);
            long need = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) + Thresholds.GiB;
            var free = new DriveInfo(Path.GetPathRoot(outDir)).AvailableFreeSpace;
            if (free < need) throw new ToolException($"{outDir} has {Text.Gb(free)} free; the ISO needs {Text.Gb(need)}.");

            var iso = BuiltMedia.IsoFor(folder);
            var work = Path.Combine(outDir, "WindowsUpgradeTool-build", "iso");
            Directory.CreateDirectory(work);
            log.Plan(new[] { "Write the ISO", "Verify the ISO" });
            var warnings = new List<string>();
            try
            {
                var sha = PatchIsoFlow.WriteVerifiedIso(folder, iso, work, manifest.Architecture, target, warnings, log);
                BuiltMedia.AsIso(manifest, Path.GetFileName(iso), sha).Warnings.AddRange(warnings);
                Json.WriteFile(iso + PackageIndex.ManifestSuffix, manifest);
                // Exactly the folder's keys go with the ISO; an earlier ISO of the same name keeps none of its own.
                var keys = folder + PackageIndex.EsuSuffix;
                Fs.DeleteFileIfExists(iso + PackageIndex.EsuSuffix);
                if (File.Exists(keys)) File.Move(keys, iso + PackageIndex.EsuSuffix);
                Fs.DeleteFileIfExists(folderManifest);
            }
            finally
            {
                try
                {
                    Fs.DeleteDirectoryIfExists(work);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    log.Warn($"{work} couldn't be removed yet ({ex.Message}); the next build clears it.");
                }
            }
            try
            {
                Fs.DeleteDirectoryIfExists(folder);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                log.Warn($"The media folder {folder} couldn't be removed ({ex.Message}); the ISO replaces it, so delete it when it's free.");
            }
            foreach (var w in warnings) log.Warn(w);
            log.Success($"ISO written: {iso}");
            return ExitCode.Ok;
        }
    }
}
