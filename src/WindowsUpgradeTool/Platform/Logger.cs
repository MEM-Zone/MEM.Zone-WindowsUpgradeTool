using System;
using System.IO;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>Writes to the log file and the console. Product keys must be masked before they get here.</summary>
    internal sealed class Logger
    {
        private readonly object _gate = new object();
        private readonly bool _echo;
        private DateTime? _stamp;

        /// <param name="echo">False for the window's own checks: their lines go to the file only, never into a running command's messages.</param>
        public Logger(string file, bool echo = true)
        {
            File = file;
            _echo = echo;
            Directory.CreateDirectory(Path.GetDirectoryName(file));
        }

        public string File { get; }

        /// <summary>Lines written until it's disposed carry <paramref name="local"/>: a remote run's lines replayed later keep their own time.</summary>
        public IDisposable Dated(DateTime local)
        {
            lock (_gate) _stamp = local;
            return new Undated(this);
        }

        private sealed class Undated : IDisposable
        {
            private readonly Logger _log;
            public Undated(Logger log) => _log = log;
            public void Dispose()
            {
                lock (_log._gate) _log._stamp = null;
            }
        }

        public void Info(string message) => Write("INFO", message, MessageLevel.Info);
        public void Success(string message) => Write("INFO", message, MessageLevel.Success);
        public void Warn(string message) => Write("WARN", message, MessageLevel.Warning);
        public void Error(string message) => Write("ERROR", message, MessageLevel.Error);

        /// <summary>File only.</summary>
        public void Detail(string message) => Write("DEBUG", message, null);

        public void Plan(System.Collections.Generic.IList<string> steps)
        {
            Write("PLAN", string.Join(" | ", steps), null);
            Ui.Plan(steps);
        }

        /// <summary>A step boundary is also where a requested cancel takes effect.</summary>
        /// <param name="parts">How many DISM runs the step makes, when known; see <see cref="IUiSink.Step"/>.</param>
        public void Step(string name, int parts = 0)
        {
            Cancellation.ThrowIfRequested();
            Write("STEP", name, null);
            Ui.Step(name, parts);
        }

        private void Write(string level, string message, MessageLevel? shown)
        {
            lock (_gate)
            {
                try
                {
                    System.IO.File.AppendAllText(File, $"{_stamp ?? DateTime.Now:yyyy-MM-dd HH:mm:ss} [{level}] {message}{Environment.NewLine}");
                }
                catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException)
                {
                    // The log is a record, not the work: a full or vanished drive only loses lines; the window still shows them.
                }
            }
            if (shown.HasValue && _echo) Ui.Message(shown.Value, message);
        }
    }
}
