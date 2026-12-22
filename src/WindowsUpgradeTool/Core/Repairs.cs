using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;

namespace WindowsUpgradeTool.Core
{
    /// <summary>A part of WMI the tool reads, and what puts it back: its service and its own definition files under System32\wbem.</summary>
    public sealed class WmiPart
    {
        public string Name { get; set; }
        public string Namespace { get; set; }
        public string Class { get; set; }
        /// <summary>Every device has at least one instance, so an empty answer is a fault too.</summary>
        public bool NeverEmpty { get; set; }
        public string Service { get; set; }
        public string[] Definitions { get; set; } = new string[0];
    }

    /// <summary>A part of WMI that didn't answer, with what Windows said.</summary>
    public sealed class WmiFault
    {
        public string Part { get; set; }
        public string Namespace { get; set; }
        public string Error { get; set; }

        internal const string Start = "WMI doesn't answer for ";

        public override string ToString() => $"{Start}{Part} ({Namespace}: {Error})";
    }

    public static class WmiParts
    {
        /// <summary>
        /// Only these files are registered again, each for the part that failed. Registering every file in wbem, or resetting
        /// the repository, would also drop what other products registered, such as ConfigMgr's root\ccm.
        /// </summary>
        public static readonly WmiPart[] All =
        {
            new WmiPart
            {
                Name = "storage", Namespace = @"root\Microsoft\Windows\Storage", Class = "MSFT_Disk", NeverEmpty = true, Service = "smphost",
                Definitions = new[] { "storagewmi.mof", "storagewmi_passthru.mof" },
            },
            // Microsoft's fix for 0x8004100E "Invalid namespace" (KB2756402).
            new WmiPart
            {
                Name = "BitLocker", Namespace = @"root\CIMV2\Security\MicrosoftVolumeEncryption", Class = "Win32_EncryptableVolume",
                Definitions = new[] { "win32_encryptablevolume.mof" },
            },
        };
    }

    public enum RepairOutcome { Open, Fixed, NotFixed, AfterRestart }

    [DataContract]
    public sealed class RepairAttempt
    {
        [DataMember(Order = 1)] public string What { get; set; }
        [DataMember(Order = 2)] public bool Worked { get; set; }
        [DataMember(Order = 3)] public string Detail { get; set; }
    }

    /// <summary>One problem the repair found: its cause, everything tried against it, and how it ended.</summary>
    [DataContract]
    public sealed class RepairRecord
    {
        [DataMember(Order = 1)] public string Cause { get; set; }
        [DataMember(Order = 2)] public List<RepairAttempt> Attempts { get; set; } = new List<RepairAttempt>();
        [DataMember(Order = 3)] public RepairOutcome Outcome { get; set; }
        /// <summary>The log has it as it stands.</summary>
        internal bool Reported { get; set; }

        private const string Restart = "restart the device";

        /// <summary>A restart was tried against it already: another one wouldn't help, and the run goes on by itself after each.</summary>
        public bool Restarted => Attempts.Any(a => a.What == Restart);

        internal void AfterRestart()
        {
            Tried(Restart, true);
            End(true);
        }

        /// <returns><paramref name="worked"/>, so a step can be recorded where it's decided on.</returns>
        public bool Tried(string what, bool worked, string detail = null)
        {
            Attempts.Add(new RepairAttempt { What = what, Worked = worked, Detail = detail });
            Reported = false;
            return worked;
        }

        public void End(bool isFixed) => Outcome = isFixed ? RepairOutcome.Fixed : RepairOutcome.NotFixed;

        public List<string> Lines()
        {
            var lines = new List<string>
            {
                (Outcome == RepairOutcome.Fixed ? "Repaired: " : Outcome == RepairOutcome.AfterRestart ? "Finishes after a restart: " : "Not repaired: ") + Cause,
            };
            lines.AddRange(Attempts.Select(a => $"  {(a.Worked ? "Worked" : "Failed")}: {a.What}{(string.IsNullOrEmpty(a.Detail) ? "" : " (" + a.Detail + ")")}"));
            if (Attempts.Count == 0) lines.Add("  Nothing was tried.");
            return lines;
        }
    }

    /// <summary>What a run found and repaired. It's kept over the restart a repair needs, so the run after it reports all of it.</summary>
    public sealed class RepairLog
    {
        private const string Mount = "Windows can't mount the ISO: ";
        private readonly HashSet<RepairRecord> _now = new HashSet<RepairRecord>();

        /// <param name="earlier">What the run before the restart did. What was to finish with the restart has; a problem found again is taken up again.</param>
        public RepairLog(IEnumerable<RepairRecord> earlier = null)
        {
            Records = (earlier ?? Enumerable.Empty<RepairRecord>()).ToList();
            foreach (var record in Records.Where(r => r.Outcome == RepairOutcome.AfterRestart)) record.AfterRestart();
        }

