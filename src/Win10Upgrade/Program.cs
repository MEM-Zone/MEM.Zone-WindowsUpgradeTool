using System;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using Win10Upgrade.Core;
using Win10Upgrade.Flows;
using Win10Upgrade.Gui;
using Win10Upgrade.Platform;

namespace Win10Upgrade
{
    internal static class Program
    {
        public static readonly string Version =
            Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        [STAThread]
        private static int Main(string[] args)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var o = CommandLine.Parse(args);
            bool window = args.Length == 0 ? Environment.UserInteractive : o.Error == null && UsesWindow(o);
            if (window) return RunWindow(args.Length == 0 ? null : o);

            if (o.Error != null)
            {
                Console.Error.WriteLine(o.Error);
                Console.Error.WriteLine();
                Console.WriteLine(CommandLine.Usage);
                ConsoleSink.PauseIfOwnConsole();
                return ExitCode.Usage;
            }
            if (o.Command == Command.Help)
            {
                Console.WriteLine(CommandLine.Usage);
                ConsoleSink.PauseIfOwnConsole();
                return ExitCode.Ok;
            }

            Logger log;
            try
            {
                log = new Logger(LogFile(o));
            }
            catch (ToolException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return ExitCode.Error;
            }
            log.Detail($"Windows Upgrade Tool {Version} '{string.Join(" ", MaskedArgs(args))}' on {Environment.MachineName}");
            if (!o.Silent && Environment.UserInteractive && TargetNeedsConsole(o))
                log.Info("Running in this console: the window doesn't offer a target choice yet, so /Target runs here.");
            // Ctrl+C cancels like the window's Cancel: stop what can stop, clean up, exit 4.
            Cancellation.Reset();
            Console.CancelKeyPress += (s, e) =>
            {
                e.Cancel = true;
                Cancellation.Request(out var message);
                Console.Error.WriteLine(message);
            };
            try
            {
                return Execute(o, log);
            }
            finally
            {
                log.Detail("Log: " + log.File);
                if (o.Command != Command.Finish && o.Command != Command.RegisterFinish && o.Command != Command.Rollback)
                    ConsoleSink.PauseIfOwnConsole();
            }
        }

        /// <summary>Kept out of Main so the headless commands the task and Setup run don't load WPF.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int RunWindow(Options launch) => MainWindow.Run(launch);

        /// <summary>
        /// The window for the technician's commands in a desktop session. finish, register-finish and rollback always run
        /// headless: the scheduled task and Setup's hook scripts start them as SYSTEM.
        /// </summary>
        private static bool UsesWindow(Options o)
        {
            if (o.Silent || !Environment.UserInteractive) return false;
            if (TargetNeedsConsole(o)) return false;
            switch (o.Command)
            {
                case Command.Check:
                case Command.Scan:
                case Command.Upgrade:
                case Command.Cleanup:
                case Command.PatchIso:
                    return true;
                case Command.Confirm:
                    // Started by the logon task: without rollback files there's nothing to show, only the task to remove.
                    return ConfirmFlow.RollbackPresent;
                default:
                    return false;
            }
        }

        /// <summary>
        /// The window has no target choice yet and rebuilds the options from its own fields, which would turn /Target Win11
        /// (or patch-iso's /Target check) back into the defaults: such runs stay in the console.
        /// </summary>
        private static bool TargetNeedsConsole(Options o) =>
            o.Target == Target.Win11 || (o.Target != null && o.Command == Command.PatchIso);

        /// <summary>Runs one command; the window calls it on a worker thread.</summary>
        public static int Execute(Options o, Logger log)
        {
            try
            {
                switch (o.Command)
                {
                    case Command.Check:
                    case Command.Scan:
                    case Command.Upgrade:
                        return UpgradeFlow.Run(o, log);
                    case Command.Finish:
                        return FinishFlow.Run(log, interactive: !o.Yes && Ui.Interactive, noRestart: o.NoRestart);
                    case Command.RegisterFinish:
                        return FinishFlow.RegisterOnly(log);
                    case Command.Rollback:
                        return RollbackFlow.Run(log);
                    case Command.Cleanup:
                        return CleanupFlow.Run(log);
                    case Command.PatchIso:
                        return PatchIsoFlow.Run(o, log);
                    case Command.Confirm:
                        return ConfirmFlow.Run(o, log);
                    case Command.GoBack:
                        return GoBackFlow.Run(o, log);
                    case Command.Unlock:
                        LockFile.Remove(log);
                        return ExitCode.Ok;
                    case Command.Share:
                        return DeployFlow.Share(o, log);
                    case Command.Stick:
                        return DeployFlow.Stick(o, log);
                    case Command.BootStick:
                        return DeployFlow.BootStick(o, log);
                    case Command.ExportLogs:
                        LogBundle.ExportThisDevice(Path.GetFullPath(o.Out), log);
                        return ExitCode.Ok;
                    case Command.PrepareWin11:
                        return PrereqFlow.Run(o, log);
                    default:
                        return ExitCode.Usage;
                }
            }
            catch (ToolException ex)
            {
                log.Error(ex.Message);
                return ExitCode.Error;
            }
            catch (OperationCanceledException)
            {
                log.Warn("Cancelled. Partial work was cleaned up; start again when ready.");
                return ExitCode.Cancelled;
            }
            catch (Exception ex)
            {
                log.Error("Unexpected error: " + ex);
                return ExitCode.Error;
            }
        }

        public static string LogFile(Options o)
        {
            if (o.Command == Command.PatchIso) return Path.Combine(Path.GetFullPath(o.Out), "patch-iso.log");
            if (!SystemProbe.IsAdmin()) return Path.Combine(Path.GetTempPath(), "WindowsUpgradeTool.log");
            Fs.EnsureSecureDir(Paths.WorkDir);
            return Path.Combine(Paths.Logs, "WindowsUpgradeTool.log");
        }

        private static string[] MaskedArgs(string[] args) => Secrets.MaskArgs(args);
    }
}
