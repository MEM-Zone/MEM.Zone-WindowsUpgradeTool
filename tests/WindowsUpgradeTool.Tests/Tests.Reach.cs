using System;
using System.Linq;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Tests
{
    public static partial class Tests
    {
        private static ReachFacts Online(int? share = 0, int? service = 0) =>
            new ReachFacts { NameFound = true, Smb = PortAnswer.Open, ShareError = share, ServiceError = service };

        public static void ReachTellsOffFromClosedFromDenied()
        {
            Assert.Equal(Reach.Ready, RemoteReach.Of(Online()));
            Assert.Equal(Reach.NameNotFound, RemoteReach.Of(new ReachFacts()));
            Assert.Equal(Reach.NoAnswer, RemoteReach.Of(new ReachFacts { NameFound = true }), "nothing answers");
            Assert.Equal(Reach.PortClosed, RemoteReach.Of(new ReachFacts { NameFound = true, Pings = true }), "ping answers");
            Assert.Equal(Reach.PortClosed, RemoteReach.Of(new ReachFacts { NameFound = true, OtherPortAnswers = true }), "ping is blocked, RDP answers");
            Assert.Equal(Reach.PortClosed, RemoteReach.Of(new ReachFacts { NameFound = true, Smb = PortAnswer.Refused }), "a refusal is an answer");
            Assert.Equal(Reach.PortClosed, RemoteReach.Of(new ReachFacts { NameFound = true, AnswersArp = true }), "Windows' default firewall: only ARP answers");
            foreach (var error in new[] { 5, 1326, 1331, 1907, 1909 }) Assert.Equal(Reach.AccessDenied, RemoteReach.Of(Online(error, null)), "ADMIN$ " + error);
            Assert.Equal(Reach.SharingOff, RemoteReach.Of(Online(2310, null)), "no ADMIN$");
            Assert.Equal(Reach.ServiceRefused, RemoteReach.Of(Online(0, 5)), "the share opened, so it isn't the account");
            Assert.Equal(Reach.ServiceRefused, RemoteReach.Of(Online(0, 1722)), "RPC blocked");
            Assert.Equal(Reach.Other, RemoteReach.Of(Online(1219, null)), "an error without words of its own");
        }

        public static void ReachCallsItRestartingOnlyWithAReason()
        {
            Assert.Equal(Reach.Restarting, RemoteReach.Of(Online(1115, null)), "Windows says it's shutting down");
            Assert.Equal(Reach.Restarting, RemoteReach.Of(Online(0, 1115)), "the service manager says so");
            Assert.Equal(Reach.Restarting, RemoteReach.Of(new ReachFacts { NameFound = true, RestartExpected = true }), "its upgrade was in progress");
            Assert.Equal(Reach.NameNotFound, RemoteReach.Of(new ReachFacts { RestartExpected = true }), "an unknown name isn't restarting");
            Assert.Equal(Reach.AccessDenied, RemoteReach.Of(new ReachFacts { NameFound = true, Smb = PortAnswer.Open, ShareError = 5, RestartExpected = true }), "it answers: not restarting");
            Assert.True(RemoteReach.Title("PC01", Reach.Restarting, 1115) == "PC01 is restarting", "certain");
            Assert.True(RemoteReach.Title("PC01", Reach.Restarting).Contains("probably"), "a guess is called one");
        }

        public static void ReachHasItsOwnExitCodes()
        {
            var codes = new[] { Reach.NoAnswer, Reach.PortClosed, Reach.Restarting, Reach.AccessDenied }.Select(RemoteReach.ExitCodeOf).ToList();
            Assert.Equal("8,9,10,11", string.Join(",", codes));
            Assert.Equal(ExitCode.Error, RemoteReach.ExitCodeOf(Reach.Other));
            foreach (Reach reach in Enum.GetValues(typeof(Reach)))
            {
                Assert.True(RemoteReach.Title("PC01", reach).Contains("PC01"), reach + " names the device");
                if (reach != Reach.Ready && reach != Reach.Other) Assert.True(RemoteReach.Advice(reach, 5, @"CORP\it").Length > 20, reach + " says what to do");
            }
            Assert.True(RemoteReach.Advice(Reach.AccessDenied, 5, @"CORP\it").Contains(@"CORP\it"), "names the account used");
        }

        public static void RestartLikelyNeedsARecentUpgrade()
        {
            var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
            UpgradeResult At(string outcome, double hoursAgo) => new UpgradeResult { Outcome = outcome, FinishedUtc = FinishPlanner.FormatUtc(now.AddHours(-hoursAgo)) };
            Assert.True(FleetResults.RestartLikely(At("InProgress", 0.5), null, now), "half an hour ago");
            Assert.True(!FleetResults.RestartLikely(At("InProgress", 5), null, now), "hours ago: something else");
            Assert.True(!FleetResults.RestartLikely(At("InProgress", 1), At("Success", 0.5), now), "it has finished since");
            Assert.True(FleetResults.RestartLikely(At("InProgress", 0.5), At("Failed", 48), now), "an older run's result");
            Assert.True(!FleetResults.RestartLikely(null, null, now), "never reported");
        }

        public static void PendingDevicesAreFoundAndDropped()
        {
            var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
            var pending = new PendingDevices();
            pending.Add("PC01", null, now.AddDays(-31));
            pending.Add("PC02", @"CORP\it", now.AddDays(-1));
            pending.Add("pc02", @"CORP\it", now);
            Assert.Equal(2, pending.Devices.Count, "one entry a device, whatever the case");
            pending = Json.Deserialize<PendingDevices>(Json.Serialize(pending));
            Assert.Equal(@"CORP\it", pending.Find("PC02").Account, "survives the file");
            pending.DropOld(now);
            Assert.Equal("pc02", string.Join(",", pending.Devices.Select(d => d.Computer)), "a month without an answer");
            pending.Remove("PC02");
            Assert.Equal(0, pending.Devices.Count);
        }

        public static void DeletedDevicesStayDeletedUntilTheyReportAgain()
        {
            var at = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
            var deleted = new DeletedDevices();
            deleted.Add("PC-0160", at);
            deleted = Json.Deserialize<DeletedDevices>(Json.Serialize(deleted));
            Assert.True(deleted.Covers("pc-0160", at.AddDays(-2)), "the stick's old result doesn't bring it back");
            Assert.True(deleted.Covers("PC-0160", null), "nor one without a date");
            Assert.True(!deleted.Covers("PC-0160", at.AddHours(1)), "a new result does");
            Assert.True(!deleted.Covers("PC-0161", at.AddDays(-2)), "another computer");
            var elsewhere = new DeletedDevices();
            elsewhere.Add("PC-0160", at.AddDays(-5));
            elsewhere.Take(deleted);
            Assert.True(elsewhere.Covers("PC-0160", at.AddDays(-2)), "another results location: deleted there too");
        }

        public static void RemoteRunKeepsTheLaunchersFolderToItself()
        {
            var o = CommandLine.Parse(new[] { "upgrade", "/ISO", @"\\srv\deploy\w10.iso", "/Computer", "PC01", "/ResultShare", @"D:\Results" });
            Assert.Equal(null, o.Error, "a folder of this computer");
            Assert.True(!RemoteRun.DeviceArgs(o).Contains("/ResultShare"), "the device isn't told to write to its own D:");
        }

        public static void ResultsSayHowTheRunWasStarted()
        {
            var result = new UpgradeResult { Outcome = "Success", FinishedUtc = "2026-12-10T10:00:00Z", StartedFrom = StartedFrom.Stick };
            Assert.Equal("From a stick", FleetResults.Of("PC01", Json.Deserialize<UpgradeResult>(Json.Serialize(result)), null).Started);
            Assert.Equal("", FleetResults.Of("PC01", new UpgradeResult { Outcome = "Success" }, null).Started, "a result from before 3.40.0");
        }

        public static void UnshareNeedsTheShareAndAsksApartForDeleting()
        {
            Assert.True(CommandLine.Parse(new[] { "unshare" }).Error != null, "which share");
            var o = CommandLine.Parse(new[] { "unshare", "/ShareName", "WindowsUpgradeTool$" });
            Assert.True(o.Error == null && !o.DeleteResults, "results stay by default");
            Assert.True(CommandLine.Parse(new[] { "share", "/DeleteResults" }).Error != null, "only with unshare");
            Assert.Equal(Command.Update, CommandLine.Parse(new[] { "update" }).Command);
        }
    }
}
