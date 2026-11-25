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

        /// <param name="image">An image a build services (it can be cancelled), rather than this Windows (it can't be stopped halfway).</param>
        public static string Describe(TimeSpan quiet, bool image = true)
        {
            if (quiet < TimeSpan.FromMinutes(1))
                return $"{(image ? "DISM" : "Windows")} is working · last activity {Math.Max(0, (int)quiet.TotalSeconds)} s ago";
            int minutes = (int)quiet.TotalMinutes;
            var text = $"No {(image ? "DISM" : "servicing")} activity for {minutes} minute{(minutes == 1 ? "" : "s")}";
            if (quiet < StuckAfter) return text;
            return text + (image
                ? ": it may be stuck; Cancel stops it and discards the mounted image"
                : ": large updates can pause this long. Windows can't be stopped halfway, so let it finish");
        }
    }
}
