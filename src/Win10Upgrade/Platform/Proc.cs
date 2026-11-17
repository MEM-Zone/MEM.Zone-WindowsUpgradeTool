using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace Win10Upgrade.Platform
{
    internal sealed class ProcResult
    {
        public int ExitCode { get; set; }
        public string Output { get; set; }
        public uint Code => unchecked((uint)ExitCode);
        public string Hex => "0x" + Code.ToString("X8");

        public string Tail(int lines = 8)
        {
            var all = (Output ?? "").Replace("\r", "").Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return string.Join(" | ", all, Math.Max(0, all.Length - lines), Math.Min(lines, all.Length));
        }
    }

    internal static class Proc
    {
        /// <param name="logArguments">What goes to the log instead of <paramref name="arguments"/> when they carry a key.</param>
        public static ProcResult Run(string file, string arguments, Logger log, string logArguments = null, string workingDirectory = null)
        {
            log.Detail($"> {Path.GetFileName(file)} {logArguments ?? arguments}");
            var psi = new ProcessStartInfo(file, arguments)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = workingDirectory ?? Paths.System32,
            };
            var output = new StringBuilder();
            var gate = new object();
            using (var p = new Process { StartInfo = psi })
            {
                DataReceivedEventHandler collect = (s, e) =>
                {
                    if (e.Data == null) return;
                    lock (gate) output.AppendLine(e.Data);
                };
                p.OutputDataReceived += collect;
                p.ErrorDataReceived += collect;
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                p.WaitForExit();
                var result = new ProcResult { ExitCode = p.ExitCode, Output = output.ToString() };
                log.Detail($"< {Path.GetFileName(file)} exit {result.Hex}");
                return result;
            }
        }

        public static string PowerShell(string script, Logger log)
        {
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes("$ErrorActionPreference = 'Stop'\n" + script));
            var r = Run(Paths.PowerShell, "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + encoded, log, "-EncodedCommand <script>");
            if (r.ExitCode != 0) throw new ToolException($"PowerShell failed ({r.Hex}): {r.Tail()}");
            return r.Output;
        }

        /// <summary>Single-quoted PowerShell literal.</summary>
        public static string Ps(string value) => "'" + value.Replace("'", "''") + "'";

        public static ProcResult Dism(string arguments, Logger log) => Run(Paths.Dism, "/English " + arguments, log);
    }
}
