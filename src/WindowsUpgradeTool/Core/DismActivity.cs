using System;

namespace WindowsUpgradeTool.Core
{
    /// <summary>
    /// Whether a long DISM run still works, when its bar can't say: the servicing processes' CPU time going up, or DISM's and
    /// CBS's logs changing size, counts as activity.
    /// </summary>
    public sealed class DismActivity
    {
        /// <summary>Long enough for the slowest quiet stretch of a cumulative update seen in practice.</summary>
        public static readonly TimeSpan StuckAfter = TimeSpan.FromMinutes(15);

        private bool _sampled;
        private TimeSpan _cpu;
        private long _logBytes;

        public DismActivity(DateTime startedUtc)
        {
            LastActiveUtc = startedUtc;
        }

        public DateTime LastActiveUtc { get; private set; }

        /// <param name="cpu">CPU time of DISM and its servicing processes so far.</param>
        /// <param name="logBytes">The DISM and CBS logs' combined size.</param>
        public void Sample(DateTime nowUtc, TimeSpan cpu, long logBytes)
        {
            if (_sampled && (cpu > _cpu || logBytes != _logBytes)) LastActiveUtc = nowUtc;
            _sampled = true;
            _cpu = cpu;
            _logBytes = logBytes;
        }

        public static string Describe(TimeSpan quiet)
        {
            if (quiet < TimeSpan.FromMinutes(1)) return $"DISM is working · last activity {Math.Max(0, (int)quiet.TotalSeconds)} s ago";
            int minutes = (int)quiet.TotalMinutes;
            var text = $"No DISM activity for {minutes} minute{(minutes == 1 ? "" : "s")}";
            return quiet >= StuckAfter ? text + ": it may be stuck; Cancel stops it and discards the mounted image" : text;
        }
    }
}
