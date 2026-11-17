using System;
using System.Collections.Generic;
using System.Text;
using Win10Upgrade.Core;

namespace Win10Upgrade.Platform
{
    internal static class ConsoleUi
    {
        private static readonly object Gate = new object();
        private static bool _progressOpen;

        public static bool Interactive => Environment.UserInteractive && !Console.IsInputRedirected;

        public static void Line(string text, ConsoleColor color)
        {
            lock (Gate)
            {
                EndProgressLocked();
                var previous = Console.ForegroundColor;
                Console.ForegroundColor = color;
                Console.WriteLine(text);
                Console.ForegroundColor = previous;
            }
        }

        public static void Progress(string label, int percent)
        {
            if (!Interactive) return;
            lock (Gate)
            {
                Console.Write("\r" + (label + " " + Math.Max(0, Math.Min(100, percent)) + "%").PadRight(60));
                _progressOpen = true;
            }
        }

        public static void EndProgress()
        {
            lock (Gate) EndProgressLocked();
        }

        private static void EndProgressLocked()
        {
            if (!_progressOpen) return;
            Console.WriteLine();
            _progressOpen = false;
        }

        public static bool Confirm(string question)
        {
            if (!Interactive) return false;
            lock (Gate)
            {
                EndProgressLocked();
                Console.Write(question + " [y/N] ");
            }
            var answer = (Console.ReadLine() ?? "").Trim().ToLowerInvariant();
            return answer == "y" || answer == "yes";
        }

        /// <summary>Reads a product key without echoing it.</summary>
        public static string ReadSecret(string prompt)
        {
            if (!Interactive) throw new ToolException("A product key prompt needs an interactive console.");
            lock (Gate)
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

        public static void PrintChecks(IEnumerable<CheckResult> checks)
        {
            foreach (var c in checks)
            {
                lock (Gate)
                {
                    EndProgressLocked();
                    var previous = Console.ForegroundColor;
                    Console.ForegroundColor = Color(c.Severity);
                    Console.Write(Tag(c.Severity));
                    Console.ForegroundColor = previous;
                    Console.WriteLine(" " + c.Title);
                    if (c.Detail.Length > 0)
                    {
                        Console.ForegroundColor = ConsoleColor.DarkGray;
                        Console.WriteLine("       " + c.Detail);
                        Console.ForegroundColor = previous;
                    }
                }
            }
        }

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

        /// <summary>Keeps the window open when the exe was double-clicked rather than run from a prompt.</summary>
        public static void PauseIfOwnConsole()
        {
            if (!Interactive) return;
            var ids = new uint[2];
            if (Native.GetConsoleProcessList(ids, (uint)ids.Length) != 1) return;
            Console.Write("Press Enter to close.");
            Console.ReadLine();
        }
    }

    /// <summary>Expected, user-fixable failures: printed without a stack trace.</summary>
    internal sealed class ToolException : Exception
    {
        public ToolException(string message) : base(message) { }
        public ToolException(string message, Exception inner) : base(message, inner) { }
    }
}
