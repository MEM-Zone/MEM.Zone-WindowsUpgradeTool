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
    // Windows 11 finish stage and stored records
    public static partial class Tests
    {
        private static FinishInputs Win11Inputs(int build = 26300, int ubr = 9457)
        {
            var i = Inputs(Lane.Iso, build, ubr);
            i.Target = Target.Win11;
            i.EsuRequested = false;
            i.EsuPrepInstalled = false;
            i.HasBaseLcuPackage = false;
            i.HasEsuPrepPackage = false;
            return i;
        }

        public static void PlannerWin11NoEsuNoBaseLcu()
        {
            var i = Win11Inputs();
            i.HasLatestLcuPackage = true;
            var first = FinishPlanner.Next(i);
            Assert.True(first.Action == FinishAction.Activate && first.EsuBlockedReason == null, "activation first, nothing ESU");
            i.WindowsActivated = true;
            Assert.Equal(FinishAction.InstallLatestLcu, FinishPlanner.Next(i).Action, "then the newest LCU the image lacked");
            i.LatestLcuDone = true;
            Assert.Equal(FinishAction.Complete, FinishPlanner.Next(i).Action, "done");

            var stale = Win11Inputs(ubr: 100);
            stale.HasBaseLcuPackage = true;
            stale.EsuRequested = true;
            Assert.Equal(FinishAction.Activate, FinishPlanner.Next(stale).Action, "a low UBR isn't Windows 10's KB5066791 gate");
            Assert.True(FinishPlanner.Next(stale).EsuBlockedReason == null, "no ESU reason for Windows 11");

            var rolledBack = Win11Inputs(19045, 6456);
            rolledBack.SetupCompleted = false;
            Assert.Equal(FinishAction.Fail, FinishPlanner.Next(rolledBack).Action, "back on Windows 10 after the restart: rolled back");
            var landed = Win11Inputs(26300, 9457);
            landed.SetupCompleted = false;
            landed.SetupIdle = false;
            Assert.Equal(FinishAction.WaitForSetup, FinishPlanner.Next(landed).Action, "on 26300 while Setup still runs");
            var recorded = Win11Inputs(26200, 9457);
            recorded.TargetBuild = 26200;
            Assert.Equal(FinishAction.Activate, FinishPlanner.Next(recorded).Action, "the recorded image build wins over the target's");
            Assert.True(FinishPlanner.Next(Win11Inputs(26100, 9457)).Reason.Contains("not 26300"), "wrong build fails with the target's");
        }

        public static void StoredRecordsCarryTheTargetAndOldOnesStayWindows10()
        {
            var state = Json.Deserialize<FinishState>(Json.Serialize(new FinishState { Lane = "Iso", Target = "Win11", TargetBuild = 26300 }));
            Assert.True(state.Target == "Win11" && state.TargetBuild == 26300, "state round trip");
            var oldState = Json.Deserialize<FinishState>("{\"Lane\":\"Iso\",\"EsuRequested\":true}");
            Assert.True(Targets.FromStored(oldState.Target) == Target.Win10 && oldState.TargetBuild == 0, "2.0.0 state.json is Windows 10");

            var result = Json.Deserialize<UpgradeResult>(Json.Serialize(new UpgradeResult { Outcome = "Success", Target = "Win11" }));
            Assert.Equal("Win11", result.Target, "result round trip");
            Assert.Equal(Target.Win10, Targets.FromStored(Json.Deserialize<UpgradeResult>("{\"Outcome\":\"Success\"}").Target), "2.0.0 result.json");

            var readiness = ReadinessResult.From("PC1", "check", Evaluate(Win11Device(), Win11Media(), ToWin11), Win11Device(), null, Target.Win11);
            Assert.Equal("Win11", Json.Deserialize<ReadinessResult>(Json.Serialize(readiness)).Target, "readiness round trip");
            Assert.Equal("Win10", ReadinessResult.From("PC1", "check", Evaluate(Device(), Media()), Device(), null).Target, "Windows 10 checks say so");
            Assert.True(Json.Deserialize<ReadinessResult>("{\"Ready\":true}").Target == null, "2.0.0 readiness.json reads");
        }
    }
}
