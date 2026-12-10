using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace WindowsUpgradeTool.Core
{
    public static class PackageRoles
    {
        public const string Enablement = "Enablement";
        public const string BaseLcu = "BaseLcu";
        public const string EsuPrep = "EsuPrep";
        public const string LatestLcu = "LatestLcu";
        public const string DotNet = "DotNet";
        /// <summary>Windows 10's newest .NET Framework update, an ESU update: never in the image; devices install it after ESU activation.</summary>
        public const string LatestDotNet = "LatestDotNet";
        /// <summary>Setup Dynamic Update: newer Setup files and compatibility data, expanded into the media's \sources.</summary>
        public const string SetupDu = "SetupDu";
        /// <summary>Safe OS Dynamic Update: applied to WinRE, which Setup runs the SafeOS phase from.</summary>
        public const string SafeOsDu = "SafeOsDu";
        /// <summary>A checkpoint update the LatestLcu needs; never installed by itself, it shares the LCU's folder.</summary>
        public const string Checkpoint = "Checkpoint";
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
        /// <summary>"Win10" or "Win11"; manifests from before 2.1.0 have none and are Windows 10.</summary>
        [DataMember(Order = 16)] public string Target { get; set; }
        /// <summary>
        /// Windows 10: the ESU updates WindowsUpgradeTool\packages.json carries, which devices install once ESU is activated.
        /// Manifests before 3.21.0 have none; the window reads them from the ISO once and records them here.
        /// </summary>
        [DataMember(Order = 17)] public List<PackageEntry> EsuUpdates { get; set; }

        /// <summary>boot.wim got the cumulative update, in the build or by update-boot: its "WinPE:KB…" entry.</summary>
        public bool BootImageUpdated() => UpdatesApplied?.Any(u => u.StartsWith("WinPE:", StringComparison.Ordinal)) == true;

        public string Summary() => $"{Targets.Build(Targets.FromStored(Target))}.{ImageUbr}, built {CreatedUtc}, {UpdatesApplied?.Count ?? 0} updates";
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

        /// <summary>
        /// /Yes from someone at a desktop restarts as asked; a deployment (SYSTEM, or no desktop) follows the ISO's policy,
        /// so it never restarts a user's session without warning.
        /// </summary>
        public static bool OperatorRun(bool isSystem, bool desktop) => !isSystem && desktop;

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
        /// <summary>For an LCU, the UBR it brings Windows 10 22H2 to (19045.&lt;Ubr&gt;); 0 when unknown, then only DISM can tell.</summary>
        [DataMember(Order = 5)] public int Ubr { get; set; }

        /// <summary>
        /// The title, and for a .NET update which of its files: one KB ships a file for .NET 3.5 and 4.8 and one for 4.8.1,
        /// with the same title, and only the one for the installed version applies.
        /// </summary>
        public string Describe() => DismProgress.NetVersion(File) is string net ? $"{Title}, the .NET {net} file" : Title;

        /// <summary>
        /// The title without the Windows version and architecture every update here shares: "2026-11 Cumulative Update
        /// (KB5136493)", "2026-10 Cumulative Update for .NET Framework 3.5, 4.8 and 4.8.1 (KB5128925), .NET 4.8.1".
        /// </summary>
        public string ShortName()
        {
            var name = string.IsNullOrWhiteSpace(Title) ? "KB" + Kb
                : System.Text.RegularExpressions.Regex.Replace(Title, @"\s+for\s+(?:Windows\s+1\d|x64|x86|ARM64)[^()]*?(?=\s*\(|$)", "",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant).Trim();
            return DismProgress.NetVersion(File) is string net ? $"{name}, .NET {net}" : name;
        }
    }

    /// <summary>Whether a 22H2 installation (an image or a device) still needs an update, from its patch level.</summary>
    public static class PatchNeeds
    {
        public static bool BaseLcu(int ubr) => ubr < Thresholds.EsuReadyUbr;

        public static bool Lcu(PackageEntry lcu, int ubr) => lcu.Ubr == 0 || ubr < lcu.Ubr;

        /// <summary>A standalone package shows up in the image as Package_for_KB&lt;number&gt;~….</summary>
        public static bool HasKb(IEnumerable<string> packageIdentities, string kb) =>
            !string.IsNullOrEmpty(kb) && packageIdentities.Any(id => id.StartsWith("Package_for_KB" + kb + "~", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>WindowsUpgradeTool\packages.json inside the media, and updates.json in the patch-iso download folder.</summary>
    [DataContract]
    public sealed class PackageIndex
    {
        [DataMember(Order = 1)] public List<PackageEntry> Packages { get; set; } = new List<PackageEntry>();

        public PackageEntry Find(string role) => (Packages ?? new List<PackageEntry>()).FirstOrDefault(p => p.Role == role);

        public List<PackageEntry> FindAll(string role) => (Packages ?? new List<PackageEntry>()).Where(p => p.Role == role).ToList();

        /// <summary>
        /// The cumulative update the boot image gets: the one the Windows images got, Windows 10's KB5066791 (not the ESU
        /// update devices install later), Windows 11's newest (its checkpoints beside it).
        /// </summary>
        public PackageEntry BootImageUpdate() => Find(PackageRoles.BaseLcu) ?? Find(PackageRoles.LatestLcu);

        public const string ManifestSuffix = ".manifest.json";
        /// <summary>The scrambled ESU keys sit beside the ISO, never inside it: a copied ISO carries no keys.</summary>
        public const string EsuSuffix = ".esu.dat";
    }

    public static class Staging
    {
        /// <summary>
        /// Packages the post-upgrade stage copies to the device: only what it lacks at the level it starts from, which is the
        /// image's after an ISO upgrade and the device's own otherwise. What patch-iso applied to the image is skipped per
        /// package, so an update that failed offline is still installed on the device.
        /// </summary>
        /// <param name="kbInstalled">Whether the running Windows has a KB; not asked on the ISO lane, which replaces it.</param>
        public static List<PackageEntry> Select(PackageIndex media, Lane lane, ImageInfo image, MediaManifest manifest,
            int deviceUbr, bool esuRequested, Func<string, bool> kbInstalled) =>
            Select(media, lane, image, manifest, deviceUbr, esuRequested, kbInstalled, Target.Win10);

        /// <summary>
        /// Windows 11 has no base LCU or ESU preparation; an LCU's checkpoints travel with it. Windows 10's newest cumulative
        /// and .NET updates are ESU updates: staged only for a device getting ESU, which installs them once ESU is activated.
        /// </summary>
        public static List<PackageEntry> Select(PackageIndex media, Lane lane, ImageInfo image, MediaManifest manifest,
            int deviceUbr, bool esuRequested, Func<string, bool> kbInstalled, Target target)
        {
            bool iso = lane == Lane.Iso && image != null;
            int ubr = iso ? image.SpBuild : deviceUbr;
            var selected = new List<PackageEntry>();
            foreach (var role in new[] { PackageRoles.BaseLcu, PackageRoles.EsuPrep, PackageRoles.LatestLcu, PackageRoles.LatestDotNet })
            {
                if (target == Target.Win11 && role != PackageRoles.LatestLcu) continue;
                if (target == Target.Win10 && role != PackageRoles.BaseLcu && !esuRequested) continue;
                foreach (var entry in media.FindAll(role))
                {
                    if (iso && manifest?.UpdatesApplied != null && manifest.UpdatesApplied.Contains($"{image.EditionId}:KB{entry.Kb}")) continue;
                    if (role == PackageRoles.BaseLcu && !PatchNeeds.BaseLcu(ubr)) continue;
                    if (role == PackageRoles.LatestLcu && !PatchNeeds.Lcu(entry, ubr)) continue;
                    if (!iso && role != PackageRoles.BaseLcu && kbInstalled(entry.Kb)) continue;
                    selected.Add(entry);
                }
            }
            if (selected.Any(e => e.Role == PackageRoles.LatestLcu)) selected.AddRange(media.FindAll(PackageRoles.Checkpoint));
            return selected;
        }
    }

    /// <summary>%ProgramData%\WindowsUpgradeTool\state.json, the post-upgrade state machine.</summary>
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
        /// <summary>Started with /NoRestart: the deployment tool owns restarts, the task never restarts by itself.</summary>
        [DataMember(Order = 16)] public bool NoRestart { get; set; }
        /// <summary>When signed-in users were last told a restart is needed.</summary>
        [DataMember(Order = 17)] public string LastNoticeUtc { get; set; }
        /// <summary>Set by setupcomplete.cmd: Setup has finished the ISO upgrade, so the post-upgrade steps may start.</summary>
        [DataMember(Order = 18)] public bool SetupCompleted { get; set; }
        [DataMember(Order = 19)] public List<TimelineEntry> Timeline { get; set; } = new List<TimelineEntry>();
        /// <summary>"Win10" or "Win11"; state.json from before 2.1.0 has none and is Windows 10.</summary>
        [DataMember(Order = 20)] public string Target { get; set; }
        /// <summary>The build the upgrade lands on (the chosen image's); 0 means the target's build.</summary>
        [DataMember(Order = 21)] public int TargetBuild { get; set; }
        /// <summary>The /TempDrive letter Setup used, where its $WINDOWS.~BT and logs are; null for C:.</summary>
        [DataMember(Order = 22)] public string TempDrive { get; set; }
        /// <summary>The stick the upgrade was started from: its volume serial number and the Results folder on it, without the
        /// drive letter, which may change over the restarts. Null when it wasn't started from a stick.</summary>
        [DataMember(Order = 23)] public string StickVolume { get; set; }
        [DataMember(Order = 24)] public string StickFolder { get; set; }
        /// <summary>How the upgrade was started (<see cref="Core.StartedFrom"/>), for the results it writes after its restarts.</summary>
        [DataMember(Order = 25)] public string StartedFrom { get; set; }
        /// <summary>A remote upgrade: the firewall rules that let its launcher in, by name, as they were before Setup.</summary>
        [DataMember(Order = 26)] public Dictionary<string, string> FileSharingRules { get; set; }
        /// <summary>Windows is upgraded and only this is missing, tried again every hour (<see cref="FinishWaits"/>); null while anything else is left.</summary>
        [DataMember(Order = 27)] public string Waiting { get; set; }
        /// <summary>Microsoft's safeguard holds the upgrade went ahead with, for its results: they may be why it fails.</summary>
        [DataMember(Order = 28)] public List<string> Blocks { get; set; }

        /// <summary>Where the upgrade is, for Results on the computer that started it.</summary>
        public string Doing => Waiting ?? (SetupCompleted ? "Installing updates and activating" : "Setup is ready; restarts to continue the upgrade");

        public void Note(string kind, string text) => (Timeline ??= new List<TimelineEntry>()).Add(TimelineEntry.Now(kind, text));

        public bool IsDone(string step) => Done != null && Done.Contains(step);

        public void MarkDone(string step)
        {
            if (Done == null) Done = new List<string>();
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
        [DataMember(Order = 14)] public List<TimelineEntry> Timeline { get; set; } = new List<TimelineEntry>();
        /// <summary>"Win10" or "Win11"; results from before 2.1.0 have none and are Windows 10.</summary>
        [DataMember(Order = 15)] public string Target { get; set; }
        /// <summary>How the run was started (<see cref="Core.StartedFrom"/>); none before 3.40.0.</summary>
        [DataMember(Order = 16)] public string StartedFrom { get; set; }
        /// <summary>What Windows Setup says blocks the upgrade (its compatibility report: apps, drivers, hardware), and Microsoft's safeguard holds.</summary>
        [DataMember(Order = 17)] public List<string> Blocks { get; set; }
    }

    /// <summary>One line of "What happened": kept in state.json across restarts and copied into result.json.</summary>
    [DataContract]
    public sealed class TimelineEntry
    {
        public const string Done = "Done";
        public const string Failed = "Failed";
        public const string RolledBack = "RolledBack";
        public const string Info = "Info";

        [DataMember(Order = 1)] public string Utc { get; set; }
        [DataMember(Order = 2)] public string Kind { get; set; }
        [DataMember(Order = 3)] public string Text { get; set; }

        public static TimelineEntry Now(string kind, string text) => new TimelineEntry { Utc = Json.UtcNow(), Kind = kind, Text = text };
    }

    /// <summary>
    /// upgrade.lock in the work folder: written when an upgrade fails, rolls back or is undone, so a deployment that runs the
    /// tool again doesn't fail the same way. Only an operator removes it (the window, or 'unlock').
    /// </summary>
    [DataContract]
    public sealed class UpgradeLock
    {
        [DataMember(Order = 1)] public string LockedUtc { get; set; }
        [DataMember(Order = 2)] public string Outcome { get; set; }
        [DataMember(Order = 3)] public string Detail { get; set; }

        public static bool Locks(string outcome) => outcome == "Failed" || outcome == "RolledBack" || outcome == "WentBack";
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

        /// <summary>Written beside and swapped in: a power loss or a second writer never leaves half a file.</summary>
        public static void WriteFileAtomic<T>(string path, T value)
        {
            var temp = path + ".tmp";
            File.WriteAllText(temp, Serialize(value), new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }

        public static string UtcNow() => FinishPlanner.FormatUtc(DateTime.UtcNow);
    }
}
