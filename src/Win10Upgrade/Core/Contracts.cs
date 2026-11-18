using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace Win10Upgrade.Core
{
    public static class PackageRoles
    {
        public const string Enablement = "Enablement";
        public const string BaseLcu = "BaseLcu";
        public const string EsuPrep = "EsuPrep";
        public const string LatestLcu = "LatestLcu";
        public const string DotNet = "DotNet";
    }

    /// <summary>&lt;iso&gt;.manifest.json, written by patch-iso next to the ISO.</summary>
    [DataContract]
    public sealed class MediaManifest
    {
        [DataMember(Order = 1)] public int FormatVersion { get; set; } = 1;
        [DataMember(Order = 2)] public string IsoFile { get; set; }
        [DataMember(Order = 3)] public string Sha256 { get; set; }
        [DataMember(Order = 4)] public string CreatedUtc { get; set; }
        [DataMember(Order = 5)] public string Architecture { get; set; }
        [DataMember(Order = 6)] public string Language { get; set; }
        [DataMember(Order = 7)] public int ImageUbr { get; set; }
        [DataMember(Order = 8)] public List<string> Images { get; set; } = new List<string>();
        [DataMember(Order = 9)] public List<string> UpdatesApplied { get; set; } = new List<string>();
        [DataMember(Order = 10)] public List<string> Warnings { get; set; } = new List<string>();
        [DataMember(Order = 11)] public bool EsuKeyIncluded { get; set; }
        /// <summary>Last ESU year with a key in the ISO; the keys run from Year 1.</summary>
        [DataMember(Order = 12)] public int EsuYear { get; set; }
        [DataMember(Order = 13)] public bool EnablementPackageIncluded { get; set; }
        [DataMember(Order = 14)] public string ResultShare { get; set; }
        /// <summary>RestartPolicy for the post-upgrade stage on the devices; null means WhenSignedOut.</summary>
        [DataMember(Order = 15)] public string UnattendedRestart { get; set; }

        public string Summary() => $"19045.{ImageUbr}, built {CreatedUtc}, {UpdatesApplied.Count} updates";
    }

    /// <summary>When the post-upgrade task may restart a device by itself to continue installing updates.</summary>
    public static class RestartPolicy
    {
        public const string WhenSignedOut = "WhenSignedOut";
        public const string AnyTime = "AnyTime";
        public const string Never = "Never";

        /// <summary>The policy's name, case-insensitive, or null when it isn't one.</summary>
        public static string Parse(string value) =>
            new[] { WhenSignedOut, AnyTime, Never }.FirstOrDefault(p => string.Equals(p, value?.Trim(), StringComparison.OrdinalIgnoreCase));

        public static bool AllowsNow(string policy, bool someoneSignedIn)
        {
            switch (policy ?? WhenSignedOut)
            {
                case AnyTime: return true;
                case Never: return false;
                default: return !someoneSignedIn;
            }
        }
    }

    [DataContract]
    public sealed class PackageEntry
    {
        [DataMember(Order = 1)] public string Role { get; set; }
        [DataMember(Order = 2)] public string Kb { get; set; }
        [DataMember(Order = 3)] public string File { get; set; }
        [DataMember(Order = 4)] public string Title { get; set; }
    }

    /// <summary>Win10Upgrade\packages.json inside the media, and updates.json in the patch-iso download folder.</summary>
    [DataContract]
    public sealed class PackageIndex
    {
        [DataMember(Order = 1)] public List<PackageEntry> Packages { get; set; } = new List<PackageEntry>();

        public PackageEntry Find(string role) => Packages.FirstOrDefault(p => p.Role == role);

        public List<PackageEntry> FindAll(string role) => Packages.Where(p => p.Role == role).ToList();

        public const string ManifestSuffix = ".manifest.json";
    }

    public static class Staging
    {
        /// <summary>
        /// Packages the post-upgrade stage copies to the device. On the ISO lane, what patch-iso already applied to the chosen
        /// image is skipped per package, so an update that failed offline is still installed on the device.
        /// </summary>
        public static List<PackageEntry> Select(PackageIndex media, Lane lane, ImageInfo image, MediaManifest manifest)
        {
            var selected = new List<PackageEntry>();
            foreach (var role in new[] { PackageRoles.BaseLcu, PackageRoles.EsuPrep, PackageRoles.LatestLcu })
            {
                foreach (var entry in media.FindAll(role))
                {
                    if (lane == Lane.Iso && image != null)
                    {
                        if (role == PackageRoles.BaseLcu && image.SpBuild >= Thresholds.EsuReadyUbr) continue;
                        if (manifest != null && manifest.UpdatesApplied.Contains($"{image.EditionId}:KB{entry.Kb}")) continue;
                    }
                    selected.Add(entry);
                }
            }
            return selected;
        }
    }

    /// <summary>%ProgramData%\Win10Upgrade\state.json, the post-upgrade state machine.</summary>
    [DataContract]
    public sealed class FinishState
    {
        [DataMember(Order = 1)] public string Lane { get; set; }
        [DataMember(Order = 2)] public string ComputerName { get; set; }
        [DataMember(Order = 3)] public string StartedUtc { get; set; }
        [DataMember(Order = 4)] public int SourceBuild { get; set; }
        [DataMember(Order = 5)] public int SourceUbr { get; set; }
        [DataMember(Order = 6)] public string SourceEdition { get; set; }
        [DataMember(Order = 7)] public string TargetEdition { get; set; }
        [DataMember(Order = 8)] public bool EsuRequested { get; set; }
        [DataMember(Order = 9)] public int Attempts { get; set; }
        [DataMember(Order = 10)] public List<string> Done { get; set; } = new List<string>();
        [DataMember(Order = 11)] public string LastError { get; set; }
        [DataMember(Order = 12)] public bool Terminal { get; set; }
        [DataMember(Order = 13)] public string ResultShare { get; set; }
        [DataMember(Order = 14)] public string RestartRequestedUtc { get; set; }
        [DataMember(Order = 15)] public string UnattendedRestart { get; set; }

        public bool IsDone(string step) => Done.Contains(step);

        public void MarkDone(string step)
        {
            if (!Done.Contains(step)) Done.Add(step);
        }
    }

    [DataContract]
    public sealed class UpgradeResult
    {
        [DataMember(Order = 1)] public string ComputerName { get; set; }
        [DataMember(Order = 2)] public string Outcome { get; set; }
        [DataMember(Order = 3)] public string Detail { get; set; }
        [DataMember(Order = 4)] public string Lane { get; set; }
        [DataMember(Order = 5)] public string SourceEdition { get; set; }
        [DataMember(Order = 6)] public string SourceBuild { get; set; }
        [DataMember(Order = 7)] public string TargetEdition { get; set; }
        [DataMember(Order = 8)] public string FinalBuild { get; set; }
        [DataMember(Order = 9)] public bool WindowsActivated { get; set; }
        [DataMember(Order = 10)] public bool EsuActivated { get; set; }
        [DataMember(Order = 11)] public string SetupExitCode { get; set; }
        [DataMember(Order = 12)] public string StartedUtc { get; set; }
        [DataMember(Order = 13)] public string FinishedUtc { get; set; }
    }

    public static class Json
    {
        public static string Serialize<T>(T value)
        {
            using (var ms = new MemoryStream())
            {
                using (var writer = JsonReaderWriterFactory.CreateJsonWriter(ms, Encoding.UTF8, false, true))
                {
                    new DataContractJsonSerializer(typeof(T)).WriteObject(writer, value);
                }
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        public static T Deserialize<T>(string json)
        {
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json)))
            {
                return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(ms);
            }
        }

        public static T ReadFile<T>(string path) => Deserialize<T>(File.ReadAllText(path, Encoding.UTF8));

        public static void WriteFile<T>(string path, T value) => File.WriteAllText(path, Serialize(value), new UTF8Encoding(false));

        public static string UtcNow() => FinishPlanner.FormatUtc(DateTime.UtcNow);
    }
}
