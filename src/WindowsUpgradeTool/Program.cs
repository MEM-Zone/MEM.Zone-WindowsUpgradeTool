using System;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Flows;
using WindowsUpgradeTool.Gui;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool
{
    internal static class Program
    {
        public static readonly string Version =
            Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        /// <summary>Why branding.json beside the tool isn't used; null when it is, or there's none.</summary>
        public static string BrandingProblem { get; private set; }

        [STAThread]
        private static int Main(string[] args)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            BrandingProblem = BrandingFile.Load();
            // Started by the SCM for a remote run: no window, no log of its own (the tool it starts writes both).
            if (args.Length == 1 && args[0] == RemoteRun.ServiceVerb) return RemoteService.Run();
            if (args.Length >= 2 && args[0] == RemoteRun.RestartVerb && int.TryParse(args[1], out _)) return RemoteHost.RestartLocal(args);
            // The tool the remote service started: its window is the launcher's, which reads these events.
            if (Environment.GetEnvironmentVariable(RemoteEvents.Variable) == "1") Ui.Sink = new EventSink();
            var o = CommandLine.Parse(args);
            if (o.Command == Command.Resume && o.Error == null)
            {
                o = Resume.Take(new Logger(LogFile(new Options { Command = Command.Upgrade }), echo: false));
                if (o == null) return ExitCode.Ok;
            }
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
            catch (Exception ex) when (ex is ToolException || ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                Console.Error.WriteLine(ex.Message);
                return ExitCode.Error;
            }
            log.Detail($"Windows Upgrade Tool {Version} '{string.Join(" ", MaskedArgs(args))}' on {Environment.MachineName}");
            if (BrandingProblem != null) log.Detail($"{Branding.FileName} isn't used: {BrandingProblem}");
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
                BatchFlow.ListenToLauncher(o);
                return Execute(o, log);
            }
            finally
            {
                Resume.End(log);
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
            if (o.Silent || !Environment.UserInteractive || o.Computer != null) return false;
            switch (o.Command)
            {
                case Command.Check:
                case Command.Scan:
                case Command.Upgrade:
                case Command.Cleanup:
                case Command.Repair:
                case Command.PatchIso:
                    return true;
                case Command.Confirm:
                    // Started by the logon task: without rollback files there's nothing to show, only the task to remove.
                    return ConfirmFlow.RollbackPresent;
                default:
                    return false;
            }
        }


        /// <summary>Runs one command; the window calls it on a worker thread.</summary>
        public static int Execute(Options o, Logger log)
        {
            Transfer.NewRun();
            Results.NewRun();
            Licensing.InvalidateHotfixCache();
            // Builds, copies and upgrades run for an hour or more: the computer mustn't sleep under them.
            using (new KeepAwake())
            try
            {
                if (o.WatchRemote) return RemoteFlow.Watch(o, log);
                if (o.RestartRemote) return RemoteFlow.Restart(o, log);
                if (o.Computer != null) return RemoteRun.Computers(o.Computer).Count > 1 ? BatchFlow.Run(o, log) : RemoteFlow.Run(o, log);
                if (o.Command == Command.Check || o.Command == Command.Scan || o.Command == Command.Upgrade) PrereqFlow.RenewBitLockerAfterConversion(log);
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
                        return CleanupFlow.Run(o, log);
                    case Command.Repair:
                        return RepairFlow.Run(o, log);
                    case Command.Esu:
                        return EsuFlow.Run(o, log);
                    case Command.PatchIso:
                        return PatchIsoFlow.Run(o, log);
                    case Command.UpdateBoot:
                        return BootImageFlow.Run(o, log);
                    case Command.WriteIso:
                        return WriteIsoFlow.Run(o, log);
                    case Command.UpdateIso:
                        return UpdateIsoFlow.Run(o, log);
                    case Command.Confirm:
                        return ConfirmFlow.Run(o, log);
                    case Command.GoBack:
                        return GoBackFlow.Run(o, log);
                    case Command.Unlock:
                        LockFile.Remove(log);
                        UpgradeFlow.ClearAbandoned(o, log);
                        return ExitCode.Ok;
                    case Command.Share:
                        return DeployFlow.Share(o, log);
                    case Command.Stick:
                        return DeployFlow.Stick(o, log);
                    case Command.BootStick:
                        return DeployFlow.BootStick(o, log);
                    case Command.Unshare:
                        return DeployFlow.Unshare(o, log);
                    case Command.Update:
                        return UpdateFlow.Run(o, log);
                    case Command.ExportLogs:
                        LogBundle.ExportThisDevice(Path.GetFullPath(o.Out), log);
                        return ExitCode.Ok;
                    case Command.PrepareWin11:
                        return PrereqFlow.Run(o, log);
                    case Command.RemoteRestart:
                        return RemoteFlow.Restart(o, log);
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
                log.Warn("Cancelled; see above for what was done before it stopped.");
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
            if (o.Command == Command.UpdateBoot) return Path.Combine(DirOrRoot(Path.GetFullPath(o.Iso)), "update-boot.log");
            if (o.Command == Command.UpdateIso) return Path.Combine(DirOrRoot(Path.GetFullPath(o.Iso)), "update-iso.log");
            if (o.Command == Command.WriteIso) return Path.Combine(DirOrRoot(Path.GetFullPath(o.Iso).TrimEnd('\\')), "write-iso.log");
            if (!SystemProbe.IsAdmin()) return Path.Combine(Path.GetTempPath(), "WindowsUpgradeTool.log");
            Fs.EnsureSecureDir(Paths.WorkDir);
            // Following this device's remote run: its tool writes this device's own log meanwhile.
            if (o.WatchRemote && o.Computer == null) return Path.Combine(Paths.WorkDir, RemoteRun.Folder, "watch.log");
            // A run on another device logs beside its collected logs, not in this device's own log.
            if (o.Computer != null && RemoteRun.Computer(o.Computer) is string computer)
                return Path.Combine(Paths.WorkDir, RemoteRun.Folder, computer, "launcher.log");
            return Path.Combine(Paths.Logs, "WindowsUpgradeTool.log");
        }

        private static string DirOrRoot(string path) => Path.GetDirectoryName(path) ?? Path.GetPathRoot(path);

        private static string[] MaskedArgs(string[] args) => Secrets.MaskArgs(args);
    }
}
