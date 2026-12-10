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
    // Post-upgrade planner
    public static partial class Tests
    {
        public static void FinishStepsFollowWhatTheRunDoes()
        {
            Assert.Equal("Check the device|Get the keys and updates|Prepare the device|Install the updates|Activate ESU",
                string.Join("|", FinishSteps.Plan(new[] { "Check the device", "Get the keys and updates" }, 3, esu: true)), "ESU with updates");
            Assert.Equal("Open the media|Check the device|Prepare the device|Activate Windows",
                string.Join("|", FinishSteps.Plan(new[] { "Open the media", "Check the device" }, 0, esu: false)), "nothing to install, no ESU");
        }

        private static readonly DateTime Staged = new DateTime(2026, 11, 17, 10, 0, 0, DateTimeKind.Utc);

        private static FinishInputs Inputs(Lane lane = Lane.Iso, int build = 19045, int ubr = 7000, DateTime? boot = null) => new FinishInputs
        {
            Lane = lane, Build = build, Ubr = ubr, StagedUtc = Staged, LastBootUtc = boot ?? Staged.AddHours(1),
            EsuRequested = true, EsuPrepInstalled = true, HasBaseLcuPackage = true, HasEsuPrepPackage = true,
        };

        public static void PlannerFastLaneWaitsForRestartNotAttempts()
        {
            var waiting = FinishPlanner.Next(Inputs(Lane.Fast, 19044, 2006, boot: Staged.AddDays(-1)));
            Assert.Equal(FinishAction.WaitForRestart, waiting.Action, "no restart since staging");
            Assert.Equal(FinishAction.Fail, FinishPlanner.Next(Inputs(Lane.Fast, 19044, 2006, boot: Staged.AddMinutes(5))).Action,
                "restarted and still 21H2: the enablement package didn't apply");
        }

        public static void PlannerFinishesAnOlderWindows10()
        {
            // 21H1 media: no ESU and no update for it, whatever its revision number.
            var i = Inputs(build: 19043, ubr: 1237);
            i.TargetBuild = 19043;
            i.EsuRequested = i.EsuPrepInstalled = i.HasBaseLcuPackage = i.HasEsuPrepPackage = false;
            i.SetupCompleted = true;
            var first = FinishPlanner.Next(i);
            Assert.True(first.Action == FinishAction.Activate && first.EsuBlockedReason == null, "only activation");
            i.WindowsActivated = true;
            var done = FinishPlanner.Next(i);
            Assert.True(done.Action == FinishAction.Complete && done.Pending == null && done.Shortfall == null, "then done: nothing it waits for");
            i.Build = 18363;
            Assert.Equal(FinishAction.Fail, FinishPlanner.Next(i).Action, "still on the Windows it came from");
        }

        public static void PlannerWaitsAfterRequestedRestart()
        {
            var i = Inputs(ubr: 2006);
            i.BaseLcuDone = true;
            i.RestartRequestedUtc = Staged.AddHours(2);
            Assert.Equal(FinishAction.WaitForRestart, FinishPlanner.Next(i).Action, "KB5072653 must not install before KB5066791's restart");
            i.LastBootUtc = Staged.AddHours(3);
            var after = FinishPlanner.Next(i);
            Assert.Equal(FinishAction.Activate, after.Action, "restarted but still low: activate Windows, block ESU");
            Assert.True(after.EsuBlockedReason.Contains("still"), "reason: " + after.EsuBlockedReason);
        }

        public static void PlannerOrder()
        {
            // Microsoft's ESU order: KB5066791, KB5072653 and a restart, activation, then the ESU-era cumulative update.
            var i = Inputs(ubr: 2006);
            i.EsuPrepInstalled = false;
            i.HasLatestLcuPackage = true;
            i.LatestLcuUbr = 7850;
            Assert.Equal(FinishAction.InstallBaseLcu, FinishPlanner.Next(i).Action, "KB5066791 first: the newer ones are ESU updates");
            i.BaseLcuDone = true;
            i.Ubr = 6456;
            Assert.Equal(FinishAction.InstallEsuPrep, FinishPlanner.Next(i).Action, "then the prep package");
            i.EsuPrepDone = true;
            Assert.Equal(FinishAction.Activate, FinishPlanner.Next(i).Action, "then activation, before the newest LCU");
            i.WindowsActivated = true;
            i.EsuActivated = true;
            Assert.Equal(FinishAction.InstallLatestLcu, FinishPlanner.Next(i).Action, "then the newest LCU, with the licence in place");
            i.LatestLcuDone = true;
            Assert.Equal(FinishAction.InstallLatestLcu, FinishPlanner.Next(i).Action, "DISM said yes but the build didn't move: once more");
            i.LatestLcuRetried = true;
            var end = FinishPlanner.Next(i);
            Assert.True(end.Action == FinishAction.Complete && end.Pending == null && end.Shortfall != null, "done, short of the newest: Partial");
            i.Ubr = 7850;
            end = FinishPlanner.Next(i);
            Assert.True(end.Action == FinishAction.Complete && end.Pending == null && end.Shortfall == null, "done");

            var noEsuYet = Inputs(ubr: 6456);
            noEsuYet.HasLatestLcuPackage = true;
            noEsuYet.WindowsActivated = true;
            noEsuYet.ActivationAttempted = true;
            Assert.Equal(FinishAction.Complete, FinishPlanner.Next(noEsuYet).Action, "no ESU licence yet: the newest LCU waits");
            Assert.True(FinishPlanner.Next(noEsuYet).Pending != null, "and it retries hourly");
            noEsuYet.HasLatestDotNetPackage = true;
            Assert.Equal(FinishAction.Complete, FinishPlanner.Next(noEsuYet).Action, "the newest .NET waits for ESU too");
            noEsuYet.EsuActivated = true;
            Assert.Equal(FinishAction.InstallLatestLcu, FinishPlanner.Next(noEsuYet).Action, "ESU activated: the newest LCU first");
            noEsuYet.LatestLcuDone = true;
            noEsuYet.Ubr = 7850;
            noEsuYet.LatestLcuUbr = 7850;
            Assert.Equal(FinishAction.InstallLatestDotNet, FinishPlanner.Next(noEsuYet).Action, "then the newest .NET");
            noEsuYet.LatestDotNetFailed = true;
            Assert.True(FinishPlanner.Next(noEsuYet).Pending.Contains(".NET"), "a failed .NET update is retried hourly");

            var withoutEsu = Inputs(ubr: 6456);
            withoutEsu.EsuRequested = false;
            withoutEsu.HasLatestLcuPackage = true;
            withoutEsu.HasLatestDotNetPackage = true;
            withoutEsu.WindowsActivated = true;
            withoutEsu.ActivationAttempted = true;
            var stops = FinishPlanner.Next(withoutEsu);
            Assert.True(stops.Action == FinishAction.Complete && stops.Pending == null, "no ESU: Windows 10 stops at KB5066791, no ESU updates");
        }

        public static void PlannerFailedPrerequisitesDontBlockActivation()
        {
            var i = Inputs(ubr: 2006);
            i.BaseLcuFailed = true;
            var d = FinishPlanner.Next(i);
            Assert.Equal(FinishAction.Activate, d.Action, "KB5066791 failed: Windows still gets activated");
            Assert.True(d.EsuBlockedReason.Contains("didn't install"), "ESU waits, saying why: " + d.EsuBlockedReason);
            var prep = Inputs(ubr: 6456);
            prep.EsuPrepInstalled = false;
            prep.EsuPrepFailed = true;
            Assert.Equal(FinishAction.Activate, FinishPlanner.Next(prep).Action, "KB5072653 failed: same");
            prep.WindowsActivated = true;
            prep.ActivationAttempted = true;
            var after = FinishPlanner.Next(prep);
            Assert.True(after.Action == FinishAction.Complete && after.Pending.Contains("KB5072653"), "pending, retried hourly, then Partial");

            var noEsu = Inputs(ubr: 2006);
            noEsu.EsuRequested = false;
            noEsu.BaseLcuFailed = true;
            noEsu.WindowsActivated = true;
            noEsu.ActivationAttempted = true;
            var baseFailed = FinishPlanner.Next(noEsu);
            Assert.True(baseFailed.Action == FinishAction.Complete && baseFailed.Pending != null, "without ESU a failed KB5066791 is still retried, not Success");

            var latest = Inputs(ubr: 6456);
            latest.EsuActivated = true;
            latest.WindowsActivated = true;
            latest.HasLatestLcuPackage = true;
            latest.LatestLcuUbr = 7850;
            latest.LatestLcuFailed = true;
            var latestFailed = FinishPlanner.Next(latest);
            Assert.True(latestFailed.Action == FinishAction.Complete && latestFailed.Pending != null, "a failed newest LCU waits for the next run, no retry in the same one");
        }

        public static void PlannerWithoutPackages()
        {
            var i = Inputs(ubr: 2006);
            i.HasBaseLcuPackage = false;
            var d = FinishPlanner.Next(i);
            Assert.Equal(FinishAction.Activate, d.Action, "Windows activation still runs");
            Assert.True(d.EsuBlockedReason.Contains("WSUS"), "ESU waits for updates");
            i.EsuRequested = false;
            Assert.True(FinishPlanner.Next(i).EsuBlockedReason == null, "no ESU requested, nothing blocked");
        }

        public static void PlannerIsoLaneWrongBuildFails()
        {
            Assert.Equal(FinishAction.Fail, FinishPlanner.Next(Inputs(Lane.Iso, 18363, 2006)).Action, "restarted and still 1909: Setup rolled back");
            Assert.Equal(FinishAction.WaitForRestart, FinishPlanner.Next(Inputs(Lane.Iso, 18363, 2006, boot: Staged.AddDays(-1))).Action,
                "'Run finish now' before the restart must not end a staged upgrade");
        }

        public static void PlannerWaitsForSetupBeforeAnything()
        {
            var staged = Inputs(Lane.Iso, 19044, 2006, boot: Staged.AddDays(-1));
            staged.SetupCompleted = false;
            Assert.Equal(FinishAction.WaitForRestart, FinishPlanner.Next(staged).Action, "staged, not restarted: may restart per policy");
            var finishing = Inputs(Lane.Iso, 19045, 2006);
            finishing.SetupCompleted = false;
            finishing.SetupIdle = false;
            Assert.Equal(FinishAction.WaitForSetup, FinishPlanner.Next(finishing).Action, "new Windows while Setup still runs: hands off");
            finishing.SetupIdle = true;
            Assert.Equal(FinishAction.InstallBaseLcu, FinishPlanner.Next(finishing).Action, "setupcomplete.cmd never ran but Setup is done: carry on");
            finishing.EditionMatches = false;
            Assert.Equal(FinishAction.Fail, FinishPlanner.Next(finishing).Action, "Home to Pro rolled back: same build, old edition");
            var rolledBack = Inputs(Lane.Iso, 19044, 2006);
            rolledBack.SetupCompleted = false;
            Assert.Equal(FinishAction.Fail, FinishPlanner.Next(rolledBack).Action, "restarted, old build: Setup rolled back");
        }

        public static void RestartPolicyRespectsSignedInUsers()
        {
            Assert.True(RestartPolicy.OperatorRun(isSystem: false, desktop: true), "technician's own /Yes restarts as asked");
            Assert.True(!RestartPolicy.OperatorRun(isSystem: true, desktop: true), "SYSTEM deployment follows the policy");
            Assert.True(!RestartPolicy.OperatorRun(isSystem: false, desktop: false), "no desktop follows the policy");
            Assert.True(!RestartPolicy.AllowsNow(null, someoneSignedIn: true), "default waits for sign-out");
            Assert.True(RestartPolicy.AllowsNow(null, someoneSignedIn: false), "default restarts an idle device");
            Assert.True(RestartPolicy.AllowsNow(RestartPolicy.AnyTime, someoneSignedIn: true), "any time");
            Assert.True(!RestartPolicy.AllowsNow(RestartPolicy.Never, someoneSignedIn: false), "never");
        }

        public static void TimestampsRoundTrip()
        {
            var text = FinishPlanner.FormatUtc(Staged);
            Assert.Equal("2026-11-17T10:00:00Z", text, "format");
            Assert.Equal(Staged, FinishPlanner.ParseUtc(text).Value, "parse");
            Assert.Equal(DateTimeKind.Utc, FinishPlanner.ParseUtc(text).Value.Kind, "kind");
        }
    }
}
