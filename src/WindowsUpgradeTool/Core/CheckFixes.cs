namespace WindowsUpgradeTool.Core
{
    public enum CheckFix { None, FreeUpSpace, Restart, CheckAgain, ChooseMedia, EnterKey, ChooseTempDrive, RemoveLock, ChooseDrivers, EnableTpm, EnableSecureBoot, ConvertToGpt, Repair }

    /// <summary>The one-click fix the window offers next to a check that stops or warns, keyed on Preflight's check ids.</summary>
    public static class CheckFixes
    {
        public static CheckFix For(CheckResult check)
        {
            if (check.Severity != Severity.Stop && check.Severity != Severity.Warn) return CheckFix.None;
            switch (check.Id)
            {
                case "disk": return CheckFix.FreeUpSpace;
                case "reboot": return CheckFix.Restart;
                case "power":
                case "setuprunning": return CheckFix.CheckAgain;
                case "media":
                case "hash":
                case "image":
                case "setup":
                case "target": return CheckFix.ChooseMedia;
                case "mount": return CheckFix.Repair;
                case "prokey": return CheckFix.EnterKey;
                case "tempdrive": return CheckFix.ChooseTempDrive;
                case "lock": return CheckFix.RemoveLock;
                case "encryption": return CheckFix.ChooseDrivers;
                // Windows 11 prerequisites, each fixed by 'prepare-win11 /Fix ...'; legacy BIOS boot goes away with the
                // disk conversion, which also switches the firmware to UEFI. A warning there means the probe couldn't tell,
                // and an unknown state is never offered a fix.
                case "tpm": return check.Severity == Severity.Stop ? CheckFix.EnableTpm : CheckFix.None;
                case "secureboot": return CheckFix.EnableSecureBoot;
                case "uefi":
                case "gpt": return check.Severity == Severity.Stop ? CheckFix.ConvertToGpt : CheckFix.None;
                default: return CheckFix.None;
            }
        }

        public static string Label(CheckFix fix)
        {
            switch (fix)
            {
                case CheckFix.FreeUpSpace: return "Free Up Space…";
                case CheckFix.Restart: return "Restart…";
                case CheckFix.CheckAgain: return "Check Again";
                case CheckFix.ChooseMedia: return "Choose…";
                case CheckFix.EnterKey: return "Enter Key";
                case CheckFix.ChooseTempDrive: return "Choose Automatically";
                case CheckFix.RemoveLock: return "Remove Lock…";
                case CheckFix.ChooseDrivers: return "Choose Drivers…";
                case CheckFix.EnableTpm: return "Turn On TPM…";
                case CheckFix.EnableSecureBoot: return "Turn On Secure Boot…";
                case CheckFix.ConvertToGpt: return "Convert Disk…";
                case CheckFix.Repair: return "Repair…";
                default: return null;
            }
        }
    }
}
