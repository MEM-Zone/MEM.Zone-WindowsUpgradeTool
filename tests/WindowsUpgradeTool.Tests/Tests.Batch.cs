using System;
using System.Linq;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Tests
{
    public static partial class Tests
    {
        private static readonly DateTime BatchNow = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

        private static Batch BatchOf(int count, bool testFirst = false, bool share = false) =>
            new Batch(Enumerable.Range(1, count).Select(i => "PC" + i.ToString("00")), testFirst, share);

        private static BatchDevice[] StartNext(Batch batch, DateTime? at = null)
        {
            var next = batch.Next(at ?? BatchNow).ToArray();
            foreach (var device in next) device.State = BatchState.Copying;
            return next;
        }

        private static void Step(BatchDevice device, string step) => Batch.Apply(device, new RemoteEvent { Kind = RemoteEvents.Step, Text = step });

        public static void BatchCopiesToAFewDevicesAtATime()
        {
            var batch = BatchOf(12);
            var first = StartNext(batch);
            Assert.Equal(Batch.CopiesFromHere, first.Length, "from this computer");
            Assert.Equal(0, StartNext(batch).Length, "no more while they copy");
            Step(first[0], RemoteRun.RunStep);
            Step(first[0], "Open the media");
            Assert.Equal(BatchState.Copying, first[0].State, "with an ISO on a share, the device copies it here");
            Step(first[0], "Check the device");
            Assert.Equal(BatchState.Upgrading, first[0].State);
            Assert.Equal("PC06", StartNext(batch).Single().Computer, "its copy is done: the next one, though it's still upgrading");
            Assert.Equal(Batch.CopiesFromShare, StartNext(BatchOf(30, share: true)).Length, "from a share");
        }

        public static void BatchTestsOnTheFirstDevices()
        {
            var batch = BatchOf(10, testFirst: true);
            var first = StartNext(batch);
            Assert.Equal("PC01,PC02,PC03", string.Join(",", first.Select(d => d.Computer)));
            foreach (var device in first) Step(device, "Run Setup");
            Assert.Equal(0, StartNext(batch).Length, "the others wait while Setup runs there");
            Batch.End(first[0], ExitCode.Blocked, false, BatchNow);
            var replacement = StartNext(batch).Single();
            Assert.Equal("PC04", replacement.Computer, "a blocked one tests nothing: the next takes its place");
            foreach (var device in new[] { first[1], first[2], replacement }) Batch.End(device, ExitCode.RestartRequired, true, BatchNow);
            Assert.Equal(Batch.CopiesFromHere, StartNext(batch).Length, "three are ready: the others start");
            Assert.True(!BatchOf(3, testFirst: true).TestFirst, "three devices are the test");
        }

        public static void BatchStopsAfterThreeFailures()
        {
            var batch = BatchOf(10);
            var first = StartNext(batch);
            Batch.Apply(first[0], new RemoteEvent { Kind = RemoteEvents.Message, Level = "Error", Text = "Setup failed." });
            foreach (var device in first.Take(3)) Batch.End(device, ExitCode.Failed, false, BatchNow);
            Assert.Equal("Setup failed.", first[0].Words, "its own error is the reason shown");
            Assert.True(batch.Held && StartNext(batch).Length == 0, "held");
            Assert.True(!batch.Settled, "two still run");
            foreach (var device in first.Skip(3)) Batch.End(device, ExitCode.RestartRequired, true, BatchNow);
            Assert.True(batch.Settled && !batch.Ended, "five are left to start, if someone says so");
            Assert.Equal("10 devices: 5 waiting, 2 ready, 3 failed", batch.Summary());
            batch.Continue();
            Assert.True(!batch.Held && StartNext(batch).Length == 5, "the rest");
        }

        public static void BatchTriesOfflineDevicesAgain()
        {
            var batch = BatchOf(2);
            var both = StartNext(batch);
            Batch.Apply(both[0], new RemoteEvent { Kind = RemoteEvents.Message, Level = "Error", Text = "PC01 wasn't found. Check the spelling, or use its IP address." });
            Batch.End(both[0], ExitCode.DeviceNoAnswer, false, BatchNow);
            Assert.Equal("PC01 wasn't found. Tried again every 10 minutes.", both[0].Words);
            Batch.End(both[1], ExitCode.RestartRequired, true, BatchNow);
            Assert.True(batch.Settled && !batch.Ended, "a script can end here; the window goes on waiting");
            Assert.Equal(0, StartNext(batch, BatchNow.AddMinutes(9)).Length);
            Assert.Equal("PC01", StartNext(batch, BatchNow.AddMinutes(10)).Single().Computer);
            Batch.End(both[0], ExitCode.DeviceAccessDenied, false, BatchNow);
            Assert.True(batch.Ended, "an answer, but no access: not tried again");
        }

        public static void BatchEndsSayWhatFollows()
        {
            var device = new BatchDevice { Computer = "PC01" };
            Batch.End(device, ExitCode.RestartRequired, false, BatchNow);
            Assert.Equal(BatchState.NeedsRestart, device.State, "the repairs asked for it; nothing is staged");
            Batch.End(device, ExitCode.Cancelled, true, BatchNow);
            Assert.Equal("The upgrade continues on the device", device.Words, "stopped here, not there");
            Batch.End(device, ExitCode.Cancelled, false, BatchNow);
            Assert.Equal(BatchState.Stopped, device.State);

            var batch = BatchOf(8);
            StartNext(batch);
            batch.Stop();
            Assert.Equal("8 devices: 5 copying, 3 stopped", batch.Summary());
        }

        public static void ComputerNamesComeFromAnyList()
        {
            Assert.Equal("PC01,PC02,pc03.corp.local,10.1.1.5", string.Join(",", RemoteRun.Computers("PC01\r\nPC02; pc03.corp.local,, \\\\pc01\t10.1.1.5 ")), "pasted from a spreadsheet, each once");
            Assert.Equal("PC01,PC02,pc03", string.Join(",", RemoteRun.Computers("\"PC01\", \"PC02\", '', \"\", 'pc03'")), "CSV quotes stripped and empty tokens skipped");
            string Error(string computers) => CommandLine.Parse(new[] { "upgrade", "/ISO", @"D:\w11.iso", "/Computer", computers }).Error;
            Assert.Equal(null, Error("PC01,PC02"));
            Assert.Equal(null, Error("\"PC01\", \"PC02\""));
            Assert.True(Error("PC01,PC_2!").Contains("'PC_2!' isn't a computer name"), "the wrong one is named");
            Assert.True(Error("PC01,\"PC_2!\"").Contains("'PC_2!' isn't a computer name"), "quoted invalid name is still reported");
            Assert.True(Error("PC01," + Environment.MachineName.Split('.')[0]) != null, "this computer among them");
            Assert.Equal(null, Error(string.Join(",", Enumerable.Range(1, 51).Select(i => "PC" + i))), "51 allowed in batches");
            Assert.Equal(0, RemoteRun.BatchCount(0));
            Assert.Equal(1, RemoteRun.BatchCount(50));
            Assert.Equal(2, RemoteRun.BatchCount(51));
            Assert.Equal(3, RemoteRun.BatchCount(120));
        }

        public static void BatchProceedsInBatchesOfLimit()
        {
            var batch = new Batch(Enumerable.Range(1, 10).Select(i => "PC" + i.ToString("00")), testFirst: false, isoOnShare: false, batchSize: 4);
            Assert.Equal(4, batch.BatchSize);
            Assert.Equal(3, batch.BatchCount);
            Assert.Equal(1, batch.CurrentBatch);

            var first = StartNext(batch);
            Assert.Equal("PC01,PC02,PC03,PC04", string.Join(",", first.Select(d => d.Computer)), "batch 1 only");
            Assert.Equal(0, StartNext(batch).Length, "PC05 waits while batch 1 is active");
            Assert.True(batch.Summary().StartsWith("Batch 1 of 3 (10 devices):"), batch.Summary());

            foreach (var device in first.Take(3)) Batch.End(device, ExitCode.RestartRequired, true, BatchNow);
            Batch.End(first[3], ExitCode.DeviceNoAnswer, false, BatchNow);
            Assert.True(batch.Summary().StartsWith("Batch 2 of 3 (10 devices):"), "summary previews next batch once batch 1 settles");

            var second = StartNext(batch);
            Assert.Equal(2, batch.CurrentBatch);
            Assert.Equal("PC05,PC06,PC07,PC08", string.Join(",", second.Select(d => d.Computer)), "offline PC04 does not stall batch 2");
            Assert.Equal(0, StartNext(batch, BatchNow.AddMinutes(9)).Length, "PC04 not due yet");
            Assert.Equal("PC04", StartNext(batch, BatchNow.AddMinutes(10)).Single().Computer, "offline PC04 retries when due");
            Batch.End(first[3], ExitCode.Ok, false, BatchNow.AddMinutes(10));

            Assert.Equal(0, StartNext(batch, BatchNow.AddMinutes(10)).Length, "batch 3 waits while batch 2 is active");
            foreach (var device in second) Batch.End(device, ExitCode.RestartRequired, true, BatchNow.AddMinutes(10));
            var third = StartNext(batch, BatchNow.AddMinutes(10));
            Assert.Equal(3, batch.CurrentBatch);
            Assert.Equal("PC09,PC10", string.Join(",", third.Select(d => d.Computer)), "batch 3 starts the rest");
            Assert.True(batch.Summary().StartsWith("Batch 3 of 3 (10 devices):"), batch.Summary());

            var large = BatchOf(60);
            Assert.Equal(Batch.MaxDevices, large.BatchSize);
            Assert.Equal(2, large.BatchCount);
            Assert.Equal(1, large.CurrentBatch);
        }

        public static void BatchSupportsCustomPilotCountAndManualPilot()
        {
            var names = Enumerable.Range(1, 10).Select(i => "PC" + i.ToString("00")).ToList();

            var custom = new Batch(names, testFirst: true, isoOnShare: false, pilotCount: 5);
            Assert.Equal(5, custom.PilotCount, "custom pilot count");
            Assert.True(custom.TestFirst && !custom.IsManualPilot, "automatic pilot of 5");
            Assert.Equal("PC01,PC02,PC03,PC04,PC05", string.Join(",", StartNext(custom).Select(d => d.Computer)), "5 devices start first");
            Assert.Equal(0, StartNext(custom).Length, "rest wait for pilot of 5");

            var clampedLow = new Batch(names, testFirst: true, isoOnShare: false, pilotCount: 0);
            Assert.Equal(1, clampedLow.PilotCount, "pilot count clamped at minimum 1");

            var clampedHigh = new Batch(names, testFirst: true, isoOnShare: false, pilotCount: 99);
            Assert.Equal(Batch.MaxDevices, clampedHigh.PilotCount, "pilot count clamped at maximum 50");
            Assert.True(!clampedHigh.TestFirst, "no pilot wait when all devices fit in pilotCount");

            var manual = new Batch(names, testFirst: false, isoOnShare: false, pilotCount: 5, manualPilot: new[] { "PC08", "PC03" });
            Assert.True(manual.IsManualPilot && manual.TestFirst, "manual pilot overrides pilotCount and enables wave 1");
            Assert.Equal(2, manual.PilotCount, "manual pilot uses exact chosen count");
            Assert.Equal(2, manual.BatchCount, "wave 1 pilot + wave 2 remainder");
            var wave1 = StartNext(manual);
            Assert.Equal("PC03,PC08", string.Join(",", wave1.Select(d => d.Computer)), "exact chosen pilot devices run in wave 1");
            Assert.Equal(0, StartNext(manual).Length, "remaining devices wait for manual pilot");
            Batch.End(wave1[0], ExitCode.Blocked, false, BatchNow);
            Assert.Equal(0, StartNext(manual).Length, "blocked manual pilot does not pull an unchosen replacement");
            Batch.End(wave1[1], ExitCode.RestartRequired, true, BatchNow);
            var wave2 = StartNext(manual);
            Assert.Equal(2, manual.CurrentBatch, "advances to wave 2 once manual pilot settles");
            Assert.True(wave2.All(d => d.Computer != "PC08" && d.Computer != "PC03"), "wave 2 contains remaining devices");
        }

        public static void BatchDeviceWordsRespectNoRestartAndUpdateLane()
        {
            var noRestartResume = new BatchDevice { Computer = "PC01", State = BatchState.NeedsRestart, Resumes = true, NoRestart = true };
            Assert.Equal("Waiting for a restart before continuing", noRestartResume.Words, "NoRestart + Resumes wording");

            var autoRestartResume = new BatchDevice { Computer = "PC02", State = BatchState.NeedsRestart, Resumes = true, NoRestart = false };
            Assert.Equal("Restarts for its repairs when no user is signed in, then goes on", autoRestartResume.Words, "auto-restart + Resumes wording");

            var updateBatch = new Batch(new[] { "PC01", "PC02" }, testFirst: false, isoOnShare: false, isUpdate: true);
            var started = StartNext(updateBatch);
            Step(started[0], "Install updates");
            Assert.True(updateBatch.Summary().Contains("1 updating"), "update lane summary uses 'updating': " + updateBatch.Summary());

            var updateReady = new BatchDevice { Computer = "PC01", State = BatchState.Ready, IsUpdate = true };
            Assert.Equal("Updates are ready; restarts to continue", updateReady.Words, "update ready wording");
            var updateRestart = new BatchDevice { Computer = "PC02", State = BatchState.NeedsRestart, IsUpdate = true };
            Assert.Equal("Needs a restart before the update. Restart it, then start its update again.", updateRestart.Words, "update needs restart wording");
            var updateBlocked = new BatchDevice { Computer = "PC03", State = BatchState.Blocked, IsUpdate = true };
            Assert.Equal("Can't update yet", updateBlocked.Words, "update blocked wording");
            var updateStopped = new BatchDevice { Computer = "PC04", State = BatchState.Stopped, IsUpdate = true };
            Assert.Equal("Stopped before the update started", updateStopped.Words, "update stopped wording");
            Batch.End(started[1], ExitCode.Cancelled, true, BatchNow);
            Assert.Equal("The update continues on the device", started[1].Words, "update cancelled while underway wording");
        }

        public static void BatchProcessesGetTheSameRunWithoutThePassword()
        {
            var o = CommandLine.Parse(new[] { "upgrade", "/ISO", @"D:\w11.iso", "/Target", "Win11", "/Computer", "PC01,PC02", "/User", @"CORP\it", "/ResultShare", @"D:\Results" });
            o.RemotePassword = "secret";
            var args = RemoteRun.LauncherArgs(o, "PC02");
            Assert.True(!args.Contains("secret"), "not on the command line");
            var one = CommandLine.Parse(args.ToArray());
            Assert.Equal(null, one.Error);
            Assert.True(one.Computer == "PC02" && one.Yes && one.Silent && one.Target == Target.Win11 && one.RemoteUser == @"CORP\it" && one.ResultShare == @"D:\Results", "one device, unattended");
        }

        public static void TheRestartWaitsForTheLogs()
        {
            Assert.True(!RemoteRun.HoldsRestart(null, BatchNow), "nobody copies logs");
            Assert.True(RemoteRun.HoldsRestart(BatchNow.AddMinutes(-5), BatchNow), "the first look, five minutes after Setup, while they're still being copied");
            Assert.True(!RemoteRun.HoldsRestart(BatchNow.AddMinutes(-65), BatchNow), "the next one: the launcher is gone");
        }

        public static void OnlyAnUnchangedFirewallRuleIsSwitchedOnAgain()
        {
            // Windows 10 22H2 and Windows 11 26H2, from a device.
            const string before = "v2.30|Action=Allow|Active=TRUE|Dir=In|Protocol=6|Profile=Private|Profile=Public|LPort=445|RA4=LocalSubnet|RA6=LocalSubnet|App=System|Name=@FirewallAPI.dll,-28511|";
            const string after = "v2.33|Action=Allow|Active=FALSE|Dir=In|Protocol=6|Profile=Private|Profile=Public|LPort=445|RA4=LocalSubnet|RA6=LocalSubnet|App=System|Name=@FirewallAPI.dll,-28511|";
            Assert.True(FirewallRule.OnlySwitchedOff(before, after), "only switched off");
            Assert.True(!FirewallRule.OnlySwitchedOff(before.Replace("RA4=LocalSubnet", "RA4=10.1.1.5"), after), "it allowed one address only: on again, it would allow the subnet");
            Assert.True(!FirewallRule.OnlySwitchedOff(before.Replace("TRUE", "FALSE"), after), "it was off before");
            Assert.True(!FirewallRule.OnlySwitchedOff(before, before), "still on");
            Assert.True(!FirewallRule.OnlySwitchedOff(before, null), "gone");
        }
    }
}
