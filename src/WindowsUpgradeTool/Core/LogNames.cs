using System;
using System.Collections.Generic;

namespace WindowsUpgradeTool.Core
{
    /// <summary>Names for a device's logs in its results folder (results\COMPUTER), where they all sit side by side.</summary>
    public static class LogNames
    {
        /// <summary>The folder under the tool's Logs where a failed run's Setup logs are kept, already under their flat names.</summary>
        public const string SetupFailure = "SetupFailure";

        /// <summary>
        /// A Setup log's flat name: the Panther logs of C:'s $WINDOWS.~BT keep their own (setupact.log, setuperr.log); any
        /// other is prefixed with where it came from: Rollback_setupact.log, D_setupact.log for /TempDrive D,
        /// UnattendGC_setupact.log for a Panther subfolder.
        /// </summary>
        /// <param name="drive">The /TempDrive letter whose $WINDOWS.~BT it came from; null for C:'s.</param>
        /// <param name="part">Panther or Rollback.</param>
        /// <param name="relative">The path under that folder.</param>
        public static string Setup(string drive, string part, string relative)
        {
            var parts = new List<string>();
            if (drive != null) parts.Add(drive);
            if (!string.Equals(part, "Panther", StringComparison.OrdinalIgnoreCase)) parts.Add(part);
            parts.AddRange(relative.Split('\\'));
            return string.Join("_", parts);
        }

        /// <summary>A file under the tool's Logs, by its path there: SetupFailure's keep their names; other folders join the path with '_'.</summary>
        public static string Flat(string relative)
        {
            var kept = SetupFailure + "\\";
            return relative.StartsWith(kept, StringComparison.OrdinalIgnoreCase) ? relative.Substring(kept.Length) : relative.Replace('\\', '_');
        }
    }
}
