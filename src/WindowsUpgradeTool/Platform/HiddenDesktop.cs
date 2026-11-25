using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>
    /// Starts a window program on a desktop of its own that nobody looks at, so its windows never show on the user's
    /// screen (Disk Cleanup's progress window). What it starts inherits that desktop. A run with no desktop of its own
    /// (SYSTEM, a deployment) has nothing on screen to hide, and starts it as usual.
    /// </summary>
    internal static class HiddenDesktop
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfo
        {
            public int cb;
            public string lpReserved;
            public string lpDesktop;
            public string lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr hProcess, hThread;
            public int dwProcessId, dwThreadId;
        }

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr devMode, int flags, uint access, IntPtr attributes);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseDesktop(IntPtr desktop);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateProcess(string application, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
            bool inheritHandles, uint creationFlags, IntPtr environment, string currentDirectory, ref StartupInfo startupInfo, out ProcessInformation information);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        /// <summary>Everything a program needs on a desktop: windows, menus, hooks, reading and switching it.</summary>
        private const uint DesktopAll = 0x000F01FF;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

        private const uint WaitTimeout = 0x102;

        /// <summary>
        /// Runs <paramref name="file"/> to its end, on a hidden desktop when someone's desktop could show it, else as usual;
        /// its exit code. A cancel kills it (and what it started) and throws.
        /// </summary>
        public static int Run(string file, string arguments)
        {
            if (!Environment.UserInteractive || System.Security.Principal.WindowsIdentity.GetCurrent().IsSystem)
            {
                using (var p = Process.Start(new ProcessStartInfo(file, arguments) { UseShellExecute = false, CreateNoWindow = true }))
                {
                    while (!p.WaitForExit(500)) CancelIfAsked(p.Id);
                    return p.ExitCode;
                }
            }
            var name = "WindowsUpgradeTool-" + Guid.NewGuid().ToString("N");
            var desktop = CreateDesktop(name, IntPtr.Zero, IntPtr.Zero, 0, DesktopAll, IntPtr.Zero);
            if (desktop == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "A hidden desktop couldn't be created");
            try
            {
                var startup = new StartupInfo { cb = Marshal.SizeOf(typeof(StartupInfo)), lpDesktop = name };
                var commandLine = new StringBuilder("\"" + file + "\" " + arguments);
                if (!CreateProcess(file, commandLine, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, null, ref startup, out var info))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Couldn't start " + file);
                try
                {
                    // Waited on through its own handle: it can't vanish between starting and being waited for.
                    while (WaitForSingleObject(info.hProcess, 500) == WaitTimeout) CancelIfAsked(info.dwProcessId);
                    return GetExitCodeProcess(info.hProcess, out var code) ? unchecked((int)code) : -1;
                }
                finally
                {
                    CloseHandle(info.hThread);
                    CloseHandle(info.hProcess);
                }
            }
            finally
            {
                CloseDesktop(desktop);
            }
        }

        private static void CancelIfAsked(int processId)
        {
            if (!Cancellation.Requested) return;
            Proc.KillTree(processId);
            throw new OperationCanceledException("Cancelled.");
        }
    }
}
