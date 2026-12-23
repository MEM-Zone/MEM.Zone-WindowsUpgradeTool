using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace WindowsUpgradeTool.Core
{
    /// <summary>Result of probing a remote device before a bulk maintenance or deployment run.</summary>
    public sealed class RemoteProbeResult
    {
        public string Computer;
        public bool Reachable;
        public bool AccessDenied;
        public bool Offline;
        public bool PendingRestart;
        public bool ActiveRun;
        public bool HasCleanupItems;
        public bool HasFailedResult;
        public bool IsCompleted;
        public string OsDescription;
        public double FreeSpaceGb;
        public DateTime? LastBootUtc;
        public string RebootStatus;
        public string Detail;
        public string Error;
    }

    /// <summary>Tracks what a remote run created or left on the target device so cancel/failure messages tell the operator what to clean up.</summary>
    public sealed class RemoteLeftovers
    {
        public string Computer { get; set; }
        public string DeviceWork { get; set; }
        public bool WorkDirCreated { get; set; }
        public string IsoPartialPath { get; set; }
        public string IsoCopiedPath { get; set; }
        public bool ToolCopied { get; set; }
        public bool ServiceStarted { get; set; }
        public bool ServiceMayBeRegistered { get; set; }
        public bool WasFollowingExisting { get; set; }
        public bool CancelledWhileConnecting { get; set; }

        public List<string> Items()
        {
            var items = new List<string>();
            if (ServiceMayBeRegistered) items.Add($"Windows service {RemoteRun.ServiceName}");
            if (!string.IsNullOrWhiteSpace(IsoPartialPath)) items.Add($"incomplete ISO {IsoPartialPath}");
            if (!string.IsNullOrWhiteSpace(IsoCopiedPath)) items.Add($"copied ISO {IsoCopiedPath}");
            if (ToolCopied && !string.IsNullOrWhiteSpace(DeviceWork)) items.Add($@"{DeviceWork}\{RemoteRun.Folder}\WindowsUpgradeTool.exe");
            else if (WorkDirCreated && !string.IsNullOrWhiteSpace(DeviceWork)) items.Add($@"{DeviceWork}\{RemoteRun.Folder}");
            return items;
        }

        public string Summary()
        {
            var pc = string.IsNullOrWhiteSpace(Computer) ? "the device" : Computer;
            var items = Items();
            if (WasFollowingExisting)
            {
                if (items.Count > 0)
                    return $"Stopped following {pc}. The run continues on the device. Left to clean up on {pc} afterwards: {string.Join("; ", items)}.";
                if (!string.IsNullOrWhiteSpace(DeviceWork))
                    return $"Stopped following {pc}. The run continues on the device; its files stay in {DeviceWork} until it finishes.";
                return $"Cancelled while connecting to {pc}. Nothing was copied or started; nothing to clean up on the device.";
            }
            if (ServiceStarted)
            {
                if (items.Count > 0)
                    return $"Stopped following {pc} (the run may still continue on the device). Left to clean up on {pc}: {string.Join("; ", items)}.";
                return $"Stopped following {pc}. The run continues on the device; its files stay in {DeviceWork ?? @"ProgramData\WindowsUpgradeTool"} until it finishes.";
            }
            if (items.Count > 0)
                return $"Stopped before the run started on {pc}. Left to clean up on the device: {string.Join("; ", items)}.";
            if (CancelledWhileConnecting)
                return $"Cancelled while connecting to {pc}. Nothing was copied or started; nothing to clean up on the device.";
            return $"Nothing was copied or started on {pc}; nothing to clean up on the device.";
        }
    }

    public enum RemoteRestartKind { None, NotRebootedYet, RebootedWaitingToResume, RebootedAndResumed, RestartLoop }

    public sealed class RemoteRestartAssessment
    {
        public RemoteRestartKind Kind { get; set; }
        public DateTime? SavedBootUtc { get; set; }
        public DateTime? LiveBootUtc { get; set; }
        public int Restarts { get; set; }
        public string Reason { get; set; }
        public string Summary { get; set; }
    }

    public static class RemoteRestartCheck
    {
        /// <summary>
        /// Compares a device's saved resume.json against its current live boot time (and optional latest readiness check)
        /// so the operator can tell whether a requested restart actually happened, is waiting to resume, or is looping.
        /// </summary>
        public static RemoteRestartAssessment Assess(ResumePlan resume, DateTime? liveBootUtc, DateTime nowUtc, bool rebootStillPending = false)
        {
            if (resume == null || !resume.Underway(nowUtc))
                return new RemoteRestartAssessment { Kind = RemoteRestartKind.None, LiveBootUtc = liveBootUtc };

            var savedBoot = FinishPlanner.ParseUtc(resume.BootUtc);
            var continuedAt = FinishPlanner.ParseUtc(resume.ContinuedUtc);
            var reasonText = string.IsNullOrWhiteSpace(resume.Reason) ? "pending restart" : resume.Reason;
            var assessment = new RemoteRestartAssessment
            {
                SavedBootUtc = savedBoot,
                LiveBootUtc = liveBootUtc,
                Restarts = resume.Restarts,
                Reason = resume.Reason,
            };

            if (continuedAt != null)
            {
                if (rebootStillPending && resume.Restarts >= 2)
                {
                    assessment.Kind = RemoteRestartKind.RestartLoop;
                    assessment.Summary = $"Already restarted {resume.Restarts} times and Windows still reports a pending restart ({reasonText}).";
                }
                else
                {
                    assessment.Kind = RemoteRestartKind.RebootedAndResumed;
                    assessment.Summary = $"Restarted and resumed at {continuedAt.Value.ToLocalTime():yyyy-MM-dd HH:mm}.";
                }
            }
            else if (liveBootUtc is DateTime live)
            {
                if (resume.SameBoot(live))
                {
                    assessment.Kind = RemoteRestartKind.NotRebootedYet;
                    assessment.Summary = $"Has not restarted since the restart was requested (last boot {live.ToLocalTime():yyyy-MM-dd HH:mm}; {reasonText}).";
                }
                else if (rebootStillPending)
                {
                    assessment.Kind = RemoteRestartKind.RestartLoop;
                    assessment.Summary = $"Restarted at {live.ToLocalTime():HH:mm} (attempt #{resume.Restarts}), yet Windows still reports a pending restart ({reasonText}).";
                }
                else
                {
                    assessment.Kind = RemoteRestartKind.RebootedWaitingToResume;
                    assessment.Summary = $"Restarted at {live.ToLocalTime():HH:mm} and is ready to resume (or be run again if the startup task hasn't started yet).";
                }
            }
            else if (resume.Restarts >= ResumePlan.MaxRestarts)
            {
                assessment.Kind = RemoteRestartKind.RestartLoop;
                assessment.Summary = $"Reached {resume.Restarts} restart attempts without a confirmed boot change ({reasonText}).";
            }
            else
            {
                assessment.Kind = RemoteRestartKind.NotRebootedYet;
                assessment.Summary = $"Waiting for restart (could not read live boot time; {reasonText}).";
            }

            return assessment;
        }
    }

    /// <summary>
    /// check, scan, upgrade, esu, cleanup, confirm, repair and remote-restart on another device (/Computer): the tool is copied there over its admin share and run as SYSTEM
    /// by a one-shot service, as PsExec does. Media on a share is read by the device as its computer account; an ISO on this
    /// computer is copied to the device first, with its manifest and ESU keys.
    /// </summary>
    public static class RemoteRun
    {
        public const string ServiceName = "WindowsUpgradeToolRemote";
        public const string ServiceVerb = "remote-service";
        public const string RestartVerb = "remote-restart";
        public const string RestartScheduledMarker = "Remote restart scheduled.";
        public const string RestartAlreadyScheduledMarker = "Remote restart already scheduled.";
        public const string RestartInProgressMarker = "Remote restart already in progress.";
        /// <summary>Under the device's ProgramData\WindowsUpgradeTool: the tool's copy, its console output and exit code.</summary>
        public const string Folder = "Remote";
        public const string OutputFile = "run.log";
        public const string RestartOutputFile = "restart.log";
        public const string ExitFile = "exit.txt";
        /// <summary>Which computer started the run, for the device's own window.</summary>
        public const string FromFile = "from.txt";
        public const string FromSwitch = "/From";
        /// <summary>On the device while its launcher still has to copy the logs: it doesn't restart, or ask its users to, until this is gone.</summary>
        public const string LogsWantedFile = "logs-wanted.txt";
        /// <summary>A launcher that's gone by then doesn't hold the upgrade up any longer; its logs stay on the device.</summary>
        public static readonly TimeSpan LogsWantedFor = TimeSpan.FromMinutes(55);

        public static bool HoldsRestart(DateTime? logsWantedUtc, DateTime nowUtc) => logsWantedUtc is DateTime since && nowUtc - since < LogsWantedFor;

        /// <summary>The launcher's own steps, before the device's.</summary>
        public const string ReachStep = "Reach the device", CopyStep = "Copy the ISO to the device", RunStep = "Run on the device";

        private static readonly Regex HostName = new Regex(@"^[A-Za-z0-9]([A-Za-z0-9-]{0,62})(\.[A-Za-z0-9-]{1,63})*$");

        /// <summary>The name as given, without leading backslashes; null when it isn't a computer name.</summary>
        public static string Computer(string value)
        {
            var name = (value ?? "").Trim().TrimStart('\\');
            return HostName.IsMatch(name) ? name : null;
        }

        /// <summary>The names in a list someone typed or pasted: one a line, or separated by commas, semicolons or spaces (with or without CSV quotes). Each once.</summary>
        public static List<string> Computers(string value) =>
            (value ?? "").Split(new[] { ',', ';', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(n => n.Trim('"', '\''))
                .Where(n => n.Length > 0)
                .Select(n => Computer(n) ?? n)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        /// <summary>How many batches of <see cref="Batch.MaxDevices"/> devices <paramref name="devices"/> take.</summary>
        public static int BatchCount(int devices) => devices <= 0 ? 0 : (devices + Batch.MaxDevices - 1) / Batch.MaxDevices;

        /// <summary>True when <paramref name="computer"/> refers to localhost or <paramref name="thisComputer"/>.</summary>
        public static bool IsThisComputer(string computer, string thisComputer)
        {
            var name = Computer(computer);
            if (name == null) return false;
            var shortName = name.Split('.')[0];
            var self = (thisComputer ?? "").Split('.')[0];
            return shortName.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || (self.Length > 0 && shortName.Equals(self, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>True when <paramref name="command"/> can run on another device via /Computer.</summary>
        public static bool IsRemoteCommand(Command command) =>
            command == Command.Check || command == Command.Scan || command == Command.Upgrade
            || command == Command.Esu || command == Command.Cleanup || command == Command.Confirm
            || command == Command.Repair || command == Command.RemoteRestart;

        /// <summary>Why the run can't go to the device, or null.</summary>
        public static string Problem(Options o, string thisComputer)
        {
            if (!IsRemoteCommand(o.Command))
                return "/Computer applies to check, scan, upgrade, esu, cleanup, confirm, repair and remote-restart.";
            var computers = Computers(o.Computer);
            if (computers.Count == 0) return "Enter a computer name.";
            foreach (var computer in computers)
            {
                if (Computer(computer) == null) return $"'{computer}' isn't a computer name.";
                if (IsThisComputer(computer, thisComputer))
                    return $"{computer} is this computer: run it without /Computer, or on This Device in the window.";
            }
            bool needsIso = o.Command == Command.Check || o.Command == Command.Scan || o.Command == Command.Upgrade
                || (o.Command == Command.Esu && o.NoCatalog);
            if (needsIso && string.IsNullOrWhiteSpace(o.Iso))
                return o.Command == Command.Esu ? "Choose the ISO (or allow downloading from Microsoft)." : "Choose the ISO.";
            if (!string.IsNullOrWhiteSpace(o.Iso) && !IsShare(o.Iso) && !o.Iso.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
                return "A media folder has to be on a share for the device to read it. Use an ISO, which is copied to the device.";
            if (o.ReflectDrivers != null && !IsShare(o.ReflectDrivers))
                return "The device reads /ReflectDrivers from a share: pass its \\\\server\\share path.";
            if (o.RemoteUser != null && !SplitAccount(o.RemoteUser, out _, out _))
                return "Give the account as DOMAIN\\user or user@domain.";
            return null;
        }

        /// <summary>DOMAIN\user into its parts; user@domain stays whole, with no domain. False for anything else.</summary>
        public static bool SplitAccount(string account, out string user, out string domain)
        {
            user = domain = null;
            var a = (account ?? "").Trim();
            int slash = a.IndexOf('\\');
            if (slash > 0 && slash < a.Length - 1 && a.IndexOf('\\', slash + 1) < 0)
            {
                domain = a.Substring(0, slash);
                user = a.Substring(slash + 1);
                return true;
            }
            int at = a.IndexOf('@');
            if (slash < 0 && at > 0 && at < a.Length - 1 && a.IndexOf('@', at + 1) < 0)
            {
                user = a;
                return true;
            }
            return false;
        }

        public static bool IsShare(string path) =>
            path != null && path.StartsWith(@"\\", StringComparison.Ordinal) && !path.StartsWith(@"\\?\", StringComparison.Ordinal)
            && !path.StartsWith(@"\\.\", StringComparison.Ordinal);

        /// <summary>
        /// True when <paramref name="share"/> is a UNC share hosted on <paramref name="thisComputer"/> (comparing short host names).
        /// </summary>
        public static bool IsShareOnThisComputer(string share, string thisComputer)
        {
            if (!IsShare(share)) return false;
            var parts = share.TrimStart('\\').Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return false;
            return IsThisComputer(parts[0], thisComputer);
        }

        /// <summary>
        /// True when <paramref name="share"/> is another computer's own ad-hoc tool share (\\OTHERPC\WindowsUpgradeTool$\...)
        /// and the tool wasn't started from that share: copying an ISO from another operator's PC mustn't send this operator's
        /// remote results back to their computer.
        /// </summary>
        public static bool IsOtherOperatorShare(string share, string thisComputer, string runningExe)
        {
            if (!IsShare(share)) return false;
            var parts = share.TrimStart('\\').Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return false;
            if (!parts[1].Equals("WindowsUpgradeTool$", StringComparison.OrdinalIgnoreCase)) return false;
            if (IsThisComputer(parts[0], thisComputer)) return false;
            if (!string.IsNullOrWhiteSpace(runningExe) && runningExe.StartsWith($@"\\{parts[0]}\{parts[1]}\", StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        /// <summary>The command the device runs: unattended, no window, everything else as given here.</summary>
        /// <param name="deviceIso">Where the device finds the ISO when it was copied there; else /ISO as given.</param>
        public static List<string> DeviceArgs(Options o, string deviceIso = null)
        {
            var verb = o.Command == Command.RemoteRestart ? RestartVerb : o.Command.ToString().ToLowerInvariant();
            var args = new List<string> { verb };
            var iso = deviceIso ?? o.Iso;
            bool includeIso = o.Command != Command.Cleanup && o.Command != Command.Confirm
                && o.Command != Command.Repair && o.Command != Command.RemoteRestart
                && !string.IsNullOrEmpty(iso);
            if (includeIso) args.AddRange(new[] { "/ISO", iso });
            if (o.Target != null) args.AddRange(new[] { "/Target", o.Target.Value.ToString() });
            if (!string.IsNullOrEmpty(o.ProKey)) args.AddRange(new[] { "/ProKey", o.ProKey });
            if (!string.IsNullOrEmpty(o.TempDrive)) args.AddRange(new[] { "/TempDrive", o.TempDrive });
            if (!string.IsNullOrEmpty(o.ReflectDrivers)) args.AddRange(new[] { "/ReflectDrivers", o.ReflectDrivers });
            // A folder of the launcher's means nothing to the device: the launcher fetches into it, and the device mustn't
            // fall back to another operator's result share left in the ISO's manifest.
            if (IsShare(o.ResultShare)) args.AddRange(new[] { "/ResultShare", o.ResultShare });
            else args.Add("/NoResultShare");
            if (o.IgnoreWarnings) args.Add("/IgnoreWarnings");
            if (o.SkipChecks) args.Add("/SkipChecks");
            if (o.ForceCheck) args.Add("/ForceCheck");
            if (o.IgnoreFailedChecks) args.Add("/IgnoreFailedChecks");
            if (o.SkipRepair) args.Add("/SkipRepair");
            if (o.Command == Command.Cleanup && o.IncludeRollback) args.Add("/IncludeRollback");
            if (o.Command == Command.Upgrade && o.OnlineUpdates)
            {
                args.Add("/OnlineUpdates");
                if (o.NoDotNet) args.Add("/NoDotNet");
                if (!string.IsNullOrEmpty(o.UpdateMonth) && o.Target != Target.Win11)
                    args.AddRange(new[] { "/UpdateMonth", o.UpdateMonth });
            }
            if (o.Command == Command.Esu && o.NoCatalog) args.Add("/NoCatalog");
            if (o.Command == Command.Esu && o.NoDotNet) args.Add("/NoDotNet");
            if (o.Command == Command.Esu && o.EsuYear > 0) args.AddRange(new[] { "/EsuYear", o.EsuYear.ToString(CultureInfo.InvariantCulture) });
            if (o.Command == Command.Esu && !string.IsNullOrEmpty(o.UpdateMonth)) args.AddRange(new[] { "/UpdateMonth", o.UpdateMonth });
            if (o.NoRestart) args.Add("/NoRestart");
            args.AddRange(new[] { "/Yes", "/Silent" });
            return args;
        }

        /// <summary>The same run for one device of several: the command line of the process that takes it. The password goes over its standard input.</summary>
        public static List<string> LauncherArgs(Options o, string computer)
        {
            var args = DeviceArgs(o);
            if (!o.NoResultShare) args.Remove("/NoResultShare");
            args.AddRange(new[] { "/Computer", computer });
            if (!string.IsNullOrEmpty(o.RemoteUser)) args.AddRange(new[] { "/User", o.RemoteUser });
            // Unlike a device, this process can use a folder of this computer.
            if (!string.IsNullOrEmpty(o.ResultShare) && !IsShare(o.ResultShare)) args.AddRange(new[] { "/ResultShare", o.ResultShare });
            if (!string.IsNullOrEmpty(o.ResultsCopyTo)) args.AddRange(new[] { "/ResultsCopyTo", o.ResultsCopyTo });
            return args;
        }

        /// <summary>
        /// The service's start arguments as the tool's command line: without the service name, which the SCM may put first,
        /// and without /From and the launcher's name, which the launcher puts before the command.
        /// </summary>
        public static string[] StartArgs(string[] args, out string from)
        {
            var rest = args.Length > 0 && args[0].Equals(ServiceName, StringComparison.OrdinalIgnoreCase) ? args.Skip(1).ToArray() : args;
            from = null;
            if (rest.Length >= 2 && rest[0].Equals(FromSwitch, StringComparison.OrdinalIgnoreCase))
            {
                from = rest[1];
                rest = rest.Skip(2).ToArray();
            }
            return rest;
        }

        public static string[] RestartArgs(int seconds, string message) =>
            new[] { RestartVerb, seconds.ToString(CultureInfo.InvariantCulture), message ?? "" };

        public static bool IsRestartCall(string[] args) =>
            args != null && args.Length > 0 && args[0].Equals(RestartVerb, StringComparison.OrdinalIgnoreCase);

        /// <summary>Follow-up service calls keep the earlier run's run.log (appended) and exit.txt intact.</summary>
        public static bool PreservesRunOutput(string[] args) =>
            args != null && args.Length > 0
            && (args[0].Equals("finish", StringComparison.OrdinalIgnoreCase)
                || args[0].Equals("resume", StringComparison.OrdinalIgnoreCase)
                || IsRestartCall(args));

        /// <summary>A command line that CommandLineToArgvW (and .NET's Main) splits back into <paramref name="args"/>.</summary>
        public static string Join(IEnumerable<string> args) => string.Join(" ", args.Select(Quote));

        public static string Quote(string arg)
        {
            if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0) return arg;
            var sb = new StringBuilder("\"");
            int slashes = 0;
            foreach (var c in arg)
            {
                if (c == '\\') { slashes++; continue; }
                // Backslashes before a quote are doubled, and the quote escaped.
                sb.Append('\\', c == '"' ? slashes * 2 + 1 : slashes);
                slashes = 0;
                sb.Append(c);
            }
            // Before the closing quote, backslashes are doubled.
            sb.Append('\\', slashes * 2);
            return sb.Append('"').ToString();
        }
    }
}
