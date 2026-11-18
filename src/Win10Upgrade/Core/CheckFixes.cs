namespace Win10Upgrade.Core
{
    public enum CheckFix { None, FreeUpSpace, Restart, CheckAgain, ChooseMedia, EnterKey, ChooseTempDrive, RemoveLock, ChooseDrivers }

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
                case "setup": return CheckFix.ChooseMedia;
                case "prokey": return CheckFix.EnterKey;
                case "tempdrive": return CheckFix.ChooseTempDrive;
                case "lock": return CheckFix.RemoveLock;
                case "encryption": return CheckFix.ChooseDrivers;
                default: return CheckFix.None;
            }
        }

        public static string Label(CheckFix fix)
        {
            switch (fix)
            {
                case CheckFix.FreeUpSpace: return "Free Up Space";
                case CheckFix.Restart: return "Restart…";
                case CheckFix.CheckAgain: return "Check Again";
                case CheckFix.ChooseMedia: return "Choose…";
                case CheckFix.EnterKey: return "Enter Key";
                case CheckFix.ChooseTempDrive: return "Choose Drive";
                case CheckFix.RemoveLock: return "Remove Lock…";
                case CheckFix.ChooseDrivers: return "Choose Drivers…";
                default: return null;
            }
        }
    }
}
