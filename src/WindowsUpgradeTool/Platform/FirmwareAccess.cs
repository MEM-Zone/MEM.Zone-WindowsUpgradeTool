using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>
    /// Dell, HP and Lenovo firmware settings over their WMI providers, and Dell Command | Configure. Nothing here has run
    /// on real hardware yet: every call is wrapped so a provider that differs from its documentation is reported, never
    /// crashes the run, and every write goes through <see cref="FirmwareRules.CheckWrite"/> first. Passwords are passed to
    /// the provider only, never logged.
    /// </summary>
    internal static class FirmwareAccess
    {
        private const string DellAttributes = @"root\dcim\sysman\biosattributes";
        private const string DellSecurity = @"root\dcim\sysman\wmisecurity";
        private const string HpBios = @"root\HP\InstrumentedBIOS";
        private const string LenovoWmi = @"root\WMI";
        /// <summary>The Lenovo settings this tool may change; their allowed values are asked for one by one.</summary>
        private static readonly string[] LenovoItems = { "SecurityChip", "SecureBoot", "Secure Boot" };

        public static bool IsWmiError(Exception ex) =>
            ex is ManagementException || ex is COMException || ex is UnauthorizedAccessException || ex is InvalidCastException
            || ex is FormatException || ex is ArgumentException || ex is InvalidOperationException || ex is OverflowException;

        public static FirmwareSnapshot Read(Logger log)
        {
            var fw = new FirmwareSnapshot();
            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT Manufacturer, Model, SystemSKUNumber FROM Win32_ComputerSystem"))
                    foreach (ManagementObject mo in searcher.Get())
                        using (mo)
                        {
                            fw.Vendor = Vendors.FromManufacturer(mo["Manufacturer"] as string);
                            fw.Model = mo["Model"] as string;
                            fw.SystemSku = mo["SystemSKUNumber"] as string;
                            log.Detail($"Manufacturer '{mo["Manufacturer"]}', model '{fw.Model}', SKU '{fw.SystemSku}'");
                        }
            }
            catch (Exception ex) when (IsWmiError(ex))
            {
                log.Warn("Couldn't read the manufacturer: " + ex.Message);
            }

            try
            {
                switch (fw.Vendor)
                {
                    case Vendor.Dell: ReadDell(fw, log); break;
                    case Vendor.Hp: ReadHp(fw, log); break;
                    case Vendor.Lenovo: ReadLenovo(fw, log); break;
                }
            }
            catch (Exception ex) when (IsWmiError(ex))
            {
                fw.Reachable = false;
                fw.Settings.Clear();
                log.Warn($"{Vendors.Name(fw.Vendor)}'s firmware settings aren't readable from Windows ({ex.Message}); only Windows' own fixes are possible.");
            }
            if (fw.Vendor == Vendor.Dell) ReadCctk(fw, log);
            log.Detail($"Firmware: {Vendors.Name(fw.Vendor)}, reachable {fw.Reachable}, {fw.Settings.Count} settings, password set {fw.PasswordSet?.ToString() ?? "unknown"}, " +
                       $"Sure Admin {fw.SureAdmin}, cctk {fw.CctkPresent} ({fw.DellActiveBootList ?? "no boot list"})");
            foreach (var name in new[] { "TpmSecurity", "TpmActivation", "SecureBoot", "LegacyOrom", "TPM Device", "TPM State", FirmwareRules.HpLegacyAndSecureBoot, "Secure Boot", "SecurityChip" })
            {
                var s = fw.Find(name);
                if (s != null) log.Detail($"  {s.Name} = {s.Current} (allowed: {string.Join(", ", s.Allowed)}{(s.ReadOnly ? "; read-only" : "")})");
            }
            return fw;
        }

        private static void ReadDell(FirmwareSnapshot fw, Logger log)
        {
            using (var searcher = new ManagementObjectSearcher(DellAttributes, "SELECT AttributeName, CurrentValue, PossibleValue FROM EnumerationAttribute"))
                foreach (ManagementObject mo in searcher.Get())
                    using (mo)
                    {
                        var name = mo["AttributeName"] as string;
                        if (string.IsNullOrEmpty(name)) continue;
                        fw.Settings[name] = new FirmwareSetting { Name = name, Current = First(mo["CurrentValue"]), Allowed = Strings(mo["PossibleValue"]) };
                    }
            fw.Reachable = true;
            try
            {
                fw.PasswordSet = false;
                using (var searcher = new ManagementObjectSearcher(DellSecurity, "SELECT NameId, IsPasswordSet FROM PasswordObject"))
                    foreach (ManagementObject mo in searcher.Get())
                        using (mo)
                            if (string.Equals(mo["NameId"] as string, "Admin", StringComparison.OrdinalIgnoreCase) && Convert.ToUInt32(mo["IsPasswordSet"]) == 1)
                                fw.PasswordSet = true;
            }
            catch (Exception ex) when (IsWmiError(ex))
            {
                fw.PasswordSet = null;
                log.Detail("Dell password state unreadable: " + ex.Message);
            }
        }

        private static void ReadHp(FirmwareSnapshot fw, Logger log)
        {
            using (var searcher = new ManagementObjectSearcher(HpBios, "SELECT Name, CurrentValue, PossibleValues, IsReadOnly FROM HP_BIOSEnumeration"))
                foreach (ManagementObject mo in searcher.Get())
                    using (mo)
                    {
                        var name = (mo["Name"] as string)?.Trim();
                        if (string.IsNullOrEmpty(name)) continue;
                        fw.Settings[name] = new FirmwareSetting
                        {
                            Name = name, Current = First(mo["CurrentValue"]), Allowed = Strings(mo["PossibleValues"]), ReadOnly = Convert.ToUInt32(mo["IsReadOnly"] ?? 0u) != 0,
                        };
                    }
            fw.Reachable = true;
            var sureAdmin = fw.Find(FirmwareRules.HpSureAdmin);
            fw.SureAdmin = sureAdmin != null && string.Equals(sureAdmin.Current, "Enable", StringComparison.OrdinalIgnoreCase);
            try
            {
                fw.PasswordSet = false;
                using (var searcher = new ManagementObjectSearcher(HpBios, "SELECT Name, IsSet FROM HP_BIOSPassword"))
                    foreach (ManagementObject mo in searcher.Get())
                        using (mo)
                            if (string.Equals((mo["Name"] as string)?.Trim(), "Setup Password", StringComparison.OrdinalIgnoreCase) && Convert.ToUInt32(mo["IsSet"]) == 1)
                                fw.PasswordSet = true;
            }
            catch (Exception ex) when (IsWmiError(ex))
            {
                fw.PasswordSet = null;
                log.Detail("HP password state unreadable: " + ex.Message);
            }
        }

        private static void ReadLenovo(FirmwareSnapshot fw, Logger log)
        {
            using (var searcher = new ManagementObjectSearcher(LenovoWmi, "SELECT CurrentSetting FROM Lenovo_BiosSetting"))
                foreach (ManagementObject mo in searcher.Get())
                    using (mo)
                    {
                        var setting = FirmwareRules.ParseLenovo(mo["CurrentSetting"] as string);
                        if (setting != null) fw.Settings[setting.Name] = setting;
                    }
            fw.Reachable = true;
            foreach (var item in LenovoItems.Where(n => fw.Settings.ContainsKey(n) && fw.Settings[n].Allowed.Count == 0))
            {
                try
                {
                    using (var instance = FirstInstance(LenovoWmi, "Lenovo_GetBiosSelections"))
                    {
                        if (instance == null) break;
                        var input = instance.GetMethodParameters("GetBiosSelections");
                        input["Item"] = item;
                        using (var output = instance.InvokeMethod("GetBiosSelections", input, null))
                            fw.Settings[item].Allowed = FirmwareRules.ParseLenovoSelections(output?["Selections"] as string);
                    }
                }
                catch (Exception ex) when (IsWmiError(ex))
                {
                    log.Detail($"Lenovo allowed values for {item} unreadable: {ex.Message}");
                }
            }
            try
            {
                using (var searcher = new ManagementObjectSearcher(LenovoWmi, "SELECT PasswordState FROM Lenovo_BiosPasswordSettings"))
                    foreach (ManagementObject mo in searcher.Get())
                        using (mo)
                            fw.PasswordSet = (Convert.ToUInt32(mo["PasswordState"]) & 2) != 0;
            }
            catch (Exception ex) when (IsWmiError(ex))
            {
                fw.PasswordSet = null;
                log.Detail("Lenovo password state unreadable: " + ex.Message);
            }
        }

        /// <summary>Dell Command | Configure: the active boot list and the legacy options this model has, read without a password.</summary>
        public static void ReadCctk(FirmwareSnapshot fw, Logger log)
        {
            var cctk = DellTools.CctkPath();
            fw.CctkPresent = cctk != null;
            if (cctk == null) return;
            try
            {
                var bootList = Proc.Run(cctk, "BootOrder --ActiveBootList", log);
                fw.DellActiveBootList = bootList.ExitCode == 0 ? FirmwareRules.ParseActiveBootList(bootList.Output) : null;
                if (fw.DellActiveBootList == null) log.Detail("cctk's active boot list answer wasn't understood: " + bootList.Tail(3));
                foreach (var option in new[] { "LegacyOrom", "AttemptLegacyBoot" })
                {
                    var r = Proc.Run(cctk, "--" + option, log);
                    if (r.ExitCode == 0 && FirmwareRules.CctkAnswered(r.Output, option)) fw.CctkOptions.Add(option);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is System.ComponentModel.Win32Exception)
            {
                fw.DellActiveBootList = null;
                log.Warn("Dell Command | Configure didn't run: " + ex.Message);
            }
        }

        /// <summary>The only way a firmware setting is written. Stops at the first refusal: HP locks after three wrong passwords.</summary>
        public static WriteResult Set(FirmwareSnapshot fw, string name, string value, string password, Logger log)
        {
            var problem = FirmwareRules.CheckWrite(fw, name, value);
            if (problem != null)
            {
                log.Error($"Not written: {problem}.");
                return WriteResult.Refused;
            }
            try
            {
                WriteResult result;
                switch (fw.Vendor)
                {
                    case Vendor.Dell: result = SetDell(name, value, password); break;
                    case Vendor.Hp: result = SetHp(name, value, password); break;
                    case Vendor.Lenovo: result = SetLenovo(name, value, password); break;
                    default: result = WriteResult.NotSupported; break;
                }
                log.Info($"  {Vendors.Name(fw.Vendor)} firmware '{name}' = '{value}': {result}");
                return result;
            }
            catch (Exception ex) when (IsWmiError(ex))
            {
                log.Error($"{Vendors.Name(fw.Vendor)}'s WMI provider failed setting '{name}': {ex.Message}");
                return WriteResult.Failed;
            }
        }

        private static WriteResult SetDell(string name, string value, string password)
        {
            using (var instance = FirstInstance(DellAttributes, "BIOSAttributeInterface"))
            {
                if (instance == null) return WriteResult.NotSupported;
                var input = instance.GetMethodParameters("SetAttribute");
                var secret = string.IsNullOrEmpty(password) ? new byte[0] : Encoding.UTF8.GetBytes(password);
                input["SecType"] = secret.Length == 0 ? 0u : 1u;
                input["SecHndCount"] = (uint)secret.Length;
                input["SecHandle"] = secret;
                input["AttributeName"] = name;
                input["AttributeValue"] = value;
                using (var output = instance.InvokeMethod("SetAttribute", input, null))
                    return FirmwareRules.DellStatus(Convert.ToUInt32(output?["Status"] ?? 1u));
            }
        }

        private static WriteResult SetHp(string name, string value, string password)
        {
            using (var instance = FirstInstance(HpBios, "HP_BIOSSettingInterface"))
            {
                if (instance == null) return WriteResult.NotSupported;
                var input = instance.GetMethodParameters("SetBIOSSetting");
                input["Name"] = name;
                input["Value"] = value;
                input["Password"] = string.IsNullOrEmpty(password) ? "" : "<utf-16/>" + password;
                using (var output = instance.InvokeMethod("SetBIOSSetting", input, null))
                    return FirmwareRules.HpStatus(Convert.ToUInt32(output?["Return"] ?? 4u));
            }
        }

        private static WriteResult SetLenovo(string name, string value, string password)
        {
            bool opcode = HasOpcodeInterface();
            string argument;
            if (string.IsNullOrEmpty(password)) argument = $"{name},{value}";
            else if (opcode)
            {
                var unlocked = LenovoOpcodePassword(password);
                if (unlocked != WriteResult.Ok) return unlocked;
                argument = $"{name},{value}";
            }
            else argument = $"{name},{value},{password},ascii,us;";
            return LenovoCall("Lenovo_SetBiosSetting", "SetBiosSetting", argument);
        }

        /// <summary>Lenovo applies nothing until the settings are saved, once, after the last write.</summary>
        public static WriteResult Save(FirmwareSnapshot fw, string password, Logger log)
        {
            if (fw.Vendor != Vendor.Lenovo) return WriteResult.Ok;
            try
            {
                WriteResult result;
                if (string.IsNullOrEmpty(password)) result = LenovoCall("Lenovo_SaveBiosSettings", "SaveBiosSettings", null);
                else if (HasOpcodeInterface())
                {
                    result = LenovoOpcodePassword(password);
                    if (result == WriteResult.Ok) result = LenovoCall("Lenovo_SaveBiosSettings", "SaveBiosSettings", null);
                }
                else result = LenovoCall("Lenovo_SaveBiosSettings", "SaveBiosSettings", $"{password},ascii,us;");
                log.Info($"  Lenovo settings saved: {result}");
                return result;
            }
            catch (Exception ex) when (IsWmiError(ex))
            {
                log.Error("Lenovo's WMI provider failed saving the settings: " + ex.Message);
                return WriteResult.Failed;
            }
        }

        private static bool HasOpcodeInterface()
        {
            using (var instance = FirstInstance(LenovoWmi, "Lenovo_WmiOpcodeInterface")) return instance != null;
        }

        private static WriteResult LenovoOpcodePassword(string password) =>
            LenovoCall("Lenovo_WmiOpcodeInterface", "WmiOpcodeInterface", $"WmiOpcodePasswordAdmin:{password};");

        private static WriteResult LenovoCall(string className, string method, string parameter)
        {
            using (var instance = FirstInstance(LenovoWmi, className))
            {
                if (instance == null) return WriteResult.NotSupported;
                ManagementBaseObject input = null;
                if (parameter != null)
                {
                    input = instance.GetMethodParameters(method);
                    input["parameter"] = parameter;
                }
                using (var output = instance.InvokeMethod(method, input, null))
                    return FirmwareRules.LenovoStatus(output?["return"] as string);
            }
        }

        /// <summary>
        /// Win32_Tpm.SetPhysicalPresenceRequest(6), "enable and activate", for a TPM Windows sees but the firmware has off.
        /// Asked only when the firmware says Windows may request it. Returns why not, or null when requested.
        /// </summary>
        public static string RequestTpmOn(Logger log)
        {
            try
            {
                using (var tpm = FirstInstance(@"root\CIMV2\Security\MicrosoftTpm", "Win32_Tpm"))
                {
                    if (tpm == null) return "Windows sees no TPM to ask for";
                    var check = tpm.GetMethodParameters("GetPhysicalPresenceConfirmationStatus");
                    check["Operation"] = 6u;
                    using (var status = tpm.InvokeMethod("GetPhysicalPresenceConfirmationStatus", check, null))
                    {
                        var confirmation = Convert.ToUInt32(status?["ConfirmationStatus"] ?? 0u);
                        log.Detail($"Physical presence operation 6 confirmation status {confirmation}");
                        // 0 not implemented, 1 firmware only, 2 blocked by the firmware's settings, 3 allowed with a prompt, 4 allowed.
                        if (confirmation < 3) return "the firmware doesn't accept this request from Windows";
                    }
                    var request = tpm.GetMethodParameters("SetPhysicalPresenceRequest");
                    request["Request"] = 6u;
                    using (var result = tpm.InvokeMethod("SetPhysicalPresenceRequest", request, null))
                    {
                        var code = Convert.ToUInt32(result?["ReturnValue"] ?? 1u);
                        return code == 0 ? null : $"the request returned 0x{code:X8}";
                    }
                }
            }
            catch (Exception ex) when (IsWmiError(ex))
            {
                return "Win32_Tpm failed: " + ex.Message;
            }
        }

        /// <summary>Initialize-Tpm without clearing it; returns whether Windows wants a restart to finish.</summary>
        public static bool InitializeTpm(Logger log)
        {
            var output = Proc.PowerShell("$r = Initialize-Tpm -AllowClear:$false -AllowPhysicalPresence:$false\n\"READY=$($r.TpmReady)\"\n\"RESTART=$($r.RestartRequired)\"", log);
            log.Detail("Initialize-Tpm: " + output.Replace(Environment.NewLine, " "));
            return output.IndexOf("RESTART=True", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static ManagementObject FirstInstance(string scope, string className)
        {
            using (var searcher = new ManagementObjectSearcher(scope, "SELECT * FROM " + className))
            {
                try
                {
                    foreach (ManagementObject mo in searcher.Get()) return mo;
                }
                catch (ManagementException ex) when (ex.ErrorCode == ManagementStatus.InvalidClass || ex.ErrorCode == ManagementStatus.InvalidNamespace)
                {
                    return null;
                }
            }
            return null;
        }

        private static string First(object value) =>
            value is string s ? s : value is string[] array && array.Length > 0 ? array[0] : null;

        private static List<string> Strings(object value) =>
            value is string[] array ? array.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).ToList()
            : value is string s && s.Length > 0 ? new List<string> { s.Trim() }
            : new List<string>();
    }

    /// <summary>
    /// Dell Command | Configure, found or fetched: from Dell's own catalog (CatalogPC.cab), checked against the catalog's MD5
    /// and Dell's Authenticode signature, installed silently.
    /// </summary>
    internal static class DellTools
    {
        public const string CatalogUrl = "https://downloads.dell.com/catalog/CatalogPC.cab";

        public static string CctkPath()
        {
            foreach (var root in new[] { Environment.GetEnvironmentVariable("ProgramFiles(x86)"), Environment.GetEnvironmentVariable("ProgramFiles") })
            {
                if (string.IsNullOrEmpty(root)) continue;
                foreach (var arch in new[] { "X86_64", "x86" })
                {
                    var path = Path.Combine(root, @"Dell\Command Configure", arch, "cctk.exe");
                    if (File.Exists(path)) return path;
                }
            }
            return null;
        }

        public static void Install(FirmwareSnapshot fw, Logger log)
        {
            Directory.CreateDirectory(Paths.Tools);
            var cab = Path.Combine(Paths.Tools, "CatalogPC.cab");
            log.Info("Downloading Dell's update catalog");
            Transfer.Download(CatalogUrl, cab, "  CatalogPC.cab", log);
            var xml = Path.Combine(Paths.Tools, "CatalogPC.xml");
            Fs.DeleteFileIfExists(xml);
            var expand = Proc.Run(Path.Combine(Paths.System32, "expand.exe"), $"\"{cab}\" -F:CatalogPC.xml \"{Paths.Tools}\"", log);
            if (expand.ExitCode != 0 || !File.Exists(xml)) throw new ToolException($"Couldn't expand Dell's catalog ({expand.Hex}): {expand.Tail(2)}");

            DellPackage package;
            try
            {
                using (var stream = File.OpenRead(xml))
                    package = DellCatalog.FindCommandConfigure(stream, fw.SystemSku, SystemProbe.Architecture() == "x64");
            }
            catch (Exception ex) when (ex is System.Xml.XmlException || ex is FormatException)
            {
                throw new ToolException("Dell's catalog couldn't be read: " + ex.Message, ex);
            }
            if (package == null) throw new ToolException("Dell's catalog lists no Dell Command | Configure package for this Windows.");
            if (!package.ListsThisSystem)
                log.Warn($"Dell's catalog doesn't list system ID {fw.SystemSku ?? "(none)"} for Dell Command | Configure; using the newest package ({package.Version}).");

            var exe = Path.Combine(Paths.Tools, package.FileName);
            log.Info($"Downloading Dell Command | Configure {package.Version}");
            Transfer.Download(package.Url, exe, "  " + package.FileName, log);
            var md5 = Fs.Md5(exe);
            if (md5 != package.Md5)
            {
                Fs.DeleteFileIfExists(exe);
                throw new ToolException($"{package.FileName} arrived damaged (MD5 {md5}, Dell's catalog says {package.Md5}).");
            }
            var signature = Proc.PowerShell($"$s = Get-AuthenticodeSignature -FilePath {Proc.Ps(exe)}\n\"STATUS=$($s.Status)\"\n\"SIGNER=$($s.SignerCertificate.Subject)\"", log);
            if (signature.IndexOf("STATUS=Valid", StringComparison.Ordinal) < 0 || signature.IndexOf("Dell", StringComparison.OrdinalIgnoreCase) < 0)
            {
                Fs.DeleteFileIfExists(exe);
                throw new ToolException($"{package.FileName} isn't validly signed by Dell: {signature.Replace(Environment.NewLine, " ").Trim()}");
            }

            log.Info("Installing Dell Command | Configure");
            var install = Proc.Run(exe, "/s", log);
            // Dell Update Packages: 0 installed, 2 installed and wants a restart.
            if (install.ExitCode != 0 && install.ExitCode != 2) throw new ToolException($"Dell Command | Configure didn't install ({install.Hex}).");
            if (CctkPath() == null) throw new ToolException("Dell Command | Configure installed, but cctk.exe isn't where Dell puts it.");
            log.Success("Dell Command | Configure installed.");
        }

        /// <summary>One cctk command; the password goes on the command line, and only a masked copy reaches the log.</summary>
        public static ProcResult Run(string arguments, string password, Logger log)
        {
            var cctk = CctkPath() ?? throw new ToolException("Dell Command | Configure (cctk.exe) isn't installed.");
            // Quoted by the Windows argument rules: a space or a quote in the password mustn't split it into a wrong one.
            var quoted = string.IsNullOrEmpty(password) ? null : SetupCommand.Argument(password);
            var full = quoted == null ? arguments : $"{arguments} --ValSetupPwd={quoted}";
            var r = Proc.Run(cctk, full, log, logArguments: quoted == null ? full : Secrets.Mask(Secrets.Mask(full, quoted), password));
            r.Output = Secrets.Mask(r.Output, password);
            return r;
        }
    }
}
