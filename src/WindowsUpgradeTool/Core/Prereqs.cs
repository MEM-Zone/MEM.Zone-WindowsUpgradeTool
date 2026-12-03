using System;
using System.Collections.Generic;
using System.Linq;

namespace WindowsUpgradeTool.Core
{
    /// <summary>What 'prepare-win11 /Fix' changes.</summary>
    [Flags]
    public enum PrereqFix { None = 0, Tpm = 1, SecureBoot = 2, Gpt = 4, All = Tpm | SecureBoot | Gpt }

    public enum StepKind
    {
        /// <summary>A vendor firmware setting (Name, Value); applies at the next restart.</summary>
        VendorSet,
        /// <summary>Lenovo: commit the settings, once, after the last write.</summary>
        VendorSave,
        /// <summary>Win32_Tpm.SetPhysicalPresenceRequest(6): the firmware turns the TPM on at the restart, maybe after a prompt.</summary>
        TpmPhysicalPresence,
        /// <summary>Initialize-Tpm: Windows provisions a TPM that is on but not ready.</summary>
        TpmInitialize,
        Mbr2GptValidate,
        /// <summary>
        /// Before converting: write the UEFI switch's setting back with its current value (HP) or set the active boot list it
        /// already has (Dell), with the password, so a refused password or a failing provider stops the run while the disk
        /// is still MBR.
        /// </summary>
        ProveFirmwareWrite,
        /// <summary>manage-bde -protectors -disable C: -RebootCount 3, to cover the restarts of the firmware switch.</summary>
        SuspendBitLocker,
        Mbr2GptConvert,
        /// <summary>The vendor's switch to UEFI boot: an HP setting (Name, Value) or a Dell Command | Configure command (Value).</summary>
        SwitchToUefi,
        /// <summary>After a conversion this tool made: new TPM protector for the UEFI boot, then protection on.</summary>
        ResumeBitLocker,
        /// <summary>shutdown /r /fw: someone at the device turns the setting on; only when the operator chooses it.</summary>
        OfferFirmwareSetup,
        Restart,
    }

    public sealed class PrereqStep
    {
        public StepKind Kind { get; set; }
        public PrereqFix Fix { get; set; }
        public string Name { get; set; }
        public string Value { get; set; }
        public string Text { get; set; }

        public override string ToString() => Text;
    }

    public enum PrereqOutcome { NothingToDo, Planned, PasswordNeeded, Refused }

    public sealed class PrereqInputs
    {
        public Win11Facts Hardware { get; set; }
        public FirmwareSnapshot Firmware { get; set; }
        public PrereqFix Fix { get; set; }
        /// <summary>Whether the operator gave a BIOS password; the password itself never reaches Core.</summary>
        public bool PasswordGiven { get; set; }
        public bool BitLockerOn { get; set; }
        /// <summary>This tool converted the disk earlier and left BitLocker's protectors to recreate for the UEFI boot.</summary>
        public bool ConvertedEarlier { get; set; }
    }

    public sealed class PrereqPlan
    {
        public List<PrereqStep> Steps { get; } = new List<PrereqStep>();
        /// <summary>What is already fine, or what the plan relies on, for the operator.</summary>
        public List<string> Notes { get; } = new List<string>();
        /// <summary>Fixes that can't be done from Windows on this device, each with the manual way.</summary>
        public List<string> Refusals { get; } = new List<string>();
        public bool PasswordNeeded { get; set; }

        public PrereqOutcome Outcome =>
            PasswordNeeded ? PrereqOutcome.PasswordNeeded
            : Steps.Count > 0 ? PrereqOutcome.Planned
            : Refusals.Count > 0 ? PrereqOutcome.Refused
            : PrereqOutcome.NothingToDo;

        public bool Converts => Steps.Any(s => s.Kind == StepKind.Mbr2GptConvert);
    }

