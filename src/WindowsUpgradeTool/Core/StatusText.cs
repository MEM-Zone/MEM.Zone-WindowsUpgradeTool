using System;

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

        public static bool IsUpdateLane(string lane) =>
            string.Equals(lane, nameof(Lane.FinishOnly), StringComparison.OrdinalIgnoreCase);

        public static string ActionName(string lane) => IsUpdateLane(lane) ? "Update" : "Upgrade";

        public static string FromLabel(string lane) => IsUpdateLane(lane) ? "Updated from" : "Upgraded from";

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

        public static string Label(string outcome, string lane)
        {
            if (IsUpdateLane(lane))
            {
                switch (outcome)
                {
                    case "Success": return "Updated";
                    case "Partial": return "Updated, not finished";
                    case "Failed": return "Update failed";
                    case "Ready": return "Ready to update";
                    case "Blocked": return "Can't update yet";
                    case "Upgrading":
                    case "Running":
                    case "InProgress": return "Updating";
                }
            }
            return Label(outcome);
        }

        public static string DetailTitle(string outcome, string lane)
        {
            if (IsUpdateLane(lane))
            {
                switch (outcome)
                {
                    case "Success": return "Updated";
                    case "Partial": return "Updated, not finished";
                    case "Failed": return "Update failed";
                    case "Running":
                    case "Upgrading":
                    case "InProgress": return "Updating";
                    case "Ready": return "Ready to update";
                    case "Blocked": return "Can't update yet";
                    default: return Label(outcome, lane);
                }
            }
            switch (outcome)
            {
                case "Success": return "Upgraded";
                case "Partial": return "Upgraded, not finished";
                case "Failed": return "The upgrade failed";
                case "Running":
                case "Upgrading":
                case "InProgress": return "Upgrading";
                case "Ready": return "Ready to upgrade";
                case "Blocked": return "Can't upgrade yet";
                default: return Label(outcome);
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
