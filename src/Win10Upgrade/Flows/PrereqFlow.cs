using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Win10Upgrade.Core;
using Win10Upgrade.Platform;

namespace Win10Upgrade.Flows
{
    /// <summary>
    /// prepare-win11: checks the Windows 11 hardware requirements and, with /Fix, turns on the TPM and Secure Boot and
    /// converts an MBR system disk to GPT, through the vendor's firmware settings where Windows can't. PrereqPlanner decides
    /// every step from what was read; this class carries them out, in order, stopping at the first failure.
    /// </summary>
    internal static class PrereqFlow
    {
        public static int Run(Options o, Logger log)
        {
            if (!SystemProbe.IsAdmin())
            {
                log.Error("prepare-win11 needs an elevated prompt.");
                return ExitCode.Blocked;
            }

            log.Step("Check the device");
            var hardware = SystemProbe.Hardware(log);
            var checks = Win11Rules.Checks(hardware);
            Ui.PrintChecks(checks);
            foreach (var check in checks) log.Detail(check.ToString());
            bool bitLocker = SystemProbe.BitLockerOn(log);

            log.Step("Read the firmware settings");
            var firmware = FirmwareAccess.Read(log);
            var fix = o.Fix;
            // Dell switches to UEFI only through Dell Command | Configure: fetched when the conversion is asked for and needed.
            if (fix.HasFlag(PrereqFix.Gpt) && hardware.SystemDiskGpt == false && firmware.Vendor == Vendor.Dell && !firmware.CctkPresent)
            {
                log.Info("Switching this Dell to UEFI needs Dell Command | Configure; getting it from Dell.");
                try
                {
                    DellTools.Install(firmware, log);
                    FirmwareAccess.ReadCctk(firmware, log);
                }
                catch (ToolException ex)
                {
                    log.Warn("Dell Command | Configure isn't available: " + ex.Message);
                }
            }

            var plan = PrereqPlanner.Plan(new PrereqInputs
            {
                Hardware = hardware,
                Firmware = firmware,
                Fix = fix == PrereqFix.None ? PrereqFix.All : fix,
                PasswordGiven = !string.IsNullOrEmpty(o.BiosPassword),
                BitLockerOn = bitLocker,
                ConvertedEarlier = File.Exists(Paths.Mbr2GptMarker),
            });
            foreach (var note in plan.Notes) log.Info(note);
            foreach (var refusal in plan.Refusals) log.Warn(refusal);

            if (fix == PrereqFix.None)
            {
                foreach (var step in plan.Steps) log.Info("Would: " + step.Text);
                if (hardware.SystemDiskGpt == false && firmware.Vendor == Vendor.Dell && !firmware.CctkPresent)
                    log.Info("With /Fix Gpt, Dell Command | Configure is downloaded from Dell first, then the switch to UEFI is checked again.");
                log.Info("Report only. 'prepare-win11 /Fix Tpm|SecureBoot|Gpt|All' makes these changes.");
                return checks.Any(c => c.Severity == Severity.Stop) ? ExitCode.Blocked : ExitCode.Ok;
            }
            if (plan.Outcome == PrereqOutcome.PasswordNeeded)
            {
                log.Error(PrereqPlanner.PasswordNeededMessage);
                return ExitCode.BiosPasswordNeeded;
            }
            if (plan.Steps.Count == 0) return plan.Refusals.Count > 0 ? ExitCode.Blocked : ExitCode.Ok;

            log.Plan(plan.Steps.Select(s => s.Text).ToList());
            if (!Confirm(o, plan, log)) return ExitCode.Cancelled;
            int code = Execute(o, plan, firmware, log);
            if (code == ExitCode.Ok || code == ExitCode.RestartRequired)
                foreach (var refusal in plan.Refusals) log.Warn("Not done: " + refusal);
            return plan.Refusals.Count > 0 && (code == ExitCode.Ok || code == ExitCode.RestartRequired) ? ExitCode.Blocked : code;
        }

