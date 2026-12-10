using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace WindowsUpgradeTool.Core
{
    /// <summary>What a release is: signed as a whole with the release key, so its hash and version can be trusted.</summary>
    [DataContract]
    public sealed class UpdateManifest
    {
        [DataMember(Order = 1)] public string Product { get; set; }
        [DataMember(Order = 2)] public string Version { get; set; }
        [DataMember(Order = 3)] public string Sha256 { get; set; }
        [DataMember(Order = 4)] public long Size { get; set; }
        /// <summary>The commit it was built from.</summary>
        [DataMember(Order = 5)] public string Commit { get; set; }
        [DataMember(Order = 6)] public string PublishedUtc { get; set; }
        [DataMember(Order = 7)] public string Notes { get; set; }
        /// <summary>Who signed the exe for Windows (the certificate's CN); null for a release without an Authenticode signature.</summary>
        [DataMember(Order = 8)] public string Signer { get; set; }
        /// <summary>CHANGELOG.md with the latest versions, for the changes since whichever version is installed; none before 3.41.0.</summary>
        [DataMember(Order = 9)] public string Changes { get; set; }
    }

    /// <summary>update.json as published: the manifest's exact bytes and their signature in one file, so they can't come from two releases.</summary>
    [DataContract]
    public sealed class SignedManifest
    {
        [DataMember(Order = 1, Name = "payload")] public string Payload { get; set; }
        [DataMember(Order = 2, Name = "signature")] public string Signature { get; set; }
    }

    public sealed class UpdateException : Exception
    {
        public UpdateException(string message) : base(message) { }
    }

    /// <summary>
    /// Where releases are and whether one may be trusted. Being on GitHub isn't enough: the manifest must be signed with the
    /// release key (<see cref="ReleaseKey"/>), and only then do its version and SHA-256 decide about the download.
    /// </summary>
    public static class Updates
    {
        public const string Product = "WindowsUpgradeTool";
        public const string Repository = "https://github.com/MEM-Zone/MEM.Zone-WindowsUpgradeTool";
        /// <summary>GitHub sends this to the newest published release's file; no API, so no rate limit for many devices behind one address.</summary>
        public const string ManifestUrl = Repository + "/releases/latest/download/update.json";
        public const int MaxManifestBytes = 64 * 1024;
        public const long MaxExeBytes = 64L * 1024 * 1024;

        /// <summary>From the version, not from the manifest: a manifest can't point the download elsewhere.</summary>
        public static string ExeUrl(string version) => $"{Repository}/releases/download/v{version}/WindowsUpgradeTool.exe";

        /// <summary>Every change between the two versions, to read before updating.</summary>
        public static string ReviewUrl(string from, string to) => $"{Repository}/compare/v{from}...v{to}";

        /// <summary>The manifest inside a downloaded update.json, once its signature and every field hold. Throws otherwise.</summary>
        /// <param name="moduli">The release keys' RSA moduli, base64; any one may have signed it.</param>
        public static UpdateManifest Open(string json, IEnumerable<string> moduli)
        {
            byte[] payload, signature;
            try
            {
                var signed = Json.Deserialize<SignedManifest>(json);
                payload = Convert.FromBase64String(signed?.Payload ?? "");
                signature = Convert.FromBase64String(signed?.Signature ?? "");
            }
            catch (Exception ex) when (ex is SerializationException || ex is FormatException)
            {
                throw new UpdateException("The release's update.json can't be read.");
            }
            if (payload.Length == 0 || !moduli.Any(m => Signed(payload, signature, m)))
                throw new UpdateException("The release isn't signed with MEM.Zone's release key.");

            // Only now is it read: what isn't signed isn't parsed further.
            UpdateManifest manifest;
            try
            {
                manifest = Json.Deserialize<UpdateManifest>(Encoding.UTF8.GetString(payload));
            }
            catch (SerializationException)
            {
                throw new UpdateException("The release's manifest can't be read.");
            }
            if (manifest?.Product != Product) throw new UpdateException("The release's manifest is for another product.");
            if (Parse(manifest.Version) == null) throw new UpdateException("The release's manifest has no version.");
            if (manifest.Sha256 == null || !Regex.IsMatch(manifest.Sha256, "^[0-9a-f]{64}$")) throw new UpdateException("The release's manifest has no SHA-256.");
            if (manifest.Size <= 0 || manifest.Size > MaxExeBytes) throw new UpdateException("The release's manifest has an invalid size.");
            return manifest;
        }

        private static bool Signed(byte[] payload, byte[] signature, string modulus)
        {
            using (var rsa = RSA.Create())
            {
                rsa.ImportParameters(new RSAParameters { Modulus = Convert.FromBase64String(modulus), Exponent = new byte[] { 1, 0, 1 } });
                try
                {
                    return rsa.VerifyData(payload, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                }
                catch (CryptographicException)
                {
                    // A signature of the wrong length throws on some versions of .NET instead of not matching.
                    return false;
                }
            }
        }

        /// <summary>Strictly newer: an older release, even a genuine one, is never installed over a newer tool.</summary>
        public static bool Newer(string candidate, string current) => Parse(candidate) is Version a && Parse(current) is Version b && a > b;

        private static Version Parse(string version) =>
            version != null && Regex.IsMatch(version, @"^\d{1,5}\.\d{1,5}\.\d{1,5}$") ? new Version(version) : null;

        /// <summary>The CN of a certificate's subject ("CN=SignPath Foundation, O=…"); null without one.</summary>
        public static string CommonName(string subject)
        {
            var match = Regex.Match(subject ?? "", @"(?:^|,\s*)CN=(?:""([^""]+)""|([^,]+))");
            return match.Success ? (match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value).Trim() : null;
        }

        /// <summary>Why the exe's Windows signature isn't what it must be, or null. The running tool's signer counts too: signed never becomes unsigned.</summary>
        public static string SignerProblem(UpdateManifest manifest, bool valid, string signer, string runningSigner)
        {
            var expected = manifest.Signer ?? runningSigner;
            if (expected == null) return null;
            if (manifest.Signer == null) return $"This version is signed by {runningSigner}, the new one isn't signed.";
            if (!valid) return $"Its Windows signature isn't valid; it should be {expected}'s.";
            return string.Equals(signer, expected, StringComparison.Ordinal) ? null : $"It's signed by {signer ?? "an unknown publisher"}, not {expected}.";
        }
    }
}
