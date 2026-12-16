using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>An ISO mounted by Mount-DiskImage. Dismounts on dispose only if this process mounted it.</summary>
    internal sealed class MountedIso : IDisposable
    {
        private readonly Logger _log;
        private readonly string _assignedLetter;
        private bool _disposed;

        /// <param name="assignedLetter">The letter this process gave the ISO, when Windows gave it none.</param>
        public MountedIso(string isoPath, string root, bool mountedHere, string assignedLetter, Logger log)
        {
            IsoPath = isoPath;
            Root = root;
            MountedHere = mountedHere;
            _assignedLetter = assignedLetter;
            _log = log;
        }

        public string IsoPath { get; }
        public string Root { get; }
        public bool MountedHere { get; }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (_assignedLetter != null) MountPoints.Remove(_assignedLetter);
                if (!MountedHere) return;
                using (Cancellation.Recovering())
                    Proc.PowerShell($"Dismount-DiskImage -ImagePath {Proc.Ps(IsoPath)} | Out-Null", _log);
                _log.Detail("Dismounted " + IsoPath);
            }
            catch (Exception ex) when (ex is ToolException || ex is OperationCanceledException || ex is System.ComponentModel.Win32Exception)
            {
                _log?.Warn($"Couldn't dismount {IsoPath}: {ex.Message}");
            }
        }
    }

    /// <summary>Windows couldn't mount the ISO or gave it no drive letter: the device may be at fault, not the file.</summary>
    internal sealed class MountException : ToolException
    {
        public MountException(string message, Exception inner = null) : base(message, inner) { }
    }

    /// <summary>Media opened for an upgrade: an ISO (copied local if on a share, hash-checked, mounted) or a folder.</summary>
    internal sealed class MediaSession : IDisposable
    {
        public MediaFacts Facts { get; } = new MediaFacts();
        public MediaManifest Manifest { get; set; }
        public PackageIndex Packages { get; set; } = new PackageIndex();
        public MountedIso Mount { get; set; }
        public string Root { get; set; }

        public string ToolDir => Path.Combine(Root, Paths.MediaToolFolder);
        /// <summary>The ESU keys beside the ISO or media folder the operator chose (never the local copy or the mount).</summary>
        public string EsuPath { get; set; }
        public string PackagePath(PackageEntry entry) => Path.Combine(ToolDir, "Packages", entry.File);

        public void Dispose()
        {
            Mount?.Dispose();
            Mount = null;
        }
    }

    internal static class MediaAccess
    {
        /// <summary>
        /// A file beside the ISO or media folder: "x.iso.esu.dat". Media at a drive root has nothing beside it, so the file
        /// sits inside: "E:\media.esu.dat".
        /// </summary>
        public static string Beside(string path, string suffix)
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full);
            return string.Equals(full.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(root, "media" + suffix)
                : full.TrimEnd('\\') + suffix;
        }

        /// <summary>Stable key for the media source and its built manifest/updates/ESU state so cached checks invalidate if it changes.</summary>
        public static string Fingerprint(string mediaPath, MediaSession media)
        {
            if (string.IsNullOrWhiteSpace(mediaPath) || media == null) return "";
            string Stamp(string file)
            {
                if (string.IsNullOrEmpty(file) || !File.Exists(file)) return "none";
                var info = new FileInfo(file);
                return $"{info.Length}:{info.LastWriteTimeUtc.Ticks}";
            }
            var full = Path.GetFullPath(mediaPath).TrimEnd('\\');
            var mediaStamp = media.Facts.IsFolder
                ? Stamp(Path.Combine(full, "setup.exe")) + "+" + Stamp(Directory.Exists(Path.Combine(full, "sources")) && File.Exists(Path.Combine(full, "sources", "install.wim"))
                    ? Path.Combine(full, "sources", "install.wim")
                    : Path.Combine(full, "sources", "install.esd"))
                : Stamp(full);
            var f = media.Facts;
            return string.Join("|", new[]
            {
                full,
                mediaStamp,
                media.Manifest?.Sha256 ?? "",
                media.Manifest?.CreatedUtc ?? "",
                f.EsuKeyOnMedia ? "1" : "0",
                f.EsuYears.ToString(),
                f.HasEnablementPackage ? "1" : "0",
                f.HasBaseLcuPackage ? "1" : "0",
                f.HasLatestLcuPackage ? "1" : "0",
                f.LatestLcuUbr.ToString(),
            });
        }

        /// <summary>A damaged manifest or package list makes the media unusable, said so, not an unexpected error.</summary>
        private static T ReadJson<T>(string path)
        {
            try
            {
                return Json.ReadFile<T>(path);
            }
            catch (System.Runtime.Serialization.SerializationException ex)
            {
                throw new ToolException($"{path} is damaged ({ex.Message}). Build the ISO again or copy it with its files.", ex);
            }
        }

        public static MediaSession Open(string path, Logger log)
        {
            var session = new MediaSession();
            session.Facts.SourcePath = path;
            session.EsuPath = Beside(path, PackageIndex.EsuSuffix);
            try
            {
                if (Directory.Exists(path))
                {
                    session.Facts.IsFolder = true;
                    session.Root = Path.GetFullPath(path);
                    var folderManifest = Beside(path, PackageIndex.ManifestSuffix);
                    if (File.Exists(folderManifest)) session.Manifest = ReadJson<MediaManifest>(folderManifest);
                }
                else if (File.Exists(path) && path.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
                {
                    OpenIso(session, Path.GetFullPath(path), log);
                    if (session.Facts.HashMatches == false) return session;
                }
                else
                {
                    throw new ToolException($"'{path}' is not an ISO file or a media folder.");
                }

                session.Facts.HasSetupExe = File.Exists(Path.Combine(session.Root, "setup.exe"));
                session.Facts.Images = ReadImages(FindInstallImage(session.Root), log);
                ReadToolFolder(session);
            }
            catch (ToolException ex)
            {
                session.Facts.LoadError = ex.Message;
                session.Facts.MountFailed = ex is MountException;
                log.Detail("Media: " + ex.Message);
            }
            return session;
        }

        private static void OpenIso(MediaSession session, string iso, Logger log)
        {
            var manifestPath = iso + PackageIndex.ManifestSuffix;
            if (File.Exists(manifestPath))
            {
                session.Manifest = ReadJson<MediaManifest>(manifestPath);
                session.Facts.ManifestFound = string.Equals(session.Manifest.IsoFile, Path.GetFileName(iso), StringComparison.OrdinalIgnoreCase);
                session.Facts.ManifestSummary = session.Manifest.Summary();
            }

            var sha256 = session.Facts.ManifestFound ? session.Manifest.Sha256 : null;
            var local = Fs.IsNetworkPath(iso) ? CopyLocal(iso, sha256, log) : iso;
            if (!string.IsNullOrEmpty(sha256))
            {
                session.Facts.HashMatches = VerifyHash(local, sha256, log);
                if (session.Facts.HashMatches == false)
                {
                    // A bad copy kept would be reused by the next run; the next one copies the ISO again.
                    if (local != iso) DropCopy(local, log);
                    return;
                }
            }

            session.Mount = Mount(local, log);
            session.Root = session.Mount.Root;
        }

        /// <summary>
        /// The copy stays on the device until the upgrade's finish stage or cleanup removes it, so later checks reuse it: same
        /// size and date, or same size and the manifest's SHA-256.
        /// </summary>
        private static string CopyLocal(string iso, string sha256, Logger log)
        {
            var source = new FileInfo(iso);
            var target = Path.Combine(Paths.MediaCache, source.Name);
            var existing = new FileInfo(target);
            if (existing.Exists && existing.Length == source.Length)
            {
                if (existing.LastWriteTimeUtc == source.LastWriteTimeUtc)
                {
                    log.Info($"Using the local copy {target}");
                    return target;
                }
                if (!string.IsNullOrEmpty(sha256))
                {
                    // Stamped first, so the verified hash is remembered under the date the next run compares.
                    File.SetLastWriteTimeUtc(target, source.LastWriteTimeUtc);
                    if (VerifyHash(target, sha256, log))
                    {
                        log.Info($"Using the local copy {target}: its size and SHA-256 match.");
                        return target;
                    }
                }
            }

            // Room for the copy only: the checks then apply each lane's own free-space need to what's left. Another ISO's copy
            // (the window keeps Windows 10 and Windows 11 media) goes only when there isn't room for both.
            long needed = source.Length + 2 * Thresholds.GiB;
            var free = new DriveInfo(Paths.SystemDriveRoot).AvailableFreeSpace;
            if (free < needed && Directory.Exists(Paths.MediaCache))
            {
                foreach (var other in Directory.GetFiles(Paths.MediaCache)) DropCopy(other, log);
                free = new DriveInfo(Paths.SystemDriveRoot).AvailableFreeSpace;
            }
            if (free < needed)
                throw new ToolException($"The ISO is on a share and C: has {Text.Gb(free)} free; copying it locally needs {Text.Gb(needed)}.");

            log.Info($"Copying the ISO from the share to {target}");
            Transfer.Copy(iso, target, "Copying ISO", log);
            // BITS doesn't carry the source's timestamp; the reuse check above compares it.
            File.SetLastWriteTimeUtc(target, source.LastWriteTimeUtc);
            return target;
        }

        private static void DropCopy(string file, Logger log)
        {
            try
            {
                Fs.DeleteFileIfExists(file);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                log.Detail($"Couldn't remove {file}: {ex.Message}");
            }
        }

        /// <summary>Hashing 5+ GB on an old disk takes minutes, so a verified path/size/date is remembered.</summary>
        private static bool VerifyHash(string iso, string expected, Logger log)
        {
            var info = new FileInfo(iso);
            var cacheKey = $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{expected.ToLowerInvariant()}";
            if (File.Exists(Paths.VerifiedCache) && File.ReadAllLines(Paths.VerifiedCache).Contains(cacheKey))
            {
                log.Detail("Hash verified earlier: " + iso);
                return true;
            }

            log.Info("Verifying the ISO hash…");
            var actual = Fs.Sha256(iso, p => Ui.Progress("SHA-256", p));
            Ui.EndProgress();
            bool ok = string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
            if (ok)
            {
                Directory.CreateDirectory(Paths.WorkDir);
                File.AppendAllText(Paths.VerifiedCache, cacheKey + Environment.NewLine);
            }
            else log.Detail($"Hash mismatch: expected {expected}, got {actual}");
            return ok;
        }

        public static MountedIso Mount(string iso, Logger log)
        {
            var script = $@"
$p = {Proc.Ps(iso)}
$img = Get-DiskImage -ImagePath $p
$mounted = $false
if (-not $img.Attached) {{ Mount-DiskImage -ImagePath $p -StorageType ISO -Access ReadOnly | Out-Null; $mounted = $true; $img = Get-DiskImage -ImagePath $p }}
$letter = $null
for ($i = 0; $i -lt 40 -and -not $letter; $i++) {{
  $letter = (Get-Volume -DiskImage $img -ErrorAction SilentlyContinue).DriveLetter
  if (-not $letter) {{ Start-Sleep -Milliseconds 250 }}
}}
""MOUNTED=$mounted""
""DEVICE=$($img.DevicePath)""
""LETTER=$letter""";
            string output;
            try
            {
                output = Proc.PowerShell(script, log);
            }
            catch (ToolException ex)
            {
                throw new MountException(ex.Message, ex);
            }
            bool mountedHere = Value(output, "MOUNTED") == "True";
            var letter = Value(output, "LETTER");
            string assigned = null;
            if (string.IsNullOrEmpty(letter))
            {
                var device = Value(output, "DEVICE");
                log.Detail($"Get-Volume finds no drive letter for {iso}, mounted as {device}: asking Windows without WMI.");
                string why = "it has no letter and none could be given";
                try
                {
                    letter = MountPoints.LetterOf(device) ?? (assigned = MountPoints.Assign(device));
                }
                catch (System.ComponentModel.Win32Exception ex)
                {
                    why = ex.Message;
                }
                if (letter == null)
                {
                    if (mountedHere) Proc.PowerShell($"Dismount-DiskImage -ImagePath {Proc.Ps(iso)} | Out-Null", log);
                    throw new MountException($"The ISO is mounted as {(string.IsNullOrEmpty(device) ? "an unknown device" : device)}, but without a drive letter: {why}.");
                }
                if (assigned != null) log.Detail($"Windows gave {device} no drive letter; it got {assigned}: for this run.");
            }
            var root = letter + @":\";
            log.Detail($"{iso} is at {root} (mounted here: {mountedHere})");
            return new MountedIso(iso, root, mountedHere, assigned, log);
        }

        public static string FindInstallImage(string root)
        {
            foreach (var name in new[] { "install.wim", "install.esd" })
            {
                var path = Path.Combine(root, "sources", name);
                if (File.Exists(path)) return path;
            }
            throw new ToolException(@"sources\install.wim or install.esd not found on the media.");
        }

        public static List<ImageInfo> ReadImages(string imagePath, Logger log)
        {
            var script = $@"
$p = {Proc.Ps(imagePath)}
Get-WindowsImage -ImagePath $p | ForEach-Object {{
  $d = Get-WindowsImage -ImagePath $p -Index $_.ImageIndex
  ""IMG|$($d.ImageIndex)|$($d.EditionId)|$($d.Architecture)|$($d.Version)|$($d.SPBuild)|$(($d.Languages) -join ',')|$($d.DefaultLanguageIndex)""
}}";
            var images = Parsers.ParseImageLines(Proc.PowerShell(script, log));
            foreach (var image in images) log.Detail("Image " + image);
            if (images.Count == 0) throw new ToolException($"No images found in {imagePath}.");
            return images;
        }

        private static void ReadToolFolder(MediaSession session)
        {
            var tool = session.ToolDir;
            var esu = session.EsuPath;
            session.Facts.EsuKeyOnMedia = File.Exists(esu);
            if (session.Facts.EsuKeyOnMedia)
            {
                try
                {
                    session.Facts.EsuYears = EsuBlob.Years(File.ReadAllText(esu)).DefaultIfEmpty(0).Max();
                }
                catch (Exception ex) when (ex is FormatException || ex is System.Runtime.Serialization.SerializationException)
                {
                    throw new ToolException($"{esu} is unreadable ({ex.Message}). Build the ISO again.", ex);
                }
            }
            var index = Path.Combine(tool, "packages.json");
            if (!File.Exists(index)) return;
            session.Packages = ReadJson<PackageIndex>(index);
            bool Present(string role) => session.Packages.FindAll(role).Any(e => File.Exists(session.PackagePath(e)));
            session.Facts.HasEnablementPackage = Present(PackageRoles.Enablement);
            session.Facts.HasBaseLcuPackage = Present(PackageRoles.BaseLcu);
            session.Facts.HasEsuPrepPackage = Present(PackageRoles.EsuPrep);
            session.Facts.HasLatestLcuPackage = Present(PackageRoles.LatestLcu);
            session.Facts.LatestLcuUbr = session.Packages.FindAll(PackageRoles.LatestLcu).Select(e => e.Ubr).DefaultIfEmpty(0).Max();
        }

        private static string Value(string output, string name)
        {
            foreach (var line in output.Split('\n'))
            {
                var t = line.Trim();
                if (t.StartsWith(name + "=", StringComparison.Ordinal)) return t.Substring(name.Length + 1);
            }
            return null;
        }
    }
}
