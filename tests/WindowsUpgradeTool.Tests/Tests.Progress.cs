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
