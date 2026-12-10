using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Text;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>
    /// The Results folder of the USB stick the tool runs from. An upgrade started from a stick remembers it by its volume
    /// serial number, so the stage after the restarts finds it under whatever letter it has then, if it's still plugged in.
    /// </summary>
    internal static class StickResults
    {
        /// <summary>The running tool's own stick; null when it doesn't run from one.</summary>
        public static string Here()
        {
            var dir = Path.GetDirectoryName(Paths.RunningExe);
            if (dir.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            return new DriveInfo(Path.GetPathRoot(dir)).DriveType == DriveType.Removable ? Path.Combine(dir, "Results") : null;
        }

        public static string Current() => Here() ?? Recorded();

        public static void Record(FinishState state)
        {
            var here = Here();
            if (here == null) return;
            var root = Path.GetPathRoot(here);
            state.StickVolume = Serial(root);
            state.StickFolder = state.StickVolume == null ? null : here.Substring(root.Length);
        }

        private static string Recorded()
        {
            FinishState state;
            try
            {
                state = File.Exists(Paths.State) ? Json.ReadFile<FinishState>(Paths.State) : null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException)
            {
                return null;
            }
            if (string.IsNullOrEmpty(state?.StickVolume) || string.IsNullOrEmpty(state.StickFolder)) return null;
            var drive = DriveInfo.GetDrives().FirstOrDefault(d => d.DriveType == DriveType.Removable && d.IsReady && Serial(d.Name) == state.StickVolume);
            return drive == null ? null : Path.Combine(drive.Name, state.StickFolder);
        }

        private static string Serial(string root) =>
            GetVolumeInformation(root, null, 0, out var serial, out _, out _, null, 0) ? serial.ToString("X8", CultureInfo.InvariantCulture) : null;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetVolumeInformation(string rootPath, StringBuilder volumeName, int volumeNameSize, out uint serial,
            out uint maximumComponentLength, out uint flags, StringBuilder fileSystemName, int fileSystemNameSize);
    }
}