        public List<RepairRecord> Records { get; }

        /// <summary>All the long steps ran in this run (disk, cleanup, component store, system files).</summary>
        public bool Ran { get; set; }

        /// <summary>The record of this cause; one already there is taken up again.</summary>
        public RepairRecord Found(string cause)
        {
            var record = Find(cause);
            if (record == null) Records.Add(record = new RepairRecord { Cause = cause });
            record.Outcome = RepairOutcome.Open;
            _now.Add(record);
            return record;
        }

        /// <summary>The ISO that can't be mounted, one record whatever Windows says each time.</summary>
        public RepairRecord MountFailed(string error) => Found(Records.FirstOrDefault(r => r.Cause.StartsWith(Mount, StringComparison.Ordinal))?.Cause ?? Mount + error);

        /// <summary>This run already tried, and failed: not again before something else changed.</summary>
        public bool FailedNow(string cause) => _now.Any(r => r.Cause == cause && r.Outcome == RepairOutcome.NotFixed);

        /// <summary>What the run before the restart couldn't repair and is gone now.</summary>
        public void GoneAfterRestart(ICollection<WmiFault> faults, bool mounted)
        {
            foreach (var record in Records.Where(r => r.Outcome == RepairOutcome.NotFixed && !_now.Contains(r)))
                if (record.Cause.StartsWith(Mount, StringComparison.Ordinal) ? mounted
                    : record.Cause.StartsWith(WmiFault.Start, StringComparison.Ordinal) && faults != null && faults.All(f => f.ToString() != record.Cause)) record.AfterRestart();
        }

        /// <summary>Something was put back in this run, but WMI still doesn't answer: it may once Windows has started afresh.</summary>
        public bool WmiMayNeedRestart => _now.Any(r => r.Outcome == RepairOutcome.NotFixed && !r.Restarted
            && r.Cause.StartsWith(WmiFault.Start, StringComparison.Ordinal) && r.Attempts.Any(a => a.Worked));

        /// <summary>What ended since the last time, for the log.</summary>
        public List<RepairRecord> News()
        {
            var news = Records.Where(r => r.Outcome != RepairOutcome.Open && !r.Reported).ToList();
            foreach (var record in news) record.Reported = true;
            return news;
        }

        private RepairRecord Find(string cause) => Records.FirstOrDefault(r => r.Cause == cause);
    }

    public static class RepairRules
    {
        /// <summary>
        /// The long repair is worth an hour only when the device, not the file, keeps the ISO from mounting: its SHA-256
        /// matches, or WMI is at fault. Not while anything else stops the upgrade anyway, and once a day at most.
        /// </summary>
        public static bool RepairForMedia(PreflightReport report, MediaFacts media, DeviceFacts device, RepairMarker marker, DateTime nowUtc) =>
            media.MountFailed && (media.HashMatches == true || device.WmiFaults?.Count > 0) && OnlyStops(report, "mount", "prokey")
            && !Health.Recent(marker?.MediaRepairUtc, nowUtc);

        /// <summary>A restart Windows asks for is all that's in the way.</summary>
        public static bool OnlyNeedsRestart(PreflightReport report) => report.HasStops && OnlyStops(report, "reboot");

        private static bool OnlyStops(PreflightReport report, params string[] ids) =>
            report.Checks.Where(c => c.Severity == Severity.Stop).All(c => ids.Contains(c.Id));
    }

    /// <summary>
    /// resume.json in the work folder: the run a restart interrupted, so it goes on after it. No product key or password is
    /// kept: a Home device's Pro key is typed again.
    /// </summary>
    [DataContract]
    public sealed class ResumePlan
    {
        /// <summary>Someone who signs in days later doesn't expect an upgrade to start.</summary>
        public static readonly TimeSpan MaxAge = TimeSpan.FromDays(3);
        /// <summary>A cause that comes back after every restart mustn't restart the device forever.</summary>
        public const int MaxRestarts = 3;

