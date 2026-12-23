using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Flows
{
    /// <summary>
    /// share, stick and boot-stick: getting a built ISO to devices. A deployment folder is the tool, the ISO, its manifest
    /// (settings and hash) and its ESU keys; devices run the tool from it and report to its Results folder.
    /// </summary>
    internal static class DeployFlow
    {
        public const string DefaultShareFolder = @"C:\WindowsUpgradeTool";
        public const string DefaultShareName = "WindowsUpgradeTool$";

        /// <summary>A share on this computer: Authenticated Users (which includes computer accounts) read; they write in Results\.</summary>
        public static int Share(Options o, Logger log)
        {
            RequireAdmin();
            // Without an ISO it's a results share only.
            var kit = o.Iso != null ? Kit(o.Iso) : null;
            var name = o.ShareName ?? DefaultShareName;
            var problem = DeploymentRules.ShareNameProblem(name);
            if (problem != null) throw new ToolException(problem);
            var folder = Path.GetFullPath(o.Out ?? DefaultShareFolder);
            var folderProblem = DeploymentRules.ShareFolderProblem(folder, EmptyOrOurs(folder));
            if (folderProblem != null) throw new ToolException(folderProblem);
            var unc = $@"\\{Environment.MachineName}\{name}";
            var results = Path.Combine(folder, "Results");

            log.Step("Create the folder and its permissions");
            Directory.CreateDirectory(results);
            Secure(folder, results);

            if (kit != null)
            {
                long needed = kit.Where(f => !Fs.SamePath(f, Path.Combine(folder, Path.GetFileName(f))))
                    .Sum(f => new FileInfo(f).Length) + 100L * 1024 * 1024;
                var root = Path.GetPathRoot(folder);
                if (!string.IsNullOrEmpty(root) && !root.StartsWith(@"\\", StringComparison.Ordinal))
                {
                    long free = new DriveInfo(root).AvailableFreeSpace;
                    if (free < needed)
                        throw new ToolException($"{root} has {Text.Gb(free)} free; copying the deployment folder needs {Text.Gb(needed)}. Free up space first.");
                }
                log.Step("Copy the deployment folder");
                Copy(kit, folder, log);
                BrandingFile.CopyTo(folder);
                // Devices run from the share and report to it, after restarts too.
                var manifestPath = Path.Combine(folder, Path.GetFileName(o.Iso) + PackageIndex.ManifestSuffix);
                var manifest = Json.ReadFile<MediaManifest>(manifestPath);
                if (!string.IsNullOrEmpty(manifest.ResultShare) && !string.Equals(manifest.ResultShare, unc + @"\Results", StringComparison.OrdinalIgnoreCase))
                    log.Info($"Devices from this share report to {unc}\\Results, not {manifest.ResultShare} as the build said.");
                manifest.ResultShare = unc + @"\Results";
                Json.WriteFileAtomic(manifestPath, manifest);
            }

            log.Step("Share it");
            var admins = Name(WellKnownSidType.BuiltinAdministratorsSid);
            var users = Name(WellKnownSidType.AuthenticatedUserSid);
            Proc.PowerShell($@"
$name = {Proc.Ps(name)}; $path = {Proc.Ps(folder)}
$existing = Get-SmbShare -Name $name -ErrorAction SilentlyContinue
if ($existing) {{
  if ($existing.Path.TrimEnd('\') -ne $path.TrimEnd('\')) {{ throw ""A share named $name already points to $($existing.Path)."" }}
  Grant-SmbShareAccess -Name $name -AccountName {Proc.Ps(admins)} -AccessRight Full -Force | Out-Null
  Grant-SmbShareAccess -Name $name -AccountName {Proc.Ps(users)} -AccessRight Change -Force | Out-Null
}} else {{
  New-SmbShare -Name $name -Path $path -FullAccess {Proc.Ps(admins)} -ChangeAccess {Proc.Ps(users)} -FolderEnumerationMode AccessBased -CachingMode None | Out-Null
}}", log);
            if (kit != null) RemoveOlderBuilds(folder, o.Iso, log);
            log.Success(kit != null ? $"Shared as {unc}. Devices run {unc}\\WindowsUpgradeTool.exe and report to {unc}\\Results." : $"Shared as {unc}; devices report to {unc}\\Results.");
            return ExitCode.Ok;
        }

        /// <summary>The folder a share of this computer points to; null when there's no such share.</summary>
        private static string SharedFolder(string name, Logger log)
        {
            var path = Proc.PowerShell($"(Get-SmbShare -Name {Proc.Ps(name)} -ErrorAction SilentlyContinue).Path", log).Trim();
            return path.Length > 0 ? path.TrimEnd('\\') : null;
        }

        /// <summary>
        /// unshare: stops sharing a folder this tool shared. Its files stay, unless /DeleteResults: then the devices' result
        /// folders go, and only those; the tool, the ISO and the keys stay.
        /// </summary>
        public static int Unshare(Options o, Logger log)
        {
            RequireAdmin();
            var folder = SharedFolder(o.ShareName, log) ?? throw new ToolException($"This computer has no share named {o.ShareName}.");
            if (!EmptyOrOurs(folder)) throw new ToolException($"{o.ShareName} shares {folder}, which holds files that aren't this tool's. Remove that share in Windows.");
            if (!o.Yes && !Ui.Confirm($@"Stop sharing \\{Environment.MachineName}\{o.ShareName}?",
                    "Devices can't run the tool from it or report to it any more. " +
                    (o.DeleteResults ? "The results and logs in it are deleted, which can't be undone." : "The results and logs in it stay on this computer.")))
            {
                log.Info("Still shared.");
                return ExitCode.Cancelled;
            }
            log.Step("Stop sharing");
            Proc.PowerShell($"Remove-SmbShare -Name {Proc.Ps(o.ShareName)} -Force", log);
            var unc = $@"\\{Environment.MachineName}\{o.ShareName}";
            var uncPrefix = unc + @"\";
            foreach (var manifestPath in Directory.GetFiles(folder, "*" + PackageIndex.ManifestSuffix))
            {
                try
                {
                    var manifest = Json.ReadFile<MediaManifest>(manifestPath);
                    if (manifest == null || string.IsNullOrEmpty(manifest.ResultShare)) continue;
                    if (string.Equals(manifest.ResultShare, unc, StringComparison.OrdinalIgnoreCase)
                        || manifest.ResultShare.StartsWith(uncPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        manifest.ResultShare = null;
                        Json.WriteFileAtomic(manifestPath, manifest);
                        log.Detail($"Cleared ResultShare in {Path.GetFileName(manifestPath)}");
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.Serialization.SerializationException)
                {
                    log.Detail($"Couldn't update {Path.GetFileName(manifestPath)}: {ex.Message}");
                }
            }
            log.Success($"{o.ShareName} is no longer shared; {folder} stays on this computer.");
            var results = Path.Combine(folder, "Results");
            if (!o.DeleteResults || !Directory.Exists(results)) return ExitCode.Ok;
            log.Step("Delete the results and logs");
            int deleted = 0;
            foreach (var device in Directory.GetDirectories(results).Where(Results.IsDeviceFolder))
            {
                // Devices could write there: a link's own entry goes, not what it points to.
                bool link = (File.GetAttributes(device) & FileAttributes.ReparsePoint) != 0;
                Directory.Delete(device, !link);
                deleted++;
            }
            log.Success($"Deleted the results and logs of {deleted} device(s) in {results}.");
            return ExitCode.Ok;
        }

        /// <summary>The deployment folder on a USB stick. Not bootable: the tool mounts the ISO from it.</summary>
        public static int Stick(Options o, Logger log)
        {
            var kit = Kit(o.Iso);
            var root = o.Drive + @":\";
            var drive = new DriveInfo(root);
            if (!drive.IsReady) throw new ToolException($"{o.Drive}: isn't ready.");
            if (drive.DriveType != DriveType.Removable) throw new ToolException($"{o.Drive}: isn't a removable drive.");
            var sizes = kit.Select(f => new FileInfo(f).Length).ToList();
            var problem = DeploymentRules.UpgradeStickProblem(drive.DriveFormat, drive.AvailableFreeSpace, sizes.Max(), sizes.Sum());
            if (problem != null) throw new ToolException(problem);

            log.Step("Copy the deployment folder");
            Copy(kit, root, log);
            BrandingFile.CopyTo(root);
            RemoveOlderBuilds(root, o.Iso, log);
            Directory.CreateDirectory(Path.Combine(root, "Results"));
            log.Success($"Upgrade stick ready on {o.Drive}:. On each device run {root}WindowsUpgradeTool.exe; it isn't needed after Setup has staged.");
            return ExitCode.Ok;
        }

        /// <summary>
        /// Emergency only: a stick a PC boots to install Windows clean. FAT32 so UEFI with Secure Boot starts it, the image
        /// split into .swm parts FAT32 can hold (Microsoft's documented layout). Windows only: no tool, keys or settings.
        /// </summary>
        public static int BootStick(Options o, Logger log)
        {
            RequireAdmin();
            var iso = Path.GetFullPath(o.Iso);
            if (!File.Exists(iso)) throw new ToolException("ISO not found: " + iso);

            log.Step("Check the stick");
            // Before anything is erased: /BootEx needs this PC's 2023-signed boot manager.
            if (o.BootEx && !BootManager2023Present())
                throw new ToolException(@"This PC has no boot manager signed with Windows UEFI CA 2023 (Windows\Boot\EFI_EX): install the latest Windows updates here, as KB5025885 requires, or make the stick without that option.");
            // Like Microsoft's Media Creation Tool: removable drives only; a USB hard disk reports as fixed.
            if (new DriveInfo(o.Drive + @":\").DriveType != DriveType.Removable)
                throw new ToolException($"{o.Drive}: isn't a removable drive. Only a USB stick is erased and made bootable.");
            if (BootImageNotUpdated(iso))
                log.Warn("The ISO's boot image isn't updated for Secure Boot's boot manager changes (KB5025885): devices with them may refuse this stick. Run update-boot on the ISO first.");
            var isoRoot = Path.GetPathRoot(iso);
            var isoDrive = isoRoot.Length >= 2 && isoRoot[1] == ':' ? isoRoot.Substring(0, 1) : "";
            var disk = Proc.PowerShell($@"
$d = Get-Partition -DriveLetter {o.Drive} | Get-Disk
""NUMBER=$($d.Number)""
""BUS=$($d.BusType)""
""SYSTEM=$($d.IsSystem -or $d.IsBoot)""
""SIZE=$($d.Size)""
""NAME=$($d.FriendlyName)""
""OTHERS=$((Get-Partition -DiskNumber $d.Number | Where-Object {{ $_.DriveLetter -and $_.DriveLetter -ne '{o.Drive}' }} | ForEach-Object {{ $_.DriveLetter }}) -join ',')""
$isoDisk = if ({Proc.Ps(isoDrive)}) {{ (Get-Partition -DriveLetter {Proc.Ps(isoDrive)} -ErrorAction SilentlyContinue | Get-Disk).Number }}
""ISODISK=$isoDisk""", log);
            // A number, checked: it goes into the erase script.
            var number = int.Parse(Value(disk, "NUMBER"), System.Globalization.CultureInfo.InvariantCulture).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var size = long.Parse(Value(disk, "SIZE"), System.Globalization.CultureInfo.InvariantCulture);
            var problem = DeploymentRules.BootStickProblem(Value(disk, "BUS"), Value(disk, "SYSTEM") == "True", size,
                Value(disk, "ISODISK") == number, new FileInfo(iso).Length, (Value(disk, "OTHERS") ?? "").Split(','));
            if (problem != null) throw new ToolException(problem);
            log.Info($"Disk {number}: {Value(disk, "NAME")}, {Text.Gb(size)}. The whole disk is erased.");
            if (!o.Yes && !Ui.Confirm($"Erase the whole disk {Value(disk, "NAME")} ({o.Drive}:, {Text.Gb(size)}) and make it a bootable Windows stick?"))
            {
                log.Info("Cancelled.");
                return ExitCode.Cancelled;
            }

            using (var mounted = MediaAccess.Mount(iso, log))
            {
                var image = MediaAccess.FindInstallImage(mounted.Root);
                using (Cancellation.Block("the stick is being erased and formatted"))
                {
                    log.Step("Erase and format the stick");
                    Proc.PowerShell($@"
$n = {number}
Clear-Disk -Number $n -RemoveData -RemoveOEM -Confirm:$false
Initialize-Disk -Number $n -PartitionStyle MBR -ErrorAction SilentlyContinue
$size = [Math]::Min((Get-Disk -Number $n).Size - 2MB, {DeploymentRules.BootPartitionMaxBytes})
$p = New-Partition -DiskNumber $n -Size $size -IsActive -DriveLetter {o.Drive}
Format-Volume -Partition $p -FileSystem FAT32 -NewFileSystemLabel 'WINDOWS' -Confirm:$false | Out-Null", log);
                }

                var root = o.Drive + @":\";
                log.Step("Copy Windows to the stick");
                CopyMedia(mounted.Root, root, image, log);

                var imageSize = new FileInfo(image).Length;
                if (imageSize > DeploymentRules.Fat32MaxFileBytes)
                {
                    log.Step("Split the Windows image");
                    var r = Proc.Dism($"/Split-Image /ImageFile:\"{image}\" /SWMFile:\"{Path.Combine(root, @"sources\install.swm")}\" /FileSize:3800", log);
                    if (r.ExitCode != 0) throw new ToolException($"DISM couldn't split the image ({r.Hex}): {r.Tail()}");
                }
                else Fs.CopyFile(image, Path.Combine(root, "sources", Path.GetFileName(image)), p => Ui.Progress("  " + Path.GetFileName(image), p));

                log.Step("Make it bootable");
                var bootsect = Path.Combine(mounted.Root, @"boot\bootsect.exe");
                if (!File.Exists(bootsect))
                {
                    log.Warn(@"boot\bootsect.exe was not found on the ISO; legacy BIOS may not start the stick; UEFI does.");
                }
                else
                {
                    var boot = Proc.Run(bootsect, $"/nt60 {o.Drive}: /force /mbr", log);
                    if (boot.ExitCode != 0) log.Warn($"bootsect returned {boot.Hex}: legacy BIOS may not start the stick; UEFI does.");
                }
                if (o.BootEx) AddBootManager2023(root, o.Drive, log);
            }
            log.Success($"Bootable stick ready on {o.Drive}:. For emergencies: a clean install doesn't keep apps, files or settings.");
            return ExitCode.Ok;
        }

        /// <summary>New, empty, or holding only this tool's files (<see cref="DeploymentRules.OnlyOurs"/>).</summary>
        public static bool EmptyOrOurs(string folder)
        {
            if (!Directory.Exists(folder)) return true;
            try
            {
                return DeploymentRules.OnlyOurs(Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // A folder that can't be listed isn't one this tool made.
                return false;
            }
        }

        /// <summary>The tool, the ISO, its manifest and keys. Only an ISO built by Build ISO has a manifest.</summary>
        private static List<string> Kit(string isoPath)
        {
            var iso = Path.GetFullPath(isoPath);
            if (!File.Exists(iso)) throw new ToolException("ISO not found: " + iso);
            var manifest = iso + PackageIndex.ManifestSuffix;
            if (!File.Exists(manifest)) throw new ToolException($"{Path.GetFileName(iso)} has no {PackageIndex.ManifestSuffix}: choose an ISO made by Build ISO.");
            var kit = new List<string> { Paths.RunningExe, iso, manifest };
            if (File.Exists(iso + PackageIndex.EsuSuffix)) kit.Add(iso + PackageIndex.EsuSuffix);
            return kit;
        }

        /// <summary>
        /// KB5025885's "Updating Windows install media": this PC's boot manager signed with Windows UEFI CA 2023 goes onto the
        /// stick with bcdboot /bootex, the stick's own BCD kept around it, exactly as Microsoft lists. Firmware with the boot
        /// manager revocations starts only such a boot manager; firmware without the 2023 certificate can't start it, hence
        /// an option. This PC needs the latest updates, which bring the 2023-signed files (Windows\Boot\EFI_EX).
        /// </summary>
        /// <summary>The ISO's manifest says its boot.wim wasn't serviced; an unreadable one only skips the warning.</summary>
        private static bool BootImageNotUpdated(string iso)
        {
            try
            {
                var manifest = iso + PackageIndex.ManifestSuffix;
                return File.Exists(manifest) && !Json.ReadFile<MediaManifest>(manifest).BootImageUpdated();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.Serialization.SerializationException)
            {
                return false;
            }
        }

        /// <summary>This PC has the files bcdboot /bootex copies: the boot manager signed with Windows UEFI CA 2023.</summary>
        public static bool BootManager2023Present() =>
            Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Boot\EFI_EX"));

        private static void AddBootManager2023(string root, string drive, Logger log)
        {
            log.Step("Add the 2023-signed boot manager");
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var bcd = Path.Combine(root, @"EFI\Microsoft\Boot\BCD");
            var backup = bcd + ".BAK";
            if (!File.Exists(bcd)) throw new ToolException(@"The stick has no EFI\Microsoft\Boot\BCD to keep: the copy isn't complete.");
            File.Copy(bcd, backup, true);
            ProcResult r;
            try
            {
                r = Proc.Run(Path.Combine(Paths.System32, "bcdboot.exe"), $"\"{windows}\" /f UEFI /s {drive}: /bootex", log);
            }
            finally
            {
                try
                {
                    if (File.Exists(backup))
                    {
                        File.Copy(backup, bcd, true);
                        Fs.DeleteFileIfExists(backup);
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    log.Warn("Couldn't restore/remove BCD.BAK: " + ex.Message);
                }
            }
            if (r.ExitCode != 0) throw new ToolException($"bcdboot couldn't add the boot manager ({r.Hex}): {r.Tail()}");
            log.Info("  boot manager signed with Windows UEFI CA 2023 added; devices without that certificate won't start this stick");
        }

        /// <summary>
        /// Once the new build is copied: the older builds this tool made in the folder (an ISO with its manifest) go, with
        /// their keys, so a share or stick that's updated build after build doesn't fill up. One in use stays, with a warning.
        /// </summary>
        private static void RemoveOlderBuilds(string folder, string newIso, Logger log)
        {
            var keep = Path.Combine(folder, Path.GetFileName(newIso));
            foreach (var old in Directory.GetFiles(folder, "*.iso").Where(f => !Fs.SamePath(f, keep) && File.Exists(f + PackageIndex.ManifestSuffix)))
            {
                try
                {
                    foreach (var file in new[] { old, old + PackageIndex.ManifestSuffix, old + PackageIndex.EsuSuffix }) Fs.DeleteFileIfExists(file);
                    log.Info("Removed the previous build " + Path.GetFileName(old));
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    log.Warn($"Kept the previous build {Path.GetFileName(old)}: {ex.Message} Delete it once no device is copying it.");
                }
            }
        }

        private static void Copy(IEnumerable<string> files, string folder, Logger log)
        {
            foreach (var file in files)
            {
                var target = Path.Combine(folder, Path.GetFileName(file));
                if (Fs.SamePath(file, target)) continue;
                log.Info("Copying " + Path.GetFileName(file));
                Fs.CopyFile(file, target, p => Ui.Progress("  " + Path.GetFileName(file), p));
                Ui.EndProgress();
            }
        }

        /// <summary>Everything but the Windows image and the tool's update folder: a clean install needs neither.</summary>
        private static void CopyMedia(string source, string target, string image, Logger log)
        {
            var skip = new[] { image, Path.Combine(source, Paths.MediaToolFolder) };
            var files = Directory.GetFiles(source, "*", SearchOption.AllDirectories)
                .Where(f => !skip.Any(s => f.StartsWith(s, StringComparison.OrdinalIgnoreCase)))
                .Select(f => new FileInfo(f)).ToList();
            long total = files.Sum(f => f.Length), done = 0;
            const long cancellableThreshold = 16L * 1024 * 1024;
            foreach (var file in files)
            {
                Cancellation.ThrowIfRequested();
                var to = Path.Combine(target, file.FullName.Substring(source.Length).TrimStart('\\'));
                Directory.CreateDirectory(Path.GetDirectoryName(to));
                if (file.Length >= cancellableThreshold)
                {
                    Fs.CopyFile(file.FullName, to, null);
                }
                else
                {
                    File.Copy(file.FullName, to, true);
                }
                File.SetAttributes(to, File.GetAttributes(to) & ~FileAttributes.ReadOnly);
                done += file.Length;
                Ui.Progress("  Windows files", (int)(done * 100 / Math.Max(1, total)));
            }
            Ui.EndProgress();
            log.Detail($"Copied {files.Count} files to {target}");
        }

        private static void Secure(string folder, string results)
        {
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var users = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
            const InheritanceFlags all = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

            var root = new DirectorySecurity();
            root.SetAccessRuleProtection(true, false);
            root.SetOwner(admins);
            root.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
            root.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
            root.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ReadAndExecute, all, PropagationFlags.None, AccessControlType.Allow));
            Directory.SetAccessControl(folder, root);

            var write = Directory.GetAccessControl(results);
            write.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.Modify, all, PropagationFlags.None, AccessControlType.Allow));
            Directory.SetAccessControl(results, write);
        }

        /// <summary>Account names are localised ("Authentifizierte Benutzer"); New-SmbShare takes names, so translate the SID.</summary>
        private static string Name(WellKnownSidType sid) => new SecurityIdentifier(sid, null).Translate(typeof(NTAccount)).Value;

        private static void RequireAdmin()
        {
            if (!SystemProbe.IsAdmin()) throw new ToolException("This needs an elevated prompt.");
        }

        private static string Value(string output, string name)
        {
            var line = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(name + "=", StringComparison.Ordinal));
            if (line == null) throw new ToolException($"Couldn't read the stick's {name.ToLowerInvariant()}.");
            return line.Substring(name.Length + 1);
        }
    }
}
