using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Flows
{
    /// <summary>
    /// check, scan or upgrade on another device (/Computer): copies the tool to its ProgramData over the admin share, starts
    /// it there as SYSTEM through a one-shot service, shows its output here as it comes, and copies its logs to this computer.
    /// </summary>
    internal static class RemoteFlow
    {
        private static readonly TimeSpan Poll = TimeSpan.FromSeconds(2);
        /// <summary>No answer for this long while an upgrade runs: the device is restarting for it.</summary>
        private static readonly TimeSpan GiveUp = TimeSpan.FromMinutes(3);

        /// <summary>The last run lost the device before it ended (most likely restarting for the upgrade), for the window's words.</summary>
        internal static bool LostContact { get; private set; }
        /// <summary>The device's run started: a stop here only stops following it.</summary>
        internal static bool Started { get; private set; }
        /// <summary>The device's upgrade is staged and waits for its restart (its 3010 isn't the repair's).</summary>
        internal static bool Staged { get; private set; }
        /// <summary>The device finished an update or enablement step (FinishOnly / Fast lane) and waits for a restart to finish updates.</summary>
        internal static bool FinishRestartPending { get; private set; }
        /// <summary>Only following the device through its restarts: nothing here is left to finish, so the window may close.</summary>
        internal static bool FollowingOnly { get; private set; }
        /// <summary>The exit code the device's run reported (exit.txt); null when it reported none.</summary>
        internal static int? DeviceExitCode { get; private set; }
        /// <summary>The device, by the name the run was given, for the window's words.</summary>
        internal static string Computer { get; private set; }
        /// <summary>Why the run couldn't start: the window's headline; null once the device was reached.</summary>
        internal static string NotReached { get; private set; }
        /// <summary>The device is upgraded, but still waits for this (its activation, say); null otherwise.</summary>
        internal static string Waiting { get; private set; }
        /// <summary>The device still needs a restart (the operator declined, /NoRestart was set, or the restart request failed).</summary>
        internal static bool NeedsRestart { get; private set; }
        /// <summary>The pending restart is for repairs or a pending reboot before Setup, not a staged upgrade.</summary>
        internal static bool RestartForRepairs { get; private set; }
        /// <summary>The device goes on automatically after the pending restart (resume.json).</summary>
        internal static bool RestartResumes { get; private set; }
        /// <summary>A remote restart was already sent during this run.</summary>
        internal static bool RestartSent { get; private set; }
        /// <summary>The account used to connect to the remote device, if different from the operator's own.</summary>
        internal static string RestartAccount { get; private set; }
        /// <summary>What this run created or left on the target device, for cancel/failure cleanup reporting.</summary>
        internal static RemoteLeftovers Leftovers { get; private set; } = new RemoteLeftovers();

        private static void ResetState(string computer, string account)
        {
            LostContact = Started = Staged = FinishRestartPending = FollowingOnly = false;
            NeedsRestart = RestartForRepairs = RestartResumes = RestartSent = false;
            DeviceExitCode = null;
            NotReached = Waiting = null;
            Computer = computer;
            RestartAccount = account;
            Leftovers = new RemoteLeftovers { Computer = computer };
        }

        private static void NoteCancel(Logger log)
        {
            if (!Started && !Leftovers.WasFollowingExisting) Leftovers.CancelledWhileConnecting = true;
            log.Warn(Leftovers.Summary());
        }

        internal static bool NeedsIso(Options o) =>
            o.Command == Command.Check || o.Command == Command.Scan || o.Command == Command.Upgrade
            || (o.Command == Command.Esu && !string.IsNullOrWhiteSpace(o.Iso));

        private static bool EnsureRemotePassword(Options o, Logger log, string purpose)
        {
            if (o.RemoteUser == null || o.RemotePassword != null) return true;
            if (!Ui.Interactive)
            {
                log.Error($"Type the password for {o.RemoteUser} to {purpose}: run it in a console, or from the window.");
                return false;
            }
            o.RemotePassword = Ui.ReadSecret($"Password for {o.RemoteUser}: ");
            return true;
        }

        public static int Run(Options o, Logger log)
        {
            if (o.Command == Command.RemoteRestart) return Restart(o, log);
            ResetState(RemoteRun.Computer(o.Computer), o.RemoteUser);
            // The device's logs are copied into this computer's ProgramData\WindowsUpgradeTool, which only administrators write.
            if (!SystemProbe.IsAdmin())
            {
                log.Error("A remote run needs an elevated prompt here.");
                return ExitCode.Blocked;
            }
            if (!EnsureRemotePassword(o, log, "connect")) return ExitCode.Blocked;
            if (o.RemoteUser != null) log.Info($"Connecting to the device as {o.RemoteUser}.");
            try
            {
                return RemoteHost.As(o.RemoteUser, o.RemotePassword, () => RunAs(o, log));
            }
            catch (OperationCanceledException)
            {
                NoteCancel(log);
                throw;
            }
        }

        /// <summary>
        /// A remote run already going (or just ended), shown from its output file from the start: here, when this device is
        /// running it, or on the device named, from the launcher again. Stopping only stops following it.
        /// </summary>
        public static int Watch(Options o, Logger log)
        {
            ResetState(o.Computer != null ? RemoteRun.Computer(o.Computer) : Environment.MachineName, o.RemoteUser);
            if (o.Computer == null) return WatchHere(log);
            if (!SystemProbe.IsAdmin())
            {
                log.Error("Following a remote run needs an elevated prompt here.");
                return ExitCode.Blocked;
            }
            if (!EnsureRemotePassword(o, log, "follow")) return ExitCode.Blocked;
            try
            {
                return RemoteHost.As(o.RemoteUser, o.RemotePassword, () => WatchThere(RemoteRun.Computer(o.Computer), o.RemoteUser, o.ResultShare, log));
            }
            catch (OperationCanceledException)
            {
                NoteCancel(log);
                throw;
            }
        }

        /// <summary>Restarts a remote device through the tool (with SYSTEM service fallback) and follows it if an upgrade is underway.</summary>
        public static int Restart(Options o, Logger log)
        {
            ResetState(RemoteRun.Computer(o.Computer), o.RemoteUser);
            if (RemoteRun.IsThisComputer(o.Computer, Environment.MachineName))
            {
                log.Error($"{o.Computer} is this computer.");
                return ExitCode.Blocked;
            }
            if (!SystemProbe.IsAdmin())
            {
                log.Error("Restarting a remote device needs an elevated prompt here.");
                return ExitCode.Blocked;
            }
            if (!EnsureRemotePassword(o, log, "restart")) return ExitCode.Blocked;
            if (o.RemoteUser != null) log.Info($"Connecting to the device as {o.RemoteUser}.");
            try
            {
                return RemoteHost.As(o.RemoteUser, o.RemotePassword, () => RestartThere(o, log));
            }
            catch (OperationCanceledException)
            {
                NoteCancel(log);
                throw;
            }
        }

        private static int RestartThere(Options o, Logger log)
        {
            var computer = RemoteRun.Computer(o.Computer);
            var before = new[] { RemoteRun.ReachStep };
            log.Plan(before.Concat(new[] { RestartStep }).ToList());
            log.Step(RemoteRun.ReachStep);
            var facts = ReachProbe.Look(computer, true, log, cancellable: true);
            var reach = RemoteReach.Of(facts);
            if (reach != Reach.Ready) return Unreached(computer, reach, facts.Error, o.RemoteUser, log);
            var windows = Cancellation.RunCancellable(() => RemoteHost.WindowsFolder(computer));
            var drive = windows.Substring(0, 1);
            var deviceWork = $@"{drive}:\ProgramData\WindowsUpgradeTool";
            Leftovers.DeviceWork = deviceWork;
            Leftovers.WasFollowingExisting = true;
            Cancellation.ThrowIfRequested();
            Started = true;
            var shareWork = $@"\\{computer}\{drive}$\ProgramData\WindowsUpgradeTool";
            var shareRemote = Path.Combine(shareWork, RemoteRun.Folder);
            var copies = Places(o.ResultShare);
            bool staged = UpgradeStaged(shareWork);
            bool finishPending = !staged && IsFinishRestartPending(shareWork);
            bool underway = Underway(shareWork);
            bool resuming = Resuming(shareWork);
            bool repairs = !staged && !finishPending;
            int minutes = RestartWarningSeconds / 60;
            RestartRequestResult req;
            try
            {
                req = TriggerRestart(computer, deviceWork, shareRemote, RestartWarningSeconds, RestartMessage(minutes, repairs, finishPending), log);
            }
            catch (ToolException ex)
            {
                NeedsRestart = true;
                RestartForRepairs = repairs;
                RestartResumes = resuming;
                DeviceExitCode = ExitCode.Error;
                log.Error($"Couldn't restart {computer}: {ex.Message}");
                return ExitCode.Error;
            }
            NeedsRestart = false;
            RestartSent = true;
            RestartForRepairs = repairs;
            RestartResumes = resuming;
            LogRestartResult(computer, minutes, req, log);
            if (underway)
            {
                Staged = staged;
                FinishRestartPending = finishPending;
                Pending.Change(p => { if (p.Find(computer) == null) p.Add(computer, o.RemoteUser, DateTime.UtcNow); });
                if (!Ui.Interactive) return ExitCode.Ok;
                int code = FollowFinish(computer, shareWork, copies, log, replayFromStart: true, out bool finishGathered);
                if (Waiting == null && finishGathered) Pending.Change(p => p.Remove(computer));
                return code;
            }
            if (resuming)
            {
                Pending.Change(p =>
                {
                    if (p.Find(computer) == null) p.Add(computer, o.RemoteUser, DateTime.UtcNow);
                    p.WaitsForRestart(computer);
                });
                Gather(computer, shareWork, copies, log);
            }
            return ExitCode.Ok;
        }

        private static int WatchHere(Logger log)
        {
            var dir = Path.Combine(Paths.WorkDir, RemoteRun.Folder);
            var output = Path.Combine(dir, RemoteRun.OutputFile);
            var exit = Path.Combine(dir, RemoteRun.ExitFile);
            // A run from 3.34 or older sends no steps of its own: this one stays current while its lines come in.
            log.Plan(new[] { "Run on this device" });
            log.Step("Run on this device");
            Started = true;
            Follow(Environment.MachineName, () => File.Exists(exit) || !RemoteHost.LocalRunActive(), output, new string[0], new string[0], log);
            return ExitOf(dir, log);
        }

        private static int WatchThere(string computer, string remoteUser, string resultShare, Logger log)
        {
            var before = new[] { RemoteRun.ReachStep };
            log.Plan(before.Concat(new[] { RemoteRun.RunStep, CollectStep }).ToList());
            log.Step(RemoteRun.ReachStep);
            bool upgrading = Pending.Read().Find(computer) != null || Results.RestartLikely(resultShare, computer.Split('.')[0]);
            var windows = WaitForDevice(computer, remoteUser, upgrading, log, out int notReached);
            if (windows == null) return notReached;
            var drive = windows.Substring(0, 1);
            Started = true;
            var deviceWork = $@"{drive}:\ProgramData\WindowsUpgradeTool";
            Leftovers.DeviceWork = deviceWork;
            Leftovers.WasFollowingExisting = true;
            var shareWork = $@"\\{computer}\{drive}$\ProgramData\WindowsUpgradeTool";
            var shareRemote = Path.Combine(shareWork, RemoteRun.Folder);
            var output = Path.Combine(shareRemote, RemoteRun.OutputFile);
            var copies = Places(resultShare);
            if (!File.Exists(output))
                return WatchLocal(computer, deviceWork, shareWork, shareRemote, copies, log);
            var service = Cancellation.RunCancellable(() => RemoteServiceControl.AttachReadOnly(computer));
            bool handedOff = false;
            try
            {
                if (service.Stopped())
                {
                    var toolLog = Path.Combine(shareWork, "Logs", "WindowsUpgradeTool.log");
                    var readinessPath = Path.Combine(shareWork, Path.GetFileName(Paths.Readiness));
                    var resultPath = Path.Combine(shareWork, Path.GetFileName(Paths.Result));
                    var resume = DeviceResume(shareWork);
                    var liveBoot = RemoteHost.TryLastBootUtc(computer);
                    var assessment = RemoteRestartCheck.Assess(resume, liveBoot, DateTime.UtcNow, HasRebootStopAfterBoot(shareWork, liveBoot));
                    var remoteEndUtc = LastEventUtc(output) ?? File.GetLastWriteTimeUtc(output);
                    bool localNewer = (File.Exists(readinessPath) && File.GetLastWriteTimeUtc(readinessPath) > remoteEndUtc.AddSeconds(5))
                        || (File.Exists(resultPath) && File.GetLastWriteTimeUtc(resultPath) > remoteEndUtc.AddSeconds(5))
                        || (File.Exists(toolLog) && LastRunHeaderUtc(toolLog) > remoteEndUtc.AddSeconds(5))
                        || Underway(shareWork);
                    if (assessment.Kind == RemoteRestartKind.RebootedAndResumed || localNewer)
                    {
                        if (assessment.Kind == RemoteRestartKind.RebootedAndResumed && !string.IsNullOrEmpty(assessment.Summary))
                            log.Info(assessment.Summary);
                        service.Dispose();
                        service = null;
                        return WatchLocal(computer, deviceWork, shareWork, shareRemote, copies, log);
                    }
                    if (assessment.Kind == RemoteRestartKind.RestartLoop)
                    {
                        service.Dispose();
                        service = null;
                        log.Warn(assessment.Summary);
                        log.Step(CollectStep);
                        Gather(computer, shareWork, copies, log);
                        Pending.Change(p => p.Remove(computer));
                        NeedsRestart = false;
                        DeviceExitCode = ExitCode.Blocked;
                        return ExitCode.Blocked;
                    }
                    if (assessment.Kind == RemoteRestartKind.RebootedWaitingToResume)
                    {
                        if (liveBoot is DateTime boot)
                        {
                            bool ranAfterBoot = (File.Exists(toolLog) && LastRunHeaderUtc(toolLog) > boot)
                                || (File.Exists(readinessPath) && File.GetLastWriteTimeUtc(readinessPath) > boot)
                                || (File.Exists(resultPath) && File.GetLastWriteTimeUtc(resultPath) > boot);
                            if (ranAfterBoot)
                            {
                                service.Dispose();
                                service = null;
                                return WatchLocal(computer, deviceWork, shareWork, shareRemote, copies, log);
                            }
                            if (DateTime.UtcNow - boot > TimeSpan.FromMinutes(3))
                            {
                                service.Dispose();
                                service = null;
                                log.Warn($"{computer} restarted at {boot.ToLocalTime():HH:mm}, but the automatic resume task hasn't started. Clearing the waiting state so you can run it again.");
                                log.Step(CollectStep);
                                Gather(computer, shareWork, copies, log);
                                Pending.Change(p => p.Remove(computer));
                                NeedsRestart = false;
                                DeviceExitCode = ExitCode.Ok;
                                return ExitCode.Ok;
                            }
                        }
                        service.Dispose();
                        service = null;
                        log.Info(assessment.Summary);
                        log.Step(CollectStep);
                        Gather(computer, shareWork, copies, log);
                        DeviceExitCode = ExitCode.Ok;
                        return ExitCode.Ok;
                    }
                    if (assessment.Kind == RemoteRestartKind.NotRebootedYet)
                        log.Warn(assessment.Summary);
                }
                handedOff = true;
                return FollowRemoteRun(computer, deviceWork, shareWork, shareRemote, copies, before, yes: false, noRestart: false, log, ownsService: false, attachedService: service);
            }
            finally
            {
                if (!handedOff) service?.Dispose();
            }
        }

        private static int WatchLocal(string computer, string deviceWork, string shareWork, string shareRemote, IList<string> copies, Logger log)
        {
            var toolLog = Path.Combine(shareWork, "Logs", "WindowsUpgradeTool.log");
            bool hasToolLog = File.Exists(toolLog);
            bool sawUnderway = false;
            DateTime logWriteUtc = DateTime.MinValue;
            string lastError = null;
            DateTime? lastErrorTime = null;
            if (hasToolLog)
            {
                var state = DeviceState(shareWork);
                sawUnderway = state != null && !state.Terminal;
                var sinceLocal = sawUnderway ? FleetResults.Parse(state.StartedUtc)?.ToLocalTime() : null;
                var offset = FindLastRun(toolLog, sinceLocal, out bool runFinished, out logWriteUtc);
                var pending = new StringBuilder();
                var decoder = Encoding.UTF8.GetDecoder();
                log.Step(RemoteRun.RunStep);
                offset = TailToolLog(toolLog, offset, pending, decoder, log, prefixStep: null, out bool sawEnd, out var err, out var errTime);
                if (err != null) { lastError = err; lastErrorTime = errTime; }
                bool active = !runFinished && !sawEnd && (DateTime.UtcNow - logWriteUtc < TimeSpan.FromMinutes(30) || sawUnderway);
                if (active)
                {
                    log.Info($"A run is currently going on {computer}; following its log.");
                    var lastContact = DateTime.UtcNow;
                    while (true)
                    {
                        Cancellation.ThrowIfRequested();
                        try
                        {
                            if (!Cancellation.RunCancellable(() => Directory.Exists(shareWork))) throw new IOException($"{shareWork} can't be reached.");
                            offset = TailToolLog(toolLog, offset, pending, decoder, log, prefixStep: null, out bool endedNow, out err, out errTime);
                            if (err != null) { lastError = err; lastErrorTime = errTime; }
                            lastContact = DateTime.UtcNow;
                            if (Underway(shareWork)) sawUnderway = true;
                            if (endedNow) break;
                            if (File.Exists(toolLog)) logWriteUtc = File.GetLastWriteTimeUtc(toolLog);
                            if (DateTime.UtcNow - logWriteUtc >= TimeSpan.FromMinutes(30) && !sawUnderway) break;
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                        {
                            log.Detail($"{computer}: {ex.Message}");
                            if (sawUnderway) break;
                            if (DateTime.UtcNow - lastContact > GiveUp)
                            {
                                LostContact = true;
                                return Lost(Command.Upgrade, log);
                            }
                        }
                        Cancellation.Wait(Poll);
                    }
                }
            }
            if (sawUnderway || Underway(shareWork))
                return FollowUnderway(computer, deviceWork, shareWork, shareRemote, copies, yes: false, noRestart: false, replayFromStart: !hasToolLog, log);
            if (Resuming(shareWork))
            {
                log.Step(CollectStep);
                Gather(computer, shareWork, copies, log);
                if (Ui.Interactive) OfferRestart(computer, deviceWork, shareRemote, log, repairs: true, resuming: true);
                else
                {
                    NeedsRestart = true;
                    RestartForRepairs = true;
                    RestartResumes = true;
                }
                DeviceExitCode = ExitCode.RestartRequired;
                return ExitCode.RestartRequired;
            }
            var resultPath = Path.Combine(shareWork, Path.GetFileName(Paths.Result));
            var readinessPath = Path.Combine(shareWork, Path.GetFileName(Paths.Readiness));
            bool hasResult = File.Exists(resultPath);
            bool hasReadiness = File.Exists(readinessPath);
            var latestRecordUtc = DateTime.MinValue;
            if (hasResult) latestRecordUtc = File.GetLastWriteTimeUtc(resultPath);
            if (hasReadiness && File.GetLastWriteTimeUtc(readinessPath) > latestRecordUtc) latestRecordUtc = File.GetLastWriteTimeUtc(readinessPath);
            // Compare the error line's own timestamp (not raw log LastWriteTimeUtc, which QuietLog() appends bump).
            bool errorIsNewer = lastError != null
                && (latestRecordUtc == DateTime.MinValue
                    || (lastErrorTime.HasValue && DateTime.SpecifyKind(lastErrorTime.Value, DateTimeKind.Local).ToUniversalTime() > latestRecordUtc.AddSeconds(5)));
            if (hasToolLog && errorIsNewer)
            {
                log.Step(CollectStep);
                if (Gather(computer, shareWork, copies, log)) Pending.Change(p => p.Remove(computer));
                else log.Warn($"Leaving {computer} in progress because its logs couldn't be collected yet.");
                bool pendingRestart = lastError.IndexOf("restart is pending", StringComparison.OrdinalIgnoreCase) >= 0;
                if (pendingRestart)
                {
                    NeedsRestart = true;
                    RestartForRepairs = true;
                    RestartResumes = false;
                }
                int errCode = pendingRestart ? ExitCode.Blocked : ExitCode.Failed;
                DeviceExitCode = errCode;
                return errCode;
            }
            if (hasResult && (!hasReadiness || File.GetLastWriteTimeUtc(resultPath) >= File.GetLastWriteTimeUtc(readinessPath)))
            {
                log.Step(CollectStep);
                if (Gather(computer, shareWork, copies, log)) Pending.Change(p => p.Remove(computer));
                else log.Warn($"Leaving {computer} in progress because its logs couldn't be collected yet.");
                int ended = Ended(computer, shareWork, log);
                DeviceExitCode = ended;
                return ended;
            }
            if (hasReadiness)
            {
                log.Step(CollectStep);
                if (Gather(computer, shareWork, copies, log)) Pending.Change(p => p.Remove(computer));
                else log.Warn($"Leaving {computer} in progress because its logs couldn't be collected yet.");
                int ready = ReadinessEnded(computer, readinessPath, log);
                DeviceExitCode = ready;
                return ready;
            }
            if (hasToolLog)
            {
                log.Step(CollectStep);
                if (Gather(computer, shareWork, copies, log)) Pending.Change(p => p.Remove(computer));
                else log.Warn($"Leaving {computer} in progress because its logs couldn't be collected yet.");
                log.Warn($"Found a log on {computer}, but no finished result yet.");
                DeviceExitCode = ExitCode.Ok;
                return ExitCode.Ok;
            }
            log.Error($"No upgrade or check was found on {computer}.");
            DeviceExitCode = ExitCode.Blocked;
            return ExitCode.Blocked;
        }

        private static int FollowRemoteRun(string computer, string deviceWork, string shareWork, string shareRemote, IList<string> copies,
            IList<string> before, bool yes, bool noRestart, Logger log, bool ownsService = false, DateTime? runStartedUtc = null,
            RemoteServiceControl attachedService = null, Command command = Command.Upgrade)
        {
            var service = attachedService ?? Cancellation.RunCancellable(() => ownsService
                ? RemoteServiceControl.Attach(computer)
                : RemoteServiceControl.AttachReadOnly(computer));
            if (!ownsService) Leftovers.WasFollowingExisting = true;
            Leftovers.DeviceWork = deviceWork;
            var output = Path.Combine(shareRemote, RemoteRun.OutputFile);
            var exit = Path.Combine(shareRemote, RemoteRun.ExitFile);
            DateTime startedUtc;
            bool finished;
            try
            {
                startedUtc = runStartedUtc ?? FirstEventUtc(output) ?? DateTime.UtcNow;
                Started = true;
                log.Step(RemoteRun.RunStep);
                finished = Follow(computer, () => File.Exists(exit) || service.Stopped(), output, before, After, log);
            }
            finally
            {
                if (ownsService) service.TryRemove(log);
                service.Dispose();
            }
            LostContact = !finished;
            int code = finished ? ExitOf(shareRemote, log) : Lost(command, log);
            var endState = finished ? DeviceState(shareWork) : null;
            if (endState != null && !endState.Terminal && endState.Waiting != null) Waiting = endState.Waiting;
            Staged = finished && code == ExitCode.RestartRequired && UpgradeStaged(shareWork);
            FinishRestartPending = finished && code == ExitCode.RestartRequired && !Staged && IsFinishRestartPending(shareWork);
            if (finished && (code == ExitCode.Ok || code == ExitCode.RestartRequired)) log.Step(CollectStep);
            bool copied = finished && Gather(computer, shareWork, copies, log);
            if (copied) ReleaseRestart(shareRemote);
            bool resuming = finished && !Staged && !FinishRestartPending && code == ExitCode.RestartRequired && Resuming(shareWork);
            if (resuming)
            {
                Pending.Change(p =>
                {
                    if (p.Find(computer) == null) p.Add(computer, RestartAccount, DateTime.UtcNow);
                    p.WaitsForRestart(computer);
                });
            }
            if (finished && code == ExitCode.Blocked && !Staged && !FinishRestartPending && !Underway(shareWork) && HasRebootStop(shareWork, startedUtc))
            {
                NeedsRestart = true;
                RestartForRepairs = true;
                RestartResumes = false;
            }
            if (!finished) return code;
            if (Waiting != null)
            {
                log.Warn($"{computer} is upgraded to {Targets.Name(Targets.FromStored(endState.Target), endState.TargetBuild.ToString())}. {Waiting}");
                return ExitCode.Ok;
            }
            if (Staged || FinishRestartPending)
            {
                if (noRestart)
                {
                    NeedsRestart = true;
                    RestartForRepairs = false;
                    RestartResumes = false;
                }
                else if (!yes && Ui.Interactive && OfferRestart(computer, deviceWork, shareRemote, log, repairs: false, resuming: false, finishUpdates: FinishRestartPending))
                {
                    code = FollowFinish(computer, shareWork, copies, log, replayFromStart: false, out bool finishGathered);
                    if (Waiting == null && finishGathered) Pending.Change(p => p.Remove(computer));
                }
            }
            else if (Underway(shareWork) && Ui.Interactive)
            {
                // Already past its restart: on through the restarts to the end of its updates and activation.
                code = FollowFinish(computer, shareWork, copies, log, replayFromStart: true, out bool finishGathered);
                if (Waiting == null && finishGathered) Pending.Change(p => p.Remove(computer));
            }
            else if (code == ExitCode.RestartRequired && !Underway(shareWork))
            {
                if (FinishedResultSupersedesExit(shareWork, exit, resuming))
                {
                    code = Ended(computer, shareWork, log);
                    if (copied) Pending.Change(p => p.Remove(computer));
                    else log.Warn($"Leaving {computer} in progress because its logs couldn't be collected yet.");
                }
                else if (noRestart)
                {
                    NeedsRestart = true;
                    RestartForRepairs = true;
                    RestartResumes = resuming;
                }
                else if (!yes && Ui.Interactive)
                {
                    OfferRestart(computer, deviceWork, shareRemote, log, repairs: true, resuming: resuming);
                }
            }
            else if (!Underway(shareWork) && !resuming)
            {
                if (ResultNewerThanExit(shareWork, exit)) code = Ended(computer, shareWork, log);
                if (copied) Pending.Change(p => p.Remove(computer));
                else log.Warn($"Leaving {computer} in progress because its logs couldn't be collected yet.");
            }
            return code;
        }

        private static int FollowUnderway(string computer, string deviceWork, string shareWork, string shareRemote, IList<string> copies,
            bool yes, bool noRestart, bool replayFromStart, Logger log)
        {
            Started = true;
            Leftovers.DeviceWork = deviceWork;
            Leftovers.WasFollowingExisting = true;
            Pending.Change(p => { if (p.Find(computer) == null) p.Add(computer, RestartAccount, DateTime.UtcNow); });
            var state = DeviceState(shareWork);
            if (state != null && !state.Terminal && state.Waiting != null)
            {
                Waiting = state.Waiting;
                Gather(computer, shareWork, copies, log);
                log.Warn($"{computer} is upgraded to {Targets.Name(Targets.FromStored(state.Target), state.TargetBuild.ToString())}. {Waiting}");
                return ExitCode.Ok;
            }
            Staged = UpgradeStaged(shareWork);
            FinishRestartPending = !Staged && IsFinishRestartPending(shareWork);
            if (Staged || FinishRestartPending)
            {
                Gather(computer, shareWork, copies, log);
                if (noRestart)
                {
                    NeedsRestart = true;
                    RestartForRepairs = false;
                    RestartResumes = false;
                    return ExitCode.RestartRequired;
                }
                if (!yes && Ui.Interactive)
                {
                    if (!OfferRestart(computer, deviceWork, shareRemote, log, repairs: false, resuming: false, finishUpdates: FinishRestartPending))
                        return ExitCode.RestartRequired;
                }
                else
                {
                    return ExitCode.RestartRequired;
                }
            }
            if (!Ui.Interactive)
            {
                Gather(computer, shareWork, copies, log);
                return (Staged || FinishRestartPending) ? ExitCode.RestartRequired : ExitCode.Ok;
            }
            int code = FollowFinish(computer, shareWork, copies, log, replayFromStart: replayFromStart, out bool finishGathered);
            if (Waiting == null && finishGathered) Pending.Change(p => p.Remove(computer));
            return code;
        }

        private static int RunAs(Options o, Logger log)
        {
            var computer = RemoteRun.Computer(o.Computer);
            bool needsIso = NeedsIso(o);
            bool copyIso = needsIso && !RemoteRun.IsShare(o.Iso);
            // The device's own steps follow "Run on the device" once its plan arrives.
            var before = copyIso ? new[] { RemoteRun.ReachStep, RemoteRun.CopyStep } : new[] { RemoteRun.ReachStep };
            log.Plan(before.Concat(new[] { RemoteRun.RunStep, CollectStep }).ToList());

            log.Step(RemoteRun.ReachStep);
            // A share the device reports to itself; or a folder of this computer, which fetches from the device instead.
            var results = o.ResultShare ?? (needsIso ? ManifestShare(o.Iso, log) : null) ?? o.ResultsCopyTo ?? Results.DefaultFolder;
            bool reports = RemoteRun.IsShare(results);
            if (o.ResultShare == null && reports) o.ResultShare = results;
            var facts = ReachProbe.Look(computer, Results.RestartLikely(results, computer.Split('.')[0]), log, cancellable: true);
            var reach = RemoteReach.Of(facts);
            if (reach == Reach.Restarting && Ui.Interactive && !o.Yes) reach = WaitForRestart(computer, log, ref facts);
            if (reach != Reach.Ready) return Unreached(computer, reach, facts.Error, o.RemoteUser, log);
            log.Info($"Connection check passed for {computer}: name, port 445, sign-in and Service Control Manager.");
            log.Info(reports ? $"The device reports its results to {results}." : $"Results and logs are collected in {results} when the device has finished.");
            var copies = Places(reports ? results : Path.GetFullPath(results), o.ResultsCopyTo);
            var windows = Cancellation.RunCancellable(() => RemoteHost.WindowsFolder(computer));
            var drive = windows.Substring(0, 1);
            // ProgramData\WindowsUpgradeTool on the device, as the device and as this computer see it.
            var deviceWork = $@"{drive}:\ProgramData\WindowsUpgradeTool";
            var shareWork = $@"\\{computer}\{drive}$\ProgramData\WindowsUpgradeTool";
            var shareRemote = Path.Combine(shareWork, RemoteRun.Folder);
            Leftovers.DeviceWork = deviceWork;
            log.Info($"{computer}: Windows in {windows}; the tool goes to {Path.Combine(deviceWork, RemoteRun.Folder)}.");
            RemoteServiceControl existingService = null;
            bool existingHandedOff = false;
            try
            {
                existingService = Cancellation.RunCancellable(() => RemoteServiceControl.AttachReadOnly(computer));
                if (!existingService.Stopped() && File.Exists(Path.Combine(shareRemote, RemoteRun.OutputFile)))
                {
                    log.Info($"A remote run is already going on {computer}; following it.");
                    existingHandedOff = true;
                    return FollowRemoteRun(computer, deviceWork, shareWork, shareRemote, copies, new[] { RemoteRun.ReachStep }, o.Yes, o.NoRestart, log, ownsService: false, attachedService: existingService, command: o.Command);
                }
            }
            finally
            {
                if (!existingHandedOff) existingService?.Dispose();
            }
            if (Underway(shareWork))
            {
                log.Info($"An upgrade is already underway on {computer}; following it.");
                return FollowUnderway(computer, deviceWork, shareWork, shareRemote, copies, o.Yes, o.NoRestart, replayFromStart: true, log);
            }
            if (LocalLogActive(shareWork))
            {
                if (Ui.Interactive)
                {
                    log.Info($"A local run is already active on {computer}; following its log.");
                    return WatchLocal(computer, deviceWork, shareWork, shareRemote, copies, log);
                }
                log.Error($"A local run is already active on {computer}. Wait for it to end, then try again.");
                return ExitCode.Blocked;
            }
            string deviceIso = null;
            try
            {
                Cancellation.ThrowIfRequested();
                bool remoteExistedBefore = Cancellation.RunCancellable(() => Directory.Exists(shareRemote));
                // The service runs the exe there as SYSTEM: only SYSTEM and Administrators may write it, as on this computer.
                Fs.EnsureSecureDir(shareWork);
                Fs.EnsureSecureDir(shareRemote);
                if (!remoteExistedBefore) Leftovers.WorkDirCreated = true;
                // Copy the ISO (and verify space) BEFORE deleting the previous run's output or replacing the exe.
                if (copyIso)
                {
                    log.Step(RemoteRun.CopyStep);
                    deviceIso = CopyIso(o.Iso, computer, o.RemoteUser != null, Path.Combine(shareWork, "Media"), Path.Combine(deviceWork, "Media"), log);
                }
                Cancellation.ThrowIfRequested();
                // An earlier run's output would show as this one's.
                Fs.DeleteFileIfExists(Path.Combine(shareRemote, RemoteRun.ExitFile));
                Fs.DeleteFileIfExists(Path.Combine(shareRemote, RemoteRun.OutputFile));
                File.Copy(Paths.RunningExe, Path.Combine(shareRemote, "WindowsUpgradeTool.exe"), true);
                Leftovers.ToolCopied = true;
                BrandingFile.CopyTo(shareRemote);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) == 32)
            {
                throw new ToolException($"The tool on {computer} is in use: a remote run is still going there.", ex);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                throw new ToolException($"{computer}: {ex.Message}", ex);
            }

            Cancellation.ThrowIfRequested();
            log.Step(RemoteRun.RunStep);
            var args = RemoteRun.DeviceArgs(o, deviceIso);
            var binary = RemoteRun.Quote(Path.Combine(deviceWork, RemoteRun.Folder, "WindowsUpgradeTool.exe")) + " " + RemoteRun.ServiceVerb;
            var runStartedUtc = DateTime.UtcNow;
            bool finished;
            Leftovers.ServiceMayBeRegistered = true;
            RemoteServiceControl service = null;
            try
            {
                service = Cancellation.RunCancellable(
                    () => RemoteHost.Start(computer, binary, args),
                    onLateResult: svc =>
                    {
                        svc.TryRemoveBounded(null, TimeSpan.FromSeconds(2));
                        svc.DisposeBounded(TimeSpan.FromSeconds(2));
                    });
                Started = true;
                Leftovers.ServiceStarted = true;
                // Until its end is seen here: a closed window or a lost connection mustn't lose its results. One that reports to a
                // share is kept too: only looking for it shows that it doesn't come back from a restart.
                Pending.Change(p => p.Add(computer, o.RemoteUser, DateTime.UtcNow));
                log.Info($"Started on {computer}: WindowsUpgradeTool {RemoteRun.Join(Secrets.MaskArgs(args.ToArray()))}");
                finished = Follow(computer, service.Stopped, Path.Combine(shareRemote, RemoteRun.OutputFile), before, After, log);
            }
            finally
            {
                // First, before the logs: the device may restart seconds after its run ends. A service still running goes
                // as soon as it stops.
                if (service != null)
                {
                    if (Cancellation.Requested)
                    {
                        bool removed = service.TryRemoveBounded(log, TimeSpan.FromSeconds(2));
                        Leftovers.ServiceMayBeRegistered = !removed;
                        service.DisposeBounded(TimeSpan.FromSeconds(2));
                    }
                    else
                    {
                        bool removed = service.TryRemove(log);
                        Leftovers.ServiceMayBeRegistered = !removed;
                        service.Dispose();
                    }
                }
            }

            LostContact = !finished;
            int code = finished ? ExitOf(shareRemote, log) : Lost(o.Command, log);
            if (finished && code == ExitCode.Blocked && Ui.Interactive && BlockedByActiveRun(Path.Combine(shareRemote, RemoteRun.OutputFile)))
            {
                // A local run already holds Global\WindowsUpgradeTool.Upgrade before state.json exists: clean up our probe files and follow its log live.
                try
                {
                    Fs.DeleteFileIfExists(Path.Combine(shareRemote, RemoteRun.ExitFile));
                    Fs.DeleteFileIfExists(Path.Combine(shareRemote, RemoteRun.OutputFile));
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
                log.Info($"A run is already active on {computer}; following its log.");
                return WatchLocal(computer, deviceWork, shareWork, shareRemote, copies, log);
            }
            var endState = finished ? DeviceState(shareWork) : null;
            if (endState != null && !endState.Terminal && endState.Waiting != null) Waiting = endState.Waiting;
            // A failed run keeps the device's last step as the one that failed; its logs are still collected under it.
            if (finished && (code == ExitCode.Ok || code == ExitCode.RestartRequired)) log.Step(CollectStep);
            Staged = finished && code == ExitCode.RestartRequired && UpgradeStaged(shareWork);
            FinishRestartPending = finished && code == ExitCode.RestartRequired && !Staged && IsFinishRestartPending(shareWork);
            bool copied = finished && Gather(computer, shareWork, copies, log);
            if (copied) ReleaseRestart(shareRemote);
            // Refused because an earlier upgrade is still going on there: that one is still to be collected.
            bool resuming = finished && !Staged && !FinishRestartPending && code == ExitCode.RestartRequired && Resuming(shareWork);
            if (resuming) Pending.Change(p => p.WaitsForRestart(computer));
            else if (finished && !Underway(shareWork))
            {
                if (copied) Pending.Change(p => p.Remove(computer));
                else log.Warn($"Leaving {computer} in progress because its logs couldn't be collected yet.");
            }
            if (finished && code == ExitCode.Blocked && !Staged && !FinishRestartPending && !Underway(shareWork) && HasRebootStop(shareWork, runStartedUtc))
            {
                NeedsRestart = true;
                RestartForRepairs = true;
                RestartResumes = false;
            }
            if (Waiting != null)
            {
                log.Warn($"{computer} is upgraded to {Targets.Name(Targets.FromStored(endState.Target), endState.TargetBuild.ToString())}. {Waiting}");
                return ExitCode.Ok;
            }
            // /Yes (or a script) leaves the restart to the device's own policy: at once, now that its logs are here.
            if ((Staged || FinishRestartPending || resuming) && copied && o.Yes && !o.NoRestart)
                RestartByPolicy(computer, binary, resuming ? "resume" : "finish", log);
            if ((Staged || FinishRestartPending) && o.NoRestart)
            {
                NeedsRestart = true;
                RestartForRepairs = false;
                RestartResumes = false;
            }
            bool restarted = false;
            if ((Staged || FinishRestartPending) && !o.NoRestart && !o.Yes && Ui.Interactive)
                restarted = OfferRestart(computer, deviceWork, shareRemote, log, repairs: false, resuming: false, finishUpdates: FinishRestartPending);
            // The repairs before Setup asked for a restart: nothing is staged, and the device goes on with the run after it.
            else if (finished && code == ExitCode.RestartRequired && !Staged && !FinishRestartPending && !o.NoRestart && !o.Yes && Ui.Interactive)
                OfferRestart(computer, deviceWork, shareRemote, log, repairs: true, resuming: resuming);
            else if (finished && code == ExitCode.RestartRequired && !Staged && !FinishRestartPending && o.NoRestart)
            {
                NeedsRestart = true;
                RestartForRepairs = true;
                RestartResumes = resuming;
            }
            if (restarted)
            {
                code = FollowFinish(computer, shareWork, copies, log, replayFromStart: false, out bool finishGathered);
                if (Waiting == null && finishGathered) Pending.Change(p => p.Remove(computer));
            }
            return code;
        }

        /// <summary>An upgrade's restarts take this long at most before the device answers again.</summary>
        private static readonly TimeSpan RestartWait = TimeSpan.FromMinutes(90);

        /// <summary>The device is restarting: the run starts by itself once it's back, or says what it found after too long.</summary>
        private static Reach WaitForRestart(string computer, Logger log, ref ReachFacts facts)
        {
            log.Info($"{RemoteReach.Title(computer, Reach.Restarting, facts.Error)}. Waiting; the upgrade starts automatically when it's back online.");
            var since = DateTime.UtcNow;
            while (true)
            {
                Cancellation.ThrowIfRequested();
                Ui.Progress($"{RemoteReach.Waiting(computer, facts)} ({(int)(DateTime.UtcNow - since).TotalMinutes} min)", null);
                Cancellation.Wait(FinishPoll);
                bool tooLong = DateTime.UtcNow - since > RestartWait;
                facts = ReachProbe.Look(computer, !tooLong, log, cancellable: true);
                var reach = RemoteReach.Of(facts);
                if (reach != Reach.Restarting || tooLong)
                {
                    Ui.EndProgress();
                    return reach;
                }
            }
        }

        /// <summary>
        /// The devices started from here whose end nobody saw, looked at again in the background: one that has finished is
        /// fetched, one still upgrading shows its step, one that doesn't answer is left for the next time. Devices reached
        /// with another account whose password isn't known any more wait for Follow, which asks for it. Returns the devices fetched.
        /// </summary>
        /// <param name="busy">Devices another process of this tool is following: it collects from them.</param>
        /// <param name="passwords">By account: those typed since the window opened.</param>
        public static List<string> FetchPending(string place, ICollection<string> busy, ConcurrentDictionary<string, string> passwords, Logger log)
        {
            var fetched = new List<string>();
            if (!SystemProbe.IsAdmin() || Pending.Read().Devices.Count == 0) return fetched;
            Pending.Change(p => p.DropOld(DateTime.UtcNow));
            // Skip devices whose alternate-account password isn't cached: probing them wastes timeouts and skews Missed.
            var candidates = Pending.Read().Devices
                .Where(d => !busy.Contains(d.Computer, StringComparer.OrdinalIgnoreCase)
                            && (string.IsNullOrEmpty(d.Account) || passwords.ContainsKey(d.Account)))
                .ToList();
            if (candidates.Count == 0) return fetched;
            // Looked at side by side: each one that's offline takes seconds to time out.
            var looked = candidates.AsParallel().WithDegreeOfParallelism(8)
                .Select(d => new { Device = d, Online = RemoteReach.Of(ReachProbe.Look(d.Computer, true, log, signIn: false)) == Reach.Ready }).ToList();
            Pending.Change(p =>
            {
                foreach (var l in looked)
                    if (l.Online) p.Seen(l.Device.Computer, null, DateTime.UtcNow);
                    else p.Missed(l.Device.Computer);
            });
            foreach (var device in looked.Where(l => l.Online).Select(l => l.Device))
            {
                string password = null;
                if (!string.IsNullOrEmpty(device.Account) && !passwords.TryGetValue(device.Account, out password)) continue;
                try
                {
                    if (RemoteHost.As(device.Account, password, () => Fetch(device, place, log))) fetched.Add(device.Computer);
                }
                catch (Exception ex) when (ex is ToolException || ex is IOException || ex is UnauthorizedAccessException)
                {
                    log.Detail($"{device.Computer} isn't fetched yet: {ex.Message}");
                    // Only clear cached credentials on a confirmed auth error, never on transient share/file errors.
                    if (password != null && IsConfirmedAccessDenied(device.Computer, device.Account, password, ex))
                        passwords.TryRemove(device.Account, out _);
                }
            }
            return fetched;
        }

        private static bool IsConfirmedAccessDenied(string computer, string account, string password, Exception ex)
        {
            if ((ex.InnerException as Win32Exception)?.NativeErrorCode is int code && RemoteReach.OfError(code) == Reach.AccessDenied)
                return true;
            try
            {
                return RemoteHost.As(account, password, () => RemoteReach.OfError(RemoteHost.AdminShareError(computer)) == Reach.AccessDenied);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>True when the device has finished and its results and logs are here.</summary>
        private static bool Fetch(PendingDevice device, string place, Logger log)
        {
            var shareWork = $@"\\{device.Computer}\{RemoteHost.WindowsFolder(device.Computer).Substring(0, 1)}$\ProgramData\WindowsUpgradeTool";
            if (!Directory.Exists(shareWork)) return false;
            // Still checking or repairing: what state.json says, if anything, is an earlier upgrade's.
            if (!File.Exists(Path.Combine(shareWork, RemoteRun.Folder, RemoteRun.ExitFile)) && RunActive(device.Computer)) return false;
            var state = DeviceState(shareWork);
            // There, but not readable right now (being written, or the connection dropped): not the same as finished.
            if (state == null && File.Exists(Path.Combine(shareWork, Path.GetFileName(Paths.State)))) return false;
            if (state != null && !state.Terminal)
            {
                Pending.Change(p => p.Seen(device.Computer, state.ComputerName, DateTime.UtcNow));
                // Its launcher's window closed before the logs were copied.
                var shareRemote = Path.Combine(shareWork, RemoteRun.Folder);
                var places = Places(place);
                if (File.Exists(Path.Combine(shareRemote, RemoteRun.LogsWantedFile)))
                {
                    if (Gather(device.Computer, shareWork, places, log, quiet: true)) ReleaseRestart(shareRemote);
                }
                else
                {
                    var localLog = CopyToolLog(device.Computer, shareWork);
                    RemoteHost.AsSelf(() =>
                    {
                        foreach (var p in places) Results.PublishProgress(state, state.Doing, log, p, localLog);
                    });
                }
                return false;
            }
            // Waiting for the restart its repairs need, or going on since.
            if (Resuming(shareWork))
            {
                Pending.Change(p => p.Seen(device.Computer, null, DateTime.UtcNow));
                return false;
            }
            if (!Gather(device.Computer, shareWork, Places(place), log, quiet: true))
            {
                log.Warn($"{device.Computer}: couldn't collect all logs yet; leaving it in pending devices to retry.");
                return false;
            }
            Pending.Change(p => p.Remove(device.Computer));
            return true;
        }

        private static bool RunActive(string computer)
        {
            using (var service = RemoteServiceControl.AttachReadOnly(computer)) return !service.Stopped();
        }

        private static bool SafeRunActive(string computer)
        {
            try
            {
                return RunActive(computer);
            }
            catch (ToolException)
            {
                return false;
            }
        }

        /// <summary>Probes a remote device's connectivity, admin share, OS version, free space, restart/run/cleanup/result state without leaving stale connections.</summary>
        public static RemoteProbeResult ProbeDevice(string computer, string remoteUser, string remotePassword, Logger log)
        {
            var clean = RemoteRun.Computer(computer) ?? (computer ?? "").Trim();
            var result = new RemoteProbeResult { Computer = clean };
            if (string.IsNullOrEmpty(clean) || RemoteRun.Computer(clean) == null)
            {
                result.Error = $"'{computer}' isn't a computer name.";
                result.Detail = result.Error;
                return result;
            }
            try
            {
                return RemoteHost.As(remoteUser, remotePassword, () =>
                {
                    // Check connectivity and ADMIN$ first, then attach to SCM once (read-only) for both reachability and active-run status.
                    var facts = ReachProbe.Look(clean, restartExpected: false, log, signIn: false);
                    RemoteServiceControl serviceControl = null;
                    bool serviceRunning = false;
                    if (facts.Smb == PortAnswer.Open)
                    {
                        facts.ShareError = RemoteHost.AdminShareError(clean);
                        if (facts.ShareError == 0)
                        {
                            try
                            {
                                serviceControl = RemoteServiceControl.AttachReadOnly(clean);
                                facts.ServiceError = 0;
                            }
                            catch (ToolException ex)
                            {
                                facts.ServiceError = (ex.InnerException as Win32Exception)?.NativeErrorCode ?? 5;
                            }
                        }
                    }
                    try
                    {
                        var reach = RemoteReach.Of(facts);
                        if (reach != Reach.Ready)
                        {
                            result.Reachable = false;
                            result.AccessDenied = reach == Reach.AccessDenied;
                            result.Offline = reach == Reach.NameNotFound || reach == Reach.NoAnswer || reach == Reach.Restarting;
                            result.PendingRestart = reach == Reach.Restarting;
                            result.Error = RemoteReach.Words(clean, reach, facts.Error, remoteUser);
                            result.Detail = RemoteReach.Title(clean, reach, facts.Error);
                            return result;
                        }
                        result.Reachable = true;
                        string windows;
                        try { windows = RemoteHost.WindowsFolder(clean); }
                        catch (ToolException ex)
                        {
                            result.Error = ex.Message;
                            result.Detail = ex.Message;
                            return result;
                        }
                        var drive = windows.Substring(0, 1);
                        var shareRoot = $@"\\{clean}\{drive}$\";
                        var shareWork = $@"\\{clean}\{drive}$\ProgramData\WindowsUpgradeTool";
                        try
                        {
                            long free = RemoteHost.FreeBytes(clean, shareRoot);
                            result.FreeSpaceGb = Math.Round(free / (double)Thresholds.GiB, 1);
                        }
                        catch (Exception ex) when (ex is ToolException || ex is IOException || ex is UnauthorizedAccessException)
                        {
                            log.Detail($"{clean}: free space unavailable ({ex.Message})");
                        }

                        if (serviceControl != null)
                        {
                            try { serviceRunning = !serviceControl.Stopped(); }
                            catch (ToolException) { serviceRunning = false; }
                        }
                        var state = DeviceState(shareWork);
                        var resume = DeviceResume(shareWork);
                        bool resuming = resume != null && resume.Underway(DateTime.UtcNow);
                        bool stagedRestart = state != null && !state.Terminal && (UpgradeStaged(shareWork) || IsFinishRestartPending(shareWork));
                        var readiness = ReadReadiness(Path.Combine(shareWork, Path.GetFileName(Paths.Readiness)));
                        bool readinessReboot = HasRebootStop(readiness);
                        result.LastBootUtc = RemoteHost.TryLastBootUtc(clean);
                        bool rebootStillPending = HasRebootStopAfterBoot(shareWork, result.LastBootUtc);
                        var restartAssessment = RemoteRestartCheck.Assess(resume, result.LastBootUtc, DateTime.UtcNow, rebootStillPending);
                        result.ActiveRun = serviceRunning || (state != null && !state.Terminal && !stagedRestart && state.Waiting == null);
                        result.PendingRestart = resuming || stagedRestart || readinessReboot;
                        switch (restartAssessment.Kind)
                        {
                            case RemoteRestartKind.NotRebootedYet:
                                result.RebootStatus = result.LastBootUtc is DateTime notRebootedAt ? $"Not restarted yet (boot {notRebootedAt.ToLocalTime():MM-dd HH:mm})" : "Waiting for restart";
                                result.PendingRestart = true;
                                break;
                            case RemoteRestartKind.RebootedWaitingToResume:
                                result.RebootStatus = result.LastBootUtc is DateTime restartedAt ? $"Restarted at {restartedAt.ToLocalTime():HH:mm} · ready" : "Restarted · ready";
                                result.PendingRestart = stagedRestart;
                                break;
                            case RemoteRestartKind.RebootedAndResumed:
                                result.RebootStatus = "Restarted · resuming";
                                result.PendingRestart = stagedRestart || rebootStillPending;
                                break;
                            case RemoteRestartKind.RestartLoop:
                                result.RebootStatus = "Restart loop · pending reboot persists";
                                result.PendingRestart = true;
                                break;
                        }

                        var res = ReadUpgradeResult(Path.Combine(shareWork, Path.GetFileName(Paths.Result)));
                        if (res != null)
                        {
                            result.IsCompleted = string.Equals(res.Outcome, "Success", StringComparison.OrdinalIgnoreCase);
                            result.HasFailedResult = string.Equals(res.Outcome, "Failed", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(res.Outcome, "Partial", StringComparison.OrdinalIgnoreCase);
                        }

                        result.HasCleanupItems = HasDirectory(Path.Combine(shareRoot, "Windows.old"))
                            || HasAnyEntries(Path.Combine(shareWork, "Media"))
                            || HasAnyEntries(Path.Combine(shareWork, "EsuDownload"));

                        result.OsDescription = ReadRemoteOsDescription(clean, res, readiness, log);

                        var notes = new List<string>();
                        if (result.ActiveRun) notes.Add("Run active");
                        if (!string.IsNullOrEmpty(result.RebootStatus)) notes.Add(result.RebootStatus);
                        else if (result.PendingRestart) notes.Add("Restart pending");
                        if (result.HasCleanupItems) notes.Add("Cleanup available");
                        if (result.HasFailedResult) notes.Add(string.Equals(res?.Outcome, "Partial", StringComparison.OrdinalIgnoreCase) ? "Partial" : "Last run failed");
                        else if (result.IsCompleted) notes.Add("Completed");
                        if (notes.Count == 0 && result.FreeSpaceGb > 0) notes.Add($"{result.FreeSpaceGb:0.#} GB free");
                        result.Detail = notes.Count > 0 ? string.Join(" · ", notes) : "Ready";
                        return result;
                    }
                    finally
                    {
                        serviceControl?.Dispose();
                    }
                });
            }
            catch (Exception ex) when (ex is ToolException || ex is IOException || ex is UnauthorizedAccessException || ex is System.ComponentModel.Win32Exception)
            {
                result.Reachable = false;
                result.Error = ex.Message;
                result.Detail = ex.Message;
                return result;
            }
        }

        /// <summary>Collects WindowsUpgradeTool.log, Logs\, result.json, readiness.json and state.json from a remote device into resultsRoot\&lt;computer&gt; (plus Results.DefaultFolder).</summary>
        public static int CollectLogsOnly(string computer, string remoteUser, string remotePassword, string resultsRoot, Logger log)
        {
            var clean = RemoteRun.Computer(computer);
            if (clean == null)
            {
                log.Error("Enter a valid computer name.");
                return ExitCode.Usage;
            }
            ResetState(clean, remoteUser);
            if (!SystemProbe.IsAdmin())
            {
                log.Error("Collecting logs from a remote device needs an elevated prompt here.");
                return ExitCode.Blocked;
            }
            if (remoteUser != null && remotePassword == null)
            {
                if (!Ui.Interactive)
                {
                    log.Error($"Type the password for {remoteUser}: run it in a console, or from the window.");
                    return ExitCode.Blocked;
                }
                remotePassword = Ui.ReadSecret($"Password for {remoteUser}: ");
            }
            var places = Places(resultsRoot ?? Results.DefaultFolder);
            try
            {
                return RemoteHost.As(remoteUser, remotePassword, () =>
                {
                    log.Plan(new[] { RemoteRun.ReachStep, CollectStep });
                    log.Step(RemoteRun.ReachStep);
                    var facts = ReachProbe.Look(clean, restartExpected: false, log, cancellable: true);
                    var reach = RemoteReach.Of(facts);
                    if (reach != Reach.Ready) return Unreached(clean, reach, facts.Error, remoteUser, log);
                    var windows = Cancellation.RunCancellable(() => RemoteHost.WindowsFolder(clean));
                    var drive = windows.Substring(0, 1);
                    var shareWork = $@"\\{clean}\{drive}$\ProgramData\WindowsUpgradeTool";
                    Leftovers.DeviceWork = $@"{drive}:\ProgramData\WindowsUpgradeTool";
                    Leftovers.WasFollowingExisting = true;
                    Started = true;
                    if (!Directory.Exists(shareWork))
                    {
                        log.Warn($"{clean}: no WindowsUpgradeTool folder found ({shareWork}).");
                        return ExitCode.Ok;
                    }
                    log.Step(CollectStep);
                    bool copied = Gather(clean, shareWork, places, log, quiet: false);
                    if (!copied)
                    {
                        log.Warn($"{clean}: couldn't copy all logs.");
                        return ExitCode.Error;
                    }
                    log.Success($"{clean}: logs collected.");
                    return ExitCode.Ok;
                });
            }
            catch (OperationCanceledException)
            {
                NoteCancel(log);
                throw;
            }
        }

        private static bool HasDirectory(string path)
        {
            try { return Directory.Exists(path); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return false; }
        }

        private static bool HasAnyEntries(string path)
        {
            try { return Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any(); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return false; }
        }

        private static UpgradeResult ReadUpgradeResult(string path)
        {
            try
            {
                return File.Exists(path) ? Json.ReadFile<UpgradeResult>(path) : null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.Serialization.SerializationException)
            {
                return null;
            }
        }

        private static string ReadRemoteOsDescription(string computer, UpgradeResult result, ReadinessResult readiness, Logger log)
        {
            // Prefer already-read JSON records over opening Remote Registry (disabled by default on Windows 10/11).
            if (!string.IsNullOrWhiteSpace(result?.FinalBuild))
                return string.Join(" ", new[] { result.TargetEdition, result.FinalBuild }.Where(p => !string.IsNullOrWhiteSpace(p)));
            if (!string.IsNullOrWhiteSpace(readiness?.SourceBuild))
                return string.Join(" ", new[] { readiness.SourceEdition, readiness.SourceBuild }.Where(p => !string.IsNullOrWhiteSpace(p)));
            string os = null;
            string error = null;
            bool completed = Cancellation.TryWithTimeout(() =>
            {
                try
                {
                    using (var hklm = RegistryKey.OpenRemoteBaseKey(RegistryHive.LocalMachine, computer, RegistryView.Registry64))
                    using (var cv = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                    {
                        if (cv != null)
                        {
                            var product = cv.GetValue("ProductName") as string;
                            var version = (cv.GetValue("DisplayVersion") as string) ?? (cv.GetValue("ReleaseId") as string);
                            var build = cv.GetValue("CurrentBuild") as string;
                            var ubr = cv.GetValue("UBR");
                            var fullBuild = string.IsNullOrEmpty(build) ? null : ubr != null ? $"{build}.{ubr}" : build;
                            var parts = new[] { product, version, fullBuild != null ? $"({fullBuild})" : null }.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
                            if (parts.Count > 0) os = string.Join(" ", parts);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException || ex is ArgumentException)
                {
                    error = ex.Message?.Trim();
                }
            }, TimeSpan.FromSeconds(3));
            if (os != null) return os;
            if (!completed) log.Detail($"{computer}: remote registry timed out");
            else if (!string.IsNullOrEmpty(error)) log.Detail($"{computer}: remote registry unavailable ({error})");
            return null;
        }

        private static int Unreached(string computer, Reach reach, int error, string account, Logger log)
        {
            NotReached = RemoteReach.Title(computer, reach, error);
            var why = reach == Reach.Other ? $"{new System.ComponentModel.Win32Exception(error).Message} ({error})" : RemoteReach.Advice(reach, error, account);
            // The window has the title as its headline; the log and the console need both.
            log.Detail(NotReached);
            log.Error(Ui.Interactive && !(Ui.Sink is ConsoleSink) ? why : $"{NotReached}. {why}");
            return RemoteReach.ExitCodeOf(reach);
        }

        /// <summary>Where this computer puts what it collects: the results location, the window's own folder, and the stick the tool runs from.</summary>
        private static List<string> Places(params string[] places) =>
            places.Concat(new[] { Results.DefaultFolder, StickResults.Here() }).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.TrimEnd('\\'))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        /// <summary>The device's logs and results to this computer, then to each place. Housekeeping: the run's result stands, so it only warns.</summary>
        /// <param name="quiet">In the background: no progress bar, and a stop of some run isn't this one's.</param>
        /// <returns>Whether all its logs are here.</returns>
        private static bool Gather(string computer, string shareWork, IList<string> places, Logger log, bool quiet = false)
        {
            var local = Path.Combine(Paths.WorkDir, RemoteRun.Folder, computer);
            bool copied = false;
            try
            {
                Collect(shareWork, local, log, quiet);
                copied = true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                log.Warn("Couldn't copy all the device's logs: " + ex.Message);
            }
            var state = DeviceState(shareWork);
            bool resuming = Resuming(shareWork);
            RemoteHost.AsSelf(() =>
            {
                foreach (var place in places) PublishCollected(place, computer, state, resuming, local, log);
            });
            return copied;
        }

        private static string CopyToolLog(string computer, string shareWork)
        {
            var remote = Path.Combine(shareWork, "Logs", "WindowsUpgradeTool.log");
            var localDir = Path.Combine(Paths.WorkDir, RemoteRun.Folder, computer);
            var local = Path.Combine(localDir, "WindowsUpgradeTool.log");
            try
            {
                if (!File.Exists(remote)) return File.Exists(local) ? local : null;
                Directory.CreateDirectory(localDir);
                File.Copy(remote, local, true);
                return local;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return File.Exists(local) ? local : null;
            }
        }

        /// <summary>The device may restart, and tell its users: what it logged so far is here.</summary>
        private static void ReleaseRestart(string shareRemote)
        {
            try
            {
                Fs.DeleteFileIfExists(Path.Combine(shareRemote, RemoteRun.LogsWantedFile));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // It stops waiting by itself within the hour.
            }
        }

        private const int ServiceMarkedForDelete = 1072;

        /// <summary>
        /// The device's own next step, now instead of at its next hourly look: it restarts when no user is signed in (or
        /// whatever the ISO's policy says).
        /// </summary>
        /// <param name="command">"finish" after Setup, which otherwise asks its users to restart; "resume" for the restart of its repairs.</param>
        private static void RestartByPolicy(string computer, string binary, string command, Logger log)
        {
            var until = DateTime.UtcNow.AddMinutes(1);
            while (true)
            {
                try
                {
                    bool stopped = false;
                    using (var service = RemoteHost.Start(computer, binary, new[] { command, "/Yes", "/Silent" }))
                    {
                        try
                        {
                            while (!service.Stopped() && DateTime.UtcNow < until.AddMinutes(1))
                                Cancellation.Wait(Poll);
                            stopped = service.Stopped();
                        }
                        finally
                        {
                            service.TryRemove(log);
                        }
                    }
                    if (stopped) log.Info($"{computer} restarts as soon as its restart policy allows.");
                    else log.Warn($"{computer}: restart policy service didn't finish within 2 minutes; it will still apply on its next check.");
                    return;
                }
                // The run's own service goes a moment after it stopped.
                catch (ToolException ex) when ((ex.InnerException as System.ComponentModel.Win32Exception)?.NativeErrorCode == ServiceMarkedForDelete && DateTime.UtcNow < until)
                {
                    Cancellation.Wait(Poll);
                }
                catch (ToolException ex)
                {
                    log.Warn($"{computer} restarts within the hour if its restart policy allows; it couldn't be told to right away: {ex.Message}");
                    return;
                }
            }
        }

        /// <summary>
        /// The ISO with its manifest and ESU keys into the device's Media folder, where the device keeps its own copy of a share
        /// ISO: the finished upgrade or cleanup there removes it. Already there with the same size and date, it isn't copied again;
        /// the device's run checks its SHA-256 against the manifest. Returns the ISO's path as the device sees it.
        /// </summary>
        private static string CopyIso(string iso, string computer, bool otherAccount, string shareMedia, string deviceMedia, Logger log)
        {
            var source = new FileInfo(iso);
            if (!source.Exists) throw new ToolException($"{iso} wasn't found.");
            var target = Path.Combine(shareMedia, source.Name);
            var existing = new FileInfo(target);
            if (existing.Exists && existing.Length == source.Length
                && (existing.LastWriteTimeUtc == source.LastWriteTimeUtc || VerifiedThere(iso, source.Name, existing, deviceMedia, shareMedia)))
                log.Info($"The ISO is already on {computer}; not copying it again.");
            else
            {
                log.Info(existing.Exists ? $"{computer} has another {source.Name}; replacing it." : $"The ISO isn't on {computer} yet.");
                Directory.CreateDirectory(shareMedia);
                // Gone first: the copy is written whole before it replaces the file, so both would need the room.
                if (existing.Exists) existing.Delete();
                long needed = source.Length + 2 * Thresholds.GiB;
                var free = RemoteHost.FreeBytes(computer, shareMedia);
                if (free < needed)
                    throw new ToolException($"{computer} has {Text.Gb(free)} free; the ISO needs {Text.Gb(needed)}. Free up space there first.");
                log.Info($"Copying {source.Name} ({Text.Gb(source.Length)}) to {computer}…");
                var label = "Copying the ISO to " + computer;
                // BITS works as the signed-in user only, not as the account this thread connects with.
                if (otherAccount)
                {
                    var partialDevice = Path.Combine(deviceMedia, source.Name + ".partial");
                    Leftovers.IsoPartialPath = partialDevice;
                    bool partialRemoved = false;
                    bool done = false;
                    try
                    {
                        done = Fs.CopyFile(iso, target, pct => Ui.Progress(label, pct), out partialRemoved);
                        Ui.EndProgress();
                    }
                    finally
                    {
                        if (done)
                        {
                            Leftovers.IsoPartialPath = null;
                            Leftovers.IsoCopiedPath = Path.Combine(deviceMedia, source.Name);
                        }
                        else if (partialRemoved)
                        {
                            Leftovers.IsoPartialPath = null;
                        }
                    }
                }
                else
                {
                    var targetDevice = Path.Combine(deviceMedia, source.Name);
                    Leftovers.IsoPartialPath = targetDevice;
                    Transfer.Copy(iso, target, label, log);
                    Leftovers.IsoPartialPath = null;
                    Leftovers.IsoCopiedPath = targetDevice;
                }
                // What "the same size and date" goes by the next time.
                File.SetLastWriteTimeUtc(target, source.LastWriteTimeUtc);
            }
            // What the device reads beside the ISO: its hash and result share, and the ESU keys. Missing ones stay missing.
            foreach (var suffix in new[] { PackageIndex.ManifestSuffix, PackageIndex.EsuSuffix })
            {
                var beside = MediaAccess.Beside(iso, suffix);
                var copy = Path.Combine(shareMedia, source.Name + suffix);
                if (File.Exists(beside)) File.Copy(beside, copy, true);
                else Fs.DeleteFileIfExists(copy);
            }
            return Path.Combine(deviceMedia, source.Name);
        }

        /// <summary>
        /// The device checked this copy against the SHA-256 in this ISO's manifest already (its verified.txt, which a local run
        /// from a share writes too): same file even with another date. Its date stays, so the device's record still matches.
        /// </summary>
        private static bool VerifiedThere(string iso, string name, FileInfo copy, string deviceMedia, string shareMedia)
        {
            var manifestPath = MediaAccess.Beside(iso, PackageIndex.ManifestSuffix);
            if (!File.Exists(manifestPath)) return false;
            var manifest = Json.ReadFile<MediaManifest>(manifestPath);
            if (string.IsNullOrEmpty(manifest.Sha256) || !string.Equals(manifest.IsoFile, name, StringComparison.OrdinalIgnoreCase)) return false;
            // ProgramData\WindowsUpgradeTool\verified.txt, beside the Media folder; the same line MediaAccess.VerifyHash writes.
            var verified = Path.Combine(Path.GetDirectoryName(shareMedia), Path.GetFileName(Paths.VerifiedCache));
            if (!File.Exists(verified)) return false;
            var line = $"{Path.Combine(deviceMedia, name)}|{copy.Length}|{copy.LastWriteTimeUtc.Ticks}|{manifest.Sha256.ToLowerInvariant()}";
            return File.ReadAllLines(verified).Any(l => string.Equals(l, line, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// What the device reported, written from here into the place Results reads: the device may not be
        /// allowed to write there, and an upgrade writes its own result only when it ends. Only what's newer than what's
        /// there; the device's own later writes are newer still and win.
        /// </summary>
        private static void PublishCollected(string root, string computer, FinishState state, bool resuming, string local, Logger log)
        {
            // Under the device's own name, which it reports under itself, not the address it was reached at (an IP, say).
            var name = state?.ComputerName ?? ReadinessName(Path.Combine(local, "readiness.json")) ?? computer;
            var target = Path.Combine(root, name);
            try
            {
                Directory.CreateDirectory(target);
                // The device may write here too, and this process writes as administrator.
                Fs.RefuseLink(target);
                foreach (var file in new[] { "WindowsUpgradeTool.log", Results.ProgressFile }) Fs.RefuseLink(Path.Combine(target, file));
                // To a share, the device copies Setup's logs itself. A folder of this computer gets them only from here; the
                // records go last, so a copy that's cut short isn't taken for a complete one.
                var records = new[] { "readiness.json", "result.json" };
                var logs = RemoteRun.IsShare(root) || !Directory.Exists(local) ? new string[0]
                    : Directory.GetFiles(local).Select(Path.GetFileName).Where(f => !records.Contains(f, StringComparer.OrdinalIgnoreCase) && f != "launcher.log").ToArray();
                foreach (var file in logs.Concat(records))
                {
                    Fs.RefuseLink(Path.Combine(target, file));
                    var collected = new FileInfo(Path.Combine(local, file));
                    var there = new FileInfo(Path.Combine(target, file));
                    if (collected.Exists && (!there.Exists || collected.LastWriteTimeUtc > there.LastWriteTimeUtc)) collected.CopyTo(there.FullName, true);
                }
                var toolLog = Path.Combine(local, "WindowsUpgradeTool.log");
                if (state != null && !state.Terminal)
                    Results.PublishProgress(state, state.Doing, log, root, toolLog);
                else if (resuming)
                    Results.PublishProgress(new FinishState { ComputerName = name, StartedUtc = Json.UtcNow(), StartedFrom = StartedFrom.Remote }, "Waiting for restart before the upgrade", log, root, toolLog);
                else if (File.Exists(toolLog)) File.Copy(toolLog, Path.Combine(target, "WindowsUpgradeTool.log"), true);
                Results.Copied(target);
                log.Info($"{name} is listed under Results ({target}).");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                log.Warn($"Couldn't write {computer}'s results to {target}: {ex.Message}");
            }
        }

        private static string ReadinessName(string file)
        {
            try
            {
                return File.Exists(file) ? Json.ReadFile<ReadinessResult>(file).ComputerName : null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.Serialization.SerializationException)
            {
                return null;
            }
        }

        /// <summary>True when <paramref name="share"/> points to a share on this computer that no longer exists.</summary>
        internal static bool IsDeadLocalShare(string share) =>
            RemoteRun.IsShareOnThisComputer(share, Environment.MachineName) && !Directory.Exists(share);

        /// <summary>The result share the ISO's manifest names, or null without one (or when it can't be read).</summary>
        private static string ManifestShare(string iso, Logger log)
        {
            try
            {
                var manifest = MediaAccess.Beside(iso, PackageIndex.ManifestSuffix);
                if (!File.Exists(manifest)) return null;
                var share = Json.ReadFile<MediaManifest>(manifest).ResultShare;
                if (string.IsNullOrWhiteSpace(share) || RemoteRun.IsOtherOperatorShare(share, Environment.MachineName, Paths.RunningExe) || IsDeadLocalShare(share)) return null;
                return share;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.Serialization.SerializationException)
            {
                log.Detail("Couldn't read the ISO's manifest: " + ex.Message);
                return null;
            }
        }

        /// <summary>The device's ISO upgrade is prepared and waits for its restart: its state.json says so, and Setup hasn't finished.</summary>
        private static bool UpgradeStaged(string shareWork) =>
            DeviceState(shareWork) is FinishState state && !state.Terminal && !state.SetupCompleted
            && string.Equals(state.Lane, nameof(Lane.Iso), StringComparison.OrdinalIgnoreCase);

        /// <summary>The device finished an update or enablement step (FinishOnly / Fast lane) and waits for a restart to finish updates.</summary>
        private static bool IsFinishRestartPending(string shareWork) =>
            DeviceState(shareWork) is FinishState state && !state.Terminal
            && (string.Equals(state.Lane, nameof(Lane.FinishOnly), StringComparison.OrdinalIgnoreCase)
                || string.Equals(state.Lane, nameof(Lane.Fast), StringComparison.OrdinalIgnoreCase));

        private static bool LocalLogActive(string shareWork)
        {
            var toolLog = Path.Combine(shareWork, "Logs", "WindowsUpgradeTool.log");
            if (!File.Exists(toolLog)) return false;
            if (LastRunHeaderUtc(toolLog) == DateTime.MinValue) return false;
            FindLastRun(toolLog, null, out bool runFinished, out var logWriteUtc);
            if (runFinished || logWriteUtc == DateTime.MinValue || DateTime.UtcNow - logWriteUtc >= TimeSpan.FromMinutes(15)) return false;
            var resultPath = Path.Combine(shareWork, Path.GetFileName(Paths.Result));
            var readinessPath = Path.Combine(shareWork, Path.GetFileName(Paths.Readiness));
            if (File.Exists(resultPath) && File.GetLastWriteTimeUtc(resultPath) > logWriteUtc.AddSeconds(-5)) return false;
            if (File.Exists(readinessPath) && File.GetLastWriteTimeUtc(readinessPath) > logWriteUtc.AddSeconds(-5)) return false;
            return true;
        }

        /// <summary>The device's upgrade hasn't ended: staged, restarting, or installing updates and activating.</summary>
        private static bool Underway(string shareWork) => DeviceState(shareWork) is FinishState state && !state.Terminal;

        private static ResumePlan DeviceResume(string shareWork)
        {
            try
            {
                var plan = Path.Combine(shareWork, Path.GetFileName(Paths.Resume));
                return File.Exists(plan) ? Json.ReadFile<ResumePlan>(plan) : null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.Serialization.SerializationException)
            {
                return null;
            }
        }

        /// <summary>The device goes on with its run by itself after the restart its repairs need (resume.json).</summary>
        private static bool Resuming(string shareWork) => DeviceResume(shareWork)?.Underway(DateTime.UtcNow) == true;

        private static FinishState DeviceState(string shareWork)
        {
            try
            {
                var state = Path.Combine(shareWork, Path.GetFileName(Paths.State));
                return File.Exists(state) ? Json.ReadFile<FinishState>(state) : null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.Serialization.SerializationException)
            {
                return null;
            }
        }

        /// <summary>Echoes the device's output until its run ends. False when the device stopped answering first.</summary>
        /// <param name="ended">Whether the device's run has ended; throws when the device can't be reached.</param>
        /// <param name="before">The steps shown before the device's own; <paramref name="after"/> those after them.</param>
        private static bool Follow(string computer, Func<bool> ended, string output, IList<string> before, IList<string> after, Logger log)
        {
            long offset = 0;
            var pending = new StringBuilder();
            var decoder = Encoding.UTF8.GetDecoder();
            var lastContact = DateTime.UtcNow;
            DateTime? lastEventLocal = null;
            while (true)
            {
                Cancellation.ThrowIfRequested();
                try
                {
                    bool stopped = Cancellation.RunCancellable(ended);
                    offset = Echo(output, offset, pending, decoder, before, after, ref lastEventLocal, log);
                    lastContact = DateTime.UtcNow;
                    if (stopped)
                    {
                        var tail = pending.ToString().TrimEnd('\r');
                        if (tail.Length > 0) Replay(tail, before, after, ref lastEventLocal, log);
                        return true;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is ToolException || ex is IOException || ex is UnauthorizedAccessException)
                {
                    log.Detail($"{computer}: {ex.Message}");
                    if (DateTime.UtcNow - lastContact > GiveUp) return false;
                }
                Cancellation.Wait(Poll);
            }
        }

        private static void AppendUtf8(StringBuilder target, Decoder decoder, byte[] bytes, int count)
        {
            if (count <= 0) return;
            var chars = new char[decoder.GetCharCount(bytes, 0, count, flush: false)];
            int n = decoder.GetChars(bytes, 0, count, chars, 0, flush: false);
            if (n > 0) target.Append(chars, 0, n);
        }

        /// <summary>Logs the whole lines added since <paramref name="offset"/>; a partial last line waits for the rest.</summary>
        private static long Echo(string output, long offset, StringBuilder pending, Decoder decoder, IList<string> before, IList<string> after, ref DateTime? lastEventLocal, Logger log)
        {
            if (!File.Exists(output)) return offset;
            using (var stream = new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (stream.Length < offset)
                {
                    lastEventLocal = null;
                    pending.Clear();
                    decoder.Reset();
                    return 0;
                }
                if (stream.Length == offset) return offset;
                stream.Seek(offset, SeekOrigin.Begin);
                var bytes = new byte[stream.Length - offset];
                int read = stream.Read(bytes, 0, bytes.Length);
                AppendUtf8(pending, decoder, bytes, read);
                offset += read;
            }
            var text = pending.ToString();
            int end = text.LastIndexOf('\n');
            if (end < 0) return offset;
            foreach (var line in text.Substring(0, end).Split('\n'))
                if (line.TrimEnd('\r').Length > 0) Replay(line.TrimEnd('\r'), before, after, ref lastEventLocal, log);
            pending.Remove(0, end + 1);
            return offset;
        }

        private const string CollectStep = "Collect the logs";
        private static readonly string[] After = { CollectStep };

        /// <summary>What the device reported, shown as if it happened here: its steps, bars, messages and checks.</summary>
        private static void Replay(string line, IList<string> before, IList<string> after, ref DateTime? lastEventLocal, Logger log)
        {
            var e = RemoteEvents.Parse(line);
            if (e == null)
            {
                bool legacyMarker = string.Equals(line, RemoteRun.RestartScheduledMarker, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(line, RemoteRun.RestartAlreadyScheduledMarker, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(line, RemoteRun.RestartInProgressMarker, StringComparison.OrdinalIgnoreCase);
                using (lastEventLocal is DateTime at ? log.Dated(at) : null)
                {
                    if (legacyMarker) log.Detail(line);
                    else log.Info(line);
                }
                return;
            }
            if (e.Local is DateTime eventLocal) lastEventLocal = eventLocal;
            using (e.Local is DateTime at ? log.Dated(at) : null)
            {
                switch (e.Kind)
                {
                    case RemoteEvents.Message:
                        if (e.Level == nameof(MessageLevel.Error)) log.Error(e.Text);
                        else if (e.Level == nameof(MessageLevel.Warning)) log.Warn(e.Text);
                        else if (e.Level == nameof(MessageLevel.Success)) log.Success(e.Text);
                        else log.Info(e.Text);
                        break;
                    case RemoteEvents.Plan: log.Plan(before.Concat(e.Steps ?? new List<string>()).Concat(after).ToList()); break;
                    case RemoteEvents.Step: log.Step(e.Text, e.Number ?? 0); break;
                    case RemoteEvents.Part: Ui.Part(e.Text); break;
                    case RemoteEvents.Progress: Ui.Progress(e.Text, e.Number); break;
                    case RemoteEvents.EndProgress: Ui.EndProgress(); break;
                    case RemoteEvents.Checks:
                        // As lines: the window's readiness list is this computer's.
                        foreach (var c in e.Checks ?? new List<ReadinessCheck>())
                            log.Info($"[{c.Severity}] {c.Title}{(string.IsNullOrEmpty(c.Detail) ? "" : " — " + c.Detail)}");
                        break;
                }
            }
        }

        private const int RestartWarningSeconds = 120;
        private const string RestartStep = "Wait for the restart";
        private static readonly TimeSpan FinishPoll = TimeSpan.FromSeconds(10);

        /// <summary>
        /// After the device's upgrade is staged: through its restarts (it's gone for a while) to the end of its updates and
        /// activation, from its own log, until its state.json says it ended. Stopping only stops following.
        /// </summary>
        private static int FollowFinish(string computer, string shareWork, IList<string> places, Logger log, bool replayFromStart, out bool gathered)
        {
            gathered = false;
            FollowingOnly = true;
            var toolLog = Path.Combine(shareWork, "Logs", "WindowsUpgradeTool.log");
            long offset = 0;
            var pending = new StringBuilder();
            var decoder = Encoding.UTF8.GetDecoder();
            log.Plan(new[] { RestartStep });
            log.Step(RestartStep);
            if (replayFromStart)
            {
                var state = DeviceState(shareWork);
                var sinceLocal = state != null && !state.Terminal ? FleetResults.Parse(state.StartedUtc)?.ToLocalTime() : null;
                offset = FindLastRun(toolLog, sinceLocal, out _, out _);
                try { offset = TailToolLog(toolLog, offset, pending, decoder, log, RestartStep); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            }
            else
            {
                try { offset = File.Exists(toolLog) ? new FileInfo(toolLog).Length : 0; }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            }
            log.Info($"Following {computer} through its restarts until its updates and activation are done. Stop only stops following.");
            DateTime? gone = null;
            bool warned = false;
            var noted = DateTime.MinValue;
            while (true)
            {
                Cancellation.ThrowIfRequested();
                try
                {
                    // A share that can't be reached reads as missing files: tell it apart before reading anything.
                    if (!Cancellation.RunCancellable(() => Directory.Exists(shareWork))) throw new IOException($"{shareWork} can't be reached.");
                    offset = TailToolLog(toolLog, offset, pending, decoder, log);
                    if (gone != null || DateTime.UtcNow - noted > TimeSpan.FromMinutes(5))
                    {
                        Pending.Change(p => p.Seen(computer, null, DateTime.UtcNow));
                        noted = DateTime.UtcNow;
                    }
                    if (gone != null)
                    {
                        log.Info($"{computer} is back after {(int)(DateTime.UtcNow - gone.Value).TotalMinutes} minutes.");
                        gone = null;
                        warned = false;
                    }
                    var statePath = Path.Combine(shareWork, Path.GetFileName(Paths.State));
                    var state = File.Exists(statePath) ? Json.ReadFile<FinishState>(statePath) : null;
                    if (state?.Terminal == false && state.Waiting != null)
                    {
                        // Up to three days of hourly tries: nothing to watch. It's collected once it's done.
                        Waiting = state.Waiting;
                        Gather(computer, shareWork, places, log);
                        log.Warn($"{computer} is upgraded to {Targets.Name(Targets.FromStored(state.Target), state.TargetBuild.ToString())}. {state.Waiting}");
                        return ExitCode.Ok;
                    }
                    if (state == null || state.Terminal)
                    {
                        // Again, now that it's done: the first copy was made before the restarts.
                        gathered = Gather(computer, shareWork, places, log);
                        if (!gathered) log.Warn($"Leaving {computer} in progress because its logs couldn't be collected yet.");
                        return Ended(computer, shareWork, log);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.Serialization.SerializationException)
                {
                    if (gone == null)
                    {
                        gone = DateTime.UtcNow;
                        Pending.Change(p => p.Missed(computer));
                        log.Info($"{computer} isn't responding, probably because it's restarting. Waiting for it to come back online.");
                    }
                    bool overdue = DateTime.UtcNow - gone.Value > PendingDevices.RestartWithin;
                    if (overdue && !warned)
                    {
                        warned = true;
                        log.Warn($"{computer} can't be reached for over an hour. Check the device: it may be stuck, turned off, waiting for input, or blocking port 445. The tool keeps waiting.");
                    }
                    Ui.Progress((overdue ? $"Check {computer}: no contact for" : RemoteReach.Waiting(computer, ReachProbe.Look(computer, true, log, signIn: false, cancellable: true)) + ",") +
                                $" {(int)(DateTime.UtcNow - gone.Value).TotalMinutes} min", null);
                }
                Cancellation.Wait(FinishPoll);
            }
        }

        /// <summary>The device's own log lines since <paramref name="offset"/>, shown as its steps, plan and messages, with their times.</summary>
        private static long TailToolLog(string file, long offset, StringBuilder pending, Decoder decoder, Logger log, string prefixStep = RestartStep) =>
            TailToolLog(file, offset, pending, decoder, log, prefixStep, out _, out _, out _);

        private static long TailToolLog(string file, long offset, StringBuilder pending, Decoder decoder, Logger log, string prefixStep, out bool sawEnd, out string lastError, out DateTime? lastErrorTime)
        {
            sawEnd = false;
            lastError = null;
            lastErrorTime = null;
            if (!File.Exists(file)) return offset;
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (stream.Length < offset)
                {
                    offset = 0;
                    pending.Clear();
                    decoder.Reset();
                }
                if (stream.Length == offset) return offset;
                stream.Seek(offset, SeekOrigin.Begin);
                var bytes = new byte[stream.Length - offset];
                int read = stream.Read(bytes, 0, bytes.Length);
                AppendUtf8(pending, decoder, bytes, read);
                offset += read;
            }
            var text = pending.ToString();
            int end = text.LastIndexOf('\n');
            if (end < 0) return offset;
            pending.Remove(0, end + 1);
            foreach (var raw in text.Substring(0, end).Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                bool hitEnd = line.IndexOf(LogLines.RunEndMarker, StringComparison.Ordinal) >= 0;
                if (!LogLines.ToolLine(line, out var time, out var level, out var message))
                {
                    if (hitEnd) sawEnd = true;
                    continue;
                }
                using (time is DateTime at ? log.Dated(at) : null)
                {
                    switch (level)
                    {
                        case "PLAN":
                            var steps = message.Split(new[] { " | " }, StringSplitOptions.RemoveEmptyEntries);
                            log.Plan((prefixStep != null ? new[] { prefixStep }.Concat(steps) : steps).ToList());
                            break;
                        case "STEP": log.Step(message); break;
                        case "WARN": log.Warn(message); break;
                        case "ERROR":
                            // Ignore lines appended after the run ended (e.g., QuietLog()).
                            if (!sawEnd)
                            {
                                lastError = message;
                                lastErrorTime = time;
                            }
                            log.Error(message);
                            break;
                        case "INFO": log.Info(message); break;
                    }
                }
                if (hitEnd) sawEnd = true;
            }
            return offset;
        }

        private static DateTime LastRunHeaderUtc(string file)
        {
            try
            {
                long offset = FindLastRun(file, null, out _, out _);
                using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (offset < 0 || offset >= stream.Length) return DateTime.MinValue;
                    stream.Seek(offset, SeekOrigin.Begin);
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        var line = reader.ReadLine();
                        if (line != null && line.IndexOf(LogLines.RunHeaderMarker, StringComparison.Ordinal) >= 0
                            && LogLines.ToolLine(line, out var time, out _, out _) && time.HasValue)
                            return DateTime.SpecifyKind(time.Value, DateTimeKind.Local).ToUniversalTime();
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
            }
            return DateTime.MinValue;
        }

        private static DateTime? LastEventUtc(string outputPath)
        {
            DateTime? last = null;
            try
            {
                if (!File.Exists(outputPath)) return null;
                using (var stream = new FileStream(outputPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        var e = RemoteEvents.Parse(line);
                        if (e?.Utc != null && DateTimeOffset.TryParse(e.Utc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                            last = parsed.UtcDateTime;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
            }
            return last;
        }

        private static DateTime? FirstEventUtc(string outputPath)
        {
            try
            {
                if (!File.Exists(outputPath)) return null;
                using (var stream = new FileStream(outputPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    var line = reader.ReadLine();
                    var e = RemoteEvents.Parse(line);
                    if (e?.Utc != null && DateTimeOffset.TryParse(e.Utc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                        return parsed.UtcDateTime;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
            }
            return null;
        }

        private static long FindLastRun(string file, DateTime? sinceLocal, out bool finished, out DateTime lastWriteUtc)
        {
            finished = false;
            lastWriteUtc = DateTime.MinValue;
            try
            {
                if (!File.Exists(file)) return 0;
                const int MaxScanBytes = 4 * 1024 * 1024;
                using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    lastWriteUtc = File.GetLastWriteTimeUtc(file);
                    long baseOffset = stream.Length > MaxScanBytes ? stream.Length - MaxScanBytes : 0;
                    stream.Seek(baseOffset, SeekOrigin.Begin);
                    var buffer = new byte[stream.Length - baseOffset];
                    int total = 0;
                    while (total < buffer.Length)
                    {
                        int read = stream.Read(buffer, total, buffer.Length - total);
                        if (read <= 0) break;
                        total += read;
                    }
                    if (total < buffer.Length) Array.Resize(ref buffer, total);
                    long rel = LogLines.LastRunOffset(buffer, out finished, sinceLocal);
                    if (rel >= 0) return baseOffset + rel;
                    return baseOffset > 0 ? stream.Length : 0;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return 0;
            }
        }

        private static ReadinessResult ReadReadiness(string path)
        {
            try
            {
                return File.Exists(path) ? Json.ReadFile<ReadinessResult>(path) : null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.Serialization.SerializationException)
            {
                return null;
            }
        }

        private static bool BlockedByActiveRun(string outputPath)
        {
            try
            {
                if (!File.Exists(outputPath)) return false;
                var text = File.ReadAllText(outputPath);
                return text.IndexOf("is running on this device", StringComparison.OrdinalIgnoreCase) >= 0
                    || text.IndexOf("is already running on this device", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return false;
            }
        }

        private static bool HasRebootStopAfterBoot(string shareWork, DateTime? liveBootUtc)
        {
            var readiness = ReadReadiness(Path.Combine(shareWork, Path.GetFileName(Paths.Readiness)));
            if (readiness == null) return false;
            if (!(FleetResults.Parse(readiness.CheckedUtc) is DateTime checkedAt)) return false;
            if (liveBootUtc is DateTime boot && checkedAt <= boot) return false;
            return HasRebootStop(readiness);
        }

        private static bool HasRebootStop(string shareWork, DateTime runStartedUtc)
        {
            var readinessPath = Path.Combine(shareWork, Path.GetFileName(Paths.Readiness));
            if (!File.Exists(readinessPath)) return false;
            if (File.GetLastWriteTimeUtc(readinessPath) < runStartedUtc.AddSeconds(-5)) return false;
            return HasRebootStop(ReadReadiness(readinessPath));
        }

        private static bool HasRebootStop(ReadinessResult readiness) =>
            readiness?.Checks?.Any(c => string.Equals(c?.Id, "reboot", StringComparison.OrdinalIgnoreCase)
                && string.Equals(c?.Severity, nameof(Severity.Stop), StringComparison.OrdinalIgnoreCase)) == true;

        private static int ReadinessEnded(string computer, string readinessPath, Logger log)
        {
            var readiness = ReadReadiness(readinessPath);
            if (readiness == null)
            {
                log.Warn($"{computer}: couldn't read readiness.json.");
                return ExitCode.Error;
            }
            if (readiness.Ready)
            {
                log.Success($"{computer}: Ready ({readiness.Lane} lane).");
                return ExitCode.Ok;
            }
            var stops = (readiness.Checks ?? new List<ReadinessCheck>())
                .Where(c => string.Equals(c?.Severity, nameof(Severity.Stop), StringComparison.OrdinalIgnoreCase))
                .Select(c => c.Title)
                .Where(t => !string.IsNullOrEmpty(t))
                .ToList();
            log.Error($"{computer}: Blocked{(stops.Count > 0 ? " — " + string.Join("; ", stops) : "")}");
            if (HasRebootStop(readiness))
            {
                NeedsRestart = true;
                RestartForRepairs = true;
                RestartResumes = false;
            }
            return ExitCode.Blocked;
        }

        private static bool FinishedResultSupersedesExit(string shareWork, string exitPath, bool resuming)
        {
            if (resuming) return false;
            var resultPath = Path.Combine(shareWork, Path.GetFileName(Paths.Result));
            return DeviceState(shareWork) is FinishState st && st.Terminal && File.Exists(resultPath)
                && (!File.Exists(exitPath) || File.GetLastWriteTimeUtc(resultPath) >= File.GetLastWriteTimeUtc(exitPath));
        }

        private static bool ResultNewerThanExit(string shareWork, string exitPath)
        {
            var resultPath = Path.Combine(shareWork, Path.GetFileName(Paths.Result));
            return DeviceState(shareWork) is FinishState st && st.Terminal && File.Exists(resultPath)
                && File.Exists(exitPath) && File.GetLastWriteTimeUtc(resultPath) > File.GetLastWriteTimeUtc(exitPath);
        }

        /// <summary>How the device's upgrade ended, from its result.json.</summary>
        private static int Ended(string computer, string shareWork, Logger log)
        {
            UpgradeResult result = null;
            try
            {
                var path = Path.Combine(shareWork, Path.GetFileName(Paths.Result));
                if (File.Exists(path)) result = Json.ReadFile<UpgradeResult>(path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.Serialization.SerializationException)
            {
                log.Detail("Couldn't read the device's result: " + ex.Message);
            }
            var outcome = result?.Outcome ?? "Unknown";
            var words = $"{computer}: {StatusText.Label(outcome)}{(string.IsNullOrEmpty(result?.Detail) ? "" : " — " + result.Detail)}";
            if (outcome == "Failed" || outcome == "RolledBack")
            {
                log.Error(words);
                DeviceExitCode = ExitCode.Failed;
                return ExitCode.Failed;
            }
            if (outcome == "Success") log.Success(words);
            else log.Warn(words);
            DeviceExitCode = ExitCode.Ok;
            return ExitCode.Ok;
        }

        private static string RestartMessage(int minutes, bool repairs, bool finishUpdates = false) =>
            $"{Branding.Current.Sender}: " + (finishUpdates
                ? $"This PC restarts in {minutes} minutes to finish installing Windows updates. Save your work now. {RestartWords.UpgradeTakes}"
                : repairs
                    ? $"This PC restarts in {minutes} minutes to finish repairs before the Windows upgrade. Save your work now. {RestartWords.RepairsTake}"
                    : $"This PC restarts in {minutes} minutes to continue the Windows upgrade. Save your work now. {RestartWords.UpgradeTakes}") + Branding.Current.ContactLine();

        private static void LogRestartResult(string computer, int minutes, RestartRequestResult req, Logger log)
        {
            switch (req)
            {
                case RestartRequestResult.AlreadyScheduled:
                    log.Warn($"{computer} already had a restart scheduled (Windows error 1190). If it doesn't restart, a signed-in user or app may be holding it up.");
                    break;
                case RestartRequestResult.InProgress:
                    log.Success($"{computer} is already restarting (Windows error 1115).");
                    break;
                default:
                    log.Success($"{computer} restarts in {minutes} minutes. Signed-in users were notified.");
                    break;
            }
        }

        /// <summary>Tries a direct remote restart first; falls back to running shutdown.exe as SYSTEM via the remote service.</summary>
        private static RestartRequestResult TriggerRestart(string computer, string deviceWork, string shareRemote, int seconds, string message, Logger log)
        {
            if (RemoteRun.IsThisComputer(computer, Environment.MachineName))
                throw new ToolException($"{computer} is this computer.");
            try
            {
                return RemoteHost.Restart(computer, seconds, message);
            }
            catch (ToolException ex)
            {
                log.Detail($"Direct remote restart didn't succeed ({ex.Message}); restarting through the remote service as SYSTEM.");
            }
            var shareWork = Path.GetDirectoryName(shareRemote);
            var exeName = "WindowsUpgradeTool.exe";
            var exe = Path.Combine(shareRemote, exeName);
            string tempExe = null;
            try
            {
                Fs.EnsureSecureDir(shareWork);
                Fs.EnsureSecureDir(shareRemote);
                try
                {
                    File.Copy(Paths.RunningExe, exe, true);
                }
                catch (IOException ex) when ((ex.HResult & 0xFFFF) == 32)
                {
                    exeName = "WindowsUpgradeTool-restart.exe";
                    var altExe = Path.Combine(shareRemote, exeName);
                    log.Detail($"The tool copy on {computer} is in use; using {exeName} for the restart request.");
                    File.Copy(Paths.RunningExe, altExe, true);
                    tempExe = altExe;
                }
                BrandingFile.CopyTo(shareRemote);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                if (tempExe != null)
                {
                    try { Fs.DeleteFileIfExists(tempExe); }
                    catch (Exception cleanEx) when (cleanEx is IOException || cleanEx is UnauthorizedAccessException) { }
                }
                throw new ToolException($"Couldn't prepare the remote restart on {computer}: {ex.Message}", ex);
            }
            var restartLog = Path.Combine(shareRemote, RemoteRun.RestartOutputFile);
            try { Fs.DeleteFileIfExists(restartLog); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            var binary = RemoteRun.Quote(Path.Combine(deviceWork, RemoteRun.Folder, exeName)) + " " + RemoteRun.ServiceVerb;
            var args = RemoteRun.RestartArgs(seconds, message);
            try
            {
                var until = DateTime.UtcNow.AddMinutes(1);
                while (true)
                {
                    try
                    {
                        using (var service = RemoteHost.Start(computer, binary, args))
                        {
                            var waitUntil = DateTime.UtcNow.AddMinutes(1);
                            try
                            {
                                while (!service.Stopped() && DateTime.UtcNow < waitUntil) Thread.Sleep(Poll);
                            }
                            finally
                            {
                                service.TryRemove(log);
                            }
                        }
                        break;
                    }
                    catch (ToolException ex) when ((ex.InnerException as System.ComponentModel.Win32Exception)?.NativeErrorCode == ServiceMarkedForDelete && DateTime.UtcNow < until)
                    {
                        Thread.Sleep(Poll);
                    }
                }
                string text = "";
                try
                {
                    if (File.Exists(restartLog))
                    {
                        using (var stream = new FileStream(restartLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        using (var reader = new StreamReader(stream, Encoding.UTF8))
                            text = reader.ReadToEnd();
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    throw new ToolException($"Couldn't verify the remote restart on {computer}: {ex.Message}", ex);
                }
                if (text.IndexOf("Remote restart failed:", StringComparison.OrdinalIgnoreCase) >= 0)
                    throw new ToolException(text.Trim());
                foreach (var raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var trimmed = raw.Trim();
                    if (trimmed.StartsWith("BootUtc=", StringComparison.OrdinalIgnoreCase))
                        log.Detail($"{computer}: {trimmed}");
                }
                if (text.IndexOf(RemoteRun.RestartAlreadyScheduledMarker, StringComparison.OrdinalIgnoreCase) >= 0)
                    return RestartRequestResult.AlreadyScheduled;
                if (text.IndexOf(RemoteRun.RestartInProgressMarker, StringComparison.OrdinalIgnoreCase) >= 0)
                    return RestartRequestResult.InProgress;
                if (text.IndexOf(RemoteRun.RestartScheduledMarker, StringComparison.OrdinalIgnoreCase) >= 0)
                    return RestartRequestResult.Scheduled;
                throw new ToolException($"The remote restart service on {computer} didn't confirm the restart{(string.IsNullOrWhiteSpace(text) ? "." : ": " + text.Trim())}");
            }
            finally
            {
                if (tempExe != null)
                {
                    try { Fs.DeleteFileIfExists(tempExe); }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
                }
            }
        }

        /// <summary>
        /// The upgrade is staged there and waits for a restart, which the device's policy holds while someone is signed in:
        /// the operator can restart it now, with a warning on the device first.
        /// </summary>
        /// <param name="repairs">The repairs before Setup asked for it: nothing is staged.</param>
        /// <param name="resuming">The device goes on with the run by itself after the restart; otherwise it's started again from here.</param>
        /// <param name="finishUpdates">An update or enablement step finished and needs a restart to complete.</param>
        private static bool OfferRestart(string computer, string deviceWork, string shareRemote, Logger log, bool repairs = false, bool resuming = false, bool finishUpdates = false)
        {
            int minutes = RestartWarningSeconds / 60;
            var later = resuming ? "Otherwise the device restarts automatically when no user is signed in (checked hourly), then goes on."
                : repairs ? "Otherwise restart it yourself, then start the upgrade again."
                : "Otherwise the device restarts automatically when no user is signed in (checked hourly).";
            var lead = finishUpdates ? "Waiting for restart to finish updates."
                : repairs ? "Its repairs need a restart before the upgrade."
                : "Setup is ready there.";
            if (!Ui.Confirm($"Restart {computer} now?",
                    lead +
                    $" Signed-in users get {minutes} minutes to save their work before the restart" +
                    (resuming ? "; the device goes on by itself after it. " : repairs ? "; start the upgrade again after it. " : finishUpdates ? " and the updates finish afterwards. " : " and the upgrade continues. ") + later))
            {
                NeedsRestart = true;
                RestartForRepairs = repairs;
                RestartResumes = resuming;
                log.Info(later);
                return false;
            }
            try
            {
                var req = TriggerRestart(computer, deviceWork, shareRemote, RestartWarningSeconds, RestartMessage(minutes, repairs, finishUpdates), log);
                NeedsRestart = false;
                RestartSent = true;
                RestartForRepairs = repairs;
                RestartResumes = resuming;
                LogRestartResult(computer, minutes, req, log);
                return true;
            }
            catch (ToolException ex)
            {
                NeedsRestart = true;
                RestartForRepairs = repairs;
                RestartResumes = resuming;
                log.Warn($"Couldn't restart {computer}: {ex.Message} {later}");
                return false;
            }
        }

        private static int ExitOf(string shareRemote, Logger log)
        {
            var file = Path.Combine(shareRemote, RemoteRun.ExitFile);
            if (File.Exists(file) && int.TryParse(File.ReadAllText(file).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var code))
            {
                log.Info($"The device's run ended with {code}.");
                DeviceExitCode = code;
                return code;
            }
            log.Warn($"The tool on the device ended without saying how; see {RemoteRun.OutputFile} in the collected logs.");
            return ExitCode.Error;
        }

        private static int Lost(Command command, Logger log)
        {
            if (command == Command.Upgrade)
            {
                log.Warn("The device stopped responding, probably because it's restarting. The upgrade continues on the device. " +
                         "Results and logs are collected when it has finished, or use Follow to see its progress.");
                return ExitCode.RestartRequired;
            }
            if (command == Command.Esu)
            {
                log.Warn("The device stopped responding, probably because it's restarting. The update continues on the device. " +
                         "Results and logs are collected when it has finished, or use Follow to see its progress.");
                return ExitCode.RestartRequired;
            }
            log.Error("The device stopped responding before the run finished. Its logs stay in its ProgramData\\WindowsUpgradeTool.");
            return ExitCode.Error;
        }

        /// <summary>On, but with file sharing closed for this long: it isn't just starting.</summary>
        private static readonly TimeSpan StartsWithin = TimeSpan.FromMinutes(15);

        /// <summary>
        /// The device's Windows folder once it answers: Follow may be started while the device restarts for its
        /// upgrade (gone for up to an hour). Null with the exit code when waiting can't help: an unknown name, access denied,
        /// or a device that's on and stays closed.
        /// </summary>
        /// <param name="upgrading">Its upgrade is known to be going on: while Setup works it may be online without file sharing for long.</param>
        private static string WaitForDevice(string computer, string account, bool upgrading, Logger log, out int notReached)
        {
            notReached = ExitCode.Ok;
            DateTime? gone = null, closedSince = null;
            while (true)
            {
                Cancellation.ThrowIfRequested();
                int error = Cancellation.RunCancellable(() => RemoteHost.AdminShareError(computer));
                if (error == 0)
                {
                    if (gone != null) log.Info($"{computer} is back after {(int)(DateTime.UtcNow - gone.Value).TotalMinutes} minutes.");
                    return Cancellation.RunCancellable(() => RemoteHost.WindowsFolder(computer));
                }
                var facts = ReachProbe.Look(computer, false, log, signIn: false, cancellable: true);
                var reach = RemoteReach.Of(facts);
                if (reach == Reach.Ready) reach = RemoteReach.OfError(error);
                closedSince = reach == Reach.PortClosed ? closedSince ?? DateTime.UtcNow : (DateTime?)null;
                bool waiting = Gone(error) && reach != Reach.NameNotFound || reach == Reach.Restarting;
                if (!waiting || !upgrading && closedSince != null && DateTime.UtcNow - closedSince.Value > StartsWithin)
                {
                    notReached = Unreached(computer, reach, error, account, log);
                    return null;
                }
                if (gone == null)
                {
                    gone = DateTime.UtcNow;
                    log.Info($"{computer} isn't responding and may be restarting. Waiting for it to come back online.");
                }
                Ui.Progress($"{RemoteReach.Waiting(computer, facts)} ({(int)(DateTime.UtcNow - gone.Value).TotalMinutes} min)", null);
                Cancellation.Wait(FinishPoll);
            }
        }

        /// <summary>Network errors of a device that's off or restarting, not of one that refuses.</summary>
        private static bool Gone(int error) => error == 53 || error == 64 || error == 67 || error == 121 || error == 1231 || error == 1722;

        private static List<FileInfo> SafeFilesUnder(string root, Logger log)
        {
            var files = new List<FileInfo>();
            if (!Directory.Exists(root)) return files;
            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var dir = stack.Pop();
                try
                {
                    foreach (var file in new DirectoryInfo(dir).GetFiles())
                        files.Add(file);
                    foreach (var sub in Directory.GetDirectories(dir))
                        stack.Push(sub);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    log?.Detail($"Skipped unreadable folder {dir}: {ex.Message}");
                }
            }
            return files;
        }

        /// <summary>
        /// The device's logs, results and console output, flat in this computer's Remote\&lt;name&gt; folder, with a bar: Setup's
        /// logs make it hundreds of MB. A stop leaves the rest on the device. Unreadable/locked files are skipped so results
        /// and remaining logs are still collected.
        /// </summary>
        private static void Collect(string shareWork, string local, Logger log, bool quiet)
        {
            Directory.CreateDirectory(local);
            var copies = new List<KeyValuePair<FileInfo, string>>();
            var logs = Path.Combine(shareWork, "Logs");
            foreach (var file in SafeFilesUnder(logs, log))
                copies.Add(new KeyValuePair<FileInfo, string>(file, Path.Combine(local, LogNames.Flat(file.FullName.Substring(logs.Length + 1)))));
            // Without a result share in the ISO's manifest, the device's tool writes Results beside itself.
            var results = Path.Combine(shareWork, RemoteRun.Folder, "Results");
            foreach (var file in SafeFilesUnder(results, log))
                copies.Add(new KeyValuePair<FileInfo, string>(file, Path.Combine(local, file.Name)));
            foreach (var name in new[]
                     {
                         "readiness.json", "result.json", "state.json",
                         Path.Combine(RemoteRun.Folder, RemoteRun.OutputFile),
                         Path.Combine(RemoteRun.Folder, RemoteRun.RestartOutputFile),
                     })
            {
                var file = new FileInfo(Path.Combine(shareWork, name));
                if (file.Exists) copies.Add(new KeyValuePair<FileInfo, string>(file, Path.Combine(local, file.Name)));
            }
            long total = Math.Max(1, copies.Sum(c => c.Key.Length)), done = 0;
            int copied = 0, skippedUnchanged = 0, skippedErrors = 0;
            log.Info($"Copying {copies.Count} log file{(copies.Count == 1 ? "" : "s")} ({total / 1048576.0:0.#} MB) from the device…");
            foreach (var copy in copies)
            {
                if (!quiet) Cancellation.ThrowIfRequested();
                try
                {
                    var existing = new FileInfo(copy.Value);
                    if (existing.Exists && existing.Length == copy.Key.Length && existing.LastWriteTimeUtc == copy.Key.LastWriteTimeUtc)
                    {
                        skippedUnchanged++;
                    }
                    else
                    {
                        File.Copy(copy.Key.FullName, copy.Value, true);
                        copied++;
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    skippedErrors++;
                    log.Warn($"Couldn't copy {copy.Key.Name}: {ex.Message}");
                }
                done += copy.Key.Length;
                if (!quiet) Ui.Progress("Copying the device's logs", (int)(done * 100 / total));
            }
            if (!quiet) Ui.EndProgress();
            if (skippedErrors > 0)
                log.Warn($"Logs copied to {local} ({copied} updated, {skippedUnchanged} unchanged, {skippedErrors} skipped).");
            else
                log.Success($"Logs copied to {local}" + (skippedUnchanged > 0 ? $" ({copied} updated, {skippedUnchanged} unchanged)." : "."));
        }
    }
}
