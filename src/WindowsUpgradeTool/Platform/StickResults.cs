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
            var plan = new ResumePlan();
            Record(plan);
            state.StickVolume = plan.StickVolume;
            state.StickFolder = plan.StickFolder;
        }

        /// <summary>The stick this run was started from, also when it goes on after a restart from the copy on C:.</summary>
        public static void Record(ResumePlan plan)
        {
            plan.StickVolume = Resume.Current?.StickVolume;
            plan.StickFolder = Resume.Current?.StickFolder;
            var here = Here();
            if (here == null) return;
            var root = Path.GetPathRoot(here);
            plan.StickVolume = Serial(root);
            plan.StickFolder = plan.StickVolume == null ? null : here.Substring(root.Length);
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
            // The run that goes on knows its own stick; state.json may still be an earlier upgrade's.
            var volume = Resume.Current?.StickVolume ?? state?.StickVolume;
            var folder = Resume.Current?.StickFolder ?? state?.StickFolder;
            if (string.IsNullOrEmpty(volume) || string.IsNullOrEmpty(folder)) return null;
            var drive = DriveInfo.GetDrives().FirstOrDefault(d => d.DriveType == DriveType.Removable && d.IsReady && Serial(d.Name) == volume);
            return drive == null ? null : Path.Combine(drive.Name, folder);
        }

        private static string Serial(string root) =>
            GetVolumeInformation(root, null, 0, out var serial, out _, out _, null, 0) ? serial.ToString("X8", CultureInfo.InvariantCulture) : null;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetVolumeInformation(string rootPath, StringBuilder volumeName, int volumeNameSize, out uint serial,
            out uint maximumComponentLength, out uint flags, StringBuilder fileSystemName, int fileSystemNameSize);
    }
}
