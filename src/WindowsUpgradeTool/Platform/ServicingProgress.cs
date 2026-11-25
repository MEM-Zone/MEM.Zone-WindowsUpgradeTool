using System;
using System.IO;
using System.Text;
using System.Threading;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>
    /// Follows CBS.log while wusa installs an update, which it does without a word: the install's own percentage under the
    /// step's circle and every tenth in the log, and the log's growth as the "last activity" beside the clock.
    /// </summary>
    internal sealed class ServicingProgress : IDisposable
    {
        private static readonly string CbsLog = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Logs\CBS\CBS.log");
        /// <summary>A tick reads at most this much; more means the log raced ahead and only its end matters.</summary>
        private const int MaxRead = 4 * 1024 * 1024;

        private readonly string _label;
        private readonly Logger _log;
        private readonly Timer _timer;
        private readonly object _gate = new object();
        private long _position;
        private string _partial = "";
        private int _logged = -1;
        private bool _stopped;

        private ServicingProgress(string label, Logger log)
        {
            _label = label;
            _log = log;
            // Only what's written from now on: earlier installs' lines say nothing about this one.
            _position = Length();
            Ui.Activity(DateTime.UtcNow);
            _timer = new Timer(_ => Tick(), null, 2000, 2000);
        }

        public static ServicingProgress Follow(string label, Logger log) => new ServicingProgress(label, log);

        private void Tick()
        {
            lock (_gate)
            {
                if (_stopped) return;
                string text;
                try
                {
                    using (var stream = new FileStream(CbsLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        // Servicing starts a new CBS.log when the old one grows too big.
                        if (stream.Length < _position)
                        {
                            _position = 0;
                            _partial = "";
                        }
                        if (stream.Length == _position) return;
                        if (stream.Length - _position > MaxRead)
                        {
                            _position = stream.Length - MaxRead;
                            _partial = "";
                        }
                        stream.Position = _position;
                        var buffer = new byte[stream.Length - _position];
                        int read = stream.Read(buffer, 0, buffer.Length);
                        _position += read;
                        text = _partial + Encoding.UTF8.GetString(buffer, 0, read);
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    return;
                }
                Ui.Activity(DateTime.UtcNow);
                // The last line may still be being written: it's read whole at the next tick.
                int end = text.LastIndexOf('\n');
                _partial = end < 0 ? text : text.Substring(end + 1);
                int? percent = null;
                foreach (var line in (end < 0 ? "" : text.Substring(0, end)).Split('\n'))
                    if (ServicingLog.Percent(line) is int p) percent = p;
                if (percent == null) return;
                Ui.Progress(_label, Math.Min(99, percent.Value));
                if (percent.Value / 10 > _logged)
                {
                    _logged = percent.Value / 10;
                    _log.Detail($"  {_label}: {percent}%");
                }
            }
        }

        private static long Length()
        {
            try { return new FileInfo(CbsLog).Length; }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return 0; }
        }

        public void Dispose()
        {
            lock (_gate) _stopped = true;
            _timer.Dispose();
            Ui.Activity(null);
        }
    }
}
