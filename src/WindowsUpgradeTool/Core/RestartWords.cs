using System;

namespace WindowsUpgradeTool.Core
{
    /// <summary>What the person at the device is told about a restart the tool makes: an upgrade's takes a long time.</summary>
    public static class RestartWords
    {
        public const string UpgradeTakes = "It can take 30–90 minutes, with a few restarts. Leave the PC on and plugged in.";
        public const string RepairsTake = "It may take longer than usual.";

        /// <summary>
        /// shutdown.exe's comment, 512 characters at most: who restarts the PC, why, how long it takes and who to ask.
        /// </summary>
        public static string Comment(string reason, Branding branding) => $"{branding.Sender}: {reason}.{HowLong(reason)}{branding.ContactLine()}";

        /// <summary>" It can take 30–90 minutes…" for an upgrade's restart, a shorter note for the repairs', nothing otherwise.</summary>
        public static string HowLong(string reason)
        {
            if (string.IsNullOrEmpty(reason)) return "";
            // A restart before the upgrade (repairs, pending changes) is an ordinary one, if maybe slower.
            if (reason.IndexOf("repair", StringComparison.OrdinalIgnoreCase) >= 0 || reason.IndexOf("before the upgrade", StringComparison.OrdinalIgnoreCase) >= 0)
                return " " + RepairsTake;
            return reason.IndexOf("upgrad", StringComparison.OrdinalIgnoreCase) >= 0 ? " " + UpgradeTakes : "";
        }
    }
}
