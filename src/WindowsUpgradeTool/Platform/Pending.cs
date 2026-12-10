using System;
using System.IO;
using System.Runtime.Serialization;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>remote-devices.json in the work folder, which only administrators write.</summary>
    internal static class Pending
    {
        private static readonly object Gate = new object();
        private static string RecordFile => Path.Combine(Paths.WorkDir, "remote-devices.json");

        public static PendingDevices Read()
        {
            try
            {
                return File.Exists(RecordFile) ? Json.ReadFile<PendingDevices>(RecordFile) ?? new PendingDevices() : new PendingDevices();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException || ex is InvalidCastException)
            {
                return new PendingDevices();
            }
        }

        public static void Change(Action<PendingDevices> change)
        {
            lock (Gate)
            {
                var pending = Read();
                change(pending);
                Json.WriteFileAtomic(RecordFile, pending);
            }
        }
    }
}
