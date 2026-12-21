using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace WindowsUpgradeTool.Core
{
    public enum LogLevel { Detail, Info, Step, Warning, Error }

    public sealed class LogEntry
    {
        public DateTime? Time { get; set; }
        public LogLevel Level { get; set; }
        /// <summary>Setup's component (SP, MOUPG, CONX, MIG…); empty for the tool's own lines.</summary>
        public string Source { get; set; } = "";
        public string Message { get; set; }
        /// <summary>The line it starts on, 1-based.</summary>
        public int Line { get; set; }
    }

    /// <summary>
    /// The lines of the logs the log viewer reads, as entries: the tool's own ("2026-11-24 16:27:15 [INFO] …") and Setup's
    /// setupact.log and setuperr.log ("2026-11-24 17:52:53, Error   SP   …"). A tool line without a time continues the one
    /// before it (an exception's stack); one in Setup's logs is an entry of its own (WIM library notes).
    /// </summary>
    public static class LogLines
    {
        private static readonly Regex Tool = new Regex(@"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}) \[(INFO|WARN|ERROR|DEBUG|STEP|PLAN)\] ?(.*)$", RegexOptions.CultureInvariant);
        private static readonly Regex Setup = new Regex(@"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}), (Info|Warning|Error|Fatal Error|Perf)\s+(.*)$", RegexOptions.CultureInvariant);
        /// <summary>Setup's component after the level: "SP", "MOUPG", or "[0x0808fe] MIG".</summary>
        private static readonly Regex Component = new Regex(@"^(?:\[0x[0-9a-fA-F]+\]\s+)?([A-Z][A-Za-z]{1,9})\s{2,}(.*)$", RegexOptions.CultureInvariant);

        public const string RunHeaderMarker = "[DEBUG] Windows Upgrade Tool ";
        public const string RunEndMarker = "[DEBUG] Log: ";

        /// <summary>One of the tool's own lines: its time, its level as written (INFO, WARN, ERROR, DEBUG, STEP, PLAN) and text.</summary>
        public static bool ToolLine(string line, out DateTime? time, out string level, out string message)
        {
            var m = Tool.Match(line ?? "");
            time = m.Success ? Time(m.Groups[1].Value) : null;
            level = m.Success ? m.Groups[2].Value : null;
            message = m.Success ? m.Groups[3].Value : null;
            return m.Success;
        }

        /// <summary>
        /// Index of the most recent run header in <paramref name="lines"/>, and whether a closing "Log: " line follows it.
        /// When <paramref name="sinceLocal"/> is supplied, prefers the last header at or after it (with a 2-minute skew).
        /// Returns -1 when no run header is present.
        /// </summary>
        public static int LastRunLine(IList<string> lines, out bool finished, DateTime? sinceLocal = null)
        {
            finished = false;
            if (lines == null || lines.Count == 0) return -1;
            int lastHeader = -1;
            int lastSince = -1;
            var cutoff = sinceLocal?.AddMinutes(-2);
            for (int i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (line == null || line.IndexOf(RunHeaderMarker, StringComparison.Ordinal) < 0) continue;
                lastHeader = i;
                if (cutoff != null && ToolLine(line, out var time, out _, out _) && time != null && time.Value >= cutoff.Value)
                    lastSince = i;
            }
            int start = lastSince >= 0 ? lastSince : lastHeader;
            if (start < 0) return -1;
            for (int i = start + 1; i < lines.Count; i++)
            {
                var line = lines[i];
                if (line != null && line.IndexOf(RunEndMarker, StringComparison.Ordinal) >= 0)
                {
                    finished = true;
                    break;
                }
            }
            return start;
        }

        /// <summary>
        /// Byte offset of the most recent run header in UTF-8 log content, and whether a closing "Log: " line follows it.
        /// Returns -1 when no run header is present.
        /// </summary>
        public static long LastRunOffset(byte[] utf8Bytes, out bool finished, DateTime? sinceLocal = null)
        {
            finished = false;
            if (utf8Bytes == null || utf8Bytes.Length == 0) return -1;
            var lines = new List<string>();
            var offsets = new List<long>();
            int pos = 0;
            // Skip a UTF-8 BOM so the timestamp matches at index 0.
            if (utf8Bytes.Length >= 3 && utf8Bytes[0] == 0xEF && utf8Bytes[1] == 0xBB && utf8Bytes[2] == 0xBF) pos = 3;
            while (pos < utf8Bytes.Length)
            {
                int start = pos;
                int nl = Array.IndexOf(utf8Bytes, (byte)'\n', pos);
                int end = nl >= 0 ? nl : utf8Bytes.Length;
                int len = end - start;
                if (len > 0 && utf8Bytes[end - 1] == '\r') len--;
                offsets.Add(start);
                lines.Add(Encoding.UTF8.GetString(utf8Bytes, start, len));
                pos = nl >= 0 ? nl + 1 : utf8Bytes.Length;
            }
            int index = LastRunLine(lines, out finished, sinceLocal);
            return index >= 0 ? offsets[index] : -1;
        }

        public static List<LogEntry> Parse(IEnumerable<string> lines)
        {
            var entries = new List<LogEntry>();
            bool lastWasTool = false;
            int number = 0;
            foreach (var raw in lines)
            {
                number++;
                var line = raw.TrimEnd();
                if (line.Length == 0) continue;
                var tool = Tool.Match(line);
                if (tool.Success)
                {
                    entries.Add(new LogEntry { Time = Time(tool.Groups[1].Value), Level = ToolLevel(tool.Groups[2].Value), Message = tool.Groups[3].Value, Line = number });
                    lastWasTool = true;
                    continue;
                }
                var setup = Setup.Match(line);
                if (setup.Success)
                {
                    var rest = setup.Groups[3].Value;
                    var component = Component.Match(rest);
                    entries.Add(new LogEntry
                    {
                        Time = Time(setup.Groups[1].Value),
                        Level = SetupLevel(setup.Groups[2].Value),
                        Source = component.Success ? component.Groups[1].Value : "",
                        Message = component.Success ? component.Groups[2].Value.Trim() : rest.Trim(),
                        Line = number,
                    });
                    lastWasTool = false;
                    continue;
                }
                if (lastWasTool && entries.Count > 0)
                {
                    entries[entries.Count - 1].Message += Environment.NewLine + line;
                    continue;
                }
                entries.Add(new LogEntry { Time = entries.LastOrDefault()?.Time, Level = LogLevel.Detail, Message = line.Trim(), Line = number });
            }
            return entries;
        }

        /// <summary>The hex codes a line names (0x80070522, 0XC1900101), each once, as numbers.</summary>
        public static List<uint> Codes(string message)
        {
            var codes = new List<uint>();
            foreach (Match m in Regex.Matches(message ?? "", @"0[xX]([0-9a-fA-F]{8})\b"))
            {
                var code = uint.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                if (code != 0 && !codes.Contains(code)) codes.Add(code);
            }
            return codes;
        }

        private static DateTime? Time(string value) =>
            DateTime.TryParseExact(value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : (DateTime?)null;

        private static LogLevel ToolLevel(string level)
        {
            switch (level)
            {
                case "ERROR": return LogLevel.Error;
                case "WARN": return LogLevel.Warning;
                case "STEP": case "PLAN": return LogLevel.Step;
                case "DEBUG": return LogLevel.Detail;
                default: return LogLevel.Info;
            }
        }

        private static LogLevel SetupLevel(string level)
        {
            switch (level)
            {
                case "Error": case "Fatal Error": return LogLevel.Error;
                case "Warning": return LogLevel.Warning;
                case "Perf": return LogLevel.Detail;
                default: return LogLevel.Info;
            }
        }
    }
}
