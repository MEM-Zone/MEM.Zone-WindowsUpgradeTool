using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Threading;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>remote-devices.json in the work folder, which only administrators write.</summary>
    internal static class Pending
    {
        /// <summary>Several devices are upgraded side by side, each by a process of its own, and all of them keep this file.</summary>
        private const string Gate = @"Global\WindowsUpgradeTool.Pending";
        private static string RecordFile => Path.Combine(Paths.WorkDir, "remote-devices.json");

        public static PendingDevices Read()
        {
            try
            {
                var pending = File.Exists(RecordFile) ? Json.ReadFile<PendingDevices>(RecordFile) ?? new PendingDevices() : new PendingDevices();
                if (pending.Devices == null) pending.Devices = new List<PendingDevice>();
                return pending;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException || ex is InvalidCastException)
            {
                return new PendingDevices();
            }
        }

        public static void Change(Action<PendingDevices> change)
        {
            using (var gate = new Mutex(false, Gate))
            {
                try
                {
                    gate.WaitOne();
                }
                catch (AbandonedMutexException)
                {
                    // Its holder was stopped halfway. The file is written whole or not at all.
                }
                try
                {
                    var pending = Read();
                    change(pending);
                    Json.WriteFileAtomic(RecordFile, pending);
                }
                finally
                {
                    gate.ReleaseMutex();
                }
            }
        }
    }
}
