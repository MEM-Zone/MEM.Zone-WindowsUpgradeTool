using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace WindowsUpgradeTool.Platform
{
    internal static class Fs
    {
        /// <summary>
        /// SYSTEM and Administrators only, inherited by everything below; the ESU blob and the exe the SYSTEM task runs live here.
        /// A folder someone else owns is refused: its owner could reopen the ACL and plant files before or after this call.
        /// </summary>
        public static void EnsureSecureDir(string path)
        {
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            foreach (var sid in new[] { system, admins })
            {
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            }

            // Created or not, its owner is checked and its rules set: someone may have made it between the check and the create.
            if (!Directory.Exists(path))
            {
                var created = new DirectorySecurity();
                created.SetAccessRuleProtection(true, false);
                foreach (FileSystemAccessRule rule in security.GetAccessRules(true, false, typeof(SecurityIdentifier))) created.AddAccessRule(rule);
                created.SetOwner(admins);
                Directory.CreateDirectory(path, created);
            }
            var owner = Directory.GetAccessControl(path, AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
            if (!owner.Equals(system) && !owner.Equals(admins))
                throw new ToolException($"{path} is owned by {AccountName(owner)}, not Administrators or SYSTEM. Delete the folder, then run again.");
            Directory.SetAccessControl(path, security);
        }

        private static string AccountName(IdentityReference sid)
        {
            try { return sid.Translate(typeof(NTAccount)).Value; }
            catch (IdentityNotMappedException) { return sid.Value; }
        }

        public static void CopyFile(string source, string destination, Action<int> progress) =>
            CopyFile(source, destination, progress, out _);

        public static bool CopyFile(string source, string destination, Action<int> progress, out bool partialRemoved)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination));
            var partial = destination + ".partial";
            bool moved = false;
            partialRemoved = true;
            try
            {
                using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
                using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                    Pump(input, output, input.Length, progress);
                if (File.Exists(destination))
                {
                    ClearReadOnly(destination);
                    File.Delete(destination);
                }
                File.Move(partial, destination);
                moved = true;
                File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(source));
                return true;
            }
            finally
            {
                // Best effort: a dropped network mustn't replace the copy's own error or stall Cancel with the cleanup's.
                if (!moved)
                {
                    if (Cancellation.Requested && partial.StartsWith(@"\\", StringComparison.Ordinal))
                    {
                        partialRemoved = Cancellation.TryWithTimeout(() => DeleteFileIfExists(partial), TimeSpan.FromSeconds(2));
                    }
                    else
                    {
                        try
                        {
                            DeleteFileIfExists(partial);
                            partialRemoved = true;
                        }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                        {
                            partialRemoved = false;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// For writing in a folder another computer may write too: a junction or link planted there would send this process's
        /// files, written as administrator, somewhere else.
        /// </summary>
        public static void RefuseLink(string path)
        {
            if ((File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"{path} is a link to another place; nothing is written through it.");
        }

        private static void ClearReadOnly(string path)
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        }

        /// <param name="cancellable">
        /// Copy chunk by chunk and stop on a cancel, even inside a 5 GB install.wim. Off for the log copies, which must finish
        /// after a cancel too.
        /// </param>
        public static void CopyDirectory(string source, string destination, bool cancellable = false)
        {
            foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(destination + dir.Substring(source.TrimEnd('\\').Length));
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                var target = destination + file.Substring(source.TrimEnd('\\').Length);
                // A cancelled copy's .partial is deleted.
                if (cancellable) CopyFile(file, target, null);
                else
                {
                    if (File.Exists(target)) ClearReadOnly(target);
                    File.Copy(file, target, true);
                }
                // The source's attributes, as File.Copy keeps them, but writable: the build services and replaces these files.
                File.SetAttributes(target, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            }
        }

        public static void Pump(Stream input, Stream output, long length, Action<int> progress)
        {
            var buffer = new byte[1 << 20];
            long done = 0;
            int lastPercent = -1;
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                Cancellation.ThrowIfRequested();
                output.Write(buffer, 0, read);
                done += read;
                if (length <= 0 || progress == null) continue;
                var percent = (int)(done * 100 / length);
                if (percent != lastPercent) progress(lastPercent = percent);
            }
        }

        public static string Sha256(string path, Action<int> progress)
        {
            using (var sha = new SHA256CryptoServiceProvider())
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
            {
                var buffer = new byte[1 << 20];
                long done = 0;
                int lastPercent = -1;
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    Cancellation.ThrowIfRequested();
                    sha.TransformBlock(buffer, 0, read, null, 0);
                    done += read;
                    var percent = (int)(done * 100 / Math.Max(1, stream.Length));
                    if (percent != lastPercent) progress?.Invoke(lastPercent = percent);
                }
                sha.TransformFinalBlock(buffer, 0, 0);
                return BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
            }
        }

        public static string Sha1(string path) => Hash(SHA1.Create(), path);

        /// <summary>Only for Dell's catalog, which gives no other hash. FIPS-only policy refuses MD5: that throws, never skips.</summary>
        public static string Md5(string path) => Hash(MD5.Create(), path);

        private static string Hash(HashAlgorithm algorithm, string path)
        {
            using (var sha = algorithm)
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
            {
                var buffer = new byte[1 << 20];
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    Cancellation.ThrowIfRequested();
                    sha.TransformBlock(buffer, 0, read, null, 0);
                }
                sha.TransformFinalBlock(buffer, 0, 0);
                return BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
            }
        }

        public static void DeleteFileIfExists(string path)
        {
            if (File.Exists(path)) File.Delete(path);
        }

        public static void DeleteDirectoryIfExists(string path)
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }

        public static bool SamePath(string a, string b) =>
            string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

        public static bool IsNetworkPath(string path)
        {
            if (path.StartsWith(@"\\", StringComparison.Ordinal)) return true;
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return !string.IsNullOrEmpty(root) && new DriveInfo(root).DriveType == DriveType.Network;
        }
    }
}