    /// <summary>What a conversion leaves: restart only when the firmware was switched to UEFI, or the device won't start.</summary>
    public sealed class ConversionAftermath
    {
        public bool RestartAllowed { get; set; }
        public string Message { get; set; }
    }

    /// <summary>
    /// Plans the Windows 11 prerequisite fixes from what was read, before anything is written. Every change that can fail
    /// after MBR2GPT /convert is proven possible first; what can't be proven is refused with the manual way.
    /// </summary>
    public static class PrereqPlanner
    {
        public const string PasswordNeededMessage = "BIOS password needed: the firmware has one set. Run again with /BiosPassword <password>.";

        public static PrereqPlan Plan(PrereqInputs i)
        {
            var plan = new PrereqPlan();
            var hw = i.Hardware ?? new Win11Facts();
            var fw = i.Firmware ?? new FirmwareSnapshot();
            var validate = new List<PrereqStep>();
            var writes = new List<PrereqStep>();
            var conversion = new List<PrereqStep>();
            var windows = new List<PrereqStep>();
            bool restart = false;

            if (i.ConvertedEarlier && hw.Uefi && hw.SystemDiskGpt == true)
                windows.Add(Step(StepKind.ResumeBitLocker, PrereqFix.Gpt, "Give BitLocker a new TPM protector for the UEFI boot and turn protection back on"));

            bool gptPlanned = false;
            if (i.Fix.HasFlag(PrereqFix.Gpt))
                gptPlanned = PlanGpt(i, hw, fw, plan, validate, conversion);
            if (i.Fix.HasFlag(PrereqFix.Tpm))
                restart |= PlanTpm(hw, fw, plan, writes, windows);
            if (i.Fix.HasFlag(PrereqFix.SecureBoot))
            {
                if (gptPlanned) plan.Notes.Add("Secure Boot is turned on with the switch to UEFI.");
                else restart |= PlanSecureBoot(hw, fw, plan, writes);
            }

            plan.Steps.AddRange(validate);
            plan.Steps.AddRange(windows);
            plan.Steps.AddRange(writes.Where(s => s.Kind != StepKind.OfferFirmwareSetup));
            plan.Steps.AddRange(conversion);
            bool vendorWrites = plan.Steps.Any(s => s.Kind == StepKind.VendorSet || s.Kind == StepKind.SwitchToUefi || s.Kind == StepKind.ProveFirmwareWrite);
            if (fw.Vendor == Vendor.Lenovo && plan.Steps.Any(s => s.Kind == StepKind.VendorSet))
                plan.Steps.Add(Step(StepKind.VendorSave, PrereqFix.None, "Save Lenovo's firmware settings"));

            if (vendorWrites && fw.PasswordSet == true && !i.PasswordGiven)
            {
                // Nothing at all is changed: the run with the password starts from the same state.
                plan.PasswordNeeded = true;
                plan.Steps.RemoveAll(s => s.Kind != StepKind.ResumeBitLocker);
                return plan;
            }

            var firmwareSetup = writes.FirstOrDefault(s => s.Kind == StepKind.OfferFirmwareSetup);
            if (firmwareSetup != null) plan.Steps.Add(firmwareSetup);
            else if (restart || gptPlanned) plan.Steps.Add(Step(StepKind.Restart, PrereqFix.None, "Restart so the firmware applies the changes"));
            return plan;
        }

