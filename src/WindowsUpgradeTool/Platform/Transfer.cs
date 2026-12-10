using System;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>
    /// Large files, cancel-aware and with progress. Downloads go through Delivery Optimization where Windows offers its API
    /// (Windows 11 22621 and later; peers and Connected Cache can serve Microsoft content), else BITS, else a direct request.
    /// Copies from a share go through BITS, which survives network drops and yields to other traffic. Every fallback is logged.
    /// </summary>
    internal static class Transfer
    {
        /// <summary>A transfer that moves no bytes for this long is given up.</summary>
        private static readonly TimeSpan Stall = TimeSpan.FromMinutes(5);

        /// <summary>
        /// Set after Delivery Optimization fails outright, or stays paused past its limit on two files running: the rest of the
        /// run goes straight to BITS. One long pause only sends that file to BITS.
        /// </summary>
        private static volatile bool _deliveryOptimizationFailed;

        private static int _deliveryOptimizationPauses;

        /// <summary>A new command tries Delivery Optimization again: the window runs many in one process.</summary>
        public static void NewRun()
        {
            _deliveryOptimizationFailed = false;
            _deliveryOptimizationPauses = 0;
        }

        public static void Download(string url, string target, string label, Logger log)
        {
            Prepare(target);
            if (!_deliveryOptimizationFailed)
            {
                if (Try("Delivery Optimization", () => DeliveryOptimization.Download(url, target, label), target, log, out var failure))
                {
                    _deliveryOptimizationPauses = 0;
                    return;
                }
                if (!(failure is PausedException) || ++_deliveryOptimizationPauses >= 2)
                {
                    _deliveryOptimizationFailed = true;
                    log.Detail("Delivery Optimization is off for the rest of this run.");
                }
            }
            if (Try("BITS", () => Bits.Transfer(url, target, label), target, log, out _)) return;
            log.Detail("Direct download: " + url);
            Http(url, target, label);
        }

        /// <summary>Between this computer and a share, either way; a device's admin share too.</summary>
        public static void Copy(string source, string target, string label, Logger log)
        {
            Prepare(target);
            if (Try("BITS", () => Bits.Transfer(source, target, label), target, log, out _)) return;
            log.Detail("Plain copy: " + source);
            Fs.CopyFile(source, target, p => Ui.Progress(label, p));
            Ui.EndProgress();
        }

        /// <summary>A stale file from an earlier attempt would make BITS and DO refuse or append.</summary>
        private static void Prepare(string target)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            Fs.DeleteFileIfExists(target);
        }

        private static bool Try(string method, Action transfer, string target, Logger log, out Exception failure)
        {
            failure = null;
            try
            {
                transfer();
                log.Detail($"{Path.GetFileName(target)} transferred by {method}");
                return true;
            }
            // COM interop surfaces failures as many exception types (E_INVALIDARG arrives as ArgumentException): anything but
            // a cancel means "try the next way", and the log keeps the HRESULT.
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                failure = ex;
                Ui.EndProgress();
                try
                {
                    Fs.DeleteFileIfExists(target);
                }
                catch (Exception cleanup) when (cleanup is IOException || cleanup is UnauthorizedAccessException)
                {
                    // Still held by the service that gave up: the next way writes over it.
                    log.Detail($"{Path.GetFileName(target)} not removed yet: {cleanup.Message}");
                }
                log.Warn($"{method} couldn't transfer {Path.GetFileName(target)} ({ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message}); trying the next way.");
                return false;
            }
        }

        private static void Http(string url, string target, string label)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)";
            request.Timeout = 60000;
            request.ReadWriteTimeout = 120000;
            try
            {
                using (var response = (HttpWebResponse)request.GetResponse())
                using (var input = response.GetResponseStream())
                using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                    Fs.Pump(input, output, response.ContentLength, p => Ui.Progress(label, p));
            }
            catch (OperationCanceledException)
            {
                Fs.DeleteFileIfExists(target);
                throw;
            }
            Ui.EndProgress();
        }

        /// <summary>Polls until <paramref name="step"/> says done; cancels and throws when the operator cancels or nothing moves.</summary>
        private static void Poll(Func<long> transferred, Func<bool> step, Action abort)
        {
            long last = -1;
            var lastMove = DateTime.UtcNow;
            while (!step())
            {
                if (Cancellation.Requested)
                {
                    abort();
                    throw new OperationCanceledException("Cancelled.");
                }
                var now = transferred();
                if (now != last)
                {
                    last = now;
                    lastMove = DateTime.UtcNow;
                }
                else if (DateTime.UtcNow - lastMove > Stall)
                {
                    abort();
                    throw new TransferException($"no progress for {Stall.TotalMinutes:0} minutes");
                }
                Thread.Sleep(500);
            }
        }

        private static int Percent(ulong done, ulong total) =>
            total == 0 || total == ulong.MaxValue ? 0 : (int)Math.Min(100, done * 100 / total);

        /// <summary>
        /// BITS and Delivery Optimization run as services and act as the caller: their proxies need the Impersonate level,
        /// which isn't COM's default for a process that never called CoInitializeSecurity.
        /// </summary>
        private static void Impersonate(object comObject, Type iface)
        {
            var pointer = Marshal.GetComInterfaceForObject(comObject, iface);
            try
            {
                int hr = CoSetProxyBlanket(pointer, uint.MaxValue, uint.MaxValue, new IntPtr(-1), 0, 3, IntPtr.Zero, 0x800);
                if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            }
            finally
            {
                Marshal.Release(pointer);
            }
        }

        [DllImport("ole32.dll")]
        private static extern int CoSetProxyBlanket(IntPtr proxy, uint authnSvc, uint authzSvc, IntPtr serverPrincName, uint authnLevel,
            uint impLevel, IntPtr authInfo, uint capabilities);

        private sealed class TransferException : Exception
        {
            public TransferException(string message) : base(message) { }
        }

        /// <summary>Delivery Optimization stayed paused past its limit: this file goes the next way, and DO stays on.</summary>
        private sealed class PausedException : Exception
        {
            public PausedException(string message) : base(message) { }
        }

        private static class DeliveryOptimization
        {
            private const int PropertyUri = 1, PropertyDisplayName = 3, PropertyLocalPath = 4, PropertyNoProgressTimeout = 10, PropertyForeground = 11;
            private const int Transferred = 2, Aborted = 4, Paused = 5;

            /// <summary>Shorter than <see cref="Stall"/>, so a pause normally ends here, as a pause, rather than as a stall.</summary>
            private static readonly TimeSpan PauseLimit = TimeSpan.FromMinutes(2);

            private static readonly TimeSpan ResumeEvery = TimeSpan.FromSeconds(15);

            public static void Download(string url, string target, string label)
            {
                var type = Type.GetTypeFromCLSID(new Guid("5b99fa76-721c-423c-adac-56d03c8a8007"), true);
                var manager = (IDOManager)Activator.CreateInstance(type);
                Impersonate(manager, typeof(IDOManager));
                manager.CreateDownload(out var download);
                Impersonate(download, typeof(IDODownload));
                Set(download, PropertyUri, url);
                Set(download, PropertyLocalPath, target);
                Set(download, PropertyDisplayName, "Windows Upgrade Tool " + Path.GetFileName(target));
                Set(download, PropertyForeground, true);
                Set(download, PropertyNoProgressTimeout, (uint)Stall.TotalSeconds);
                // Microsoft: the first Start takes an empty DO_DOWNLOAD_RANGES_INFO (RangeCount 0) for the whole file; null is
                // only allowed to resume. 24 bytes: RangeCount, padding, one DO_DOWNLOAD_RANGE.
                var ranges = Marshal.AllocHGlobal(24);
                try
                {
                    for (int b = 0; b < 24; b++) Marshal.WriteByte(ranges, b, 0);
                    download.Start(ranges);
                }
                finally
                {
                    Marshal.FreeHGlobal(ranges);
                }
                Status status = default;
                DateTime? pausedSince = null;
                var lastResume = DateTime.MinValue;
                Exception resumeFailure = null;
                void TryAbort()
                {
                    try { download.Abort(); }
                    catch (COMException) { }
                }
                bool finished = false;
                try
                {
                    Poll(() => (long)status.BytesTransferred, () =>
                    {
                        download.GetStatus(out status);
                        if (status.Error != 0 || status.State == Aborted)
                        {
                            TryAbort();
                            throw new TransferException($"error 0x{status.Error:X8} (extended 0x{status.ExtendedError:X8})");
                        }
                        if (status.State == Paused)
                        {
                            var now = DateTime.UtcNow;
                            pausedSince ??= now;
                            if (now - pausedSince.Value > PauseLimit)
                            {
                                // Aborted first, so DO stops writing the file the next way writes.
                                TryAbort();
                                throw new PausedException($"paused for over {PauseLimit.TotalMinutes:0} minutes (extended 0x{status.ExtendedError:X8})" +
                                                          (resumeFailure != null ? $"; resuming failed: {resumeFailure.Message}" : ""));
                            }
                            // A pause with an extended error is a transient error, which Microsoft's own DO SDK waits out without
                            // resuming. A pause without one is resumed, every 15 seconds rather than every poll.
                            if (status.ExtendedError == 0 && now - lastResume >= ResumeEvery)
                            {
                                lastResume = now;
                                try
                                {
                                    download.Start(IntPtr.Zero);
                                }
                                // Any COM failure: a refused resume is tried again until the limit, and the limit's message names it.
                                catch (Exception ex) when (!(ex is OperationCanceledException))
                                {
                                    resumeFailure = ex;
                                }
                            }
                        }
                        else pausedSince = null;
                        Ui.Progress(label, Percent(status.BytesTransferred, status.BytesTotal));
                        return status.State == Transferred;
                    }, TryAbort);
                    download.Complete();
                    finished = true;
                    Ui.EndProgress();
                }
                finally
                {
                    if (!finished) TryAbort();
                }
            }

            private static void Set(IDODownload download, int property, object value) => download.SetProperty(property, ref value);

            [StructLayout(LayoutKind.Sequential)]
            private struct Status
            {
                public ulong BytesTotal;
                public ulong BytesTransferred;
                public int State;
                public int Error;
                public int ExtendedError;
            }

            [ComImport, Guid("400e2d4a-1431-4c1a-a748-39ca472cfdb1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            private interface IDOManager
            {
                void CreateDownload(out IDODownload download);
                void EnumDownloads(IntPtr category, out IntPtr downloads);
            }

            [ComImport, Guid("fbbd7fc0-c147-4727-a38d-827ef071ee77"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            private interface IDODownload
            {
                void Start(IntPtr ranges);
                void Pause();
                void Abort();
                /// <summary>IDODownload::Finalize: makes the file available at LocalPath.</summary>
                void Complete();
                void GetStatus(out Status status);
                void GetProperty(int property, [MarshalAs(UnmanagedType.Struct)] out object value);
                void SetProperty(int property, [In, MarshalAs(UnmanagedType.Struct)] ref object value);
            }
        }

        private static class Bits
        {
            private const int JobTypeDownload = 0, PriorityForeground = 0;
            private const int StateError = 4, StateTransientError = 5, StateTransferred = 6;

            public static void Transfer(string source, string target, string label)
            {
                var type = Type.GetTypeFromCLSID(new Guid("4991d34b-80a1-4291-83b6-3328366b9097"), true);
                var manager = (IBackgroundCopyManager)Activator.CreateInstance(type);
                Impersonate(manager, typeof(IBackgroundCopyManager));
                manager.CreateJob("Windows Upgrade Tool " + Path.GetFileName(target), JobTypeDownload, out _, out var job);
                Impersonate(job, typeof(IBackgroundCopyJob));
                bool finished = false;
                try
                {
                    job.AddFile(source, target);
                    job.SetPriority(PriorityForeground);
                    job.SetNoProgressTimeout((uint)Stall.TotalSeconds);
                    job.Resume();
                    Progress progress = default;
                    Poll(() => (long)progress.BytesTransferred, () =>
                    {
                        job.GetState(out var state);
                        job.GetProgress(out progress);
                        if (state == StateError) throw new TransferException(ErrorOf(job));
                        Ui.Progress(label, Percent(progress.BytesTransferred, progress.BytesTotal));
                        return state == StateTransferred;
                    }, () =>
                    {
                        try { job.Cancel(); }
                        catch (COMException) { }
                    });
                    job.Complete();
                    finished = true;
                    Ui.EndProgress();
                }
                finally
                {
                    // A job left behind would keep downloading in the background after a cancel or failure.
                    if (!finished)
                    {
                        try { job.Cancel(); }
                        catch (COMException) { }
                    }
                }
            }

            private static string ErrorOf(IBackgroundCopyJob job)
            {
                job.GetError(out var error);
                error.GetError(out _, out var hr);
                try
                {
                    error.GetErrorDescription((uint)Thread.CurrentThread.CurrentUICulture.LCID, out var text);
                    return $"0x{hr:X8} {text?.Trim()}";
                }
                catch (COMException)
                {
                    return $"0x{hr:X8}";
                }
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct Progress
            {
                public ulong BytesTotal;
                public ulong BytesTransferred;
                public uint FilesTotal;
                public uint FilesTransferred;
            }

            [ComImport, Guid("5ce34c0d-0dc9-4c1f-897c-daa1b78cee7c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            private interface IBackgroundCopyManager
            {
                void CreateJob([MarshalAs(UnmanagedType.LPWStr)] string displayName, int type, out Guid jobId, out IBackgroundCopyJob job);
                void GetJob(ref Guid jobId, out IBackgroundCopyJob job);
                void EnumJobs(uint flags, out IntPtr jobs);
                void GetErrorDescription(int hr, uint languageId, [MarshalAs(UnmanagedType.LPWStr)] out string description);
            }

            /// <summary>The vtable up to SetNoProgressTimeout, in the order bits.h declares it.</summary>
            [ComImport, Guid("37668d37-507e-4160-9316-26306d150b12"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            private interface IBackgroundCopyJob
            {
                void AddFileSet(uint count, IntPtr files);
                void AddFile([MarshalAs(UnmanagedType.LPWStr)] string remoteUrl, [MarshalAs(UnmanagedType.LPWStr)] string localName);
                void EnumFiles(out IntPtr files);
                void Suspend();
                void Resume();
                void Cancel();
                void Complete();
                void GetId(out Guid id);
                void GetType(out int type);
                void GetProgress(out Progress progress);
                void GetTimes(IntPtr times);
                void GetState(out int state);
                void GetError(out IBackgroundCopyError error);
                void GetOwner([MarshalAs(UnmanagedType.LPWStr)] out string owner);
                void SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name);
                void GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
                void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string description);
                void GetDescription([MarshalAs(UnmanagedType.LPWStr)] out string description);
                void SetPriority(int priority);
                void GetPriority(out int priority);
                void SetNotifyFlags(uint flags);
                void GetNotifyFlags(out uint flags);
                void SetNotifyInterface([MarshalAs(UnmanagedType.IUnknown)] object notify);
                void GetNotifyInterface([MarshalAs(UnmanagedType.IUnknown)] out object notify);
                void SetMinimumRetryDelay(uint seconds);
                void GetMinimumRetryDelay(out uint seconds);
                void SetNoProgressTimeout(uint seconds);
            }

            [ComImport, Guid("19c613a0-fcb8-4f28-81ae-897c3d078f81"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            private interface IBackgroundCopyError
            {
                void GetError(out int context, out int hr);
                void GetFile(out IntPtr file);
                void GetErrorDescription(uint languageId, [MarshalAs(UnmanagedType.LPWStr)] out string description);
            }
        }
    }
}
