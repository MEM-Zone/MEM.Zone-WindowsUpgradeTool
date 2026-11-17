using System;
using System.IO;

namespace Win10Upgrade.Platform
{
    /// <summary>Writes to the log file and the console. Product keys must be masked before they get here.</summary>
    internal sealed class Logger
    {
        private readonly object _gate = new object();

        public Logger(string file)
        {
            File = file;
            Directory.CreateDirectory(Path.GetDirectoryName(file));
        }

        public string File { get; }

        public void Info(string message) => Write("INFO", message, ConsoleColor.Gray);
        public void Success(string message) => Write("INFO", message, ConsoleColor.Green);
        public void Warn(string message) => Write("WARN", message, ConsoleColor.Yellow);
        public void Error(string message) => Write("ERROR", message, ConsoleColor.Red);

        /// <summary>File only.</summary>
        public void Detail(string message) => Write("DEBUG", message, null);

        private void Write(string level, string message, ConsoleColor? color)
        {
            lock (_gate)
            {
                System.IO.File.AppendAllText(File, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{level}] {message}{Environment.NewLine}");
            }
            if (color.HasValue) ConsoleUi.Line(message, color.Value);
        }
    }
}