        /// <returns>True when the plan needs a restart.</returns>
        private static bool PlanTpm(Win11Facts hw, FirmwareSnapshot fw, PrereqPlan plan, List<PrereqStep> writes, List<PrereqStep> windows)
        {
            if (hw.TpmMajorVersion == 1)
            {
                plan.Refusals.Add("TPM: this is TPM 1.2. Some models move to TPM 2.0 with a TPM firmware update from the vendor; no setting changes it.");
                return false;
            }
            if (hw.TpmFound == null)
            {
                plan.Refusals.Add("TPM: Windows didn't answer the TPM query, so nothing is changed. Check tpm.msc.");
                return false;
            }
            bool on = hw.TpmFound == true && hw.TpmEnabled != false && hw.TpmActivated != false;
            if (on && hw.TpmMajorVersion == 0)
            {
                plan.Refusals.Add("TPM: Windows found a TPM but couldn't read its version. Verify TPM 2.0 in tpm.msc or firmware settings.");
                return false;
            }
            if (on && hw.TpmReady != false)
            {
                plan.Notes.Add("TPM 2.0 is on and ready.");
                return false;
            }
            if (on)
            {
                windows.Add(Step(StepKind.TpmInitialize, PrereqFix.Tpm, "Have Windows provision the TPM (Initialize-Tpm)"));
                return false;
            }

            var vendor = FirmwareRules.Tpm(fw);
            if (vendor.Ok && vendor.NeedsPasswordSet && fw.PasswordSet != true)
            {
                plan.Refusals.Add("TPM: Dell activates the TPM only while a BIOS admin password is set. Set one in the firmware settings (F2), then run again with /BiosPassword.");
                return false;
            }
            if (vendor.Ok && vendor.Writes.Count > 0)
            {
                foreach (var w in vendor.Writes)
                    writes.Add(Step(StepKind.VendorSet, PrereqFix.Tpm, $"Set {Vendors.Name(fw.Vendor)} firmware '{w.Name}' to '{w.Value}'", w.Name, w.Value));
                if (vendor.AgainAfterRestart) plan.Notes.Add("TPM: Dell turns the TPM on first; run 'prepare-win11 /Fix Tpm' again after the restart to activate it.");
                if (fw.Vendor == Vendor.Hp) plan.Notes.Add("TPM: HP may ask someone at the device to confirm the change at the restart.");
                return true;
            }
            if (vendor.Ok)
            {
                // Nothing to write: restarting by itself on every run would make no progress.
                plan.Notes.Add("TPM: the firmware already has it on; Windows sees it after the next restart.");
                return false;
            }
            if (hw.TpmFound == true)
            {
                plan.Notes.Add($"TPM: no vendor setting ({vendor.Problem}); asking the firmware through Windows instead. Someone may have to confirm at the restart.");
                windows.Add(Step(StepKind.TpmPhysicalPresence, PrereqFix.Tpm, "Ask the firmware to turn the TPM on at the restart (physical presence request 6)"));
                return true;
            }
            plan.Refusals.Add($"TPM: Windows can't see one and {vendor.Problem}. Turn it on in the firmware settings (Intel PTT, AMD fTPM or Security Chip).");
            return false;
        }

        private static bool PlanSecureBoot(Win11Facts hw, FirmwareSnapshot fw, PrereqPlan plan, List<PrereqStep> writes)
        {
            if (!hw.Uefi)
            {
                plan.Refusals.Add("Secure Boot: needs UEFI boot first ('prepare-win11 /Fix Gpt' converts the disk and switches the firmware).");
                return false;
            }
            if (!hw.SecureBootCapable)
            {
                plan.Refusals.Add("Secure Boot: the firmware doesn't support it. A firmware update from the vendor may add it.");
                return false;
            }
            if (hw.SecureBootOn == true)
            {
                plan.Notes.Add("Secure Boot is on.");
                return false;
            }
            if (hw.SecureBootOn == null)
            {
                plan.Refusals.Add("Secure Boot: Windows didn't report its state, so nothing is changed.");
                return false;
            }
            var vendor = FirmwareRules.SecureBoot(fw);
            if (vendor.Ok && vendor.Writes.Count > 0)
            {
                foreach (var w in vendor.Writes)
                    writes.Add(Step(StepKind.VendorSet, PrereqFix.SecureBoot, $"Set {Vendors.Name(fw.Vendor)} firmware '{w.Name}' to '{w.Value}'", w.Name, w.Value));
                return true;
            }
            if (vendor.Ok)
            {
                plan.Notes.Add("Secure Boot: the firmware already has it on; it applies after the next restart.");
                return false;
            }
            plan.Notes.Add($"Secure Boot: no vendor setting ({vendor.Problem}). Turn it on in the firmware settings (Boot or Security page).");
            writes.Add(Step(StepKind.OfferFirmwareSetup, PrereqFix.SecureBoot, "Restart into the firmware settings to turn Secure Boot on there (only if you choose to)"));
            return false;
        }

