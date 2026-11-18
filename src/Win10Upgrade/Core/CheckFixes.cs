namespace Win10Upgrade.Core
{
    public enum CheckFix { None, FreeUpSpace, Restart, CheckAgain, ChooseMedia, EnterKey, ChooseTempDrive }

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
                default: return CheckFix.None;
            }
        }

        public static string Label(CheckFix fix)
        {
            switch (fix)
            {
                case CheckFix.FreeUpSpace: return "Free up space";
                case CheckFix.Restart: return "Restart";
                case CheckFix.CheckAgain: return "Check again";
                case CheckFix.ChooseMedia: return "Choose media";
                case CheckFix.EnterKey: return "Enter key";
                case CheckFix.ChooseTempDrive: return "Pick drive";
                default: return null;
            }
        }
    }
}
