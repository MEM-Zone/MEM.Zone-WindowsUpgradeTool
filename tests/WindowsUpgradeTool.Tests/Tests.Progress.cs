using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Tests
{
    public static partial class Tests
    {
        public static void ProgressShowsTheUpgradeGoingOn()
        {
            var ready = new ReadinessResult { CheckedUtc = "2026-12-09T14:00:00Z", Ready = true };
            var progress = new UpgradeResult { Outcome = "InProgress", Detail = "Install the updates", Lane = "Iso", FinishedUtc = "2026-12-09T17:40:00Z" };
            var going = FleetResults.Of("PC01", null, ready, progress);
            Assert.Equal("InProgress", going.Status, "newer progress: upgrading");
            Assert.Equal("Install the updates", going.Detail);
            Assert.Equal("Upgrading", going.Label);

            var done = new UpgradeResult { Outcome = "Success", Detail = "22H2, Windows and ESU activated.", FinishedUtc = "2026-12-09T19:10:00Z" };
            Assert.Equal("Success", FleetResults.Of("PC01", done, ready, progress).Status, "its result, written at the end, wins");
            var recheck = new ReadinessResult { CheckedUtc = "2026-12-10T08:00:00Z", Ready = true };
            Assert.Equal("Ready", FleetResults.Of("PC01", null, recheck, progress).Status, "a newer check wins over old progress");
            Assert.Equal("Ready", FleetResults.Of("PC01", null, ready, null).Status, "no progress: as before");

            var lost = FleetResults.Of("PC01", null, ready, progress, noContact: true);
            Assert.True(lost.Status == StatusText.NoContact && lost.Group == StatusGroup.Attention, "upgrading, but it doesn't answer: look after it");
            Assert.Equal("Success", FleetResults.Of("PC01", done, ready, progress, noContact: true).Status, "switched off after it finished");
        }

        public static void AnUpgradedDeviceWaitingForActivationIsntUpgrading()
        {
            Assert.Equal("Windows activation pending: no activation server (KMS) was found in DNS. Tried again every hour.", FinishWaits.Words("Windows activation pending", "0x8007232B "));
            Assert.Equal("Windows activation pending. Tried again every hour.", FinishWaits.Words("Windows activation pending", "0x80070005 Access denied"), "a code without words");
            Assert.Equal("The newest cumulative update didn't install. Tried again every hour.", FinishWaits.Words("the newest cumulative update didn't install", null));
            var waiting = new UpgradeResult { Outcome = "Partial", Detail = "Windows activation pending. Tried again every hour.", FinalBuild = "26300", FinishedUtc = "2026-12-10T09:49:39Z" };
            var status = FleetResults.Of("PC01", null, null, waiting, noContact: true);
            Assert.True(status.Status == "Partial" && status.Build == "26300", "upgraded, not finished; switched off at night, it isn't stuck in a restart");
        }

        public static void StepsShowInTheOrderTheyRan()
        {
            string Merge(string ran, string plan) => string.Join(" ", StepOrder.Merge(ran.Split(' '), plan?.Split(' ')));
            Assert.Equal("Reach Copy Run Open Check Setup", Merge("Reach Copy Run Open", "Reach Copy Open Check Setup"), "the device's plan doesn't name the step before it");
            Assert.Equal("Setup Collect Wait Activate", Merge("Setup Collect Wait Activate", "Wait"), "a step no plan named");
            Assert.Equal("Reach Copy", Merge("Reach Copy", null), "no plan yet");
        }

        public static void ADeviceThatStaysAwayIsOverdue()
        {
            var start = new System.DateTime(2026, 12, 10, 8, 0, 0, System.DateTimeKind.Utc);
            var pending = new PendingDevices();
            pending.Add("10.1.1.20", null, start);
            pending.Seen("10.1.1.20", "PC01", start.AddHours(5));
            Assert.True(!pending.Overdue("PC01", start.AddHours(9)), "waiting for its user to sign out: it answers, however long that takes");
            pending.Missed("10.1.1.20");
            Assert.True(!pending.Overdue("PC01", start.AddHours(5).AddMinutes(50)), "restarting");
            pending = Json.Deserialize<PendingDevices>(Json.Serialize(pending));
            Assert.True(pending.Overdue("PC01", start.AddHours(6).AddMinutes(1)) && pending.Overdue("10.1.1.20", start.AddHours(7)), "gone for over an hour, by either name");
            pending.Seen("10.1.1.20", null, start.AddHours(8));
            Assert.True(!pending.Overdue("PC01", start.AddHours(20)), "back");
            Assert.True(!pending.Overdue("PC02", start.AddHours(20)), "a device nobody started from here");
        }

        public static void ToolLinesAreReadBack()
        {
            Assert.True(LogLines.ToolLine("2026-12-09 17:26:52 [STEP] Install the updates", out var time, out var level, out var message), "a step");
            Assert.Equal("STEP", level);
            Assert.Equal("Install the updates", message);
            Assert.Equal(new System.DateTime(2026, 12, 9, 17, 26, 52), time.Value);
            Assert.True(LogLines.ToolLine("2026-12-09 17:26:52 [PLAN] Install the updates | Activate Windows", out _, out level, out message) && level == "PLAN", "a plan");
            Assert.True(!LogLines.ToolLine("   at WindowsUpgradeTool.Flows…", out _, out _, out _), "a stack line isn't one");
        }
    }
}

namespace WindowsUpgradeTool.Tests
{
    public static partial class Tests
    {
        public static void RestartNoticesSayHowLong()
        {
            Assert.Equal(" " + RestartWords.UpgradeTakes, RestartWords.HowLong("continue the Windows 10 22H2 upgrade"));
            Assert.Equal(" " + RestartWords.UpgradeTakes, RestartWords.HowLong("finish upgrading Windows"));
            Assert.Equal(" " + RestartWords.RepairsTake, RestartWords.HowLong("finish the repairs before the upgrade"), "repairs, not the upgrade");
            Assert.Equal("", RestartWords.HowLong("finish installing updates"), "an update restart is an ordinary one");
            Assert.Equal(" " + RestartWords.RepairsTake, RestartWords.HowLong("finish pending changes before the upgrade"), "not the upgrade's own restart");
        }
    }
}
