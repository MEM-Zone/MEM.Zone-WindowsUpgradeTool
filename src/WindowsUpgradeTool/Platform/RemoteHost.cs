using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using Microsoft.Win32.SafeHandles;
using System.Text;
using System.Threading;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>The device's side of a remote run: the one-shot service the launcher starts, which runs the tool as SYSTEM.</summary>
    internal sealed class RemoteService : ServiceBase
    {
        private RemoteService()
        {
            ServiceName = RemoteRun.ServiceName;
            AutoLog = false;
        }

        public static int Run()
        {
            ServiceBase.Run(new RemoteService());
            return Core.ExitCode.Ok;
        }

        /// <summary>Returns at once, as the SCM expects; the tool's run is a child process whose output the launcher reads.</summary>
        protected override void OnStart(string[] args)
        {
            var deviceArgs = RemoteRun.StartArgs(args, out var from);
            new Thread(() => RunTool(deviceArgs, from)).Start();
        }

        /// <summary>How long the tool's output may keep arriving after it exits; a process it started may hold the pipe open.</summary>
        private static readonly TimeSpan Drain = TimeSpan.FromSeconds(30);

        /// <summary>
        /// The run's last word is always exit.txt, then the stop: without it the launcher can't tell how the run ended.
        /// What goes wrong here is written to run.log as text.
        /// </summary>
        private void RunTool(string[] args, string from)
        {
            var dir = Path.GetDirectoryName(Paths.RunningExe);
            bool isRestart = RemoteRun.IsRestartCall(args);
            var output = Path.Combine(dir, isRestart ? RemoteRun.RestartOutputFile : RemoteRun.OutputFile);
            if (!isRestart)
            {
                try
                {
                    File.WriteAllText(Path.Combine(dir, RemoteRun.FromFile), from ?? "");
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // Only the device's own window's heading lacks it.
                }
            }
            // Follow-up calls (finish, resume) append to run.log and keep exit.txt; remote-restart writes restart.log without touching run.log, exit.txt, or from.txt.
            bool preserve = RemoteRun.PreservesRunOutput(args);
            var fileMode = preserve && !isRestart ? FileMode.Append : FileMode.Create;
            int code = Core.ExitCode.Error;
            try
            {
                using (var writer = new StreamWriter(new FileStream(output, fileMode, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete),
                           new UTF8Encoding(false)) { AutoFlush = true })
                using (var tool = new Process())
                using (var outDone = new ManualResetEvent(false))
                using (var errDone = new ManualResetEvent(false))
                {
                    try
                    {
                        tool.StartInfo = new ProcessStartInfo(Paths.RunningExe, RemoteRun.Join(args))
                        {
                            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = dir,
                            // The tool writes its events as UTF-8 (EventSink); read in another code page, "»" came out as "¯".
                            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                        };
                        tool.StartInfo.EnvironmentVariables[RemoteEvents.Variable] = "1";
                        var gate = new object();
                        DataReceivedEventHandler Writer(ManualResetEvent done) => (s, e) =>
                        {
                            // A full disk, or a line arriving after the drain gave up, mustn't take the service down.
                            try
                            {
                                if (e.Data == null) done.Set();
                                else lock (gate) writer.WriteLine(e.Data);
                            }
                            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException) { }
                        };
                        tool.OutputDataReceived += Writer(outDone);
                        tool.ErrorDataReceived += Writer(errDone);
                        tool.Start();
                        tool.BeginOutputReadLine();
                        tool.BeginErrorReadLine();
                        // Not WaitForExit(): it also waits for the pipes, which Setup's processes inherit and may hold for long.
                        tool.WaitForExit(int.MaxValue);
                        WaitHandle.WaitAll(new WaitHandle[] { outDone, errDone }, Drain);
                        code = tool.ExitCode;
                    }
                    catch (Exception ex) when (ex is Win32Exception || ex is IOException || ex is InvalidOperationException || ex is UnauthorizedAccessException)
                    {
                        writer.WriteLine("The tool couldn't run: " + ex);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // run.log itself couldn't be written; exit.txt still says how it ended.
            }
            if (!preserve) try
            {
                File.WriteAllText(Path.Combine(dir, RemoteRun.ExitFile), code.ToString(CultureInfo.InvariantCulture));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // The launcher reports a run that ended without an exit code.
            }
            Stop();
        }
    }

    /// <summary>
    /// The device's side of a remote run: what the run reports goes out as RemoteEvents lines, which the launcher's window
    /// shows with the same steps, circles and bars as a run of its own. Nobody is at the device to answer anything.
    /// </summary>
    internal sealed class EventSink : IUiSink
    {
        private readonly object _gate = new object();
        private readonly TextWriter _out = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        private string _label;
        private int? _percent;

        public bool Interactive => false;
        public void Message(MessageLevel level, string text) => Send(new RemoteEvent { Kind = RemoteEvents.Message, Level = level.ToString(), Text = text });
        public void Step(string name, int parts) => Send(new RemoteEvent { Kind = RemoteEvents.Step, Text = name, Number = parts == 0 ? (int?)null : parts });
        public void Part(string what) => Send(new RemoteEvent { Kind = RemoteEvents.Part, Text = what });
        public void Activity(DateTime? lastActiveUtc) { }

        /// <summary>Only changes: hashing an ISO reports thousands of times.</summary>
        public void Progress(string label, int? percent)
        {
            lock (_gate)
            {
                if (label == _label && percent == _percent) return;
                _label = label;
                _percent = percent;
            }
            Send(new RemoteEvent { Kind = RemoteEvents.Progress, Text = label, Number = percent });
        }

        public void EndProgress()
        {
            lock (_gate) _label = null;
            Send(new RemoteEvent { Kind = RemoteEvents.EndProgress });
        }

        public bool Confirm(string question, string details) => false;
        public string ReadSecret(string prompt) => throw new ToolException("A remote upgrade runs unattended, so this value must be provided when you start it.");
        public void Plan(IList<string> steps) => Send(new RemoteEvent { Kind = RemoteEvents.Plan, Steps = steps.ToList() });

        public void Checks(IList<CheckResult> checks) => Send(new RemoteEvent
        {
            Kind = RemoteEvents.Checks,
            Checks = checks.Select(c => new ReadinessCheck { Id = c.Id, Severity = c.Severity.ToString(), Title = c.Title, Detail = c.Detail }).ToList(),
        });

        private void Send(RemoteEvent e)
        {
            e.Utc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            var line = RemoteEvents.Line(e);
            lock (_gate) _out.WriteLine(line);
        }
    }

    /// <summary>The launcher's side: the device's admin share and Service Control Manager, as PsExec uses them.</summary>
    internal static class RemoteHost
    {
        /// <summary>
        /// Runs <paramref name="work"/> with connections to other computers made as <paramref name="account"/>, as runas
        /// /netonly does: locally this process stays who it is. The password is checked by the device, at the first connection.
        /// </summary>
        public static T As<T>(string account, string password, Func<T> work)
        {
            if (string.IsNullOrEmpty(account)) return work();
            RemoteRun.SplitAccount(account, out var user, out var domain);
            if (!LogonUser(user, domain, password, Logon32LogonNewCredentials, Logon32ProviderWinnt50, out var token))
                throw new ToolException($"Can't use the account {account}: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
            using (token) return WindowsIdentity.RunImpersonated(token, work);
        }

        /// <summary>
        /// Runs <paramref name="work"/> as this process's own account instead of the account <see cref="As{T}"/> connects with,
        /// so network writes to a results share use the operator's credentials rather than the target account's.
        /// </summary>
        public static void AsSelf(Action work)
        {
            using (WindowsIdentity.Impersonate(IntPtr.Zero)) work();
        }

        /// <summary>
        /// Runs on the target device as SYSTEM (invoked by the remote service with remote-restart &lt;seconds&gt; &lt;message&gt;).
        /// </summary>
        public static int RestartLocal(string[] args)
        {
            int seconds = 120;
            if (args.Length >= 2 && int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                seconds = Math.Max(0, Math.Min(3600, parsed));
            var message = args.Length >= 3 && !string.IsNullOrEmpty(args[2]) ? args[2] : "restart the device";
            Logger log = null;
            try
            {
                Fs.EnsureSecureDir(Paths.WorkDir);
                log = new Logger(Path.Combine(Paths.Logs, "WindowsUpgradeTool.log"), echo: false);
            }
            catch (Exception ex) when (ex is ToolException || ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                // Still request the restart even if the log file can't be opened.
            }
            try
            {
                log?.Info($"Restart requested remotely ({seconds} seconds): {message}");
                RestartRequestResult result;
                if (log != null) result = Tasks.RestartWithMessage(log, seconds, message);
                else
                {
                    var comment = Tasks.ShutdownComment(message);
                    using (var p = Process.Start(new ProcessStartInfo(Paths.Shutdown, $"/r /f /t {seconds} /c \"{comment}\"") { UseShellExecute = false, CreateNoWindow = true }))
                    {
                        p.WaitForExit();
                        if (p.ExitCode == 0) result = RestartRequestResult.Scheduled;
                        else if (p.ExitCode == 1115) result = RestartRequestResult.InProgress;
                        else if (p.ExitCode == 1190) result = RestartRequestResult.AlreadyScheduled;
                        else throw new ToolException($"Restart request failed (0x{unchecked((uint)p.ExitCode):X8}).");
                    }
                }
                var marker = result == RestartRequestResult.AlreadyScheduled ? RemoteRun.RestartAlreadyScheduledMarker
                    : result == RestartRequestResult.InProgress ? RemoteRun.RestartInProgressMarker
                    : RemoteRun.RestartScheduledMarker;
                Console.WriteLine(marker);
                Console.WriteLine($"BootUtc={FinishPlanner.FormatUtc(Native.LastBootUtc())}");
                return Core.ExitCode.Ok;
            }
            catch (Exception ex) when (ex is ToolException || ex is Win32Exception || ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
            {
                log?.Error($"Remote restart failed: {ex.Message}");
                Console.Error.WriteLine($"Remote restart failed: {ex.Message}");
                return Core.ExitCode.Error;
            }
        }

        /// <summary>
        /// Restarts the device after <paramref name="seconds"/>, showing <paramref name="message"/> to whoever is signed in
        /// there (InitiateSystemShutdownEx, as shutdown /m does). A restart already on its way counts as done.
        /// </summary>
        public static RestartRequestResult Restart(string computer, int seconds, string message)
        {
            // Planned, operating system, upgrade.
            const uint reason = 0x80000000 | 0x00020000 | 0x00000003;
            if (InitiateSystemShutdownEx(computer, message, (uint)seconds, true, true, reason))
                return RestartRequestResult.Scheduled;
            int error = Marshal.GetLastWin32Error();
            // 1115: a shutdown is in progress; 1190: one is already scheduled.
            if (error == 1115) return RestartRequestResult.InProgress;
            if (error == 1190) return RestartRequestResult.AlreadyScheduled;
            throw Unreachable(computer, error);
        }

        /// <summary>
        /// Queries the remote device's live boot time over SMB port 445 via NetStatisticsGet without requiring WMI/DCOM/RemoteRegistry.
        /// Tries LanmanServer (STAT_SERVER_0.sts0_start, Unix seconds) first, then falls back to LanmanWorkstation (STAT_WORKSTATION_0.StatisticsStartTime, FILETIME).
        /// </summary>
        public static DateTime? TryLastBootUtc(string computer)
        {
            if (string.IsNullOrWhiteSpace(computer)) return null;
            var server = @"\\" + computer.Trim().TrimStart('\\');
            try
            {
                if (NetStatisticsGet(server, "LanmanServer", 0, 0, out var buf) == 0 && buf != IntPtr.Zero)
                {
                    try
                    {
                        uint sts0Start = unchecked((uint)Marshal.ReadInt32(buf));
                        var dt = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(sts0Start);
                        if (dt.Year >= 2000 && dt <= DateTime.UtcNow.AddDays(1)) return dt;
                    }
                    finally
                    {
                        NetApiBufferFree(buf);
                    }
                }
                if (NetStatisticsGet(server, "LanmanWorkstation", 0, 0, out var wbuf) == 0 && wbuf != IntPtr.Zero)
                {
                    try
                    {
                        long fileTime = Marshal.ReadInt64(wbuf);
                        if (fileTime > 0)
                        {
                            var dt = DateTime.FromFileTimeUtc(fileTime);
                            if (dt.Year >= 2000 && dt <= DateTime.UtcNow.AddDays(1)) return dt;
                        }
                    }
                    finally
                    {
                        NetApiBufferFree(wbuf);
                    }
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException || ex is ArgumentOutOfRangeException)
            {
                return null;
            }
            return null;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool InitiateSystemShutdownEx(string machineName, string message, uint timeout, bool forceAppsClosed,
            bool rebootAfterShutdown, uint reason);

        /// <summary>A remote run is going on this device: its service is running.</summary>
        public static bool LocalRunActive()
        {
            try
            {
                using (var service = new ServiceController(RemoteRun.ServiceName))
                    return service.Status == ServiceControllerStatus.Running || service.Status == ServiceControllerStatus.StartPending;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        /// <summary>Free bytes on the volume of a path on another computer (its admin share).</summary>
        public static long FreeBytes(string computer, string uncPath)
        {
            // A UNC path must end in a backslash here.
            if (!GetDiskFreeSpaceEx(uncPath.TrimEnd('\\') + "\\", out var free, out _, out _)) throw Unreachable(computer, Marshal.GetLastWin32Error());
            return (long)free;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetDiskFreeSpaceEx(string directory, out ulong freeBytesAvailable, out ulong totalBytes, out ulong totalFreeBytes);

        private const int Logon32LogonNewCredentials = 9, Logon32ProviderWinnt50 = 3;

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool LogonUser(string user, string domain, string password, int logonType, int provider, out SafeAccessTokenHandle token);

        /// <summary>The device's Windows folder (its ADMIN$ share's path), e.g. C:\Windows.</summary>
        public static string WindowsFolder(string computer)
        {
            int status = NetShareGetInfo(computer, "ADMIN$", 2, out var buffer);
            try
            {
                if (status != 0) throw Unreachable(computer, status);
                var path = Marshal.PtrToStructure<ShareInfo2>(buffer).Path;
                if (string.IsNullOrEmpty(path) || path.Length < 3 || path[1] != ':')
                    throw new ToolException($"{computer}'s ADMIN$ share points at '{path}', not a Windows folder.");
                return path;
            }
            finally
            {
                if (buffer != IntPtr.Zero) NetApiBufferFree(buffer);
            }
        }

        /// <summary>
        /// Registers the service (or points the stopped one from an earlier run at this copy) and starts it. The connection
        /// stays open for the run: with only port 445 open, each new one waits 21 seconds for RPC over TCP to time out.
        /// </summary>
        public static RemoteServiceControl Start(string computer, string binaryPath, IList<string> args)
        {
            var control = new RemoteServiceControl(computer);
            try
            {
                control.Start(binaryPath, args);
                return control;
            }
            catch
            {
                // A service created but not started goes again; nothing of the run stays registered.
                control.TryRemove(null);
                control.Dispose();
                throw;
            }
        }

        internal static IntPtr OpenManager(string computer, uint access)
        {
            var scm = OpenSCManager(computer, null, access);
            if (scm == IntPtr.Zero) throw Unreachable(computer, Marshal.GetLastWin32Error());
            return scm;
        }

        internal static uint State(string computer, IntPtr service)
        {
            if (!QueryServiceStatus(service, out var status)) throw Unreachable(computer, Marshal.GetLastWin32Error());
            return status.CurrentState;
        }

        /// <summary>The usual reasons in words; the code stays for the rest.</summary>
        internal static ToolException Unreachable(string computer, int error)
        {
            var win32 = new Win32Exception(error);
            if (error == 1072) return new ToolException($"The last remote run on {computer} is still ending. Try again in a minute.", win32);
            var reach = RemoteReach.OfError(error);
            return new ToolException(reach == Reach.Other ? $"{computer}: {win32.Message} ({error})." : RemoteReach.Words(computer, reach, error), win32);
        }

        /// <summary>Win32 error of reading the device's ADMIN$ share; 0 when this account may.</summary>
        internal static int AdminShareError(string computer)
        {
            int status = NetShareGetInfo(computer, "ADMIN$", 2, out var buffer);
            if (buffer != IntPtr.Zero) NetApiBufferFree(buffer);
            if (status != AccessDenied) return status;
            // It says "access denied" for a wrong password too; opening the share gives the sign-in's own error.
            if (GetFileAttributes($@"\\{computer}\ADMIN$") != InvalidFileAttributes) return status;
            int signIn = Marshal.GetLastWin32Error();
            return RemoteReach.OfError(signIn) == Reach.AccessDenied ? signIn : status;
        }

        private const int AccessDenied = 5;
        private const uint InvalidFileAttributes = 0xFFFFFFFF;

        [DllImport("kernel32.dll", EntryPoint = "GetFileAttributesW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFileAttributes(string path);

        /// <summary>Win32 error of opening the device's service manager as the run will; 0 when it opens.</summary>
        internal static int ServiceManagerError(string computer)
        {
            var scm = OpenSCManager(computer, null, ScManagerConnect | ScManagerCreateService);
            if (scm == IntPtr.Zero) return Marshal.GetLastWin32Error();
            CloseServiceHandle(scm);
            return 0;
        }

        internal const uint ScManagerConnect = 0x0001, ScManagerCreateService = 0x0002;
        internal const uint ServiceQueryStatus = 0x0004;
        internal const uint ServiceAllAccess = 0xF01FF;
        internal const uint ServiceWin32OwnProcess = 0x10, ServiceDemandStart = 3, ServiceErrorNormal = 1, ServiceNoChange = 0xFFFFFFFF;
        internal const uint ServiceStopped = 1;
        internal const int ErrorServiceDoesNotExist = 1060;

        [StructLayout(LayoutKind.Sequential)]
        internal struct ServiceStatus
        {
            public uint ServiceType;
            public uint CurrentState;
            public uint ControlsAccepted;
            public uint Win32ExitCode;
            public uint ServiceSpecificExitCode;
            public uint CheckPoint;
            public uint WaitHint;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ShareInfo2
        {
            public string NetName;
            public uint Type;
            public string Remark;
            public uint Permissions;
            public uint MaxUses;
            public uint CurrentUses;
            public string Path;
            public string Password;
        }

        [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int NetShareGetInfo(string serverName, string netName, int level, out IntPtr buffer);

        [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int NetStatisticsGet(string serverName, string service, int level, int options, out IntPtr buffer);

        [DllImport("netapi32.dll")]
        private static extern int NetApiBufferFree(IntPtr buffer);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern IntPtr OpenSCManager(string machineName, string databaseName, uint access);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern IntPtr OpenService(IntPtr manager, string serviceName, uint access);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern IntPtr CreateService(IntPtr manager, string serviceName, string displayName, uint access, uint serviceType,
            uint startType, uint errorControl, string binaryPathName, string loadOrderGroup, IntPtr tagId, string dependencies,
            string serviceStartName, string password);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern bool ChangeServiceConfig(IntPtr service, uint serviceType, uint startType, uint errorControl, string binaryPathName,
            string loadOrderGroup, IntPtr tagId, string dependencies, string serviceStartName, string password, string displayName);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern bool StartService(IntPtr service, int argCount, string[] args);

        [DllImport("advapi32.dll", SetLastError = true)]
        internal static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);

        [DllImport("advapi32.dll", SetLastError = true)]
        internal static extern bool DeleteService(IntPtr service);

        [DllImport("advapi32.dll", SetLastError = true)]
        internal static extern bool CloseServiceHandle(IntPtr handle);
    }

    /// <summary>The run's service on the device, through one SCM connection kept for the whole run.</summary>
    internal sealed class RemoteServiceControl : IDisposable
    {
        private readonly string _computer;
        private IntPtr _scm, _service;

        private RemoteServiceControl(string computer, uint managerAccess)
        {
            _computer = computer;
            _scm = RemoteHost.OpenManager(computer, managerAccess);
        }

        public RemoteServiceControl(string computer) : this(computer, RemoteHost.ScManagerConnect | RemoteHost.ScManagerCreateService) { }

        /// <summary>The service of a run already going (or ended), with full access (e.g. to remove it); none registered counts as stopped.</summary>
        public static RemoteServiceControl Attach(string computer)
        {
            var control = new RemoteServiceControl(computer);
            control._service = RemoteHost.OpenService(control._scm, RemoteRun.ServiceName, RemoteHost.ServiceAllAccess);
            if (control._service == IntPtr.Zero && Marshal.GetLastWin32Error() is int error && error != RemoteHost.ErrorServiceDoesNotExist)
            {
                control.Dispose();
                throw RemoteHost.Unreachable(computer, error);
            }
            return control;
        }

        /// <summary>Least-privilege SCM connection solely for checking whether the remote run service is active.</summary>
        public static RemoteServiceControl AttachReadOnly(string computer)
        {
            var control = new RemoteServiceControl(computer, RemoteHost.ScManagerConnect);
            control._service = RemoteHost.OpenService(control._scm, RemoteRun.ServiceName, RemoteHost.ServiceQueryStatus);
            if (control._service == IntPtr.Zero && Marshal.GetLastWin32Error() is int error && error != RemoteHost.ErrorServiceDoesNotExist)
            {
                control.Dispose();
                throw RemoteHost.Unreachable(computer, error);
            }
            return control;
        }

        public void Start(string binaryPath, IList<string> args)
        {
            _service = RemoteHost.OpenService(_scm, RemoteRun.ServiceName, RemoteHost.ServiceAllAccess);
            if (_service == IntPtr.Zero)
            {
                int error = Marshal.GetLastWin32Error();
                if (error != RemoteHost.ErrorServiceDoesNotExist) throw RemoteHost.Unreachable(_computer, error);
                _service = RemoteHost.CreateService(_scm, RemoteRun.ServiceName, "Windows Upgrade Tool (remote run)", RemoteHost.ServiceAllAccess,
                    RemoteHost.ServiceWin32OwnProcess, RemoteHost.ServiceDemandStart, RemoteHost.ServiceErrorNormal, binaryPath, null, IntPtr.Zero, null, null, null);
                if (_service == IntPtr.Zero) throw RemoteHost.Unreachable(_computer, Marshal.GetLastWin32Error());
            }
            else
            {
                if (RemoteHost.State(_computer, _service) != RemoteHost.ServiceStopped)
                    throw new ToolException($"A remote run is already going on {_computer}. Wait for it to finish.");
                if (!RemoteHost.ChangeServiceConfig(_service, RemoteHost.ServiceNoChange, RemoteHost.ServiceDemandStart, RemoteHost.ServiceNoChange, binaryPath,
                        null, IntPtr.Zero, null, null, null, null))
                    throw RemoteHost.Unreachable(_computer, Marshal.GetLastWin32Error());
            }
            // The SCM passes the name first, as a service's own start would; /From names this computer for the device's window.
            var argv = new[] { RemoteRun.ServiceName, RemoteRun.FromSwitch, Environment.MachineName }.Concat(args).ToArray();
            if (!RemoteHost.StartService(_service, argv.Length, argv)) throw RemoteHost.Unreachable(_computer, Marshal.GetLastWin32Error());
        }

        /// <summary>Whether the run's service has stopped; throws when the device can't be reached.</summary>
        public bool Stopped() => _service == IntPtr.Zero || RemoteHost.State(_computer, _service) == RemoteHost.ServiceStopped;

        /// <summary>
        /// Unregisters the service: at once when it has stopped, else as soon as it stops. Only warns when the device is
        /// gone (restarting): the next run reuses the registration. Returns true when removed or already marked for deletion.
        /// </summary>
        public bool TryRemove(Logger log)
        {
            if (_service == IntPtr.Zero) return true;
            if (!RemoteHost.DeleteService(_service))
            {
                int error = Marshal.GetLastWin32Error();
                // 1072: already marked for deletion.
                if (error == 1072) return true;
                log?.Warn($"The remote run's service stays registered on {_computer}: {new Win32Exception(error).Message}");
                return false;
            }
            return true;
        }

        public bool TryRemoveBounded(Logger log, TimeSpan timeout)
        {
            if (_service == IntPtr.Zero) return true;
            bool ok = false;
            bool done = Cancellation.TryWithTimeout(() => ok = TryRemove(log), timeout);
            return done && ok;
        }

        public void DisposeBounded(TimeSpan timeout)
        {
            var svc = _service;
            var scm = _scm;
            _service = _scm = IntPtr.Zero;
            if (svc == IntPtr.Zero && scm == IntPtr.Zero) return;
            Cancellation.TryWithTimeout(() =>
            {
                if (svc != IntPtr.Zero) RemoteHost.CloseServiceHandle(svc);
                if (scm != IntPtr.Zero) RemoteHost.CloseServiceHandle(scm);
            }, timeout);
        }

        public void Dispose()
        {
            if (_service != IntPtr.Zero) RemoteHost.CloseServiceHandle(_service);
            if (_scm != IntPtr.Zero) RemoteHost.CloseServiceHandle(_scm);
            _service = _scm = IntPtr.Zero;
        }
    }
}
