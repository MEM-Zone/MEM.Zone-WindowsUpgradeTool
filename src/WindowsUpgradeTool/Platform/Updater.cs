using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Cache;
using System.Text;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>
    /// The tool's own update from its GitHub releases: the signed manifest, the download checked against it, and the swap.
    /// Nothing is sent but the requests themselves. Only a person starts an update; a run never does.
    /// </summary>
    internal static class Updater
    {
        private static string Folder => Path.Combine(Paths.WorkDir, "Update");
        private static string OldExe => Paths.RunningExe + ".old";

        /// <summary>Why this copy of the tool isn't updated in place, or null. Copies are updated where they were made.</summary>
        public static string Refusal()
        {
            if (ReleaseKey.Moduli.Length == 0) return "This build has no release key, so it can't check that an update is genuine.";
            var exe = Paths.RunningExe;
            if (exe.StartsWith(Paths.WorkDir + "\\", StringComparison.OrdinalIgnoreCase)) return "This copy belongs to a running upgrade. Update the original instead.";
            if (Fs.IsNetworkPath(exe)) return "The tool is running from a share. Update it on the computer where you build, then update the share.";
            return new DriveInfo(Path.GetPathRoot(exe)).DriveType == DriveType.Fixed ? null
                : "The tool is running from a USB stick. Update it on the computer where you build, then create the stick again.";
        }

        /// <summary>The newest release, its signature checked; null when this version is it.</summary>
        public static UpdateManifest Check(Logger log)
        {
            var refusal = Refusal();
            if (refusal != null) throw new ToolException(refusal);
            try
            {
                string json;
                using (var buffer = new MemoryStream())
                {
                    Get(Updates.ManifestUrl, buffer, Updates.MaxManifestBytes, null);
                    json = Encoding.UTF8.GetString(buffer.ToArray());
                }
                var release = Updates.Open(json, ReleaseKey.Moduli);
                log.Detail($"Newest release: {release.Version}, {release.Commit}, SHA-256 {release.Sha256}");
                return Updates.Newer(release.Version, Program.Version) ? release : null;
            }
            catch (UpdateException ex)
            {
                throw new ToolException(ex.Message, ex);
            }
            catch (WebException ex) when ((ex.Response as HttpWebResponse)?.StatusCode == HttpStatusCode.NotFound)
            {
                throw new ToolException("No release has been published yet.", ex);
            }
            catch (WebException ex)
            {
                throw new ToolException("GitHub can't be reached: " + ex.Message, ex);
            }
        }

        /// <summary>Downloads the release into the administrators' work folder and checks it. Returns the file; throws, with it deleted, when anything is off.</summary>
        public static string Download(UpdateManifest release, Logger log)
        {
            Fs.EnsureSecureDir(Paths.WorkDir);
            Fs.EnsureSecureDir(Folder);
            var file = Path.Combine(Folder, "WindowsUpgradeTool.exe");
            Fs.DeleteFileIfExists(file);
            try
            {
                using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    Get(Updates.ExeUrl(release.Version), output, release.Size, p => Ui.Progress("Downloading " + release.Version, p));
                Ui.EndProgress();
                log.Step("Verify the download");
                Verify(file, release, log);
                return file;
            }
            catch (WebException ex)
            {
                Fs.DeleteFileIfExists(file);
                throw new ToolException("The download failed: " + ex.Message, ex);
            }
            catch
            {
                Fs.DeleteFileIfExists(file);
                throw;
            }
        }

        private static void Verify(string file, UpdateManifest release, Logger log)
        {
            const string kept = " The file was deleted and the current version was kept.";
            var size = new FileInfo(file).Length;
            if (size != release.Size) throw new ToolException($"The download doesn't match the release: {size} bytes instead of {release.Size}.{kept}");
            var sha = Fs.Sha256(file, null);
            if (sha != release.Sha256) throw new ToolException($"The download doesn't match the release. SHA-256: {sha}, expected: {release.Sha256}.{kept}");
            log.Info("SHA-256 matches the signed release: " + sha);
            var version = FileVersionInfo.GetVersionInfo(file).ProductVersion;
            if (version != release.Version) throw new ToolException($"The file says it's version {version}, the release says {release.Version}.{kept}");

            Signature(Paths.RunningExe, log, out var runningValid, out var runningSigner);
            Signature(file, log, out var valid, out var signer);
            var problem = Updates.SignerProblem(release, valid, signer, runningValid ? runningSigner : null);
            if (problem != null) throw new ToolException(problem + kept);
            log.Info(release.Signer != null ? "Windows signature: " + signer : "It has no Windows signature, as its release says.");
        }

        private static void Signature(string file, Logger log, out bool valid, out string signer)
        {
            var output = Proc.PowerShell($"$s = Get-AuthenticodeSignature -LiteralPath {Proc.Ps(file)}\n\"STATUS=$($s.Status)\"\n\"SIGNER=$($s.SignerCertificate.Subject)\"", log);
            valid = false;
            signer = null;
            foreach (var line in output.Split('\n'))
            {
                if (line.Trim() == "STATUS=Valid") valid = true;
                if (line.StartsWith("SIGNER=", StringComparison.Ordinal)) signer = Updates.CommonName(line.Substring("SIGNER=".Length).Trim());
            }
        }

        /// <summary>
        /// Puts the checked file in the running tool's place. Windows lets a running exe be renamed, not overwritten: the old
        /// one steps aside and comes back if the new one can't take its name.
        /// </summary>
        public static void Install(string file, UpdateManifest release, Logger log)
        {
            var exe = Paths.RunningExe;
            var staged = exe + ".new";
            try
            {
                File.Copy(file, staged, true);
                // The tool's own folder may be open to others: what's there is checked again, not what was copied.
                if (Fs.Sha256(staged, null) != release.Sha256) throw new ToolException("The file changed while it was being copied. The current version was kept.");
                Fs.DeleteFileIfExists(OldExe);
                File.Move(exe, OldExe);
                try
                {
                    File.Move(staged, exe);
                }
                catch
                {
                    File.Move(OldExe, exe);
                    throw;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                throw new ToolException($"The tool couldn't be replaced in {Path.GetDirectoryName(exe)}: {ex.Message}", ex);
            }
            finally
            {
                try
                {
                    Fs.DeleteFileIfExists(staged);
                    Fs.DeleteFileIfExists(file);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    log.Detail("Left over from the update: " + ex.Message);
                }
            }
        }

        /// <summary>The version before the last update, once the new one has started.</summary>
        public static void RemoveOld()
        {
            try
            {
                Fs.DeleteFileIfExists(OldExe);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // Still closing: the next start removes it.
            }
        }

        private static void Get(string url, Stream output, long maxBytes, Action<int> progress)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.UserAgent = Updates.Product;
            request.Timeout = 20000;
            request.ReadWriteTimeout = 60000;
            request.CachePolicy = new RequestCachePolicy(RequestCacheLevel.NoCacheNoStore);
            request.Headers[HttpRequestHeader.CacheControl] = "no-cache";
            using (var response = (HttpWebResponse)request.GetResponse())
            using (var input = response.GetResponseStream())
            {
                if (response.ResponseUri.Scheme != Uri.UriSchemeHttps) throw new ToolException("The download was redirected to an unencrypted address and was cancelled.");
                var buffer = new byte[81920];
                long done = 0;
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    Cancellation.ThrowIfRequested();
                    done += read;
                    if (done > maxBytes) throw new ToolException("The download is larger than expected and was cancelled.");
                    output.Write(buffer, 0, read);
                    progress?.Invoke((int)(done * 100 / maxBytes));
                }
            }
        }
    }
}
