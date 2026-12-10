using System;
using System.Collections.Generic;
using System.Linq;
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
            Assert.True(Parse("repair", "/Computer", "PC01").Error != null, "check, scan and upgrade only");
            Assert.True(Parse("upgrade", "/ISO", @"\\srv\deploy\w10.iso", "/ReflectDrivers", @"C:\drivers", "/Computer", "PC01").Error != null,
                "drivers from a share too");
        }

        public static void RemoteRunPassesTheOptionsUnattended()
        {
            var o = CommandLine.Parse(new[] { "upgrade", "/ISO", @"\\srv\deploy\w11.iso", "/Target", "Win11", "/ProKey", "QQQQQ-WWWWW-EEEEE-RRRRR-TTTTT",
                "/SkipChecks", "/IgnoreFailedChecks", "/NoRestart", "/Computer", "PC01" });
            var args = RemoteRun.DeviceArgs(o);
            Assert.Equal(@"upgrade /ISO \\srv\deploy\w11.iso /Target Win11 /ProKey QQQQQ-WWWWW-EEEEE-RRRRR-TTTTT /SkipChecks /IgnoreFailedChecks /NoRestart /Yes /Silent",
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
    }
}
