using System;
using System.IO;
using System.Net;
using System.Reflection;
using Win10Upgrade.Core;
using Win10Upgrade.Flows;
using Win10Upgrade.Platform;

namespace Win10Upgrade
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var o = CommandLine.Parse(args);
            if (o.Error != null)
            {
                Console.Error.WriteLine(o.Error);
                Console.Error.WriteLine();
                Console.WriteLine(CommandLine.Usage);
                return ExitCode.Usage;
            }
            if (o.Command == Command.Help)
            {
                Console.WriteLine(CommandLine.Usage);
                ConsoleUi.PauseIfOwnConsole();
                return ExitCode.Ok;
            }

            var log = new Logger(LogFile(o));
            var version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            log.Detail($"Win10Upgrade {version} '{string.Join(" ", MaskedArgs(args))}' on {Environment.MachineName}");
            try
            {
                switch (o.Command)
                {
                    case Command.Check:
                    case Command.Scan:
                    case Command.Upgrade:
                        return UpgradeFlow.Run(o, log);
                    case Command.Finish:
                        return FinishFlow.Run(log, interactive: !o.Yes && ConsoleUi.Interactive);
                    case Command.RegisterFinish:
                        return FinishFlow.RegisterOnly(log);
                    case Command.Rollback:
                        return RollbackFlow.Run(log);
                    case Command.Cleanup:
                        return CleanupFlow.Run(log);
                    case Command.PatchIso:
                        return PatchIsoFlow.Run(o, log);
                    default:
                        return ExitCode.Usage;
                }
            }
            catch (ToolException ex)
            {
                log.Error(ex.Message);
                return ExitCode.Error;
            }
            catch (Exception ex)
            {
                log.Error("Unexpected error: " + ex);
                return ExitCode.Error;
            }
            finally
            {
                log.Detail("Log: " + log.File);
                if (o.Command != Command.Finish && o.Command != Command.RegisterFinish && o.Command != Command.Rollback)
                    ConsoleUi.PauseIfOwnConsole();
            }
        }

        private static string LogFile(Options o)
        {
            if (o.Command == Command.PatchIso) return Path.Combine(Path.GetFullPath(o.Out), "patch-iso.log");
            if (!SystemProbe.IsAdmin()) return Path.Combine(Path.GetTempPath(), "Win10Upgrade.log");
            Fs.EnsureSecureDir(Paths.WorkDir);
            return Path.Combine(Paths.Logs, "Win10Upgrade.log");
        }

        private static string[] MaskedArgs(string[] args)
        {
            var masked = (string[])args.Clone();
            for (int i = 0; i < masked.Length - 1; i++)
                if (masked[i].TrimStart('/', '-').Equals("ProKey", StringComparison.OrdinalIgnoreCase))
                    masked[i + 1] = Keys.Mask(masked[i + 1]);
            return masked;
        }
    }
}
