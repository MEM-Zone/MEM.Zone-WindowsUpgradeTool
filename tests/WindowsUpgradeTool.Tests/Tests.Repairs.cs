using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Tests
{
    // Repairs a check starts by itself, their account in the log, and going on after a restart.
    public static partial class Tests
    {
        private static readonly DateTime RepairNow = new DateTime(2026, 12, 16, 9, 0, 0, DateTimeKind.Utc);

        private static WmiFault BitLockerFault() => new WmiFault { Part = "BitLocker", Namespace = @"root\CIMV2\Security\MicrosoftVolumeEncryption", Error = "Invalid namespace" };

        private static MediaFacts Unmounted(bool? hashMatches) => new MediaFacts { LoadError = "No drive letter.", MountFailed = true, HashMatches = hashMatches };

        public static void AnIsoThatDoesNotMountIsTheDevicesFaultOnlyWithEvidence()
        {
            bool Repairs(DeviceFacts d, MediaFacts m, RepairMarker marker = null) => RepairRules.RepairForMedia(Evaluate(d, m), m, d, marker, RepairNow);
            var healthy = Device("Enterprise", 17763);
            var damaged = Device("Enterprise", 17763);
            damaged.WmiFaults = new List<WmiFault> { BitLockerFault() };

            Assert.True(Has(Evaluate(healthy, Unmounted(true)), "mount", Severity.Stop), "said as what it is, not as unusable media");
            Assert.Equal(CheckFix.Repair, CheckFixes.For(Evaluate(healthy, Unmounted(true)).Checks.Single(c => c.Id == "mount")), "choosing another ISO wouldn't help");
            Assert.True(Repairs(healthy, Unmounted(true)), "its SHA-256 matches: the file is fine");
            Assert.True(Repairs(damaged, Unmounted(null)), "WMI is damaged");
            Assert.True(!Repairs(healthy, Unmounted(null)), "an unverified ISO may be corrupt: no hour of repairs for it");
            Assert.True(!Repairs(damaged, new MediaFacts { LoadError = "Not an ISO." }), "unusable media isn't repaired");

            damaged.HasBattery = true;
            damaged.OnAc = false;
            Assert.True(!Repairs(damaged, Unmounted(true)), "something else stops the upgrade anyway");
            Assert.True(!Repairs(healthy, Unmounted(true), new RepairMarker { MediaRepairUtc = FinishPlanner.FormatUtc(RepairNow.AddHours(-3)) }), "once a day");
            Assert.True(Repairs(healthy, Unmounted(true), new RepairMarker { MediaRepairUtc = FinishPlanner.FormatUtc(RepairNow.AddHours(-30)) }), "the next day again");
        }

        public static void ARepairThatFixedTheIsoIsNotRepeatedByTheUpgrade()
        {
            var marker = new RepairMarker { MediaRepairUtc = FinishPlanner.FormatUtc(RepairNow.AddHours(-1)) };
            Assert.True(!Health.RepairRecent(marker, RepairNow), "it ran but didn't help");
            marker.MediaFixedUtc = FinishPlanner.FormatUtc(RepairNow.AddHours(-1));
            Assert.True(Health.RepairRecent(marker, RepairNow), "fixed, even if an optional step didn't complete");
            Assert.True(!Health.RepairRecent(marker, RepairNow.AddDays(1)), "for a day");
        }

        public static void OnlyAPendingRestartGoesOnByItself()
        {
            var d = Device("Professional", 17763);
            d.RebootPendingCbs = true;
            Assert.True(RepairRules.OnlyNeedsRestart(Evaluate(d, Media())), "nothing else in the way");
            Assert.True(!RepairRules.OnlyNeedsRestart(Evaluate(Device("Professional", 17763), Media())), "no stop at all");
            d.HasBattery = true;
            d.OnAc = false;
            Assert.True(!RepairRules.OnlyNeedsRestart(Evaluate(d, Media())), "on battery too");
        }

        public static void FailedRepairsSayCauseAndEveryAttempt()
        {
            var repairs = new RepairLog();
            var record = repairs.Found(BitLockerFault().ToString());
            Assert.Equal(0, repairs.News().Count, "still being repaired");
            record.Tried("register win32_encryptablevolume.mof again", true);
            record.Tried("ask WMI again", false, "Invalid namespace");
            record.End(false);
            Assert.Equal("Not repaired: WMI doesn't answer for BitLocker (root\\CIMV2\\Security\\MicrosoftVolumeEncryption: Invalid namespace)\n"
                + "  Worked: register win32_encryptablevolume.mof again\n  Failed: ask WMI again (Invalid namespace)",
                string.Join("\n", repairs.News().Single().Lines()));
            Assert.Equal(0, repairs.News().Count, "said once");
            Assert.True(repairs.FailedNow(record.Cause), "not tried again in the same run");
            Assert.True(repairs.WmiMayNeedRestart, "registered, but it doesn't answer yet");
            record.AfterRestart();
            repairs.Found(record.Cause).End(false);
            Assert.True(!repairs.WmiMayNeedRestart, "a restart was tried");
        }

        public static void RepairRecordsAreTakenUpAfterTheRestart()
        {
            var before = new RepairLog();
            before.Found("disk").Outcome = RepairOutcome.AfterRestart;
            before.Found(BitLockerFault().ToString()).End(false);
            before.MountFailed("no letter").End(false);
            var marker = Json.Deserialize<RepairMarker>(Json.Serialize(new RepairMarker { Records = before.Records }));

            var after = new RepairLog(marker.Records);
            Assert.Equal(RepairOutcome.Fixed, after.Records[0].Outcome, "finished with the restart");
            Assert.True(after.Found("disk").Restarted && !before.Records[0].Restarted, "found again after its restart: another restart wouldn't help");
            Assert.True(!after.FailedNow(after.Records[1].Cause), "tried again after the restart");
            after.GoneAfterRestart(new[] { BitLockerFault() }, mounted: true);
            Assert.Equal(RepairOutcome.NotFixed, after.Records[1].Outcome, "WMI still doesn't answer");
            Assert.Equal(RepairOutcome.Fixed, after.Records[2].Outcome, "the ISO mounts");
            Assert.True(ReferenceEquals(after.Records[2], after.MountFailed("another message")), "one record for the ISO, whatever Windows says");
        }

        public static void TheInterruptedRunGoesOnAsItWas()
        {
            var o = CommandLine.Parse(new[] { "upgrade", "/ISO", @"D:\w11.iso", "/Target", "Win11", "/TempDrive", "E", "/IgnoreFailedChecks", "/ForceCheck", "/ProKey", HomeKey });
            o.Confirmed = o.HoldRestart = true;
            var boot = RepairNow.AddHours(-5);
            var json = Json.Serialize(ResumePlan.From(o, "why", false, RepairNow, boot));
            Assert.True(!json.Contains(HomeKey), "no key on disk");
            var plan = Json.Deserialize<ResumePlan>(json);
            var back = plan.ToOptions();
            Assert.True(back.Command == Command.Upgrade && back.Iso == o.Iso && back.Target == Target.Win11 && back.TempDrive == "E" && back.IgnoreFailedChecks, "the same run");
            Assert.True(back.Resumed && back.Confirmed && back.HoldRestart, "with what was agreed to");
            Assert.True(!back.ForceCheck, "what passed before the restart isn't run again");
            Assert.Equal(null, CommandLine.Validate(back), "and it can start");

            Assert.True(plan.SameBoot(boot.AddSeconds(30)) && !plan.SameBoot(RepairNow.AddMinutes(5)), "only after the restart");
            Assert.True(!plan.Expired(RepairNow.AddDays(2)) && plan.Expired(RepairNow.AddDays(4)), "not days later");
            plan.ContinuedUtc = FinishPlanner.FormatUtc(RepairNow.AddHours(1));
            Assert.True(plan.Underway(RepairNow.AddHours(9)) && !plan.Underway(RepairNow.AddDays(2)), "a run cut off isn't waited for forever");
        }

        public static void ResumeTaskIsValid()
        {
            XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
            string exe = @"C:\A & B\tool.exe";
            XElement Task(bool unattended) => XDocument.Parse(TaskXml.ResumeTask(exe, unattended, RepairNow).Replace("encoding=\"UTF-16\"", "")).Root;
            var desk = Task(false);
            Assert.True(desk.Descendants(ns + "LogonTrigger").Any() && !desk.Descendants(ns + "BootTrigger").Any(), "at the device: when an administrator signs in");
            Assert.Equal("S-1-5-32-544", desk.Descendants(ns + "GroupId").Single().Value);
            var remote = Task(true);
            Assert.True(remote.Descendants(ns + "BootTrigger").Any() && remote.Descendants(ns + "TimeTrigger").Any() && !remote.Descendants(ns + "LogonTrigger").Any(), "unattended: at startup");
            Assert.Equal("S-1-5-18", remote.Descendants(ns + "UserId").Single().Value);
            Assert.Equal(exe, remote.Descendants(ns + "Command").Single().Value, "path escaped");
        }

        public static void ABatchDeviceThatGoesOnIsNotAStagedOne()
        {
            var device = new BatchDevice { Computer = "PC01" };
            Batch.End(device, ExitCode.RestartRequired, false, BatchNow, resumes: true);
            Assert.Equal(BatchState.NeedsRestart, device.State, "nothing is staged, so it doesn't pass as a tested device");
            Assert.True(device.Words.Contains("then goes on"), device.Words);
        }

        public static void TheBuildsNewestUpdateComesFromItsManifest()
        {
            Assert.True(EsuStatus.NewestIn(null) == null && EsuStatus.NewestIn(new MediaManifest()) == null, "older builds don't list them");
            var build = new MediaManifest
            {
                EsuUpdates = new List<PackageEntry>
                {
                    new PackageEntry { Role = PackageRoles.LatestLcu, Kb = "1", Ubr = 6575 }, new PackageEntry { Role = PackageRoles.LatestLcu, Kb = "2", Ubr = 7850 },
                    new PackageEntry { Role = PackageRoles.LatestDotNet, Kb = "3" },
                },
            };
            Assert.Equal("2", EsuStatus.NewestIn(build).Kb);
            Assert.Equal(null, CommandLine.Parse(new[] { "esu", "/NoCatalog" }).Error, "a build beside the tool is enough");
        }
    }
}
