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
    // prepare-win11: firmware rules and the prerequisite planner
    public static partial class Tests
    {
        private static FirmwareSetting Setting(string name, string current, params string[] allowed) =>
            new FirmwareSetting { Name = name, Current = current, Allowed = allowed.ToList() };

        private static FirmwareSnapshot Firmware(Vendor vendor, bool? passwordSet, params FirmwareSetting[] settings)
        {
            var fw = new FirmwareSnapshot { Vendor = vendor, Reachable = true, PasswordSet = passwordSet };
            foreach (var s in settings) fw.Settings[s.Name] = s;
            return fw;
        }

        private static Win11Facts Mbr() => Tweak(f => { f.Uefi = false; f.SystemDiskGpt = false; f.SecureBootCapable = false; f.SecureBootOn = null; });

        private static string Kinds(PrereqPlan plan) => string.Join(",", plan.Steps.Select(s => s.Kind));

        public static void VendorsAndFirmwareRules()
        {
            Assert.Equal(Vendor.Dell, Vendors.FromManufacturer("Dell Inc."), "Dell");
            Assert.Equal(Vendor.Hp, Vendors.FromManufacturer("Hewlett-Packard"), "HP old");
            Assert.Equal(Vendor.Hp, Vendors.FromManufacturer("HP"), "HP");
            Assert.Equal(Vendor.Lenovo, Vendors.FromManufacturer("LENOVO"), "Lenovo");
            Assert.Equal(Vendor.Unknown, Vendors.FromManufacturer("HPE-ish Contoso"), "not HP");

            var dell = Firmware(Vendor.Dell, false, Setting("TpmSecurity", "Disabled", "Disabled", "Enabled"), Setting("TpmActivation", "Disabled", "Disabled", "Enabled"));
            var first = FirmwareRules.Tpm(dell);
            Assert.True(first.Writes.Single().ToString() == "TpmSecurity = Enabled" && first.AgainAfterRestart, "Dell: security first, activation next run");
            dell.Settings["TpmSecurity"].Current = "Enabled";
            var second = FirmwareRules.Tpm(dell);
            Assert.True(second.Writes.Single().Name == "TpmActivation" && second.NeedsPasswordSet, "Dell activation needs an admin password set");

            var hp = Firmware(Vendor.Hp, false, Setting("TPM Device", "Hidden", "Hidden", "Available"), Setting("TPM State", "Disable", "Disable", "Enable"));
            Assert.Equal("TPM Device = Available|TPM State = Enable", string.Join("|", FirmwareRules.Tpm(hp).Writes), "HP: both in one run");
            var lenovo = Firmware(Vendor.Lenovo, false, Setting("SecurityChip", "Disable", "Disable", "Enable"));
            Assert.Equal("SecurityChip = Enable", FirmwareRules.Tpm(lenovo).Writes.Single().ToString(), "Lenovo fTPM picks Enable from what's allowed");
            Assert.True(!FirmwareRules.Tpm(Firmware(Vendor.Lenovo, false, Setting("SecurityChip", "Disable", "Disable"))).Ok, "no allowed on-value: refuse");

            var hpSecure = Firmware(Vendor.Hp, false, Setting(FirmwareRules.HpLegacyAndSecureBoot, "Legacy Support Enable and Secure Boot Disable",
                "Legacy Support Enable and Secure Boot Disable", FirmwareRules.HpUefiWithSecureBoot));
            Assert.Equal(FirmwareRules.HpUefiWithSecureBoot, FirmwareRules.HpUefi(hpSecure).Writes.Single().Value, "HP 2019 switch");
            Assert.True(!FirmwareRules.HpUefi(Firmware(Vendor.Hp, false, Setting("Secure Boot", "Disable", "Disable", "Enable"))).Ok, "2020+ HP has no legacy switch");
            var dellSecure = Firmware(Vendor.Dell, false, Setting("SecureBoot", "Disabled", "Disabled", "Enabled"), Setting("LegacyOrom", "Enabled", "Enabled", "Disabled"));
            Assert.Equal("LegacyOrom = Disabled|SecureBoot = Enabled", string.Join("|", FirmwareRules.SecureBoot(dellSecure).Writes), "Dell: legacy option ROMs off first");

            // The one write gate: only what the firmware reported, never read-only, only an allowed value.
            Assert.True(FirmwareRules.CheckWrite(hp, "TPM State", "Enable") == null, "allowed");
            Assert.True(FirmwareRules.CheckWrite(hp, "TPM State", "Enabled") != null, "unlisted value");
            Assert.True(FirmwareRules.CheckWrite(hp, "Secure Boot", "Enable") != null, "unreported name");
            hp.Settings["TPM State"].ReadOnly = true;
            Assert.True(FirmwareRules.CheckWrite(hp, "TPM State", "Enable").Contains("read-only"), "read-only");
            hp.SureAdmin = true;
            Assert.True(FirmwareRules.CheckWrite(hp, "TPM Device", "Available").Contains("Sure Admin"), "Sure Admin");

            Assert.Equal(WriteResult.AccessDenied, FirmwareRules.HpStatus(6), "HP access denied");
            Assert.Equal(WriteResult.AccessDenied, FirmwareRules.DellStatus(3), "Dell access denied");
            Assert.Equal(WriteResult.Ok, FirmwareRules.LenovoStatus("Success"), "Lenovo success");
            Assert.Equal(WriteResult.Failed, FirmwareRules.LenovoStatus("success"), "Lenovo is case-sensitive");
        }

        public static void ParsersForLenovoAndCctk()
        {
            var chip = FirmwareRules.ParseLenovo("SecurityChip,Inactive;[Optional:Disable,Active,Inactive]");
            Assert.True(chip.Name == "SecurityChip" && chip.Current == "Inactive", "name and value");
            Assert.Equal("Disable,Active,Inactive", string.Join(",", chip.Allowed), "allowed from the Optional list");
            Assert.Equal(0, FirmwareRules.ParseLenovo("SecureBoot,Disable").Allowed.Count, "no list: asked with GetBiosSelections");
            Assert.True(FirmwareRules.ParseLenovo("") == null, "empty");
            Assert.Equal("Enable,Disable", string.Join(",", FirmwareRules.ParseLenovoSelections("Enable,Disable")), "selections");
            Assert.Equal("legacy", FirmwareRules.ParseActiveBootList("ActiveBootList=Legacy\r\n"), "legacy");
            Assert.True(FirmwareRules.ParseActiveBootList("Error: option not supported") == null, "unparseable answer refuses");
            Assert.True(FirmwareRules.CctkAnswered("LegacyOrom=Enabled", "LegacyOrom") && !FirmwareRules.CctkAnswered("Unknown option", "LegacyOrom"), "option read");
        }

        public static void PlannerGptGatesOnTheFirmwareSwitch()
        {
            var hp = Firmware(Vendor.Hp, false, Setting(FirmwareRules.HpLegacyAndSecureBoot, "Legacy Support Enable and Secure Boot Disable",
                "Legacy Support Enable and Secure Boot Disable", FirmwareRules.HpUefiWithSecureBoot));
            var plan = PrereqPlanner.Plan(new PrereqInputs { Hardware = Mbr(), Firmware = hp, Fix = PrereqFix.Gpt, BitLockerOn = true });
            Assert.Equal("Mbr2GptValidate,ProveFirmwareWrite,SuspendBitLocker,Mbr2GptConvert,SwitchToUefi,Restart", Kinds(plan),
                "validate, prove a write with the password while still MBR, suspend, convert, switch, restart");
            Assert.True(plan.Converts && plan.Outcome == PrereqOutcome.Planned, "planned");
            var prove = plan.Steps.Single(s => s.Kind == StepKind.ProveFirmwareWrite);
            Assert.Equal("Legacy Support Enable and Secure Boot Disable", prove.Value, "the current value is written back");
            var oddCurrent = Firmware(Vendor.Hp, false, Setting(FirmwareRules.HpLegacyAndSecureBoot, "Custom", "Legacy Support Enable and Secure Boot Disable", FirmwareRules.HpUefiWithSecureBoot));
            Assert.True(!PrereqPlanner.Plan(new PrereqInputs { Hardware = Mbr(), Firmware = oddCurrent, Fix = PrereqFix.Gpt }).Converts, "a write that can't be proven refuses");

            var lenovo = PrereqPlanner.Plan(new PrereqInputs { Hardware = Mbr(), Firmware = Firmware(Vendor.Lenovo, false), Fix = PrereqFix.Gpt });
            Assert.True(lenovo.Steps.Count == 0 && lenovo.Refusals.Single().Contains("Lenovo"), "Lenovo: refused with the manual way");
            Assert.True(lenovo.Refusals.Single().Contains("MBR2GPT /convert"), "manual guidance");

            hp.PasswordSet = null;
            Assert.True(PrereqPlanner.Plan(new PrereqInputs { Hardware = Mbr(), Firmware = hp, Fix = PrereqFix.Gpt }).Refusals.Single().Contains("password"),
                "unknown password state can't be proven: refused before converting");
            hp.PasswordSet = true;
            var locked = PrereqPlanner.Plan(new PrereqInputs { Hardware = Mbr(), Firmware = hp, Fix = PrereqFix.Gpt });
            Assert.True(locked.Outcome == PrereqOutcome.PasswordNeeded && locked.Steps.Count == 0, "password set, none given: nothing at all");
            Assert.True(PrereqPlanner.Plan(new PrereqInputs { Hardware = Mbr(), Firmware = hp, Fix = PrereqFix.Gpt, PasswordGiven = true }).Converts, "with the password");
            hp.SureAdmin = true;
            Assert.True(!PrereqPlanner.Plan(new PrereqInputs { Hardware = Mbr(), Firmware = hp, Fix = PrereqFix.Gpt, PasswordGiven = true }).Converts, "Sure Admin refused");

            var dell = Firmware(Vendor.Dell, false);
            Assert.True(PrereqPlanner.Plan(new PrereqInputs { Hardware = Mbr(), Firmware = dell, Fix = PrereqFix.Gpt }).Refusals.Single().Contains("Dell Command | Configure isn't installed"), "no cctk");
            dell.CctkPresent = true;
            Assert.True(!PrereqPlanner.Plan(new PrereqInputs { Hardware = Mbr(), Firmware = dell, Fix = PrereqFix.Gpt }).Converts, "cctk's boot list unread: fail closed");
            dell.DellActiveBootList = "legacy";
            dell.CctkOptions.Add("LegacyOrom");
            var dellPlan = PrereqPlanner.Plan(new PrereqInputs { Hardware = Mbr(), Firmware = dell, Fix = PrereqFix.Gpt });
            Assert.Equal("BootOrder --ActiveBootList=uefi|--LegacyOrom=Disabled|--SecureBoot=Enabled",
                string.Join("|", dellPlan.Steps.Where(s => s.Kind == StepKind.SwitchToUefi).Select(s => s.Value)), "Dell commands, only options read on this model");
            Assert.Equal("BootOrder --ActiveBootList=legacy", dellPlan.Steps.Single(s => s.Kind == StepKind.ProveFirmwareWrite).Value, "Dell proves with the list it has");
            Assert.True(!dellPlan.Steps.Any(s => s.Kind == StepKind.SuspendBitLocker), "no BitLocker, no suspend");

            Assert.True(PrereqPlanner.Plan(new PrereqInputs { Hardware = Tweak(f => f.SystemDiskGpt = null), Firmware = hp, Fix = PrereqFix.Gpt }).Refusals.Any(), "unknown disk is never converted");
            Assert.Equal(PrereqOutcome.NothingToDo, PrereqPlanner.Plan(new PrereqInputs { Hardware = CapableHardware(), Firmware = hp, Fix = PrereqFix.All }).Outcome, "capable device: nothing");

            Assert.True(!PrereqPlanner.AfterConversion(false).RestartAllowed, "converted but not switched: never restart automatically");
            Assert.True(PrereqPlanner.AfterConversion(false).Message.Contains("UEFI"), "tells how to switch");
            Assert.True(PrereqPlanner.AfterConversion(true).RestartAllowed, "switched: restart");
            Assert.True(Mbr2GptCodes.Describe(6).Contains("encrypted"), "MBR2GPT code 6");
        }

        public static void PlannerTpmAndSecureBoot()
        {
            var hidden = Tweak(f => { f.TpmFound = false; f.TpmMajorVersion = 0; f.TpmEnabled = null; f.TpmActivated = null; f.TpmReady = null; });
            var hp = Firmware(Vendor.Hp, false, Setting("TPM Device", "Hidden", "Hidden", "Available"), Setting("TPM State", "Disable", "Disable", "Enable"));
            Assert.Equal("VendorSet,VendorSet,Restart", Kinds(PrereqPlanner.Plan(new PrereqInputs { Hardware = hidden, Firmware = hp, Fix = PrereqFix.Tpm })), "HP turns a hidden TPM on");
            var noVendor = PrereqPlanner.Plan(new PrereqInputs { Hardware = hidden, Firmware = new FirmwareSnapshot(), Fix = PrereqFix.Tpm });
            Assert.True(noVendor.Steps.Count == 0 && noVendor.Refusals.Single().Contains("firmware settings"), "hidden TPM without vendor tools: by hand");

            var off = Tweak(f => f.TpmEnabled = false);
            Assert.Equal("TpmPhysicalPresence,Restart", Kinds(PrereqPlanner.Plan(new PrereqInputs { Hardware = off, Firmware = new FirmwareSnapshot(), Fix = PrereqFix.Tpm })),
                "Windows sees it off: physical presence request, the logged fallback");
            Assert.Equal("TpmInitialize", Kinds(PrereqPlanner.Plan(new PrereqInputs { Hardware = Tweak(f => f.TpmReady = false), Firmware = new FirmwareSnapshot(), Fix = PrereqFix.Tpm })), "provision only");
            Assert.True(PrereqPlanner.Plan(new PrereqInputs { Hardware = Tweak(f => f.TpmMajorVersion = 1), Firmware = hp, Fix = PrereqFix.Tpm }).Refusals.Single().Contains("1.2"), "TPM 1.2");

            var dell = Firmware(Vendor.Dell, false, Setting("TpmSecurity", "Enabled", "Disabled", "Enabled"), Setting("TpmActivation", "Disabled", "Disabled", "Enabled"));
            Assert.True(PrereqPlanner.Plan(new PrereqInputs { Hardware = off, Firmware = dell, Fix = PrereqFix.Tpm }).Refusals.Single().Contains("admin password"), "Dell activation without a password set");

            var sbOff = Tweak(f => f.SecureBootOn = false);
            var lenovo = Firmware(Vendor.Lenovo, true, Setting("SecureBoot", "Disable", "Disable", "Enable"));
            Assert.Equal(PrereqOutcome.PasswordNeeded, PrereqPlanner.Plan(new PrereqInputs { Hardware = sbOff, Firmware = lenovo, Fix = PrereqFix.SecureBoot }).Outcome, "supervisor password set");
            Assert.Equal("VendorSet,VendorSave,Restart", Kinds(PrereqPlanner.Plan(new PrereqInputs { Hardware = sbOff, Firmware = lenovo, Fix = PrereqFix.SecureBoot, PasswordGiven = true })),
                "Lenovo saves once after the writes");
            Assert.Equal("OfferFirmwareSetup", Kinds(PrereqPlanner.Plan(new PrereqInputs { Hardware = sbOff, Firmware = new FirmwareSnapshot(), Fix = PrereqFix.SecureBoot })),
                "no vendor setting: the firmware screen, as the operator's choice");
            Assert.True(PrereqPlanner.Plan(new PrereqInputs { Hardware = Mbr(), Firmware = lenovo, Fix = PrereqFix.SecureBoot }).Refusals.Single().Contains("UEFI"), "legacy boot first");

            var pending = Firmware(Vendor.Hp, false, Setting("TPM Device", "Available", "Hidden", "Available"), Setting("TPM State", "Enable", "Disable", "Enable"));
            var waiting = PrereqPlanner.Plan(new PrereqInputs { Hardware = hidden, Firmware = pending, Fix = PrereqFix.Tpm });
            Assert.True(waiting.Steps.Count == 0 && waiting.Notes.Any(n => n.Contains("next restart")), "already on in the firmware: a note, no restart every run");
            Assert.Equal(Severity.Warn, Win11Rules.Checks(Tweak(f => f.TpmMajorVersion = 0)).Single(c => c.Id == "tpm").Severity, "found but no version: unknown");

            var converted = PrereqPlanner.Plan(new PrereqInputs { Hardware = CapableHardware(), Firmware = new FirmwareSnapshot(), Fix = PrereqFix.Gpt, ConvertedEarlier = true });
            Assert.Equal("ResumeBitLocker", Kinds(converted), "after the conversion boots UEFI: BitLocker's protector for the new boot");
        }

        public static void PlannerCombinesFirmwareChangesInOneRun()
        {
            // Prepare for Windows 11 sends every change the check asked for at once: one restart at the end.
            var bare = Tweak(f =>
            {
                f.Uefi = false; f.SystemDiskGpt = false; f.SecureBootCapable = false; f.SecureBootOn = null;
                f.TpmFound = false; f.TpmMajorVersion = 0; f.TpmEnabled = null; f.TpmActivated = null; f.TpmReady = null;
            });
            var hp = Firmware(Vendor.Hp, false,
                Setting("TPM Device", "Hidden", "Hidden", "Available"), Setting("TPM State", "Disable", "Disable", "Enable"),
                Setting(FirmwareRules.HpLegacyAndSecureBoot, "Legacy Support Enable and Secure Boot Disable", "Legacy Support Enable and Secure Boot Disable", FirmwareRules.HpUefiWithSecureBoot));
            var all = PrereqPlanner.Plan(new PrereqInputs { Hardware = bare, Firmware = hp, Fix = PrereqFix.Tpm | PrereqFix.Gpt | PrereqFix.SecureBoot });
            Assert.True(all.Converts && all.Steps.Count(s => s.Kind == StepKind.Restart) == 1 && all.Steps.Last().Kind == StepKind.Restart,
                "TPM, GPT and Secure Boot: converted, one restart, last: " + Kinds(all));

            var uefiNoTpm = Tweak(f => { f.SecureBootOn = false; f.TpmFound = false; f.TpmMajorVersion = 0; f.TpmEnabled = null; f.TpmActivated = null; f.TpmReady = null; });
            var hpUefi = Firmware(Vendor.Hp, false,
                Setting("TPM Device", "Hidden", "Hidden", "Available"), Setting("TPM State", "Disable", "Disable", "Enable"), Setting("Secure Boot", "Disable", "Disable", "Enable"));
            var two = PrereqPlanner.Plan(new PrereqInputs { Hardware = uefiNoTpm, Firmware = hpUefi, Fix = PrereqFix.Tpm | PrereqFix.SecureBoot });
            Assert.Equal("VendorSet,VendorSet,VendorSet,Restart", Kinds(two), "TPM and Secure Boot: three writes, one restart");
        }

        public static void DellCatalogPicksCommandConfigure()
        {
            Stream Open() => File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "dell-catalog-trimmed.xml"));
            using (var s = Open())
            {
                var listed = DellCatalog.FindCommandConfigure(s, "0BCC", x64: true);
                Assert.Equal("5.2.2.292", listed.Version.ToString(), "newest listing this system");
                Assert.Equal("https://downloads.dell.com/FOLDER14333137M/1/Dell-Command-Configure-Application_F2V9N_WIN64_5.2.2.292_A00.EXE", listed.Url, "baseLocation + path");
                Assert.Equal("d2f66423d2d29c887f7b84b30f9fd40e", listed.Md5, "catalog MD5");
                Assert.True(listed.ListsThisSystem, "matched");
            }
            using (var s = Open())
                Assert.Equal("4.6.0.277", DellCatalog.FindCommandConfigure(s, "07A8", x64: true).Version.ToString(), "the package that lists an older system");
            using (var s = Open())
            {
                var unlisted = DellCatalog.FindCommandConfigure(s, "FFFF", x64: true);
                Assert.True(unlisted.Version.ToString() == "5.2.2.292" && !unlisted.ListsThisSystem, "unlisted: newest, flagged for the log");
            }
            using (var s = Open())
                Assert.Equal("4.6.0.277", DellCatalog.FindCommandConfigure(s, "0BCC", x64: false).Version.ToString(), "32-bit Windows: LWXP only");
        }

        public static void SecretsNeverReachTheLog()
        {
            var masked = Secrets.MaskArgs(new[] { "prepare-win11", "/Fix", "All", "/BiosPassword", "Hunter2!", "/ProKey", HomeKey });
            Assert.True(!string.Join(" ", masked).Contains("Hunter2!"), "BIOS password hidden");
            Assert.True(!string.Join(" ", masked).Contains("ABCDE"), "Pro key masked as before");
            Assert.Equal("BootOrder --ActiveBootList=uefi --ValSetupPwd=********", Secrets.Mask("BootOrder --ActiveBootList=uefi --ValSetupPwd=Hunter2!", "Hunter2!"), "cctk line");
        }

        public static void CommandLineTargetAndPrepare()
        {
            Assert.True(CommandLine.Parse(new[] { "upgrade", "/ISO", "w.iso" }).Target == null, "no /Target: Windows 10 as before");
            var win11 = CommandLine.Parse(new[] { "check", "/ISO", "w.iso", "/Target", "win11" });
            Assert.True(win11.Error == null && win11.Target == Target.Win11, "check /Target Win11");
            Assert.True(CommandLine.Parse(new[] { "scan", "/ISO", "w.iso", "/Target", "Win12" }).Error.Contains("/Target"), "bad target");
            Assert.True(CommandLine.Parse(new[] { "scan", "/ISO", "w.iso" }).Error.Contains("Windows 11"), "no scan for Windows 10 → Windows 10");
            Assert.True(CommandLine.Parse(new[] { "scan", "/ISO", "w.iso", "/Target", "Win10" }).Error.Contains("Windows 11"), "nor with /Target Win10");
            Assert.True(CommandLine.Parse(new[] { "scan", "/ISO", "w.iso", "/Target", "Win11" }).Error == null, "scan for Windows 11");
            Assert.True(Targets.HasScan(Target.Win11, 19045), "Windows 10 → Windows 11 scans");
            Assert.True(!Targets.HasScan(Target.Win11, 26100) && !Targets.HasScan(Target.Win10, 19045), "same Windows doesn't");
            Assert.True(CommandLine.Parse(new[] { "cleanup", "/Target", "Win11" }).Error.Contains("/Target applies"), "only where it means something");
            Assert.True(CommandLine.Parse(new[] { "patch-iso", "/FromMicrosoft", "/Out", "o", "/Target", "Win11" }).Error.Contains("Windows 10 only"), "no Microsoft image for Windows 11");
            Assert.True(CommandLine.Parse(new[] { "patch-iso", "/ISO", "a", "/Out", "o", "/Target", "Win11", "/Esu" }).Error.Contains("no ESU"), "no ESU for Windows 11");
            Assert.True(CommandLine.Parse(new[] { "patch-iso", "/ISO", "a", "/Out", "o", "/Target", "Win11" }).Error == null, "patch-iso asserts the target");

            var prepare = CommandLine.Parse(new[] { "prepare-win11", "/Fix", "Tpm,SecureBoot", "/BiosPassword", "pw", "/Yes" });
            Assert.True(prepare.Error == null && prepare.Command == Command.PrepareWin11, "prepare-win11: " + prepare.Error);
            Assert.Equal(PrereqFix.Tpm | PrereqFix.SecureBoot, prepare.Fix, "two fixes");
            Assert.Equal(PrereqFix.All, CommandLine.Parse(new[] { "prepare-win11", "/Fix", "all" }).Fix, "all");
            Assert.Equal(PrereqFix.None, CommandLine.Parse(new[] { "prepare-win11" }).Fix, "report only");
            Assert.True(CommandLine.Parse(new[] { "prepare-win11", "/Fix", "bios" }).Error.Contains("/Fix"), "bad fix");
            Assert.True(CommandLine.Parse(new[] { "upgrade", "/ISO", "w.iso", "/BiosPassword", "pw" }).Error.Contains("prepare-win11"), "password only for prepare-win11");
            Assert.True(CommandLine.Usage.Contains("/Target") && CommandLine.Usage.Contains("prepare-win11") && CommandLine.Usage.Contains("/BiosPassword") && CommandLine.Usage.Contains("/Fix"), "documented");
        }

        public static void FinishTaskXml()
        {
            var xml = XDocument.Parse(TaskXml.FinishTask(@"C:\ProgramData\WindowsUpgradeTool\WindowsUpgradeTool.exe", new DateTime(2026, 11, 17, 10, 0, 0)));
            XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
            Assert.Equal("finish /Yes", xml.Descendants(ns + "Arguments").Single().Value, "unattended arguments");
            Assert.Equal("S-1-5-18", xml.Descendants(ns + "UserId").Single().Value, "SYSTEM");
            Assert.Equal("2026-11-17T10:00:00", xml.Descendants(ns + "StartBoundary").Single().Value, "start");
            Assert.True(TaskXml.SetupCompleteCmd(@"C:\x.exe").Contains("\"C:\\x.exe\" register-finish"), "setupcomplete");

            var confirm = XDocument.Parse(TaskXml.ConfirmTask(@"C:\ProgramData\WindowsUpgradeTool\WindowsUpgradeTool.exe"));
            Assert.Equal("confirm", confirm.Descendants(ns + "Arguments").Single().Value, "confirm arguments");
            Assert.Equal("S-1-5-32-544", confirm.Descendants(ns + "GroupId").Single().Value, "administrators only");
            Assert.Equal(1, confirm.Descendants(ns + "LogonTrigger").Count(), "at logon");
        }

        public static void SetupTaskRunsSetupAsSystem()
        {
            XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
            var task = XDocument.Parse(TaskXml.SetupTask(@"C:\Windows\System32\cmd.exe", @"C:\ProgramData\WindowsUpgradeTool\SetupTask\setup.cmd"));
            Assert.Equal("S-1-5-18", task.Descendants(ns + "UserId").Single().Value, "SYSTEM");
            Assert.Equal("/c \"C:\\ProgramData\\WindowsUpgradeTool\\SetupTask\\setup.cmd\"", task.Descendants(ns + "Arguments").Single().Value, "runs the script");
            Assert.Equal("false", task.Descendants(ns + "StopIfGoingOnBatteries").Single().Value, "not stopped on battery");
            Assert.Equal("PT0S", task.Descendants(ns + "ExecutionTimeLimit").Single().Value, "no time limit");
            Assert.Equal("4", task.Descendants(ns + "Priority").Single().Value, "normal priority");
            Assert.Equal(0, task.Descendants(ns + "Triggers").Single().Elements().Count(), "on demand only");

            var cmd = TaskXml.SetupCmd(@"E:\setup.exe", "/Auto Upgrade /PostOOBE \"C:\\100%\\x\"", @"E:\", @"C:\t\exitcode.txt");
            Assert.True(cmd.Contains("\"E:\\setup.exe\" /Auto Upgrade /PostOOBE \"C:\\100%%\\x\""), "setup with its arguments, % kept");
            Assert.True(cmd.Contains(">\"C:\\t\\exitcode.txt\" echo %errorlevel%"), "exit code written, redirect first");
            Assert.True(cmd.Contains("if not exist \"E:\\setup.exe\"") && cmd.Contains("echo missing"), "SYSTEM without the media says so");
            Assert.True(cmd.IndexOf("cd /d \"E:\\\"", System.StringComparison.Ordinal) > 0, "runs from the media");
        }
    }
}
