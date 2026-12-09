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
            var deviceArgs = RemoteRun.StartArgs(args);
            new Thread(() => RunTool(deviceArgs)).Start();
        }

        private void RunTool(string[] args)
        {
            var dir = Path.GetDirectoryName(Paths.RunningExe);
            var output = Path.Combine(dir, RemoteRun.OutputFile);
            int code;
            using (var writer = new StreamWriter(new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete),
                       new UTF8Encoding(false)) { AutoFlush = true })
            using (var tool = new Process())
            {
                tool.StartInfo = new ProcessStartInfo(Paths.RunningExe, RemoteRun.Join(args))
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = dir,
                    // The tool writes its events as UTF-8 (EventSink); read in another code page, "»" came out as "¯".
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                };
                tool.StartInfo.EnvironmentVariables[RemoteEvents.Variable] = "1";
                var gate = new object();
                DataReceivedEventHandler write = (s, e) =>
                {
                    if (e.Data == null) return;
                    lock (gate) writer.WriteLine(e.Data);
                };
                tool.OutputDataReceived += write;
                tool.ErrorDataReceived += write;
                tool.Start();
                tool.BeginOutputReadLine();
                tool.BeginErrorReadLine();
                tool.WaitForExit();
                code = tool.ExitCode;
            }
            File.WriteAllText(Path.Combine(dir, RemoteRun.ExitFile), code.ToString(CultureInfo.InvariantCulture));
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
        public string ReadSecret(string prompt) => throw new ToolException("Nobody can type at the device in a remote run: give it when starting the run.");
        public void Plan(IList<string> steps) => Send(new RemoteEvent { Kind = RemoteEvents.Plan, Steps = steps.ToList() });

        public void Checks(IList<CheckResult> checks) => Send(new RemoteEvent
        {
            Kind = RemoteEvents.Checks,
            Checks = checks.Select(c => new ReadinessCheck { Id = c.Id, Severity = c.Severity.ToString(), Title = c.Title, Detail = c.Detail }).ToList(),
        });

        private void Send(RemoteEvent e)
        {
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

        /// <summary>Free bytes on the volume of a path on another computer (its admin share).</summary>
        public static long FreeBytes(string uncPath)
        {
            if (!GetDiskFreeSpaceEx(uncPath, out var free, out _, out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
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

        /// <summary>Registers the service (or points the stopped one from an earlier run at this copy) and starts it.</summary>
        public static void Start(string computer, string binaryPath, IList<string> args)
        {
            var scm = OpenManager(computer, ScManagerConnect | ScManagerCreateService);
            try
            {
                var service = OpenService(scm, RemoteRun.ServiceName, ServiceAllAccess);
                if (service == IntPtr.Zero)
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error != ErrorServiceDoesNotExist) throw Unreachable(computer, error);
                    service = CreateService(scm, RemoteRun.ServiceName, "Windows Upgrade Tool (remote run)", ServiceAllAccess, ServiceWin32OwnProcess,
                        ServiceDemandStart, ServiceErrorNormal, binaryPath, null, IntPtr.Zero, null, null, null);
                    if (service == IntPtr.Zero) throw Unreachable(computer, Marshal.GetLastWin32Error());
                }
                try
                {
                    if (State(computer, service) != ServiceStopped)
                        throw new ToolException($"A remote run is already going on {computer}. Wait for it to finish.");
                    if (!ChangeServiceConfig(service, ServiceNoChange, ServiceDemandStart, ServiceNoChange, binaryPath, null, IntPtr.Zero, null, null, null, null))
                        throw Unreachable(computer, Marshal.GetLastWin32Error());
                    // The SCM passes the name first, as a service's own start would.
                    var argv = new[] { RemoteRun.ServiceName }.Concat(args).ToArray();
                    if (!StartService(service, argv.Length, argv)) throw Unreachable(computer, Marshal.GetLastWin32Error());
                }
                finally
                {
                    CloseServiceHandle(service);
                }
            }
            finally
            {
                CloseServiceHandle(scm);
            }
        }

        /// <summary>Whether the run's service has stopped; throws when the device can't be reached.</summary>
        public static bool Stopped(string computer)
        {
            var scm = OpenManager(computer, ScManagerConnect);
            try
            {
                var service = OpenService(scm, RemoteRun.ServiceName, ServiceQueryStatus);
                if (service == IntPtr.Zero)
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == ErrorServiceDoesNotExist) return true;
                    throw Unreachable(computer, error);
                }
                try
                {
                    return State(computer, service) == ServiceStopped;
                }
                finally
                {
                    CloseServiceHandle(service);
                }
            }
            finally
            {
                CloseServiceHandle(scm);
            }
        }

        /// <summary>Unregisters the stopped service; nothing of the run stays registered on the device.</summary>
        public static void Remove(string computer)
        {
            var scm = OpenManager(computer, ScManagerConnect);
            try
            {
                var service = OpenService(scm, RemoteRun.ServiceName, Delete);
                if (service == IntPtr.Zero)
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == ErrorServiceDoesNotExist) return;
                    throw Unreachable(computer, error);
                }
                try
                {
                    if (!DeleteService(service)) throw Unreachable(computer, Marshal.GetLastWin32Error());
                }
                finally
                {
                    CloseServiceHandle(service);
                }
            }
            finally
            {
                CloseServiceHandle(scm);
            }
        }

        private static IntPtr OpenManager(string computer, uint access)
        {
            var scm = OpenSCManager(computer, null, access);
            if (scm == IntPtr.Zero) throw Unreachable(computer, Marshal.GetLastWin32Error());
            return scm;
        }

        private static uint State(string computer, IntPtr service)
        {
            if (!QueryServiceStatus(service, out var status)) throw Unreachable(computer, Marshal.GetLastWin32Error());
            return status.CurrentState;
        }

        /// <summary>The usual reasons in words; the code stays for the rest.</summary>
        private static ToolException Unreachable(string computer, int error)
        {
            var win32 = new Win32Exception(error);
            switch (error)
            {
                case 5:
                case 1326:
                    return new ToolException($"Access denied on {computer}: check the account's password, and that it's an administrator there.", win32);
                case 53:
                case 67:
                case 1722:
                    return new ToolException($"{computer} can't be reached: check it's on and its firewall allows File and Printer Sharing (445).", win32);
                case 2310:
                    return new ToolException($"{computer} has no ADMIN$ share: its administrative shares are turned off (AutoShareWks).", win32);
                default:
                    return new ToolException($"{computer}: {win32.Message} ({error}).", win32);
            }
        }

        private const uint ScManagerConnect = 0x0001, ScManagerCreateService = 0x0002;
        private const uint ServiceQueryStatus = 0x0004, ServiceAllAccess = 0xF01FF, Delete = 0x10000;
        private const uint ServiceWin32OwnProcess = 0x10, ServiceDemandStart = 3, ServiceErrorNormal = 1, ServiceNoChange = 0xFFFFFFFF;
        private const uint ServiceStopped = 1;
        private const int ErrorServiceDoesNotExist = 1060;

        [StructLayout(LayoutKind.Sequential)]
        private struct ServiceStatus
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

        [DllImport("netapi32.dll")]
        private static extern int NetApiBufferFree(IntPtr buffer);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenSCManager(string machineName, string databaseName, uint access);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenService(IntPtr manager, string serviceName, uint access);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateService(IntPtr manager, string serviceName, string displayName, uint access, uint serviceType,
            uint startType, uint errorControl, string binaryPathName, string loadOrderGroup, IntPtr tagId, string dependencies,
            string serviceStartName, string password);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool ChangeServiceConfig(IntPtr service, uint serviceType, uint startType, uint errorControl, string binaryPathName,
            string loadOrderGroup, IntPtr tagId, string dependencies, string serviceStartName, string password, string displayName);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool StartService(IntPtr service, int argCount, string[] args);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool DeleteService(IntPtr service);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool CloseServiceHandle(IntPtr handle);
    }
}
