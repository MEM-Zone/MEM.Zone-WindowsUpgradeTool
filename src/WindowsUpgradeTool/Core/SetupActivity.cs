using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace WindowsUpgradeTool.Core
{
    /// <summary>One line of Setup's setupact.log: "2026-12-09 16:45:12, Info                  MOUPG  CSetupManager::Execute: …".</summary>
    public sealed class SetupActLine
    {
        public string Level { get; set; }
        /// <summary>MOUPG, SP, CONX… when the line names one; empty otherwise.</summary>
        public string Component { get; set; }
        public string Message { get; set; }

        public bool IsError => string.Equals(Level, "Error", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>What the tool's log shows of Setup's own log while Setup runs, so a stall can be told from slow work.</summary>
    public static class SetupActivity
    {
        private static readonly Regex Progress = new Regex(@"Overall progress:\s*\[?(\d{1,3})%", RegexOptions.IgnoreCase);

        /// <summary>Null for a line that isn't one of Setup's (a continuation, a blank).</summary>
        public static SetupActLine Parse(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return null;
            int comma = line.IndexOf(", ", StringComparison.Ordinal);
            if (comma < 10 || !char.IsDigit(line[0])) return null;
            var rest = line.Substring(comma + 2).TrimStart();
            var level = rest.Split(new[] { ' ' }, 2, StringSplitOptions.RemoveEmptyEntries);
            if (level.Length == 0) return null;
            var after = level.Length > 1 ? level[1].TrimStart() : "";
            var component = after.Split(new[] { ' ' }, 2, StringSplitOptions.RemoveEmptyEntries);
            bool named = component.Length == 2 && component[0].Length <= 8 && component[0].All(c => char.IsUpper(c) || char.IsDigit(c));
            return new SetupActLine
            {
                Level = level[0],
                Component = named ? component[0] : "",
                Message = (named ? component[1] : after).Trim(),
            };
        }

        /// <summary>Setup's own overall percentage, when the line reports it.</summary>
        public static int? OverallProgress(string message)
        {
            var m = Progress.Match(message ?? "");
            return m.Success && int.TryParse(m.Groups[1].Value, out var p) && p <= 100 ? p : (int?)null;
        }

        /// <summary>A line short enough for the log's list.</summary>
        public static string Short(string message, int max = 160) =>
            message == null || message.Length <= max ? message : message.Substring(0, max - 1) + "…";
    }
}