        [DataMember(Order = 1)] public string Command { get; set; }
        [DataMember(Order = 2)] public string SavedUtc { get; set; }
        [DataMember(Order = 3)] public string BootUtc { get; set; }
        [DataMember(Order = 4)] public string Reason { get; set; }
        /// <summary>Nobody is at the device: it goes on at startup as SYSTEM, not when an administrator signs in.</summary>
        [DataMember(Order = 5)] public bool Unattended { get; set; }
        [DataMember(Order = 6)] public string Iso { get; set; }
        [DataMember(Order = 7)] public string Target { get; set; }
        [DataMember(Order = 8)] public string TempDrive { get; set; }
        [DataMember(Order = 9)] public string ReflectDrivers { get; set; }
        [DataMember(Order = 10)] public bool IgnoreWarnings { get; set; }
        [DataMember(Order = 11)] public bool IgnoreFailedChecks { get; set; }
        [DataMember(Order = 12)] public bool SkipChecks { get; set; }
        [DataMember(Order = 13)] public bool SkipRepair { get; set; }
        [DataMember(Order = 14)] public bool Yes { get; set; }
        [DataMember(Order = 15)] public bool Silent { get; set; }
        [DataMember(Order = 16)] public bool NoRestart { get; set; }
        [DataMember(Order = 17)] public string ResultShare { get; set; }
        /// <summary>The upgrade was confirmed before the restart: it isn't asked again.</summary>
        [DataMember(Order = 18)] public bool Confirmed { get; set; }
        [DataMember(Order = 19)] public bool HoldRestart { get; set; }
        /// <summary>The ISO's policy for restarts nobody confirms.</summary>
        [DataMember(Order = 20)] public string UnattendedRestart { get; set; }
        [DataMember(Order = 21)] public string StartedFrom { get; set; }
        [DataMember(Order = 22)] public string StickVolume { get; set; }
        [DataMember(Order = 23)] public string StickFolder { get; set; }
        /// <summary>An unattended run went on from here; the file stays until it ends, so the computer that started it keeps waiting.</summary>
        [DataMember(Order = 24)] public string ContinuedUtc { get; set; }
        [DataMember(Order = 25)] public bool PassLock { get; set; }
        /// <summary>How many restarts this run has needed, with this one.</summary>
        [DataMember(Order = 26)] public int Restarts { get; set; } = 1;
        [DataMember(Order = 27)] public bool NoResultShare { get; set; }
        [DataMember(Order = 28)] public bool OnlineUpdates { get; set; }
        [DataMember(Order = 29)] public string UpdateMonth { get; set; }
        [DataMember(Order = 30)] public bool NoDotNet { get; set; }

        public static ResumePlan From(Options o, string reason, bool unattended, DateTime nowUtc, DateTime bootUtc) => new ResumePlan
        {
            Command = o.Command.ToString(), SavedUtc = FinishPlanner.FormatUtc(nowUtc), BootUtc = FinishPlanner.FormatUtc(bootUtc), Reason = reason,
            Unattended = unattended, Iso = o.Iso, Target = o.Target?.ToString(), TempDrive = o.TempDrive, ReflectDrivers = o.ReflectDrivers,
            IgnoreWarnings = o.IgnoreWarnings, IgnoreFailedChecks = o.IgnoreFailedChecks, SkipChecks = o.SkipChecks, SkipRepair = o.SkipRepair,
            Yes = o.Yes, Silent = o.Silent, NoRestart = o.NoRestart, NoResultShare = o.NoResultShare, Confirmed = o.Confirmed, HoldRestart = o.HoldRestart, PassLock = o.PassLock,
            OnlineUpdates = o.OnlineUpdates, UpdateMonth = o.UpdateMonth, NoDotNet = o.NoDotNet,
        };

        public Options ToOptions() => new Options
        {
            Command = (Command)Enum.Parse(typeof(Command), Command), Resumed = true, Iso = Iso, Target = Target == null ? (Target?)null : Targets.FromStored(Target),
            TempDrive = TempDrive, ReflectDrivers = ReflectDrivers, IgnoreWarnings = IgnoreWarnings, IgnoreFailedChecks = IgnoreFailedChecks,
            SkipChecks = SkipChecks, SkipRepair = SkipRepair, Yes = Yes, Silent = Silent, NoRestart = NoRestart, ResultShare = ResultShare, NoResultShare = NoResultShare,
            Confirmed = Confirmed, HoldRestart = HoldRestart, PassLock = PassLock,
            OnlineUpdates = OnlineUpdates, UpdateMonth = UpdateMonth, NoDotNet = NoDotNet,
        };

        /// <summary>The restart it waits for hasn't happened yet.</summary>
        public bool SameBoot(DateTime bootUtc) => FinishPlanner.ParseUtc(BootUtc) is DateTime saved && Math.Abs((saved - bootUtc).TotalMinutes) < 2;

        public bool Expired(DateTime nowUtc) => !(FinishPlanner.ParseUtc(SavedUtc) is DateTime saved) || nowUtc - saved > MaxAge;

        /// <summary>For the computer that started it: still waiting for its restart, or going on since. One cut off by a power loss ends with the day.</summary>
        public bool Underway(DateTime nowUtc) =>
            FinishPlanner.ParseUtc(ContinuedUtc) is DateTime continued ? nowUtc - continued < TimeSpan.FromDays(1) : !Expired(nowUtc);
    }
}
