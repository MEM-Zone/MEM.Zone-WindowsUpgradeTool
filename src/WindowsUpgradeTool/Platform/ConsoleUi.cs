using System;
using System.Collections.Generic;
using System.Text;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    internal enum MessageLevel { Info, Success, Warning, Error }

    /// <summary>Where the flows report to and ask from: the console (headless) or the window.</summary>
    internal interface IUiSink
    {
        bool Interactive { get; }
        void Message(MessageLevel level, string text);
        /// <summary>The start of a named step; the window times each one.</summary>
        /// <param name="parts">How many DISM runs the step makes, when the flow knows: the window then shows "part N of M"
        /// and one bar for the whole step. 0: each run has its own bar.</param>
        void Step(string name, int parts);
        /// <summary>A DISM run starts, described in words.</summary>
        void Part(string what);
        /// <summary>When the running DISM last showed activity (CPU or log writes); null when it has ended.</summary>
        void Activity(DateTime? lastActiveUtc);
        /// <param name="percent">Null: still working, with nothing left to measure.</param>
        void Progress(string label, int? percent);
        void EndProgress();
        /// <param name="details">"Label: value" lines summarising what happens next, or null.</param>
        bool Confirm(string question, string details);
        string ReadSecret(string prompt);
        void Checks(IList<CheckResult> checks);
        /// <summary>The steps a command will take, in order; Step names match them.</summary>
        void Plan(IList<string> steps);
        /// <summary>A raw line from DISM, for the window's details view.</summary>
        void Output(string line);
    }

    internal static class Ui
    {
        public static IUiSink Sink { get; set; } = new ConsoleSink();

        public static bool Interactive => Sink.Interactive;
        public static void Message(MessageLevel level, string text) => Sink.Message(level, text);
        public static void Step(string name, int parts) => Sink.Step(name, parts);
        public static void Part(string what) => Sink.Part(what);
        public static void Activity(DateTime? lastActiveUtc) => Sink.Activity(lastActiveUtc);
        public static void Progress(string label, int? percent) => Sink.Progress(label, percent);
        public static void EndProgress() => Sink.EndProgress();
        public static bool Confirm(string question) => Sink.Confirm(question, null);
        public static bool Confirm(string question, string details) => Sink.Confirm(question, details);
        public static string ReadSecret(string prompt) => Sink.ReadSecret(prompt);
        public static void PrintChecks(IList<CheckResult> checks) => Sink.Checks(checks);
        public static void Plan(IList<string> steps) => Sink.Plan(steps);
        public static void Output(string line) => Sink.Output(line);

        public static string Tag(Severity s)
        {
            switch (s)
            {
                case Severity.Pass: return "[ OK ]";
                case Severity.Info: return "[INFO]";
                case Severity.Warn: return "[WARN]";
                default: return "[STOP]";
            }
        }
    }

    /// <summary>Headless mode: the scheduled task, Setup's hook scripts and /Silent.</summary>
    internal sealed class ConsoleSink : IUiSink
    {
        private readonly object _gate = new object();
        private bool _progressOpen;

        public void Plan(IList<string> steps) { }

        public void Output(string line) { }

        public bool Interactive => Environment.UserInteractive && !Console.IsInputRedirected;

        public void Message(MessageLevel level, string text)
        {
            lock (_gate)
            {
                EndProgressLocked();
                var previous = Console.ForegroundColor;
                Console.ForegroundColor = Color(level);
                Console.WriteLine(text);
                Console.ForegroundColor = previous;
            }
        }

        public void Part(string what) => Progress(what, null);

        public void Activity(DateTime? lastActiveUtc) { }

        public void Step(string name, int parts)
        {
            lock (_gate)
            {
                EndProgressLocked();
                var previous = Console.ForegroundColor;
                Console.ForegroundColor = ConsoleColor.Cyan;
                Console.WriteLine("» " + name);
                Console.ForegroundColor = previous;
            }
        }

        public void Progress(string label, int? percent)
        {
            if (!Interactive) return;
            lock (_gate)
            {
                var text = percent == null ? label + " …" : label + " " + Math.Max(0, Math.Min(100, percent.Value)) + "%";
                Console.Write("\r" + text.PadRight(60));
                _progressOpen = true;
            }
        }

        public void EndProgress()
        {
            lock (_gate) EndProgressLocked();
        }

        private void EndProgressLocked()
        {
            if (!_progressOpen) return;
            Console.WriteLine();
            _progressOpen = false;
        }

        /// <summary>The details are already in the log lines above the question.</summary>
        public bool Confirm(string question, string details)
        {
            if (!Interactive) return false;
            lock (_gate)
            {
                EndProgressLocked();
                Console.Write(question + " [y/N] ");
            }
            var answer = (Console.ReadLine() ?? "").Trim().ToLowerInvariant();
            return answer == "y" || answer == "yes";
        }

        /// <summary>Reads a product key without echoing it.</summary>
        public string ReadSecret(string prompt)
        {
            if (!Interactive) throw new ToolException("A product key prompt needs an interactive console.");
            lock (_gate)
            {
                EndProgressLocked();
                Console.Write(prompt);
            }
            var sb = new StringBuilder();
            while (true)
            {
                var k = Console.ReadKey(true);
                if (k.Key == ConsoleKey.Enter) break;
                if (k.Key == ConsoleKey.Backspace)
                {
                    if (sb.Length == 0) continue;
                    sb.Length--;
                    Console.Write("\b \b");
                    continue;
                }
                if (char.IsControl(k.KeyChar)) continue;
                sb.Append(k.KeyChar);
                Console.Write('*');
            }
            Console.WriteLine();
            return sb.ToString();
        }

        public void Checks(IList<CheckResult> checks)
        {
            lock (_gate)
            {
                EndProgressLocked();
                Console.WriteLine();
                foreach (var c in checks)
                {
                    var previous = Console.ForegroundColor;
                    Console.ForegroundColor = Color(c.Severity);
                    Console.Write(Ui.Tag(c.Severity));
                    Console.ForegroundColor = previous;
                    Console.WriteLine(" " + c.Title);
                    if (c.Detail.Length == 0) continue;
                    Console.ForegroundColor = ConsoleColor.DarkGray;
                    Console.WriteLine("       " + c.Detail);
                    Console.ForegroundColor = previous;
                }
                Console.WriteLine();
            }
        }

        /// <summary>Keeps the window open when the exe was started from Explorer or Run rather than a prompt.</summary>
        public static void PauseIfOwnConsole()
        {
            if (!Environment.UserInteractive || Console.IsInputRedirected || !OwnsConsole()) return;
            Console.Write("Press Enter to close.");
            Console.ReadLine();
        }

        public static bool OwnsConsole()
        {
            var ids = new uint[2];
            return Native.GetConsoleProcessList(ids, (uint)ids.Length) == 1;
        }

        private static ConsoleColor Color(MessageLevel level)
        {
            switch (level)
            {
                case MessageLevel.Success: return ConsoleColor.Green;
                case MessageLevel.Warning: return ConsoleColor.Yellow;
                case MessageLevel.Error: return ConsoleColor.Red;
                default: return ConsoleColor.Gray;
            }
        }

        private static ConsoleColor Color(Severity s)
        {
            switch (s)
            {
                case Severity.Pass: return ConsoleColor.Green;
                case Severity.Info: return ConsoleColor.Cyan;
                case Severity.Warn: return ConsoleColor.Yellow;
                default: return ConsoleColor.Red;
            }
        }
    }

    /// <summary>Expected, user-fixable failures: printed without a stack trace.</summary>
    internal sealed class ToolException : Exception
    {
        public ToolException(string message) : base(message) { }
        public ToolException(string message, Exception inner) : base(message, inner) { }
    }
}
