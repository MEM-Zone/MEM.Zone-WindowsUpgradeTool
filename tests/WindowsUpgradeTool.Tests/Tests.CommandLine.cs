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
    // Command line
    public static partial class Tests
    {
        public static void CommandLineParsing()
        {
            Assert.Equal(Command.Help, CommandLine.Parse(new string[0]).Command, "no args");
            var up = CommandLine.Parse(new[] { "upgrade", "/ISO", @"\\srv\share\w.iso", "/ProKey", HomeKey, "-Yes", "/TempDrive", "d:" });
            Assert.True(up.Error == null, "valid: " + up.Error);
            Assert.Equal(Command.Upgrade, up.Command, "command");
            Assert.Equal(@"\\srv\share\w.iso", up.Iso, "UNC iso");
            Assert.Equal("D", up.TempDrive, "temp drive");
            Assert.True(up.Yes, "yes");
            Assert.Equal(Command.Check, CommandLine.Parse(new[] { "/ISO", "w.iso" }).Command, "switches only → check");

            Assert.True(CommandLine.Parse(new[] { "check" }).Error.Contains("/ISO"), "ISO required");
            Assert.True(CommandLine.Parse(new[] { "upgrade", "/ISO" }).Error.Contains("needs a value"), "missing value");
            Assert.True(CommandLine.Parse(new[] { "upgrade", "/ISO", "a", "/TempDrive", "DD" }).Error != null, "bad drive");
            Assert.True(CommandLine.Parse(new[] { "bogus" }).Error.Contains("Unknown command"), "unknown command");
            Assert.True(CommandLine.Parse(new[] { "patch-iso", "/ISO", "a" }).Error.Contains("/Out"), "patch needs /Out");
            var refresh = CommandLine.Parse(new[] { "update-iso", "/ISO", "a.iso", "/Esu", "/EsuYear", "2", "/Updates" });
            Assert.True(refresh.Error == null && refresh.Command == Command.UpdateIso && refresh.Esu && refresh.Updates && refresh.EsuYear == 2, "update-iso with keys and updates");
            Assert.True(CommandLine.Parse(new[] { "update-iso", "/ISO", "a.iso" }).Error.Contains("/Esu, /Updates"), "update-iso needs something to do");
            Assert.True(CommandLine.Parse(new[] { "update-iso", "/Esu" }).Error.Contains("/ISO"), "update-iso needs /ISO");
            Assert.True(CommandLine.Parse(new[] { "update-iso", "/ISO", "a.iso", "/Esu", "/NoDotNet" }).Error.Contains("/Updates"), "update options need /Updates");
            Assert.True(CommandLine.Parse(new[] { "update-iso", "/ISO", "a.iso", "/Updates", "/NoCatalog" }).Error.Contains("/MsuFolder"), "no Catalog needs a folder");
            Assert.True(CommandLine.Parse(new[] { "patch-iso", "/ISO", "a", "/Out", "o", "/Updates" }).Error.Contains("update-iso"), "/Updates is update-iso's");
            var repair = CommandLine.Parse(new[] { "repair", "/TempDrive", "D", "/NoRestart" });
            Assert.True(repair.Error == null && repair.Command == Command.Repair && repair.TempDrive == "D", "repair on its own");
            Assert.True(CommandLine.Parse(new[] { "upgrade", "/ISO", "a.iso", "/SkipChecks" }).SkipChecks, "skip upgrade diagnostics");
            Assert.True(CommandLine.Parse(new[] { "check", "/ISO", "a.iso", "/ForceCheck" }).ForceCheck, "manually refresh device check");
            Assert.True(CommandLine.Parse(new[] { "check", "/ISO", "a.iso", "/SkipChecks" }).Error != null, "checks cannot skip themselves");
            Assert.True(CommandLine.Parse(new[] { "upgrade", "/ISO", "a.iso", "/ForceCheck", "/SkipChecks" }).Error != null, "conflicting switches");
            Assert.True(CommandLine.Parse(new[] { "upgrade", "/ISO", "a.iso", "/IgnoreFailedChecks" }).IgnoreFailedChecks, "upgrade anyway");
            Assert.True(CommandLine.Parse(new[] { "check", "/ISO", "a.iso", "/IgnoreFailedChecks" }).Error != null, "a check reports, it ignores nothing");
            Assert.True(CommandLine.Parse(new[] { "upgrade", "/ISO", "a.iso", "/SkipRepair" }).SkipRepair, "upgrade without the repair");
            Assert.True(CommandLine.Parse(new[] { "check", "/ISO", "a.iso", "/SkipRepair" }).Error.Contains("upgrade"), "/SkipRepair is upgrade's");
            var esu = CommandLine.Parse(new[] { "esu", "/EsuYear", "2", "/NoDotNet", "/Yes" });
            Assert.True(esu.Error == null && esu.Command == Command.Esu && esu.EsuYear == 2 && esu.NoDotNet, "esu needs no ISO and takes /EsuYear");
            Assert.True(CommandLine.Parse(new[] { "esu", "/ISO", "kit.iso" }).Error == null, "esu from a build");
            Assert.True(CommandLine.Parse(new[] { "patch-iso", "/ISO", "a", "/Out", "o", "/NoCatalog" }).Error.Contains("/MsuFolder"), "offline needs folder");
            Assert.True(CommandLine.Parse(new[] { "patch-iso", "/ISO", "a", "/Out", "o", "/EsuYear", "2" }).Error.Contains("/Esu"), "year needs /Esu");
            var patch = CommandLine.Parse(new[] { "patch-iso", "/ISO", "a", "/Out", "o", "/Esu", "/EsuYear", "3", "/ResultShare", @"\\srv\results" });
            Assert.True(patch.Error == null && patch.Esu && patch.EsuYear == 3, "patch options");

            Assert.Equal(Command.Confirm, CommandLine.Parse(new[] { "confirm", "/Yes" }).Command, "confirm");
            var goBack = CommandLine.Parse(new[] { "go-back", "/Yes" });
            Assert.True(goBack.Error == null && goBack.Command == Command.GoBack && goBack.Yes, "go-back is its own command, distinct from Setup's rollback hook");
            var enterpriseOnly = CommandLine.Parse(new[] { "patch-iso", "/ISO", "a", "/Out", "o", "/Editions", "enterprise" });
            Assert.Equal("Enterprise", string.Join(",", enterpriseOnly.Editions), "editions");
            Assert.True(CommandLine.Parse(new[] { "patch-iso", "/ISO", "a", "/Out", "o", "/Editions", "home" }).Error.Contains("/Editions"), "bad edition");
            Assert.Equal(RestartPolicy.AnyTime, CommandLine.Parse(new[] { "patch-iso", "/ISO", "a", "/Out", "o", "/Restarts", "anytime" }).Restarts, "restarts");
            Assert.True(CommandLine.Parse(new[] { "patch-iso", "/ISO", "a", "/Out", "o", "/Restarts", "later" }).Error.Contains("/Restarts"), "bad policy");
            var silent = CommandLine.Parse(new[] { "upgrade", "/ISO", "w.iso", "/Silent", "/Yes" });
            Assert.True(silent.Error == null && silent.Silent, "silent");
            Assert.True(CommandLine.Validate(new Options { Command = Command.PatchIso, Iso = "a" }).Contains("/Out"), "window shares the rules");
            Assert.True(CommandLine.Validate(new Options { Command = Command.Cleanup }) == null, "cleanup needs nothing");

            var cleanupRollback = CommandLine.Parse(new[] { "cleanup", "/IncludeRollback" });
            Assert.True(cleanupRollback.Error == null && cleanupRollback.Command == Command.Cleanup && cleanupRollback.IncludeRollback, "/IncludeRollback accepted on cleanup");
            Assert.True(CommandLine.Parse(new[] { "upgrade", "/ISO", "a.iso", "/IncludeRollback" }).Error.Contains("/IncludeRollback"), "/IncludeRollback rejected on upgrade");

            var copyTo = CommandLine.Parse(new[] { "upgrade", "/ISO", @"D:\w11.iso", "/Computer", "PC01", "/ResultsCopyTo", @"D:\Results" });
            Assert.True(copyTo.Error == null && copyTo.ResultsCopyTo == @"D:\Results", "/ResultsCopyTo parses cleanly");

            var remoteRestart = CommandLine.Parse(new[] { "remote-restart", "/Computer", "PC01" });
            Assert.True(remoteRestart.Error == null && remoteRestart.Command == Command.RemoteRestart && remoteRestart.Computer == "PC01", "remote-restart /Computer PC01 parses cleanly");
            Assert.True(CommandLine.Parse(new[] { "remote-restart" }).Error != null, "remote-restart requires /Computer");

            var esuMonth = CommandLine.Parse(new[] { "esu", "/UpdateMonth", "2026-03" });
            Assert.True(esuMonth.Error == null && esuMonth.UpdateMonth == "2026-03", "/UpdateMonth accepted on esu");
            var patchMonth = CommandLine.Parse(new[] { "patch-iso", "/ISO", "a.iso", "/Out", "o", "/UpdateMonth", "2026-03" });
            Assert.True(patchMonth.Error == null && patchMonth.UpdateMonth == "2026-03", "/UpdateMonth accepted on patch-iso");
            var updateIsoMonth = CommandLine.Parse(new[] { "update-iso", "/ISO", "a.iso", "/Updates", "/UpdateMonth", "2026-03" });
            Assert.True(updateIsoMonth.Error == null && updateIsoMonth.UpdateMonth == "2026-03", "/UpdateMonth accepted on update-iso");

            Assert.True(CommandLine.Parse(new[] { "upgrade", "/ISO", "a.iso", "/UpdateMonth", "2026-03" }).Error.Contains("/UpdateMonth"), "/UpdateMonth rejected on upgrade");
            Assert.True(CommandLine.Parse(new[] { "esu", "/NoCatalog", "/UpdateMonth", "2026-03" }).Error.Contains("/NoCatalog"), "/UpdateMonth rejected with /NoCatalog");
            Assert.True(CommandLine.Parse(new[] { "patch-iso", "/ISO", "a.iso", "/Out", "o", "/Target", "Win11", "/UpdateMonth", "2026-03" }).Error.Contains("Windows 10"), "/UpdateMonth rejected on patch-iso /Target Win11");
            Assert.True(CommandLine.Parse(new[] { "esu", "/UpdateMonth", "2025-09" }).Error.Contains("2025-10"), "/UpdateMonth rejects pre-baseline month 2025-09");

            var upgradeOnline = CommandLine.Parse(new[] { "upgrade", "/ISO", @"C:\a.iso", "/OnlineUpdates" });
            Assert.True(upgradeOnline.Error == null && upgradeOnline.OnlineUpdates, "upgrade /OnlineUpdates parses and validates");
            var upgradeOnlineMonth = CommandLine.Parse(new[] { "upgrade", "/ISO", @"C:\a.iso", "/OnlineUpdates", "/UpdateMonth", "2026-03" });
            Assert.True(upgradeOnlineMonth.Error == null && upgradeOnlineMonth.OnlineUpdates && upgradeOnlineMonth.UpdateMonth == "2026-03", "upgrade /OnlineUpdates /UpdateMonth 2026-03 parses and validates");
            Assert.True(CommandLine.Parse(new[] { "upgrade", "/ISO", @"C:\a.iso", "/UpdateMonth", "2026-03" }).Error.Contains("/OnlineUpdates"), "upgrade /UpdateMonth without /OnlineUpdates fails mentioning /OnlineUpdates");
            Assert.True(CommandLine.Parse(new[] { "upgrade", "/ISO", @"C:\a.iso", "/OnlineUpdates", "/Target", "Win11", "/UpdateMonth", "2026-03" }).Error.Contains("Windows 10"), "upgrade /OnlineUpdates /Target Win11 /UpdateMonth fails mentioning Windows 10");
            Assert.True(CommandLine.Parse(new[] { "esu", "/OnlineUpdates" }).Error.Contains("upgrade"), "esu /OnlineUpdates fails mentioning upgrade");
        }
    }
}