        /// <returns>True when the conversion is planned.</returns>
        private static bool PlanGpt(PrereqInputs i, Win11Facts hw, FirmwareSnapshot fw, PrereqPlan plan, List<PrereqStep> validate, List<PrereqStep> conversion)
        {
            if (hw.SystemDiskGpt == true && hw.Uefi)
            {
                plan.Notes.Add("The system disk is GPT and the firmware boots UEFI.");
                return false;
            }
            if (hw.SystemDiskGpt == null)
            {
                plan.Refusals.Add("GPT: Windows didn't report the system disk's partition style, so nothing is converted.");
                return false;
            }
            if (hw.SystemDiskGpt == true)
            {
                plan.Refusals.Add("GPT: the disk is GPT but the firmware reports legacy boot; check the firmware's boot mode.");
                return false;
            }

            var problem = UefiSwitch(i, fw, out var switchSteps, out var prove);
            if (problem != null)
            {
                plan.Refusals.Add($"GPT: not converted, because {problem}. By hand: 'MBR2GPT /validate /allowFullOS', then 'MBR2GPT /convert /allowFullOS' (suspend BitLocker first), and at the restart switch the firmware to UEFI boot with Secure Boot on, or Windows won't start.");
                return false;
            }
            validate.Add(Step(StepKind.Mbr2GptValidate, PrereqFix.Gpt, "Check that MBR2GPT can convert the system disk"));
            validate.Add(prove);
            if (i.BitLockerOn)
                conversion.Add(Step(StepKind.SuspendBitLocker, PrereqFix.Gpt, "Suspend BitLocker for 3 restarts"));
            conversion.Add(Step(StepKind.Mbr2GptConvert, PrereqFix.Gpt, "Convert the system disk to GPT (MBR2GPT, data kept)"));
            conversion.AddRange(switchSteps);
            return true;
        }

        /// <summary>Proves the firmware can be switched to UEFI on this model; the reason it can't, or null with the steps.</summary>
        private static string UefiSwitch(PrereqInputs i, FirmwareSnapshot fw, out List<PrereqStep> steps, out PrereqStep prove)
        {
            steps = new List<PrereqStep>();
            prove = null;
            switch (fw.Vendor)
            {
                case Vendor.Hp:
                {
                    if (fw.SureAdmin) return "HP Sure Admin is on (it needs signed payloads)";
                    var hp = FirmwareRules.HpUefi(fw);
                    if (!hp.Ok) return hp.Problem;
                    if (hp.AlreadyDone) return "the firmware already reports UEFI boot while Windows started in legacy mode";
                    if (fw.PasswordSet == null) return "the firmware didn't say whether a BIOS password is set";
                    var setting = fw.Find(FirmwareRules.HpLegacyAndSecureBoot);
                    if (FirmwareRules.CheckWrite(fw, setting.Name, setting.Current) != null)
                        return $"'{setting.Name}' can't be written back with its current value to prove the write works";
                    prove = Step(StepKind.ProveFirmwareWrite, PrereqFix.Gpt, $"Check HP's firmware takes a write ('{setting.Name}' kept as it is)", setting.Name, setting.Current);
                    foreach (var w in hp.Writes)
                        steps.Add(Step(StepKind.SwitchToUefi, PrereqFix.Gpt, $"Set HP firmware '{w.Name}' to '{w.Value}'", w.Name, w.Value));
                    return null;
                }
                case Vendor.Dell:
                {
                    if (!fw.CctkPresent) return "Dell Command | Configure isn't installed";
                    if (fw.DellActiveBootList == null) return "Dell Command | Configure didn't report the active boot list on this model";
                    if (fw.PasswordSet == null) return "the firmware didn't say whether a BIOS password is set";
                    prove = Step(StepKind.ProveFirmwareWrite, PrereqFix.Gpt, "Check Dell Command | Configure can write (active boot list kept as it is)",
                        null, "BootOrder --ActiveBootList=" + fw.DellActiveBootList);
                    foreach (var command in FirmwareRules.DellUefiCommands(fw))
                        steps.Add(Step(StepKind.SwitchToUefi, PrereqFix.Gpt, "Dell Command | Configure: cctk " + command, null, command));
                    return null;
                }
                case Vendor.Lenovo:
                    return "Lenovo has no boot-mode setting over WMI";
                default:
                    return "only HP (2019 models) and Dell (with Dell Command | Configure) can be switched to UEFI from Windows";
            }
        }

