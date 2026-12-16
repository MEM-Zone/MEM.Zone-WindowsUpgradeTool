using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>
    /// Drive letters as the kernel knows them, without WMI: Get-Volume finds nothing on a device whose storage WMI is damaged,
    /// though the ISO is mounted and has its letter.
    /// </summary>
    internal static class MountPoints
    {
        /// <param name="device">A mounted ISO's device as Get-DiskImage names it: \\.\CDROM1.</param>
        /// <returns>Its drive letter, or null.</returns>
        public static string LetterOf(string device)
        {
            // Both names are links to the same kernel device (\Device\CdRom1), whatever each is called.
            var target = Target(Name(device));
            return target == null ? null : Letters().FirstOrDefault(l => Same(Target(l + ":"), target));
        }

        /// <summary>Gives the device's volume a free letter, from Z down. Null when it has no volume or no letter is free.</summary>
        public static string Assign(string device)
        {
            var target = Target(Name(device));
            var volume = target == null ? null : Volumes().FirstOrDefault(v => Same(Target(Name(v).TrimEnd('\\')), target));
            var letter = Letters().Reverse().FirstOrDefault(l => Target(l + ":") == null);
            if (volume == null || letter == null) return null;
            if (!SetVolumeMountPoint(letter + @":\", volume)) throw new Win32Exception();
            return letter;
        }

        public static void Remove(string letter)
        {
            if (!DeleteVolumeMountPoint(letter + @":\")) throw new Win32Exception();
        }

        private static IEnumerable<string> Letters() => "DEFGHIJKLMNOPQRSTUVWXYZ".Select(c => c.ToString());

        /// <summary>Without the \\.\ or \\?\ in front, as QueryDosDevice wants it.</summary>
        private static string Name(string device) =>
            string.IsNullOrEmpty(device) ? null : device.StartsWith(@"\\.\", StringComparison.Ordinal) || device.StartsWith(@"\\?\", StringComparison.Ordinal) ? device.Substring(4) : device;

        private static bool Same(string a, string b) => a != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private static string Target(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            var buffer = new StringBuilder(1024);
            return QueryDosDevice(name, buffer, buffer.Capacity) == 0 ? null : buffer.ToString();
        }

        /// <summary>\\?\Volume{…}\ of every volume, with or without a letter.</summary>
        private static List<string> Volumes()
        {
            var volumes = new List<string>();
            var buffer = new StringBuilder(260);
            var search = FindFirstVolume(buffer, buffer.Capacity);
            if (search == new IntPtr(-1)) throw new Win32Exception();
            try
            {
                do volumes.Add(buffer.ToString());
                while (FindNextVolume(search, buffer, buffer.Capacity));
            }
            finally
            {
                FindVolumeClose(search);
            }
            return volumes;
        }

        [DllImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint QueryDosDevice(string deviceName, StringBuilder targetPath, int maximum);

        [DllImport("kernel32.dll", EntryPoint = "FindFirstVolumeW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindFirstVolume(StringBuilder volumeName, int length);

        [DllImport("kernel32.dll", EntryPoint = "FindNextVolumeW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindNextVolume(IntPtr search, StringBuilder volumeName, int length);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindVolumeClose(IntPtr search);

        [DllImport("kernel32.dll", EntryPoint = "SetVolumeMountPointW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetVolumeMountPoint(string mountPoint, string volumeName);

        [DllImport("kernel32.dll", EntryPoint = "DeleteVolumeMountPointW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteVolumeMountPoint(string mountPoint);
    }
}
