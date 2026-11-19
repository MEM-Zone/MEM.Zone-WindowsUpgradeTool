using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace WindowsUpgradeTool.Core
{
    public enum Vendor { Unknown, Dell, Hp, Lenovo }

    public static class Vendors
    {
        /// <summary>Win32_ComputerSystem.Manufacturer: "Dell Inc.", "HP", "Hewlett-Packard", "LENOVO".</summary>
        public static Vendor FromManufacturer(string manufacturer)
        {
            var m = (manufacturer ?? "").Trim();
            if (m.StartsWith("Dell", StringComparison.OrdinalIgnoreCase)) return Vendor.Dell;
            if (m.Equals("HP", StringComparison.OrdinalIgnoreCase) || m.StartsWith("HP ", StringComparison.OrdinalIgnoreCase)
                || m.StartsWith("Hewlett", StringComparison.OrdinalIgnoreCase)) return Vendor.Hp;
            if (m.StartsWith("Lenovo", StringComparison.OrdinalIgnoreCase)) return Vendor.Lenovo;
            return Vendor.Unknown;
        }

        public static string Name(Vendor vendor) => vendor == Vendor.Hp ? "HP" : vendor.ToString();
    }

    /// <summary>One firmware setting as the vendor's WMI reported it: what it is and what it may become.</summary>
    public sealed class FirmwareSetting
    {
        public string Name { get; set; }
        public string Current { get; set; }
        public List<string> Allowed { get; set; } = new List<string>();
        public bool ReadOnly { get; set; }
    }

    /// <summary>What was read from the firmware before anything is written. Nothing here is guessed: unread means unknown.</summary>
    public sealed class FirmwareSnapshot
    {
        public Vendor Vendor { get; set; }
        public string Model { get; set; }
        /// <summary>Win32_ComputerSystem.SystemSKUNumber; on Dell the system ID its catalog lists packages by.</summary>
        public string SystemSku { get; set; }
        /// <summary>The vendor's WMI namespace answered.</summary>
        public bool Reachable { get; set; }
        /// <summary>Keyed by the exact (case-sensitive) setting name; Lenovo's names are case-sensitive.</summary>
        public Dictionary<string, FirmwareSetting> Settings { get; set; } = new Dictionary<string, FirmwareSetting>(StringComparer.Ordinal);
        /// <summary>A setup/admin/supervisor password is set; null when the firmware didn't say.</summary>
        public bool? PasswordSet { get; set; }
        /// <summary>HP Sure Admin (Enhanced BIOS Authentication Mode): settings need signed payloads, not passwords.</summary>
        public bool SureAdmin { get; set; }
        /// <summary>Dell Command | Configure (cctk.exe) is installed.</summary>
        public bool CctkPresent { get; set; }
        /// <summary>"uefi" or "legacy" as cctk read it; null when cctk is missing or its answer couldn't be parsed.</summary>
        public string DellActiveBootList { get; set; }
        /// <summary>cctk read these options (e.g. LegacyOrom, AttemptLegacyBoot); one it can't read isn't on this model.</summary>
        public HashSet<string> CctkOptions { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public FirmwareSetting Find(string name) => Settings.TryGetValue(name, out var s) ? s : null;
    }

    public enum WriteResult { Ok, AccessDenied, NotSupported, InvalidParameter, Failed, Refused }

    public sealed class SettingWrite
    {
        public SettingWrite(string name, string value)
        {
            Name = name;
            Value = value;
        }

        public string Name { get; }
        public string Value { get; }

        public override string ToString() => $"{Name} = {Value}";
    }

    /// <summary>The vendor writes one fix needs, or why there are none.</summary>
    public sealed class VendorPlan
    {
        public List<SettingWrite> Writes { get; } = new List<SettingWrite>();
        public string Problem { get; set; }
        /// <summary>The setting already has the wanted value.</summary>
        public bool AlreadyDone { get; set; }
        /// <summary>Another run is needed after the restart (Dell turns the TPM on first and activates it after a restart).</summary>
        public bool AgainAfterRestart { get; set; }
        /// <summary>The write itself needs a firmware password to be set, not only supplied (Dell TPM activation).</summary>
        public bool NeedsPasswordSet { get; set; }

        public bool Ok => Problem == null;
    }

    /// <summary>
    /// The settings each vendor's firmware uses for TPM, Secure Boot and UEFI boot (research of 2026-11-18; names marked
    /// unverified there are only used when the firmware itself reports them with the wanted value among its allowed values).
    /// </summary>
    public static class FirmwareRules
    {
        public const string HpLegacyAndSecureBoot = "Configure Legacy Support and Secure Boot";
        public const string HpUefiWithSecureBoot = "Legacy Support Disable and Secure Boot Enable";
        public const string HpSureAdmin = "Enhanced BIOS Authentication Mode";

        /// <summary>The first of <paramref name="preferred"/> the firmware allows, in the firmware's own spelling; null when none is.</summary>
        public static string Choose(FirmwareSetting setting, params string[] preferred)
        {
            if (setting == null) return null;
            foreach (var p in preferred)
            {
                var exact = setting.Allowed.FirstOrDefault(a => a == p);
                if (exact != null) return exact;
            }
            foreach (var p in preferred)
            {
                var loose = setting.Allowed.FirstOrDefault(a => string.Equals(a, p, StringComparison.OrdinalIgnoreCase));
                if (loose != null) return loose;
            }
            return null;
        }

        /// <summary>
        /// The one gate every vendor write passes: only a setting the firmware reported, not read-only, set to a value the
        /// firmware listed as allowed. Null when the write may go ahead.
        /// </summary>
        public static string CheckWrite(FirmwareSnapshot fw, string name, string value)
        {
            if (fw == null || !fw.Reachable) return "the firmware settings couldn't be read";
            if (fw.SureAdmin) return "HP Sure Admin is on: settings need a signed payload, which this tool doesn't make";
            var setting = fw.Find(name);
            if (setting == null) return $"the firmware has no setting '{name}'";
            if (setting.ReadOnly) return $"'{name}' is read-only";
            if (!setting.Allowed.Contains(value)) return $"'{name}' doesn't allow '{value}' (allowed: {string.Join(", ", setting.Allowed)})";
            return null;
        }

        public static VendorPlan Tpm(FirmwareSnapshot fw)
        {
            var plan = new VendorPlan();
            if (fw == null || !fw.Reachable) return Fail(plan, "the vendor's firmware settings aren't reachable from Windows");
            switch (fw.Vendor)
            {
                case Vendor.Dell:
                {
                    // Dell: TpmSecurity first, then after a restart TpmActivation, which Dell only accepts with an admin password set.
                    var security = fw.Find("TpmSecurity");
                    var activation = fw.Find("TpmActivation");
                    if (security == null && activation == null) return Fail(plan, "this Dell exposes no TPM setting");
                    if (security != null && !Is(security, "Enabled"))
                    {
                        Want(plan, security, "Enabled");
                        if (plan.Ok && activation != null && !Is(activation, "Enabled")) plan.AgainAfterRestart = true;
                        return plan;
                    }
                    if (activation == null || Is(activation, "Enabled")) return Done(plan);
                    plan.NeedsPasswordSet = true;
                    return Want(plan, activation, "Enabled");
                }
                case Vendor.Hp:
                {
                    var device = fw.Find("TPM Device");
                    var state = fw.Find("TPM State");
                    if (device == null && state == null) return Fail(plan, "this HP exposes no TPM setting");
                    if (device != null && !Is(device, "Available")) Want(plan, device, "Available");
                    if (plan.Ok && state != null && !Is(state, "Enable")) Want(plan, state, "Enable");
                    if (plan.Ok && plan.Writes.Count == 0) plan.AlreadyDone = true;
                    return plan;
                }
                case Vendor.Lenovo:
                {
                    // ThinkPad: Active (discrete TPM) or Enable (firmware TPM); ThinkCentre and ThinkStation: Enabled.
                    var chip = fw.Find("SecurityChip");
                    if (chip == null) return Fail(plan, "this Lenovo exposes no SecurityChip setting");
                    if (Is(chip, "Active") || Is(chip, "Enable") || Is(chip, "Enabled")) return Done(plan);
                    var value = Choose(chip, "Active", "Enable", "Enabled");
                    if (value == null) return Fail(plan, $"SecurityChip allows none of Active, Enable, Enabled (allowed: {string.Join(", ", chip.Allowed)})");
                    plan.Writes.Add(new SettingWrite(chip.Name, value));
                    return plan;
                }
                default:
                    return Fail(plan, "the manufacturer isn't Dell, HP or Lenovo");
            }
        }

        public static VendorPlan SecureBoot(FirmwareSnapshot fw)
        {
            var plan = new VendorPlan();
            if (fw == null || !fw.Reachable) return Fail(plan, "the vendor's firmware settings aren't reachable from Windows");
            switch (fw.Vendor)
            {
                case Vendor.Dell:
                {
                    var secureBoot = fw.Find("SecureBoot");
                    if (secureBoot == null) return Fail(plan, "this Dell exposes no SecureBoot setting over WMI");
                    if (Is(secureBoot, "Enabled")) return Done(plan);
                    // Dell refuses Secure Boot while Legacy Option ROMs are on.
                    var orom = fw.Find("LegacyOrom");
                    if (orom != null && !Is(orom, "Disabled")) Want(plan, orom, "Disabled");
                    return plan.Ok ? Want(plan, secureBoot, "Enabled") : plan;
                }
                case Vendor.Hp:
                {
                    var combined = fw.Find(HpLegacyAndSecureBoot);
                    if (combined != null)
                        return Is(combined, HpUefiWithSecureBoot) ? Done(plan) : Want(plan, combined, HpUefiWithSecureBoot);
                    var secureBoot = fw.Find("Secure Boot");
                    if (secureBoot == null) return Fail(plan, "this HP exposes no Secure Boot setting");
                    return Toggle(plan, secureBoot, "Enable", "Enabled");
                }
                case Vendor.Lenovo:
                {
                    var secureBoot = fw.Find("SecureBoot") ?? fw.Find("Secure Boot");
                    if (secureBoot == null) return Fail(plan, "this Lenovo exposes no SecureBoot setting");
                    return Toggle(plan, secureBoot, "Enable", "Enabled");
                }
                default:
                    return Fail(plan, "the manufacturer isn't Dell, HP or Lenovo");
            }
        }

        /// <summary>
        /// HP's switch to UEFI boot over WMI: only 2019 models have it, as one setting that also turns Secure Boot on. Dell
        /// switches through Dell Command | Configure (<see cref="DellUefiCommands"/>); Lenovo has no boot-mode setting in WMI.
        /// </summary>
        public static VendorPlan HpUefi(FirmwareSnapshot fw)
        {
            var plan = new VendorPlan();
            if (fw == null || fw.Vendor != Vendor.Hp || !fw.Reachable) return Fail(plan, "HP's firmware settings aren't reachable from Windows");
            var combined = fw.Find(HpLegacyAndSecureBoot);
            if (combined == null) return Fail(plan, $"this HP has no '{HpLegacyAndSecureBoot}' setting");
            return Is(combined, HpUefiWithSecureBoot) ? Done(plan) : Want(plan, combined, HpUefiWithSecureBoot);
        }

        /// <summary>
        /// Dell Command | Configure commands that boot the firmware from the UEFI list, in order. The first is the switch
        /// itself; the others are only sent when cctk read them on this model, and Secure Boot only needs to be supported.
        /// </summary>
        public static List<string> DellUefiCommands(FirmwareSnapshot fw)
        {
            var commands = new List<string> { "BootOrder --ActiveBootList=uefi" };
            if (fw.CctkOptions.Contains("LegacyOrom")) commands.Add("--LegacyOrom=Disabled");
            if (fw.CctkOptions.Contains("AttemptLegacyBoot")) commands.Add("--AttemptLegacyBoot=Disabled");
            commands.Add("--SecureBoot=Enabled");
            return commands;
        }

        private static readonly Regex ActiveBootList = new Regex(@"ActiveBootList\s*=\s*(?<v>uefi|legacy)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>"uefi" or "legacy" from cctk's answer to 'BootOrder --ActiveBootList'; null when it doesn't say, which refuses.</summary>
        public static string ParseActiveBootList(string cctkOutput)
        {
            var m = ActiveBootList.Match(cctkOutput ?? "");
            return m.Success ? m.Groups["v"].Value.ToLowerInvariant() : null;
        }

        /// <summary>cctk answers a read with "Option=Value"; the option is on this model when it does.</summary>
        public static bool CctkAnswered(string cctkOutput, string option) =>
            Regex.IsMatch(cctkOutput ?? "", @"(^|\s)" + Regex.Escape(option) + @"\s*=\s*\S", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>
        /// Lenovo_BiosSetting.CurrentSetting: "Item,Value", on some models followed by ";[Optional:A,B,C]" listing the allowed
        /// values. Returns null for an empty or nameless entry.
        /// </summary>
        public static FirmwareSetting ParseLenovo(string currentSetting)
        {
            var text = (currentSetting ?? "").Trim();
            int comma = text.IndexOf(',');
            if (comma <= 0) return null;
            var setting = new FirmwareSetting { Name = text.Substring(0, comma) };
            var rest = text.Substring(comma + 1);
            int semicolon = rest.IndexOf(';');
            setting.Current = (semicolon >= 0 ? rest.Substring(0, semicolon) : rest).Trim();
            var optional = Regex.Match(rest, @"\[Optional:(?<v>[^\]]*)\]", RegexOptions.CultureInvariant);
            if (optional.Success)
                setting.Allowed = optional.Groups["v"].Value.Split(',').Select(v => v.Trim()).Where(v => v.Length > 0).ToList();
            return setting;
        }

        /// <summary>Lenovo_GetBiosSelections returns the allowed values comma-separated.</summary>
        public static List<string> ParseLenovoSelections(string selections) =>
            (selections ?? "").Split(',').Select(v => v.Trim()).Where(v => v.Length > 0).ToList();

        /// <summary>Dell BIOSAttributeInterface.SetAttribute Status.</summary>
        public static WriteResult DellStatus(uint status)
        {
            switch (status)
            {
                case 0: return WriteResult.Ok;
                case 2: return WriteResult.InvalidParameter;
                case 3: return WriteResult.AccessDenied;
                case 4: return WriteResult.NotSupported;
                default: return WriteResult.Failed;
            }
        }

        /// <summary>HP_BIOSSettingInterface.SetBIOSSetting Return.</summary>
        public static WriteResult HpStatus(uint status)
        {
            switch (status)
            {
                case 0: return WriteResult.Ok;
                case 1: return WriteResult.NotSupported;
                case 5: return WriteResult.InvalidParameter;
                case 6: return WriteResult.AccessDenied;
                default: return WriteResult.Failed;
            }
        }

        /// <summary>Lenovo's methods return a word, case-sensitive.</summary>
        public static WriteResult LenovoStatus(string status)
        {
            switch ((status ?? "").Trim())
            {
                case "Success": return WriteResult.Ok;
                case "Access Denied": return WriteResult.AccessDenied;
                case "Not Supported": return WriteResult.NotSupported;
                case "Invalid Parameter": return WriteResult.InvalidParameter;
                default: return WriteResult.Failed;
            }
        }

        private static bool Is(FirmwareSetting s, string value) => string.Equals(s.Current, value, StringComparison.OrdinalIgnoreCase);

        private static VendorPlan Want(VendorPlan plan, FirmwareSetting setting, string value)
        {
            var allowed = Choose(setting, value);
            if (allowed == null) return Fail(plan, $"'{setting.Name}' doesn't allow '{value}' (allowed: {string.Join(", ", setting.Allowed)})");
            plan.Writes.Add(new SettingWrite(setting.Name, allowed));
            return plan;
        }

        private static VendorPlan Toggle(VendorPlan plan, FirmwareSetting setting, params string[] on)
        {
            if (on.Any(v => Is(setting, v))) return Done(plan);
            var value = Choose(setting, on);
            if (value == null) return Fail(plan, $"'{setting.Name}' allows none of {string.Join(", ", on)} (allowed: {string.Join(", ", setting.Allowed)})");
            plan.Writes.Add(new SettingWrite(setting.Name, value));
            return plan;
        }

        private static VendorPlan Done(VendorPlan plan)
        {
            plan.AlreadyDone = true;
            return plan;
        }

        private static VendorPlan Fail(VendorPlan plan, string problem)
        {
            plan.Problem = problem;
            plan.Writes.Clear();
            return plan;
        }
    }
}