        private static bool Confirm(Options o, PrereqPlan plan, Logger log)
        {
            if (o.Yes) return true;
            if (!Ui.Interactive)
            {
                log.Error("Unattended run: pass /Yes to confirm.");
                return false;
            }
            var question = plan.Converts ? "Convert the system disk to GPT and change the firmware settings?" : "Change the firmware settings?";
            var go = Ui.Confirm(question, string.Join("\n", plan.Steps.Select(s => "Step: " + s.Text)));
            if (!go) log.Info("Cancelled.");
            return go;
        }

        private static int Execute(Options o, PrereqPlan plan, FirmwareSnapshot firmware, Logger log)
        {
            var password = o.BiosPassword;
            // A password the firmware doesn't have is never sent: a provider may count it as a wrong one.
            if (!string.IsNullOrEmpty(password) && firmware.PasswordSet == false)
            {
                log.Info("The firmware reports no BIOS password; /BiosPassword is ignored.");
                password = null;
            }
            bool restart = false, converted = false, switched = false, suspended = false;
            foreach (var step in plan.Steps)
            {
                log.Step(step.Text);
                switch (step.Kind)
                {
                    case StepKind.VendorSet:
                    {
                        var result = FirmwareAccess.Set(firmware, step.Name, step.Value, password, log);
                        if (result == WriteResult.AccessDenied) return PasswordRefused(password, log);
                        if (result != WriteResult.Ok) return Stopped($"The firmware didn't take '{step.Name}' ({result}).", converted, log);
                        restart = true;
                        break;
                    }
                    case StepKind.VendorSave:
                    {
                        var result = FirmwareAccess.Save(firmware, password, log);
                        if (result == WriteResult.AccessDenied) return PasswordRefused(password, log);
                        if (result != WriteResult.Ok) return Stopped($"Lenovo didn't save the settings ({result}).", converted, log);
                        break;
                    }
                    case StepKind.TpmPhysicalPresence:
                    {
                        var problem = FirmwareAccess.RequestTpmOn(log);
                        if (problem != null)
                            return Stopped($"The TPM can't be turned on from Windows: {problem}. Turn it on in the firmware settings (Intel PTT, AMD fTPM or Security Chip).", converted, log);
                        log.Info("  At the restart the firmware turns the TPM on; someone may have to confirm it on screen.");
                        restart = true;
                        break;
                    }
                    case StepKind.TpmInitialize:
                        restart |= FirmwareAccess.InitializeTpm(log);
                        break;
                    case StepKind.Mbr2GptValidate:
                    {
                        var r = Mbr2Gpt("/validate", log);
                        // MBR2GPT may count a BitLocker volume as encrypted until protection is suspended: suspend, then ask again.
                        if (r == 6 && plan.Steps.Any(s => s.Kind == StepKind.SuspendBitLocker))
                        {
                            log.Info("  MBR2GPT reports an encrypted volume; suspending BitLocker and validating again.");
                            if (!SuspendBitLocker(log)) return Stopped("BitLocker couldn't be suspended. The disk wasn't converted.", false, log);
                            suspended = true;
                            r = Mbr2Gpt("/validate", log);
                        }
                        if (r != 0)
                            return Stopped($"MBR2GPT can't convert this disk: {Mbr2GptCodes.Describe(r)}. The disk is unchanged; see {Mbr2GptLogs}." +
                                           (suspended ? " BitLocker resumes by itself after 3 restarts." : ""), false, log, ExitCode.Blocked);
                        break;
                    }
                    case StepKind.ProveFirmwareWrite:
                    {
                        bool ok;
                        if (step.Name != null)
                        {
                            var result = FirmwareAccess.Set(firmware, step.Name, step.Value, password, log);
                            if (result == WriteResult.AccessDenied) return PasswordRefused(password, log);
                            ok = result == WriteResult.Ok;
                        }
                        else
                        {
                            var r = DellTools.Run(step.Value, password, log);
                            ok = r.ExitCode == 0;
                            if (!ok) log.Warn($"  cctk {step.Value} returned {r.Hex}: {r.Tail(2)}");
                        }
                        if (!ok) return Stopped("The firmware didn't take a write, so the disk wasn't converted (it would need the switch to UEFI next).", false, log);
                        break;
                    }
                    case StepKind.SuspendBitLocker:
                        if (!suspended && !SuspendBitLocker(log)) return Stopped("BitLocker couldn't be suspended. The disk wasn't converted.", false, log);
                        suspended = true;
                        break;
                    case StepKind.Mbr2GptConvert:
                    {
                        var r = Mbr2Gpt("/convert", log);
                        if (r != 0 && r != 100)
                            return Stopped($"MBR2GPT /convert failed: {Mbr2GptCodes.Describe(r)}. Don't restart before checking the disk and the logs in {Mbr2GptLogs}.", false, log);
                        if (r == 100) log.Warn(Mbr2GptCodes.Describe(r) + "; check the boot entries (bcdedit) before restarting.");
                        converted = true;
                        // The next run gives BitLocker a protector for the UEFI boot, once the device starts that way.
                        if (suspended) File.WriteAllText(Paths.Mbr2GptMarker, Json.UtcNow());
                        log.Success("The system disk is GPT.");
                        break;
                    }
                    case StepKind.SwitchToUefi:
                    {
                        bool required = step.Name != null || step.Value.StartsWith("BootOrder", StringComparison.OrdinalIgnoreCase);
                        bool ok;
                        if (step.Name != null)
                        {
                            var result = FirmwareAccess.Set(firmware, step.Name, step.Value, password, log);
                            ok = result == WriteResult.Ok;
                        }
                        else
                        {
                            var r = DellTools.Run(step.Value, password, log);
                            ok = r.ExitCode == 0;
                            if (!ok) log.Warn($"  cctk {step.Value} returned {r.Hex}: {r.Tail(2)}");
                        }
                        if (required && !ok)
                        {
                            var aftermath = PrereqPlanner.AfterConversion(false);
                            log.Error(aftermath.Message);
                            return ExitCode.Failed;
                        }
                        if (required) switched = true;
                        restart = true;
                        break;
                    }
                    case StepKind.ResumeBitLocker:
                        ResumeBitLocker(log);
                        break;
                    case StepKind.OfferFirmwareSetup:
                        log.Info("Turn Secure Boot on in the firmware settings (Boot or Security page), then save and exit.");
                        if (Ui.Interactive && !o.Yes && Ui.Confirm("Restart into the firmware settings now?"))
                        {
                            var r = Proc.Run(Paths.Shutdown, "/r /fw /t 0", log);
                            if (r.ExitCode != 0) throw new ToolException($"Restart into the firmware settings failed ({r.Hex}).");
                            return ExitCode.RestartRequired;
                        }
                        return restart ? OfferRestart(o, log) : ExitCode.Ok;
                    case StepKind.Restart:
                        if (converted)
                        {
                            var aftermath = PrereqPlanner.AfterConversion(switched);
                            if (!aftermath.RestartAllowed)
                            {
                                log.Error(aftermath.Message);
                                return ExitCode.Failed;
                            }
                            log.Info(aftermath.Message);
                        }
                        if (plan.Notes.Any(n => n.Contains("run 'prepare-win11 /Fix Tpm' again")) || converted)
                            log.Info("After the restart, run 'prepare-win11' again to check the device (and finish what is left).");
                        return OfferRestart(o, log);
                }
            }
            return restart ? OfferRestart(o, log) : ExitCode.Ok;
        }

