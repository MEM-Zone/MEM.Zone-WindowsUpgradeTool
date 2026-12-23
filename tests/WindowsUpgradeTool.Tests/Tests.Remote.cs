using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Tests
{
    public static partial class Tests
    {
        public static void RemoteRunNeedsAShareAndAnotherComputer()
        {
            Options Parse(params string[] args) => CommandLine.Parse(args);
            Assert.Equal(null, Parse("upgrade", "/ISO", @"\\srv\deploy\w10.iso", "/Computer", "PC01").Error, "share and device");
            Assert.Equal("PC01", RemoteRun.Computer(@"\\PC01"), "UNC-style name");
            Assert.Equal("pc01.corp.example", RemoteRun.Computer("pc01.corp.example"), "DNS name");
            Assert.Equal(null, RemoteRun.Computer("PC 01"), "no spaces");
            Assert.Equal(null, Parse("upgrade", "/ISO", @"D:\w10.iso", "/Computer", "PC01").Error, "a local ISO is copied there");
            Assert.True(Parse("upgrade", "/ISO", @"D:\media", "/Computer", "PC01").Error.Contains("share"), "a local folder isn't");
            Assert.True(Parse("upgrade", "/ISO", @"\\srv\deploy\w10.iso", "/Computer", "localhost").Error != null, "not this computer");
            Assert.True(Parse("upgrade", "/ISO", @"\\srv\deploy\w10.iso", "/Computer", Environment.MachineName).Error != null, "not this computer by name");
            Assert.Equal(null, Parse("esu", "/Computer", "PC01").Error, "esu remote allowed");
            Assert.Equal(null, Parse("cleanup", "/IncludeRollback", "/Computer", "PC01").Error, "cleanup /IncludeRollback remote allowed");
            Assert.Equal(null, Parse("confirm", "/Computer", "PC01").Error, "confirm remote allowed");
            Assert.Equal(null, Parse("repair", "/Computer", "PC01").Error, "repair remote allowed");
            Assert.Equal(null, Parse("remote-restart", "/Computer", "PC01").Error, "remote-restart allowed");
            Assert.True(Parse("patch-iso", "/ISO", "a.iso", "/Out", "o", "/Computer", "PC01").Error != null, "patch-iso cannot run remotely");
            Assert.True(Parse("upgrade", "/ISO", @"\\srv\deploy\w10.iso", "/ReflectDrivers", @"C:\drivers", "/Computer", "PC01").Error != null,
                "drivers from a share too");
        }

        public static void RemoteRunPassesTheOptionsUnattended()
        {
            var o = CommandLine.Parse(new[] { "upgrade", "/ISO", @"\\srv\deploy\w11.iso", "/Target", "Win11", "/ProKey", "QQQQQ-WWWWW-EEEEE-RRRRR-TTTTT",
                "/SkipChecks", "/IgnoreFailedChecks", "/NoRestart", "/Computer", "PC01" });
            var args = RemoteRun.DeviceArgs(o);
            Assert.Equal(@"upgrade /ISO \\srv\deploy\w11.iso /Target Win11 /ProKey QQQQQ-WWWWW-EEEEE-RRRRR-TTTTT /NoResultShare /SkipChecks /IgnoreFailedChecks /NoRestart /Yes /Silent",
                string.Join(" ", args));
            Assert.True(!args.Contains("/Computer"), "the device runs it itself");
            Assert.Equal(@"C:\ProgramData\WindowsUpgradeTool\Media\w11.iso", RemoteRun.DeviceArgs(o, @"C:\ProgramData\WindowsUpgradeTool\Media\w11.iso")[2],
                "a copied ISO is read where it was put");
            o.ResultShare = @"\\ADMIN01\Upgrade\Results";
            Assert.True(string.Join(" ", RemoteRun.DeviceArgs(o)).Contains(@"/ResultShare \\ADMIN01\Upgrade\Results"), "the device reports where the launcher reads");
            var parsed = CommandLine.Parse(args.ToArray());
            Assert.Equal(null, parsed.Error, "the device parses it");
            Assert.Equal(null, parsed.Computer, "no loop");
            Assert.True(!RemoteRun.Join(Secrets.MaskArgs(args.ToArray())).Contains("WWWWW"), "the key stays out of the launcher's log");
            Assert.Equal("check", string.Join(",", RemoteRun.StartArgs(new[] { RemoteRun.ServiceName, "check" }, out var from)), "the SCM's name goes");
            Assert.Equal(null, from, "no origin given");
            Assert.Equal("check", string.Join(",", RemoteRun.StartArgs(new[] { "check" }, out _)), "already without it");
            Assert.Equal("upgrade,/ISO,x.iso", string.Join(",", RemoteRun.StartArgs(new[] { RemoteRun.ServiceName, "/From", "ADMIN01", "upgrade", "/ISO", "x.iso" }, out from)),
                "the launcher's name isn't the tool's");
            Assert.Equal("ADMIN01", from);
        }

        public static void RemoteRunConnectsAsAnotherAccount()
        {
            var o = CommandLine.Parse(new[] { "upgrade", "/ISO", @"\\srv\deploy\w10.iso", "/Computer", "PC01", "/User", @"CORP\itadmin" });
            Assert.Equal(null, o.Error, "domain account");
            Assert.Equal(@"CORP\itadmin", o.RemoteUser);
            Assert.Equal(null, o.RemotePassword, "never from the command line");
            Assert.True(!RemoteRun.DeviceArgs(o).Contains("/User"), "the device runs as SYSTEM");
            Assert.True(RemoteRun.SplitAccount(@"CORP\itadmin", out var user, out var domain) && user == "itadmin" && domain == "CORP", "DOMAIN\\user");
            Assert.True(RemoteRun.SplitAccount("itadmin@corp.example", out user, out domain) && user == "itadmin@corp.example" && domain == null, "user@domain");
            Assert.True(!RemoteRun.SplitAccount("itadmin", out _, out _), "a bare name is ambiguous on another device");
            Assert.True(!RemoteRun.SplitAccount(@"CORP\", out _, out _), "no user");
            Assert.True(CommandLine.Parse(new[] { "upgrade", "/ISO", @"\\srv\deploy\w10.iso", "/Computer", "PC01", "/User", "itadmin" }).Error != null, "format");
            Assert.True(CommandLine.Parse(new[] { "upgrade", "/ISO", "a.iso", "/User", @"CORP\itadmin" }).Error != null, "only with /Computer");
        }

        public static void RemoteEventsRoundTrip()
        {
            var line = RemoteEvents.Line(new RemoteEvent { Kind = RemoteEvents.Step, Text = "Check the disk » C:\nnext", Number = 3 });
            Assert.True(line.StartsWith(RemoteEvents.Prefix) && !line.Contains("\n"), "one line: " + line);
            var back = RemoteEvents.Parse(line);
            Assert.Equal("Check the disk » C:\nnext", back.Text, "text with a newline and a non-ASCII mark");
            Assert.Equal(3, back.Number.Value);
            var plan = RemoteEvents.Parse(RemoteEvents.Line(new RemoteEvent { Kind = RemoteEvents.Plan, Steps = new List<string> { "Open the media", "Check the device" } }));
            Assert.Equal("Open the media,Check the device", string.Join(",", plan.Steps));
            Assert.Equal(0, RemoteEvents.Parse(RemoteEvents.Line(new RemoteEvent { Kind = RemoteEvents.Progress, Text = "SHA-256", Number = 0 })).Number.Value, "0% isn't dropped");
            var when = new DateTime(2026, 12, 9, 15, 43, 1, DateTimeKind.Utc);
            var dated = RemoteEvents.Parse(RemoteEvents.Line(new RemoteEvent { Kind = RemoteEvents.Message, Text = "Running Setup", Utc = when.ToString("o") }));
            Assert.Equal(when.ToLocalTime(), dated.Local.Value, "a replayed line keeps the device's time");
            Assert.Equal(null, back.Local, "older events have no time");
            Assert.Equal(null, RemoteEvents.Parse("Unhandled exception: boom"), "plain text stays text");
            Assert.Equal(null, RemoteEvents.Parse(RemoteEvents.Prefix + "{\"k\":\"s\",\"t\":\"cut sh"), "a line cut short");
        }

        public static void RemoteRunQuotesLikeWindows()
        {
            Assert.Equal(@"\\srv\share\a.iso", RemoteRun.Quote(@"\\srv\share\a.iso"), "nothing to quote");
            Assert.Equal("\"\"", RemoteRun.Quote(""), "empty");
            Assert.Equal("\"a b\"", RemoteRun.Quote("a b"), "space");
            Assert.Equal("\"C:\\Program Files\\\\\"", RemoteRun.Quote(@"C:\Program Files\"), "trailing backslash doubled");
            Assert.Equal("\"say \\\"hi\\\"\"", RemoteRun.Quote("say \"hi\""), "quotes escaped");
            Assert.Equal("\"a\\\\\\\"b\"", RemoteRun.Quote("a\\\"b"), "backslash before a quote");
        }

        public static void RemoteRestartArgsAndPreservedOutput()
        {
            var args = RemoteRun.RestartArgs(120, "Restarting...");
            Assert.Equal(3, args.Length, "restart arg count");
            Assert.Equal(RemoteRun.RestartVerb, args[0], "restart verb");
            Assert.Equal("120", args[1], "restart delay");
            Assert.Equal("Restarting...", args[2], "restart message");

            var noMessage = RemoteRun.RestartArgs(120, null);
            Assert.Equal(3, noMessage.Length, "restart arg count without message");
            Assert.Equal(RemoteRun.RestartVerb, noMessage[0], "restart verb without message");
            Assert.Equal("120", noMessage[1], "restart delay without message");
            Assert.Equal("", noMessage[2], "null message becomes empty");

            Assert.True(RemoteRun.PreservesRunOutput(new[] { "finish" }), "finish preserves run output");
            Assert.True(RemoteRun.PreservesRunOutput(new[] { "FINISH", "/Yes", "/Silent" }), "FINISH preserves run output");
            Assert.True(RemoteRun.PreservesRunOutput(new[] { "resume", "/Yes", "/Silent" }), "resume preserves run output");
            Assert.True(RemoteRun.PreservesRunOutput(new[] { RemoteRun.RestartVerb, "120", "msg" }), "remote-restart preserves run output");
            Assert.True(!RemoteRun.PreservesRunOutput(new[] { "upgrade", "/ISO", "x.iso" }), "upgrade does not preserve run output");
            Assert.True(!RemoteRun.PreservesRunOutput(new[] { "check", "/ISO", "x.iso" }), "check does not preserve run output");
            Assert.True(!RemoteRun.PreservesRunOutput(new string[0]), "empty args do not preserve run output");
            Assert.True(!RemoteRun.PreservesRunOutput(null), "null args do not preserve run output");

            Assert.Equal(null, CommandLine.Validate(new Options { Command = Command.Remote, RestartRemote = true, Computer = "PC01" }),
                "remote restart allowed without /ISO");
            Assert.True(RemoteRun.IsThisComputer("localhost", "ADMIN01"), "localhost is this computer");
            Assert.True(RemoteRun.IsThisComputer("ADMIN01.corp.local", "ADMIN01"), "FQDN matching short name is this computer");
            Assert.True(!RemoteRun.IsThisComputer("PC01", "ADMIN01"), "other computer is not this computer");
            Assert.True(CommandLine.Validate(new Options { Command = Command.Remote, RestartRemote = true, Computer = "localhost" }) != null,
                "remote restart rejects localhost");
            Assert.True(CommandLine.Validate(new Options { Command = Command.Remote, RestartRemote = true, Computer = Environment.MachineName }) != null,
                "remote restart rejects this computer by name");
        }

        public static void LogLinesFindsLastRunWithBomAndCrlf()
        {
            var run1 = "2026-12-21 10:00:00 [DEBUG] Windows Upgrade Tool 3.35";
            var run1Body = "2026-12-21 10:00:01 [INFO] Check";
            var run1End = @"2026-12-21 10:00:05 [DEBUG] Log: C:\ProgramData\WindowsUpgradeTool\Logs\WindowsUpgradeTool.log";
            var run2 = "2026-12-21 11:00:00 [DEBUG] Windows Upgrade Tool 3.35";
            var run2Body = "2026-12-21 11:00:02 [INFO] Upgrade";
            var run2End = @"2026-12-21 11:05:00 [DEBUG] Log: C:\ProgramData\WindowsUpgradeTool\Logs\WindowsUpgradeTool.log";
            var run3 = "2026-12-21 12:00:00 [DEBUG] Windows Upgrade Tool 3.35";
            var run3Body = "2026-12-21 12:00:03 [INFO] Running Setup";

            byte[] WithBom(params string[] lines)
            {
                var bom = new byte[] { 0xEF, 0xBB, 0xBF };
                var body = Encoding.UTF8.GetBytes(string.Join("\r\n", lines) + "\r\n");
                return bom.Concat(body).ToArray();
            }

            var finishedLines = new[] { run1, run1Body, run1End, run2, run2Body, run2End };
            Assert.Equal(3, LogLines.LastRunLine(finishedLines, out var finished), "last finished run line");
            Assert.True(finished, "last run ended with Log: marker");

            var finishedBytes = WithBom(finishedLines);
            var expectedFinishedOffset = 3L + Encoding.UTF8.GetByteCount(string.Join("\r\n", new[] { run1, run1Body, run1End }) + "\r\n");
            Assert.Equal(expectedFinishedOffset, LogLines.LastRunOffset(finishedBytes, out finished), "last finished run byte offset with BOM+CRLF");
            Assert.True(finished, "byte offset scan sees closing Log: marker");

            var activeLines = new[] { run1, run1Body, run1End, run2, run2Body, run2End, run3, run3Body };
            Assert.Equal(6, LogLines.LastRunLine(activeLines, out finished), "active run line");
            Assert.True(!finished, "active run has no closing Log: marker");

            var activeBytes = WithBom(activeLines);
            var expectedActiveOffset = 3L + Encoding.UTF8.GetByteCount(string.Join("\r\n", finishedLines) + "\r\n");
            Assert.Equal(expectedActiveOffset, LogLines.LastRunOffset(activeBytes, out finished), "active run byte offset with BOM+CRLF");
            Assert.True(!finished, "byte offset scan sees active run");

            // BOM on line 0 is skipped so the timestamp matches for sinceLocal.
            var singleRunBytes = WithBom(run1, run1Body);
            Assert.Equal(3L, LogLines.LastRunOffset(singleRunBytes, out finished, new DateTime(2026, 12, 21, 10, 1, 0)),
                "BOM skipped before timestamp match");
            Assert.True(!finished, "single active run not finished");

            // sinceLocal selects the run at/after the timestamp (with 2-minute skew), and falls back cleanly.
            var skewedLines = new[]
            {
                run1, run1End,
                run2, run2Body,
                "2026-12-21 10:30:00 [DEBUG] Windows Upgrade Tool 3.35",
            };
            Assert.Equal(2, LogLines.LastRunLine(skewedLines, out finished, new DateTime(2026, 12, 21, 11, 1, 0)),
                "sinceLocal selects run within 2-minute skew over older clock line");
            Assert.True(!finished, "selected run has no closing Log: marker");
            Assert.Equal(4, LogLines.LastRunLine(skewedLines, out finished, new DateTime(2026, 12, 21, 15, 0, 0)),
                "sinceLocal past all headers falls back to last header");
            Assert.True(!finished, "fallback run has no closing Log: marker");
            Assert.Equal(6, LogLines.LastRunLine(activeLines, out finished, new DateTime(2026, 12, 21, 11, 59, 0)),
                "sinceLocal selects run at or after timestamp");
            Assert.True(!finished, "selected active run not finished");

            var noHeader = new[] { "2026-12-21 10:00:00 [INFO] Hello", run1End };
            Assert.Equal(-1, LogLines.LastRunLine(noHeader, out finished), "log without run header");
            Assert.True(!finished, "no header is not finished");
            Assert.Equal(-1L, LogLines.LastRunOffset(WithBom(noHeader), out finished), "offset scan without run header");
            Assert.True(!finished, "offset scan with no header is not finished");
            Assert.Equal(-1, LogLines.LastRunLine(null, out finished), "null lines");
            Assert.True(!finished, "null lines not finished");
            Assert.Equal(-1L, LogLines.LastRunOffset(new byte[0], out finished), "empty bytes");
            Assert.True(!finished, "empty bytes not finished");
            Assert.Equal(-1L, LogLines.LastRunOffset(null, out finished), "null bytes");
            Assert.True(!finished, "null bytes not finished");
        }

        public static void OtherOperatorShareAndNoResultShare()
        {
            const string otherShare = @"\\WPRDBES4JD0127\WindowsUpgradeTool$\Results";
            Assert.True(RemoteRun.IsOtherOperatorShare(otherShare, "PC_B", @"C:\Tools\WindowsUpgradeTool.exe"),
                "another operator's WindowsUpgradeTool$ share when run locally");
            Assert.True(!RemoteRun.IsOtherOperatorShare(otherShare, "WPRDBES4JD0127", @"C:\Tools\WindowsUpgradeTool.exe"),
                "this computer's own share");
            Assert.True(!RemoteRun.IsOtherOperatorShare(otherShare, "PC_B", @"\\WPRDBES4JD0127\WindowsUpgradeTool$\WindowsUpgradeTool.exe"),
                "launched directly from that share");
            Assert.True(!RemoteRun.IsOtherOperatorShare(@"\\fileserver\OSUpgrades\Results", "PC_B", @"C:\Tools\WindowsUpgradeTool.exe"),
                "central corporate share is allowed");
            Assert.True(!RemoteRun.IsOtherOperatorShare(otherShare, "WPRDBES4JD0127.corp.local", @"C:\Tools\WindowsUpgradeTool.exe"),
                "FQDN matching this computer's own share");
            Assert.True(RemoteRun.IsOtherOperatorShare(otherShare, "PC_B", @"\\WPRDBES4JD0127\WindowsUpgradeTool$2\WindowsUpgradeTool.exe"),
                "share name prefix collision is still another operator's share");
            Assert.True(!RemoteRun.IsOtherOperatorShare(@"C:\ProgramData\WindowsUpgradeTool\Results", "PC_B", @"C:\Tools\WindowsUpgradeTool.exe"),
                "local folder is not another operator's share");
            Assert.True(!RemoteRun.IsOtherOperatorShare(null, "PC_B", @"C:\Tools\WindowsUpgradeTool.exe"),
                "null share is not another operator's share");

            var nullShare = CommandLine.Parse(new[] { "upgrade", "/ISO", @"C:\w10.iso", "/Computer", "PC01" });
            var nullShareArgs = RemoteRun.DeviceArgs(nullShare);
            Assert.True(nullShareArgs.Contains("/NoResultShare") && !nullShareArgs.Contains("/ResultShare"),
                "DeviceArgs passes /NoResultShare when ResultShare is null");

            var localShare = CommandLine.Parse(new[] { "upgrade", "/ISO", @"C:\w10.iso", "/Computer", "PC01", "/ResultShare", @"C:\ProgramData\WindowsUpgradeTool\Results" });
            var localShareArgs = RemoteRun.DeviceArgs(localShare);
            Assert.True(localShareArgs.Contains("/NoResultShare") && !localShareArgs.Contains("/ResultShare"),
                "DeviceArgs passes /NoResultShare when ResultShare is a local folder");

            var uncShare = CommandLine.Parse(new[] { "upgrade", "/ISO", @"C:\w10.iso", "/Computer", "PC01", "/ResultShare", @"\\server\Results" });
            var uncShareArgs = RemoteRun.DeviceArgs(uncShare);
            Assert.True(uncShareArgs.Contains("/ResultShare") && uncShareArgs.Contains(@"\\server\Results") && !uncShareArgs.Contains("/NoResultShare"),
                "DeviceArgs passes /ResultShare without /NoResultShare when ResultShare is a UNC share");

            var noShareFlag = CommandLine.Parse(new[] { "upgrade", "/ISO", @"C:\w10.iso", "/NoResultShare" });
            Assert.Equal(null, noShareFlag.Error, "/NoResultShare parses cleanly");
            Assert.True(noShareFlag.NoResultShare, "/NoResultShare sets Options.NoResultShare");

            var noShareLower = CommandLine.Parse(new[] { "upgrade", "/ISO", @"C:\w10.iso", "/noresultshare" });
            Assert.Equal(null, noShareLower.Error, "/noresultshare parses cleanly");
            Assert.True(noShareLower.NoResultShare, "/noresultshare is case-insensitive");

            var launcherArgs = RemoteRun.LauncherArgs(localShare, "PC01");
            Assert.True(!launcherArgs.Contains("/NoResultShare") && launcherArgs.Contains("/ResultShare") && launcherArgs.Contains(@"C:\ProgramData\WindowsUpgradeTool\Results"),
                "LauncherArgs keeps local /ResultShare without /NoResultShare");
        }

        public static void RemoteDeviceArgsForCleanupEsuAndResultsCopyTo()
        {
            var cleanup = CommandLine.Parse(new[] { "cleanup", "/IncludeRollback", "/Computer", "PC01" });
            Assert.Equal(null, cleanup.Error, "cleanup /IncludeRollback /Computer parses cleanly");
            var cleanupArgs = RemoteRun.DeviceArgs(cleanup);
            Assert.True(cleanupArgs.Contains("cleanup") && cleanupArgs.Contains("/IncludeRollback") && !cleanupArgs.Contains("/ISO"),
                "cleanup DeviceArgs passes /IncludeRollback without /ISO");

            var esu = CommandLine.Parse(new[] { "esu", "/ISO", @"\\srv\deploy\w10.iso", "/NoCatalog", "/NoDotNet", "/EsuYear", "2", "/Computer", "PC01" });
            Assert.Equal(null, esu.Error, "esu /NoCatalog /NoDotNet /Computer parses cleanly");
            var esuArgs = RemoteRun.DeviceArgs(esu);
            Assert.True(esuArgs.Contains("esu") && esuArgs.Contains("/NoCatalog") && esuArgs.Contains("/NoDotNet")
                && esuArgs.Contains("/EsuYear") && esuArgs.Contains("2"),
                "esu DeviceArgs preserves /NoCatalog, /NoDotNet, and /EsuYear");

            var copyTo = CommandLine.Parse(new[] { "upgrade", "/ISO", @"D:\w11.iso", "/Computer", "PC01,PC02", "/ResultsCopyTo", @"D:\SharedCopy" });
            Assert.Equal(null, copyTo.Error, "/ResultsCopyTo parses cleanly");
            var launcherArgs = RemoteRun.LauncherArgs(copyTo, "PC02");
            int idx = launcherArgs.IndexOf("/ResultsCopyTo");
            Assert.True(idx >= 0 && idx + 1 < launcherArgs.Count && launcherArgs[idx + 1] == @"D:\SharedCopy",
                "LauncherArgs preserves /ResultsCopyTo and its folder path");

            var esuPinned = CommandLine.Parse(new[] { "esu", "/UpdateMonth", "2026-03", "/Computer", "PC01" });
            Assert.Equal(null, esuPinned.Error, "esu /UpdateMonth /Computer parses cleanly");
            var esuPinnedArgs = RemoteRun.DeviceArgs(esuPinned);
            int monthIdx = esuPinnedArgs.IndexOf("/UpdateMonth");
            Assert.True(monthIdx >= 0 && monthIdx + 1 < esuPinnedArgs.Count && esuPinnedArgs[monthIdx + 1] == "2026-03",
                "esu DeviceArgs emits /UpdateMonth 2026-03");

            var upgradeOnline = CommandLine.Parse(new[] { "upgrade", "/ISO", @"\\srv\deploy\w10.iso", "/OnlineUpdates", "/UpdateMonth", "2026-03", "/NoDotNet", "/Computer", "PC01" });
            Assert.Equal(null, upgradeOnline.Error, "upgrade /OnlineUpdates /UpdateMonth /NoDotNet /Computer parses cleanly");
            var upgradeOnlineArgs = RemoteRun.DeviceArgs(upgradeOnline);
            int upMonthIdx = upgradeOnlineArgs.IndexOf("/UpdateMonth");
            Assert.True(upgradeOnlineArgs.Contains("/OnlineUpdates") && upgradeOnlineArgs.Contains("/NoDotNet")
                && upMonthIdx >= 0 && upMonthIdx + 1 < upgradeOnlineArgs.Count && upgradeOnlineArgs[upMonthIdx + 1] == "2026-03",
                "upgrade DeviceArgs emits /OnlineUpdates, /NoDotNet, and /UpdateMonth 2026-03 for Win10");

            var upgradeOnlineWin11 = new Options
            {
                Command = Command.Upgrade,
                Iso = @"\\srv\deploy\w11.iso",
                Target = Target.Win11,
                OnlineUpdates = true,
                UpdateMonth = "2026-03",
                Computer = "PC01",
            };
            var upgradeOnlineWin11Args = RemoteRun.DeviceArgs(upgradeOnlineWin11);
            Assert.True(upgradeOnlineWin11Args.Contains("/OnlineUpdates") && !upgradeOnlineWin11Args.Contains("/UpdateMonth"),
                "upgrade DeviceArgs emits /OnlineUpdates and omits /UpdateMonth for Win11");

            Assert.True(RemoteRun.IsShareOnThisComputer(@"\\ADMIN01\WindowsUpgradeTool$\Results", "ADMIN01"),
                "short name matches this computer");
            Assert.True(RemoteRun.IsShareOnThisComputer(@"\\admin01.corp.local\WindowsUpgradeTool$\Results", "ADMIN01"),
                "FQDN matches short name case-insensitively");
            Assert.True(RemoteRun.IsShareOnThisComputer(@"\\ADMIN01\WindowsUpgradeTool$\Results", "admin01.corp.local"),
                "short host matches FQDN case-insensitively");
            Assert.True(!RemoteRun.IsShareOnThisComputer(@"\\FILESRV01\OSUpgrades\Results", "ADMIN01"),
                "non-matching host returns false");
            Assert.True(!RemoteRun.IsShareOnThisComputer(@"C:\ProgramData\WindowsUpgradeTool\Results", "ADMIN01"),
                "local path returns false");
        }

        public static void RemoteRestartIsolationAndAssessment()
        {
            Assert.True(RemoteRun.IsRestartCall(RemoteRun.RestartArgs(120, "msg")), "RestartArgs is a restart call");
            Assert.True(!RemoteRun.IsRestartCall(new[] { "upgrade", "/ISO", "x.iso" }), "upgrade is not a restart call");
            Assert.True(!RemoteRun.IsRestartCall(new[] { "finish" }), "finish is not a restart call");
            Assert.True(!RemoteRun.IsRestartCall(new[] { "resume" }), "resume is not a restart call");
            Assert.True(!RemoteRun.IsRestartCall(null), "null is not a restart call");
            Assert.True(!RemoteRun.IsRestartCall(new string[0]), "empty is not a restart call");

            Assert.Equal("restart.log", RemoteRun.RestartOutputFile, "restart output file name");
            Assert.True(!string.Equals(RemoteRun.RestartOutputFile, RemoteRun.OutputFile, StringComparison.OrdinalIgnoreCase),
                "restart output file differs from run output file");

            var now = new DateTime(2026, 12, 22, 14, 0, 0, DateTimeKind.Utc);
            var savedBoot = now.AddHours(-2);
            ResumePlan Plan(DateTime savedUtc, DateTime bootUtc, DateTime? continuedUtc = null, int restarts = 1) => new ResumePlan
            {
                Command = "Upgrade",
                SavedUtc = FinishPlanner.FormatUtc(savedUtc),
                BootUtc = FinishPlanner.FormatUtc(bootUtc),
                ContinuedUtc = continuedUtc.HasValue ? FinishPlanner.FormatUtc(continuedUtc.Value) : null,
                Restarts = restarts,
                Reason = "Windows servicing",
            };

            Assert.Equal(RemoteRestartKind.None, RemoteRestartCheck.Assess(null, savedBoot, now).Kind, "null plan");
            Assert.Equal(RemoteRestartKind.None, RemoteRestartCheck.Assess(Plan(now - ResumePlan.MaxAge - TimeSpan.FromMinutes(1), savedBoot), now, now).Kind, "expired plan");
            Assert.Equal(RemoteRestartKind.NotRebootedYet, RemoteRestartCheck.Assess(Plan(now.AddMinutes(-10), savedBoot), savedBoot.AddSeconds(90), now).Kind, "same boot within 2 minutes");
            Assert.Equal(RemoteRestartKind.RebootedWaitingToResume, RemoteRestartCheck.Assess(Plan(now.AddMinutes(-10), savedBoot), now.AddMinutes(-5), now, rebootStillPending: false).Kind, "rebooted and waiting to resume");
            Assert.Equal(RemoteRestartKind.RestartLoop, RemoteRestartCheck.Assess(Plan(now.AddMinutes(-10), savedBoot), now.AddMinutes(-5), now, rebootStillPending: true).Kind, "rebooted yet pending reboot persists");
            Assert.Equal(RemoteRestartKind.RebootedAndResumed, RemoteRestartCheck.Assess(Plan(now.AddMinutes(-20), savedBoot, now.AddMinutes(-5), restarts: 1), now.AddMinutes(-6), now, rebootStillPending: false).Kind, "rebooted and resumed once");
            Assert.Equal(RemoteRestartKind.RestartLoop, RemoteRestartCheck.Assess(Plan(now.AddMinutes(-20), savedBoot, now.AddMinutes(-5), restarts: 2), now.AddMinutes(-6), now, rebootStillPending: true).Kind, "resumed twice with pending reboot persists");

            var options = new Options
            {
                Command = Command.Upgrade,
                Iso = @"\\srv\deploy\w10.iso",
                Target = Target.Win10,
                OnlineUpdates = true,
                UpdateMonth = "2026-03",
                NoDotNet = true,
            };
            var resume = ResumePlan.From(options, "Windows servicing", unattended: true, now, savedBoot);
            Assert.True(resume.OnlineUpdates, "ResumePlan preserves OnlineUpdates");
            Assert.Equal("2026-03", resume.UpdateMonth, "ResumePlan preserves UpdateMonth");
            Assert.True(resume.NoDotNet, "ResumePlan preserves NoDotNet");

            var restored = resume.ToOptions();
            Assert.True(restored.OnlineUpdates, "ToOptions restores OnlineUpdates");
            Assert.Equal("2026-03", restored.UpdateMonth, "ToOptions restores UpdateMonth");
            Assert.True(restored.NoDotNet, "ToOptions restores NoDotNet");

            var defaultRestored = ResumePlan.From(new Options { Command = Command.Upgrade }, "Windows Update", unattended: false, now, savedBoot).ToOptions();
            Assert.True(!defaultRestored.OnlineUpdates, "default OnlineUpdates stays false");
            Assert.Equal(null, defaultRestored.UpdateMonth, "default UpdateMonth stays null");
            Assert.True(!defaultRestored.NoDotNet, "default NoDotNet stays false");
        }

        public static void RemoteLeftoversReportsNothingWhenCancelledWhileConnecting()
        {
            var leftovers = new RemoteLeftovers
            {
                Computer = "PC-01",
                CancelledWhileConnecting = true,
            };
            Assert.Equal(0, leftovers.Items().Count, "nothing left to clean up");
            var summary = leftovers.Summary();
            Assert.True(summary.Contains("PC-01"), "mentions computer name");
            Assert.True(summary.Contains("Nothing was copied or started"), "says nothing was copied or started");
            Assert.True(summary.Contains("nothing to clean up"), "says nothing to clean up");

            var followingConnect = new RemoteLeftovers
            {
                Computer = "PC-02",
                WasFollowingExisting = true,
                CancelledWhileConnecting = true,
            };
            Assert.True(followingConnect.Summary().Contains("nothing to clean up"), "following cancelled while connecting reports nothing to clean up");
        }

        public static void RemoteLeftoversListsPartialIsoToolAndService()
        {
            var leftovers = new RemoteLeftovers
            {
                Computer = "PC-03",
                DeviceWork = @"C:\ProgramData\WindowsUpgradeTool",
                WorkDirCreated = true,
                IsoPartialPath = @"C:\ProgramData\WindowsUpgradeTool\Media\win10.iso.partial",
                ToolCopied = true,
                ServiceMayBeRegistered = true,
            };
            var items = leftovers.Items();
            Assert.Equal(3, items.Count, "lists service, partial ISO, and copied exe");
            Assert.True(items[0].Contains(RemoteRun.ServiceName), "lists service name");
            Assert.True(items[1].Contains("win10.iso.partial"), "lists partial ISO");
            Assert.True(items[2].Contains(@"C:\ProgramData\WindowsUpgradeTool\Remote\WindowsUpgradeTool.exe"), "lists copied exe");
            var summary = leftovers.Summary();
            Assert.True(summary.Contains("Left to clean up"), "summary lists leftovers");
            Assert.True(summary.Contains("Stopped before the run started"), "states run never started");

            var dirOnly = new RemoteLeftovers
            {
                Computer = "PC-04",
                DeviceWork = @"C:\ProgramData\WindowsUpgradeTool",
                WorkDirCreated = true,
            };
            Assert.Equal(1, dirOnly.Items().Count, "lists created Remote dir");
            Assert.True(dirOnly.Items()[0].EndsWith(@"\Remote"), "names Remote folder");

            var copiedIso = new RemoteLeftovers
            {
                Computer = "PC-05",
                DeviceWork = @"C:\ProgramData\WindowsUpgradeTool",
                IsoCopiedPath = @"C:\ProgramData\WindowsUpgradeTool\Media\win10.iso",
                ServiceStarted = true,
                ServiceMayBeRegistered = true,
            };
            var startedSummary = copiedIso.Summary();
            Assert.True(startedSummary.Contains("may still continue"), "notes started run may continue");
            Assert.True(startedSummary.Contains("copied ISO"), "mentions copied ISO");

            var following = new RemoteLeftovers
            {
                Computer = "PC-06",
                DeviceWork = @"C:\ProgramData\WindowsUpgradeTool",
                WasFollowingExisting = true,
            };
            Assert.True(following.Summary().Contains("The run continues on the device"), "following reports run continues");
        }

        public static void OptionsCloneCopiesScalarAndListFields()
        {
            var original = new Options
            {
                Command = Command.Upgrade,
                Computer = "PC-09",
                Iso = @"\\srv\share\w10.iso",
                Target = Target.Win10,
                RemoteUser = @"CORP\admin",
                RemotePassword = "secret",
                OnlineUpdates = true,
                UpdateMonth = "2026-03",
                NoDotNet = true,
                Recheck = new List<string> { "disk" },
                Editions = new List<string> { "Professional" },
                EsuMaks = new List<string> { HomeKey },
            };
            var clone = original.Clone();
            Assert.Equal(original.Command, clone.Command, "command");
            Assert.Equal(original.Computer, clone.Computer, "computer");
            Assert.Equal(original.Iso, clone.Iso, "iso");
            Assert.Equal(original.Target, clone.Target, "target");
            Assert.Equal(original.RemoteUser, clone.RemoteUser, "remote user");
            Assert.Equal(original.RemotePassword, clone.RemotePassword, "remote password");
            Assert.Equal(original.OnlineUpdates, clone.OnlineUpdates, "online updates");
            Assert.Equal(original.UpdateMonth, clone.UpdateMonth, "update month");
            Assert.Equal(original.NoDotNet, clone.NoDotNet, "no dotnet");

            clone.Recheck.Add("tpm");
            clone.Editions.Add("Enterprise");
            clone.EsuMaks.Clear();
            Assert.Equal(1, original.Recheck.Count, "Recheck list cloned independently");
            Assert.Equal(1, original.Editions.Count, "Editions list cloned independently");
            Assert.Equal(1, original.EsuMaks.Count, "EsuMaks list cloned independently");
        }
    }
}