        /// <summary>
        /// After MBR2GPT /convert: a firmware still on legacy boot can't start Windows from GPT, so the device only restarts
        /// by itself when the switch to UEFI went through.
        /// </summary>
        public static ConversionAftermath AfterConversion(bool firmwareSwitched) => firmwareSwitched
            ? new ConversionAftermath { RestartAllowed = true, Message = "The disk is GPT and the firmware boots UEFI at the restart." }
            : new ConversionAftermath
            {
                RestartAllowed = false,
                Message = "The disk is GPT now, but the firmware is still set to legacy boot. Don't restart until you can open the firmware settings " +
                          "at the restart (Dell F2, HP F10, Lenovo F1) and switch to UEFI boot with legacy/CSM off; otherwise Windows won't start.",
            };

        private static PrereqStep Step(StepKind kind, PrereqFix fix, string text, string name = null, string value = null) =>
            new PrereqStep { Kind = kind, Fix = fix, Text = text, Name = name, Value = value };
    }

    /// <summary>MBR2GPT's documented return codes.</summary>
    public static class Mbr2GptCodes
    {
        public static string Describe(int code)
        {
            switch (code)
            {
                case 0: return "Conversion completed successfully";
                case 1: return "Cancelled by the user";
                case 2: return "Internal error";
                case 3: return "Initialization error";
                case 4: return "Invalid command-line parameters";
                case 5: return "Error reading the geometry and layout of the disk";
                case 6: return "One or more volumes on the disk are encrypted";
                case 7: return "The disk's geometry and layout don't meet the requirements (at most 3 primary partitions, one active, no extended or logical partitions, free space at both ends)";
                case 8: return "Error creating the EFI system partition";
                case 9: return "Error installing boot files";
                case 10: return "Error applying the GPT layout";
                case 100: return "Converted to GPT, but some boot configuration entries couldn't be restored";
                default: return "Unexpected result " + code;
            }
        }
    }

    /// <summary>Secrets never reach the log or the console: product keys keep their last block, BIOS passwords nothing.</summary>
    public static class Secrets
    {
        public const string Hidden = "********";

        public static string[] MaskArgs(string[] args)
        {
            var masked = (string[])args.Clone();
            for (int i = 0; i < masked.Length - 1; i++)
            {
                var name = masked[i].TrimStart('/', '-');
                if (name.Equals("ProKey", StringComparison.OrdinalIgnoreCase)) masked[i + 1] = Keys.Mask(masked[i + 1]);
                else if (name.Equals("BiosPassword", StringComparison.OrdinalIgnoreCase)) masked[i + 1] = Hidden;
            }
            return masked;
        }

        /// <summary>A command line with every occurrence of <paramref name="secret"/> hidden.</summary>
        public static string Mask(string text, string secret) =>
            string.IsNullOrEmpty(secret) || text == null ? text : text.Replace(secret, Hidden);
    }
}
