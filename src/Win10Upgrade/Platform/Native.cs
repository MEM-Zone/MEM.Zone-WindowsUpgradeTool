using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Win10Upgrade.Platform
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

        [DllImport("dnsapi.dll", EntryPoint = "DnsQuery_W", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int DnsQuery(string name, ushort type, uint options, IntPtr extra, out IntPtr results, IntPtr reserved);

        [DllImport("dnsapi.dll")]
        private static extern void DnsRecordListFree(IntPtr recordList, int freeType);

        private const ushort DnsTypeSrv = 33;
        private const int DnsFreeRecordList = 1;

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
                    var record = Marshal.PtrToStructure<DnsSrvRecord>(ptr);
                    if (record.Type == DnsTypeSrv)
                        targets.Add(new SrvTarget { Host = Marshal.PtrToStringUni(record.NameTarget), Port = record.Port, Priority = record.Priority });
                    ptr = record.Next;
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
        public KeepAwake() => Native.SetThreadExecutionState(Native.EsContinuous | Native.EsSystemRequired);

        public void Dispose() => Native.SetThreadExecutionState(Native.EsContinuous);
    }
}
