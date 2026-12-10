using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace WindowsUpgradeTool.Core
{
    /// <summary>
    /// Windows' servicing log (CBS.log, always in English) records an update's install as it goes: "Progress: UI message
    /// updated. Operation type: Update. Stage: 1 out of 2. Percent progress: 54." wusa shows nothing while it installs, so
    /// this is the progress the window shows for it.
    /// </summary>
    public static class ServicingLog
    {
        private static readonly Regex Progress = new Regex(
            @"(?:Stage:\s*(?<stage>\d+)\s*out of\s*(?<of>\d+)\D*?)?Percent progress:\s*(?<pct>\d{1,3})",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>The install's overall percentage on a progress line, across its stages; null for any other line.</summary>
        public static int? Percent(string line)
        {
            var m = Progress.Match(line ?? "");
            if (!m.Success) return null;
            int pct = Math.Min(100, int.Parse(m.Groups["pct"].Value, CultureInfo.InvariantCulture));
            if (!m.Groups["stage"].Success) return pct;
            int of = Math.Max(1, int.Parse(m.Groups["of"].Value, CultureInfo.InvariantCulture));
            int stage = Math.Max(1, Math.Min(of, int.Parse(m.Groups["stage"].Value, CultureInfo.InvariantCulture)));
            return ((stage - 1) * 100 + pct) / of;
        }
    }
}
