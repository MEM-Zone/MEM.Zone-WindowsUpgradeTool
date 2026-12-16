using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Xml.Linq;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Tests
{
    // Window wording for checks
    public static partial class Tests
    {
        private static readonly string[] CheckWordsBanned =
            { "WindowsUpgradeTool ", "prepare-win11", "patch-iso", "cleanup'", "MBR2GPT", "GVLK", "LCU", "SafeOS", "DISM", "KMS", "GiB", "SYSTEM", " lane" };

        /// <summary>Every variant of every check Preflight and Win11Rules emit.</summary>
        private static List<CheckResult> CheckWordsSamples()
        {
            var all = new List<CheckResult>();
            var today = new DateTime(2026, 11, 18);
            void Add(DeviceFacts d, MediaFacts m, PreflightOptions o = null)
            {
                o = o ?? new PreflightOptions();
                o.Today = today;
                all.AddRange(Preflight.Evaluate(d, m, o).Checks);
            }
            DeviceFacts Tweaked(Action<DeviceFacts> change, string edition = "Professional", int build = 19044, int ubr = 2006)
            {
                var d = Device(edition, build, ubr);
                change(d);
                return d;
            }
            MediaFacts TweakedMedia(Action<MediaFacts> change)
            {
                var m = Media();
                change(m);
                return m;
            }
            PreflightOptions Win11(string key = null) => new PreflightOptions { Target = Target.Win11, HomeProKey = key };

            Add(Device(), Media());
            Add(Tweaked(d => d.IsAdmin = false), Media());
            Add(Device(), Media(), new PreflightOptions { InProgress = "Started 2026-11-18T10:00:00Z (Iso lane)." });
            Add(Device(), Media(), new PreflightOptions { Lock = new UpgradeLock { LockedUtc = "2026-11-16T11:46:05Z", Outcome = "RolledBack", Detail = "Setup rolled back." } });
            Add(Tweaked(d => d.InstallationType = "Server"), Media());
            Add(Device(build: 22631), Media());
            Add(Win11Device(build: 22631), Win11Media(), Win11());
            Add(Device(build: 9600), Media());
            Add(Device(build: 19046), Media());
            Add(Win11Device(build: 18363), Win11Media(), Win11());
            Add(Win11Device(build: 19044, ubr: 1000), Win11Media(), Win11());

            // Editions and lanes, both targets.
            Add(Device("Education"), Media());
            Add(Device("Core"), Media(), new PreflightOptions { HomeProKey = HomeKey });
            Add(Device("Enterprise", 18363), Media());
            Add(Device("EnterpriseS", 19044, 5000), Media());
            Add(Device("Professional", 19044, 2006), Media(enablement: true));
            Add(Tweaked(d => d.PendingFileRename = true, build: 19045, ubr: 6575), TweakedMedia(m => m.EsuKeyOnMedia = false));
            Add(Win11Device("Core"), Win11Media(), Win11(HomeKey));
            Add(Win11Device("Professional"), Win11Media(), Win11());
            Add(Win11Device("Enterprise"), Win11Media(), Win11());
            Add(Win11Device("EnterpriseS", 19044, 6456), Win11Media(), Win11());

            // Media.
            Add(Device(), null);
            Add(Device(), new MediaFacts { LoadError = "The file isn't an ISO." });
            Add(Device(), new MediaFacts { LoadError = @"The ISO is mounted as \\.\CDROM1, but without a drive letter: Access is denied.", MountFailed = true });
            Add(Tweaked(d => d.WmiFaults = new List<WmiFault> { new WmiFault { Part = "storage", Namespace = "root", Error = "MSFT_Disk is empty" } }), Media());
            Add(Device(), TweakedMedia(m => m.ManifestSummary = "19045.6575, built 2026-11-18T10:00:00Z, 3 updates"));
            Add(Device(), TweakedMedia(m => m.HashMatches = false));
            Add(Device(), TweakedMedia(m => { m.HashMatches = null; m.IsFolder = true; }));
            Add(Device(), TweakedMedia(m => { m.HashMatches = null; m.ManifestSummary = null; }));
            Add(Device(), Win11Media());
            Add(Tweaked(d => d.Architecture = "x86", build: 19045, ubr: 6456), Media());
            Add(Device(), TweakedMedia(m => m.HasSetupExe = false));
            Add(Device(), TweakedMedia(m => m.Images.RemoveAll(i => i.EditionId == "Professional")));
            Add(Tweaked(d => d.Architecture = "x86"), Media());
            Add(Device(), TweakedMedia(m => m.Images.ForEach(i => i.Build = 19044)));
            Add(Tweaked(d => d.UiLanguage = "de-DE"), Media());
            Add(Device(), TweakedMedia(m => m.Images.ForEach(i => i.DefaultLanguage = null)));
            var older = Win11Media();
            older.Images.ForEach(i => i.Build = 22631);
            Add(Win11Device(), older, Win11());
            var held = Win11Device();
            held.SafeguardHolds = new Dictionary<int, List<string>> { [22631] = new List<string> { "41332279" } };
            Add(held, older, Win11());

            // ESU.
            Add(Device(), TweakedMedia(m => m.EsuKeyOnMedia = false));
            Add(Device(), TweakedMedia(m => { m.HasBaseLcuPackage = false; m.Images.ForEach(i => i.SpBuild = 5000); }));
            Add(Tweaked(d => d.EsuEndpointReachable = false), Media());
            Add(Device(), TweakedMedia(m => m.EsuYears = 1));

            // Keys and activation.
            Add(Device("Core"), Media(), new PreflightOptions { CheckOnly = true });
            Add(Device("Core"), Media());
            Add(Device("Core"), Media(), new PreflightOptions { HomeProKey = "ABC" });
            Add(Tweaked(d => { d.LicenseChannel = "Retail"; d.KmsReachable = false; }), Media());

            // Space, temporary files, restarts, power, security products.
            Add(Tweaked(d => d.SystemFreeBytes = Thresholds.GiB), Media());
            Add(Device(), Media(), new PreflightOptions { TempDrive = "E", TempDriveFreeBytes = 100L * Thresholds.GiB, TempDriveType = DriveType.Removable });
            Add(Device(), Media(), new PreflightOptions { TempDrive = "Z", TempDriveFreeBytes = 100L * Thresholds.GiB, TempDriveType = DriveType.Network });
            Add(Device(), Media(), new PreflightOptions { TempDrive = "D", TempDriveFreeBytes = Thresholds.GiB, TempDriveType = DriveType.Fixed });
            Add(Tweaked(d => d.RebootPendingCbs = true), Media());
            Add(Tweaked(d => { d.PendingFileRename = true; d.Uptime = TimeSpan.FromHours(2); }), Media());
            Add(Tweaked(d => { d.VolumeDirty = true; d.Uptime = TimeSpan.FromDays(40); }), Media());
            Add(Tweaked(d => d.PendingFileRename = true), Media());
            Add(Tweaked(d => { d.SetupRunning = true; d.HasBattery = true; d.OnAc = false; d.BitLockerOn = true; }), Media());
            Add(Tweaked(d => { d.ThirdPartyAntivirus = new List<string> { "Contoso AV" }; d.ThirdPartyEncryption = "Sophos SafeGuard"; }), Media());
            Add(Tweaked(d => d.ThirdPartyEncryption = "Sophos SafeGuard"), Media(), new PreflightOptions { ReflectDrivers = @"D:\Drivers" });

            // What can make Setup fail.
            Add(Tweaked(d =>
            {
                d.MissingPrivileges = new List<string> { "SeBackupPrivilege" };
                d.DisabledServices = new List<string> { "WIMMount" };
                d.UpgradeLeftovers = new List<string> { @"C:\$WINDOWS.~BT" };
                d.SystemPartitionFreeBytes = 5L * 1024 * 1024;
                d.SystemPartitionEfi = true;
                d.ExternalDrives = new List<string> { "F:" };
                d.DriverProblems = Enumerable.Range(1, 7).Select(i => "Device " + i).ToList();
                d.ProfileProblems = new List<string> { "S-1-5-21-1 has no profile folder" };
                d.DiskFailurePredicted = true;
            }), Media());
            Add(Tweaked(d => { d.SystemPartitionFreeBytes = 5L * 1024 * 1024; d.SystemPartitionEfi = false; }), Media());

            // Windows 11 hardware.
            Add(Tweaked(d => d.Win11 = null, build: 19045, ubr: 6456), Win11Media(), Win11());
            Add(Tweaked(d => d.Win11 = CapableHardware()), Media());
            foreach (var change in new Action<Win11Facts>[]
            {
                f => { },
                f => f.TpmFound = null,
                f => f.TpmFound = false,
                f => f.TpmMajorVersion = 0,
                f => f.TpmMajorVersion = 1,
                f => f.TpmEnabled = false,
                f => f.TpmReady = false,
                f => { f.Uefi = false; f.SystemDiskGpt = false; },
                f => f.SecureBootCapable = false,
                f => f.SecureBootOn = false,
                f => { f.SecureBootOn = null; f.SystemDiskGpt = null; f.Sse42 = null; },
                f => { f.Is64Bit = false; f.LogicalProcessors = 1; f.CpuModel = 60; f.Sse42 = false; },
                f => { f.InstalledRamBytes = 2 * Thresholds.GiB; f.SystemDriveBytes = 50 * Thresholds.GiB; },
                f => f.SystemDriveBytes = 64 * Thresholds.GiB - 1,
            })
                all.AddRange(Win11Rules.Checks(Tweak(change)));
            return all;
        }

        public static void CheckWordsCoverEveryIdInTheSource()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "src", "WindowsUpgradeTool", "Core", "Preflight.cs"))) dir = dir.Parent;
            Assert.True(dir != null, "the sources are found above " + AppContext.BaseDirectory);
            var core = Path.Combine(dir.FullName, "src", "WindowsUpgradeTool", "Core");
            var ids = new[] { "Preflight.cs", "Win11Rules.cs" }
                .SelectMany(f => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(Path.Combine(core, f)), "(?<![.\\w])[Aa]dd\\(\"([a-z0-9-]+)\",")
                    .Cast<System.Text.RegularExpressions.Match>().Select(m => m.Groups[1].Value))
                .Distinct().OrderBy(i => i, StringComparer.Ordinal).ToList();
            Assert.Equal(string.Join(",", CheckWords.Ids.OrderBy(i => i, StringComparer.Ordinal)), string.Join(",", ids), "ids with window wording");
        }

        public static void CheckWordsSamplesReachEveryId()
        {
            var seen = CheckWordsSamples().Select(c => c.Id).Distinct().ToList();
            var missing = CheckWords.Ids.Except(seen).ToList();
            Assert.True(missing.Count == 0, "ids without a sample: " + string.Join(", ", missing));
            var unknown = seen.Except(CheckWords.Ids).ToList();
            Assert.True(unknown.Count == 0, "ids CheckWords doesn't list: " + string.Join(", ", unknown));
        }

        public static void CheckWordsAreFreeOfCommandsAndJargon()
        {
            foreach (var check in CheckWordsSamples())
            {
                var words = CheckWords.For(check);
                var text = words.Title + "\n" + words.Detail;
                var at = $"{check.Id} '{check.Title}' -> '{words.Title}' / '{words.Detail}'";
                Assert.True(words.Id == check.Id && words.Severity == check.Severity, "id and severity kept, so the fix stays: " + at);
                Assert.True(!string.IsNullOrWhiteSpace(words.Title), "a title: " + at);
                Assert.True(!words.Title.EndsWith(".", StringComparison.Ordinal), "the title is a heading (the main card adds the full stop): " + at);
                Assert.True(!System.Text.RegularExpressions.Regex.IsMatch(text, @"(^|\s|\()/[A-Za-z]"), "no command-line switch: " + at);
                Assert.True(!System.Text.RegularExpressions.Regex.IsMatch(text, @"KB\d"), "no KB numbers: " + at);
                foreach (var banned in CheckWordsBanned)
                    Assert.True(text.IndexOf(banned, StringComparison.Ordinal) < 0, $"no '{banned.Trim()}': " + at);
                Assert.True(text.IndexOf("ESU", StringComparison.Ordinal) < 0 || text.IndexOf("Extended Security Updates", StringComparison.Ordinal) >= 0,
                    "ESU is spelled out: " + at);
            }
        }

        public static void CheckWordsPinTheExamples()
        {
            CheckResult Words(string id, DeviceFacts d, MediaFacts m, PreflightOptions o = null) => CheckWords.For(Evaluate(d, m, o).Checks.Single(c => c.Id == id));
            var low = Device();
            low.SystemFreeBytes = Thresholds.GiB;
            var disk = Words("disk", low, Media());
            Assert.Equal($"Use {CheckFixes.Label(CheckFix.FreeUpSpace)} to make room on C:. Setup's temporary files go on another drive inside this device automatically once one has 20 GB free.", disk.Detail, "disk");
            Assert.True(disk.Title.StartsWith("Not enough free space on C: (1.0 GB free", StringComparison.Ordinal), "sizes kept: " + disk.Title);
            Assert.Equal(CheckFix.FreeUpSpace, CheckFixes.For(disk), "the fix stays");

            var off = CheckWords.For(Win11Rules.Checks(Tweak(f => f.TpmEnabled = false)).Single(c => c.Id == "tpm"));
            Assert.Equal($"{CheckFixes.Label(CheckFix.EnableTpm)} switches it on; someone may need to confirm at the next start.", off.Detail, "TPM off");

            var encrypted = Device();
            encrypted.ThirdPartyEncryption = "Sophos SafeGuard";
            var encryption = Words("encryption", encrypted, Media());
            Assert.True(encryption.Detail.EndsWith($"{CheckFixes.Label(CheckFix.ChooseDrivers)} with the vendor's driver folder, or decrypt the disk first.", StringComparison.Ordinal),
                "encryption: " + encryption.Detail);
            Assert.Equal("Disk encrypted by Sophos SafeGuard", encryption.Title, "names kept");

            Assert.Equal("Home becomes Pro 22H2", Words("edition", Device("Core"), Media(), new PreflightOptions { HomeProKey = HomeKey }).Title, "Home");
            Assert.Equal("Pro stays Pro, moves to 22H2", Words("edition", Device(), Media()).Title, "Pro");
            Assert.Equal("Pro stays Pro, moves to Windows 11 26H2", Words("edition", Win11Device(), Win11Media(), ToWin11).Title, "Pro to Windows 11");
            Assert.Equal("Pro stays Pro, moves to 26H2", CheckWords.For(new CheckResult("edition", Severity.Info, "Professional → Professional 26H2", "")).Title, "a record from 3.41");
            Assert.Equal("Quick upgrade, one restart", Words("lane", Device("Professional", 19044, 2006), Media(enablement: true)).Title, "fast lane");

            var offline = Device();
            offline.KmsReachable = false;
            var kms = Words("kms", offline, Media());
            Assert.Equal("Can't reach the activation server", kms.Title, "activation server");
            Assert.Equal("Windows activates once on the company network or VPN.", kms.Detail, "activation server detail");

            var running = Words("inprogress", Device(), Media(), new PreflightOptions { InProgress = "Started 2026-11-18T10:00:00Z (Iso lane): Setup failed." });
            // In this computer's time, which differs between machines: the date in words, not the stored UTC.
            Assert.True(System.Text.RegularExpressions.Regex.IsMatch(running.Detail, @"^Started 1[89] November 2026, \d\d:\d\d: Setup failed\. Let it finish"), "when it started, readable: " + running.Detail);
        }

        public static void CheckWordsKeepTextTheyDontKnow()
        {
            var future = new CheckResult("future", Severity.Warn, "Something new", "Run /Fix later.");
            Assert.True(ReferenceEquals(future, CheckWords.For(future)), "an unknown id keeps its words");
            var older = new CheckResult("disk", Severity.Stop, "Low disk", "Older wording.");
            Assert.Equal("Low disk", CheckWords.For(older).Title, "older wording kept");
            var renamed = new CheckResult("uefi", Severity.Stop, "Boot mode is legacy", "Older wording.");
            Assert.True(ReferenceEquals(renamed, CheckWords.For(renamed)), "a known id with another title keeps its words");
            Assert.Equal(null, CheckWords.For(new CheckResult("os", Severity.Stop, null, null)).Title, "no title, no crash");
            Assert.Equal("Not running as administrator", CheckWords.For(new CheckResult("admin", Severity.Stop, "Not elevated", "")).Title, "admin");

            var stored = CheckWords.For(new ReadinessCheck { Id = "kms", Severity = "Warn", Title = "No KMS host reachable", Detail = "No answer." });
            Assert.True(stored.Severity == Severity.Warn && stored.Title == "Can't reach the activation server", "from readiness.json: " + stored.Title);
            Assert.Equal("", CheckWords.For(new ReadinessCheck()).Detail, "an empty record");
        }
    }
}