        private static string SystemDrive => Paths.SystemDriveRoot.TrimEnd('\\');

        private static string Mbr2GptLogs => Path.Combine(Paths.Logs, "MBR2GPT");

        private static bool SuspendBitLocker(Logger log)
        {
            var r = Proc.Run(Paths.ManageBde, $"-protectors -disable {SystemDrive} -RebootCount 3", log);
            if (r.ExitCode != 0) log.Error($"manage-bde returned {r.Hex}: {r.Tail(2)}");
            return r.ExitCode == 0;
        }

        private static int Mbr2Gpt(string action, Logger log)
        {
            Directory.CreateDirectory(Mbr2GptLogs);
            var r = Proc.Run(Paths.Mbr2Gpt, $"{action} /allowFullOS /logs:\"{Mbr2GptLogs}\"", log);
            log.Detail($"MBR2GPT {action}: {Mbr2GptCodes.Describe(r.ExitCode)}");
            return r.ExitCode;
        }

        /// <summary>
        /// Microsoft: after MBR2GPT, recreate BitLocker's TPM protector so it seals to the UEFI boot, then turn protection on.
        /// Only a TPM-only protector is recreated; TPM+PIN or startup-key protectors are left as the operator set them.
        /// </summary>
        private static void ResumeBitLocker(Logger log)
        {
            var tpmOnly = Proc.Run(Paths.ManageBde, $"-protectors -get {SystemDrive} -Type TPM", log);
            if (tpmOnly.ExitCode == 0)
            {
                var deleted = Proc.Run(Paths.ManageBde, $"-protectors -delete {SystemDrive} -Type TPM", log);
                if (deleted.ExitCode != 0)
                    log.Warn($"BitLocker's old TPM protector couldn't be removed ({deleted.Hex}); turning protection on with it.");
                else
                {
                    var added = Proc.Run(Paths.ManageBde, $"-protectors -add {SystemDrive} -TPM", log);
                    if (added.ExitCode != 0)
                    {
                        // Turning protection on without a TPM protector would ask for the recovery key at every start.
                        log.Error($"BitLocker's new TPM protector couldn't be added ({added.Hex}): {added.Tail(2)}. Protection stays suspended. " +
                                  $"Add it by hand: 'manage-bde -protectors -add {SystemDrive} -TPM', then 'manage-bde -protectors -enable {SystemDrive}'.");
                        return;
                    }
                }
            }
            else log.Info("BitLocker has no TPM-only protector to recreate; its other protectors stay as they are.");
            var enabled = Proc.Run(Paths.ManageBde, $"-protectors -enable {SystemDrive}", log);
            if (enabled.ExitCode == 0)
            {
                Fs.DeleteFileIfExists(Paths.Mbr2GptMarker);
                log.Success("BitLocker protects the drive again.");
            }
            else log.Warn($"BitLocker protection couldn't be turned back on ({enabled.Hex}); it resumes by itself after the remaining restarts.");
        }

        /// <summary>A refused password is never retried: HP locks its firmware after three wrong ones until a restart.</summary>
        private static int PasswordRefused(string password, Logger log)
        {
            log.Error(string.IsNullOrEmpty(password)
                ? PrereqPlanner.PasswordNeededMessage
                : "The firmware refused the BIOS password. Check it before trying again (HP locks after three wrong passwords until a restart).");
            return ExitCode.BiosPasswordNeeded;
        }

        private static int Stopped(string message, bool converted, Logger log, int code = ExitCode.Failed)
        {
            log.Error(message);
            if (converted) log.Error(PrereqPlanner.AfterConversion(false).Message);
            return code;
        }

        private static int OfferRestart(Options o, Logger log)
        {
            const string reason = "apply the firmware changes for Windows 11";
            if (o.NoRestart)
            {
                log.Info("Restart the device to " + reason + ".");
                return ExitCode.RestartRequired;
            }
            if (o.Yes || Ui.Confirm("Restart now to " + reason + "?")) Tasks.Restart(log, 15, reason);
            else log.Info("Restart the device to " + reason + ".");
            return ExitCode.RestartRequired;
        }
    }
}
