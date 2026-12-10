using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace WindowsUpgradeTool.Platform
{
    internal static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct SystemPowerStatus
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public int BatteryLifeTime;
            public int BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

        [DllImport("kernel32.dll")]
        public static extern ushort GetSystemDefaultUILanguage();

        /// <summary>1 = BIOS, 2 = UEFI.</summary>
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetFirmwareType(out uint firmwareType);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetPhysicallyInstalledSystemMemory(out ulong totalMemoryInKilobytes);

        public const uint PfSsse3 = 36;
        public const uint PfSse42 = 38;

        /// <summary>False for a feature this Windows doesn't know as well as for one the CPU lacks.</summary>
        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsProcessorFeaturePresent(uint processorFeature);

        [DllImport("kernel32.dll")]
        public static extern uint SetThreadExecutionState(uint flags);

        [DllImport("kernel32.dll")]
        private static extern ulong GetTickCount64();

        /// <summary>A restart resets the tick count; a Fast Startup shutdown doesn't, but every step here asks for a restart.</summary>
        public static DateTime LastBootUtc() => DateTime.UtcNow - TimeSpan.FromMilliseconds(GetTickCount64());

        public const uint EsContinuous = 0x80000000;
        public const uint EsSystemRequired = 0x00000001;

        [DllImport("kernel32.dll")]
        public static extern uint GetConsoleProcessList(uint[] processList, uint processCount);

        [DllImport("kernel32.dll")]
        public static extern bool FreeConsole();

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WtsSessionInfo
        {
            public int SessionId;
            public IntPtr WinStationName;
            public int State;
        }

        private const int WtsActive = 0, WtsDisconnected = 4, WtsUserName = 5;

        [DllImport("wtsapi32.dll", EntryPoint = "WTSEnumerateSessionsW", SetLastError = true)]
        private static extern bool WTSEnumerateSessions(IntPtr server, int reserved, int version, out IntPtr sessions, out int count);

        [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", SetLastError = true)]
        private static extern bool WTSQuerySessionInformation(IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytes);

        [DllImport("wtsapi32.dll", EntryPoint = "WTSSendMessageW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool WTSSendMessage(IntPtr server, int sessionId, string title, int titleBytes, string message, int messageBytes,
            int style, int timeoutSeconds, out int response, bool wait);

        [DllImport("wtsapi32.dll")]
        private static extern void WTSFreeMemory(IntPtr memory);

        /// <summary>Sessions with a signed-in user, connected or not (console, remote, switched-away).</summary>
        /// <summary>Sessions with a signed-in user; null when Windows can't tell, which callers treat as someone signed in.</summary>
        public static List<int> SignedInSessions()
        {
            var sessions = new List<int>();
            if (!WTSEnumerateSessions(IntPtr.Zero, 0, 1, out var list, out var count)) return null;
            try
            {
                int size = Marshal.SizeOf(typeof(WtsSessionInfo));
                for (int i = 0; i < count; i++)
                {
                    var info = Marshal.PtrToStructure<WtsSessionInfo>(list + i * size);
                    if (info.SessionId == 0 || (info.State != WtsActive && info.State != WtsDisconnected)) continue;
                    // An active session whose user can't be read counts as signed in: never restart on a guess.
                    if (!WTSQuerySessionInformation(IntPtr.Zero, info.SessionId, WtsUserName, out var name, out _))
                    {
                        sessions.Add(info.SessionId);
                        continue;
                    }
                    try
                    {
                        if (!string.IsNullOrEmpty(Marshal.PtrToStringUni(name))) sessions.Add(info.SessionId);
                    }
                    finally
                    {
                        WTSFreeMemory(name);
                    }
                }
            }
            finally
            {
                WTSFreeMemory(list);
            }
            return sessions;
        }

        /// <summary>A message box in each session, without waiting for anyone to click; works on every edition, unlike msg.exe.</summary>
        public static void Notify(IEnumerable<int> sessions, string title, string message)
        {
            const int MbOk = 0, MbIconInformation = 0x40, MbSetForeground = 0x10000;
            foreach (var session in sessions)
                WTSSendMessage(IntPtr.Zero, session, title, title.Length * 2, message, message.Length * 2,
                    MbOk | MbIconInformation | MbSetForeground, 0, out _, false);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FlashWindowInfo
        {
            public uint Size;
            public IntPtr Window;
            public uint Flags;
            public uint Count;
            public uint Timeout;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FlashWindowEx(ref FlashWindowInfo info);

        /// <summary>
        /// Flashes the window's taskbar button until it comes to the front: Windows may refuse to bring it forward while
        /// someone works in another app.
        /// </summary>
        public static void FlashUntilFront(IntPtr window)
        {
            const uint FlashAll = 3, FlashUntilForeground = 12;
            var info = new FlashWindowInfo
            {
                Size = (uint)Marshal.SizeOf(typeof(FlashWindowInfo)), Window = window, Flags = FlashAll | FlashUntilForeground,
            };
            FlashWindowEx(ref info);
        }

        [DllImport("dnsapi.dll", EntryPoint = "DnsQuery_W", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int DnsQuery(string name, ushort type, uint options, IntPtr extra, out IntPtr results, IntPtr reserved);

        [DllImport("dnsapi.dll")]
        private static extern void DnsRecordListFree(IntPtr recordList, int freeType);

        private const ushort DnsTypeSrv = 33;
        private const int DnsFreeRecordList = 1;

        [StructLayout(LayoutKind.Sequential)]
        private struct DnsRecordHeader
        {
            public IntPtr Next;
            public IntPtr Name;
            public ushort Type;
            public ushort DataLength;
            public uint Flags;
            public uint Ttl;
            public uint Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DnsSrvRecord
        {
            public IntPtr Next;
            public IntPtr Name;
            public ushort Type;
            public ushort DataLength;
            public uint Flags;
            public uint Ttl;
            public uint Reserved;
            public IntPtr NameTarget;
            public ushort Priority;
            public ushort Weight;
            public ushort Port;
            public ushort Pad;
        }

        public sealed class SrvTarget
        {
            public string Host { get; set; }
            public int Port { get; set; }
            public int Priority { get; set; }
        }

        /// <summary>SRV lookup; empty when the name doesn't resolve.</summary>
        public static List<SrvTarget> QuerySrv(string name)
        {
            var targets = new List<SrvTarget>();
            if (DnsQuery(name, DnsTypeSrv, 0, IntPtr.Zero, out var results, IntPtr.Zero) != 0) return targets;
            try
            {
                for (var ptr = results; ptr != IntPtr.Zero;)
                {
                    var header = Marshal.PtrToStructure<DnsRecordHeader>(ptr);
                    if (header.Type == DnsTypeSrv)
                    {
                        var record = Marshal.PtrToStructure<DnsSrvRecord>(ptr);
                        targets.Add(new SrvTarget { Host = Marshal.PtrToStringUni(record.NameTarget), Port = record.Port, Priority = record.Priority });
                    }
                    ptr = header.Next;
                }
            }
            finally
            {
                DnsRecordListFree(results, DnsFreeRecordList);
            }
            targets.Sort((a, b) => a.Priority.CompareTo(b.Priority));
            return targets;
        }
    }

    /// <summary>Stops the device sleeping while Setup or DISM runs.</summary>
    internal sealed class KeepAwake : IDisposable
    {
        // Nested uses share one request: only the outermost releases it.
        [ThreadStatic] private static int _depth;

        public KeepAwake()
        {
            if (_depth++ == 0) Native.SetThreadExecutionState(Native.EsContinuous | Native.EsSystemRequired);
        }

        public void Dispose()
        {
            if (--_depth == 0) Native.SetThreadExecutionState(Native.EsContinuous);
        }
    }
}
