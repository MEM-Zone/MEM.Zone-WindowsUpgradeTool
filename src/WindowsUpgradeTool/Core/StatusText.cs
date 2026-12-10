namespace WindowsUpgradeTool.Core
{
    public enum StatusGroup { Attention, Ready, Upgraded, Other }

    /// <summary>
    /// The words the window shows for a stored outcome or readiness. Stored values (result.json, the detection key) stay as
    /// they are: detection rules read them.
    /// </summary>
    public static class StatusText
    {
        /// <summary>Upgrading, but the device hasn't answered for over an hour. Never stored: it depends on when it's looked at.</summary>
        public const string NoContact = "NoContact";

        public static string Label(string status)
        {
            switch (status)
            {
                case "Success": return "Upgraded";
                case "Partial": return "Upgraded, not finished";
                case "InProgress": return "Upgrading";
                case NoContact: return "No contact, check the device";
                case "Failed": return "Failed";
                case "RolledBack": return "Rolled back";
                case "WentBack": return "Went back";
                case "Ready": return "Ready to upgrade";
                case "Blocked": return "Can't upgrade yet";
                default: return "Unknown";
            }
        }

        /// <summary>Needs Attention: anything an operator has to act on before the device is done.</summary>
        public static StatusGroup Group(string status)
        {
            switch (status)
            {
                case "Success": return StatusGroup.Upgraded;
                case "Ready": return StatusGroup.Ready;
                case "InProgress": return StatusGroup.Other;
                default: return StatusGroup.Attention;
            }
        }

        public static string Method(string lane)
        {
            switch (lane)
            {
                case nameof(Lane.Iso): return "Windows Setup";
                case nameof(Lane.Fast): return "Enablement package";
                case nameof(Lane.FinishOnly): return "Updates only";
                default: return "";
            }
        }
    }
}
