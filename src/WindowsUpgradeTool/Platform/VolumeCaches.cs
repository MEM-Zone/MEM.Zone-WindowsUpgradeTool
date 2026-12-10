using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>
    /// Disk Cleanup's own cleaners (the handlers under Explorer\VolumeCaches), run by the tool itself as Disk Cleanup runs
    /// them, so no Disk Cleanup window opens: each category is reported under the step's circle instead. Interface ids and
    /// flags from emptyvc.h (checked against ReactOS's emptyvc.idl).
    /// </summary>
    internal static class VolumeCaches
    {
        internal sealed class Outcome
        {
            public List<string> Cleaned { get; } = new List<string>();
            public List<string> Failed { get; } = new List<string>();
            public List<string> Missing { get; } = new List<string>();
        }

        private const string CachesKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches";
        private const int SFalse = 1;
        internal const int EAbort = unchecked((int)0x80004004);
        /// <summary>EVCF_USERCONSENTOBTAINED: the categories were chosen for cleaning, as Disk Cleanup's own run tells them.</summary>
        private const uint UserConsentObtained = 0x80;

        /// <summary>
        /// Cleans <paramref name="handlers"/> on <paramref name="volume"/> (e.g. "C:\"), one after the other, on a thread of
        /// the kind the cleaners expect (single-threaded apartment). A cancel stops the cleaner at work and throws.
        /// </summary>
        public static Outcome Clean(IEnumerable<string> handlers, string volume, Logger log)
        {
            Outcome outcome = null;
            ExceptionDispatchInfo error = null;
            var thread = new Thread(() =>
            {
                try { outcome = CleanHere(handlers, volume, log); }
                catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); }
            }) { IsBackground = true, Name = "Disk Cleanup" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            error?.Throw();
            return outcome;
        }

        private static Outcome CleanHere(IEnumerable<string> handlers, string volume, Logger log)
        {
            var outcome = new Outcome();
            using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var caches = hklm.OpenSubKey(CachesKey))
            {
                if (caches == null) throw new ToolException("No Disk Cleanup handlers are registered.");
                var present = caches.GetSubKeyNames();
                var names = new List<string>();
                foreach (var handler in handlers)
                {
                    var name = present.FirstOrDefault(p => string.Equals(p, handler, StringComparison.OrdinalIgnoreCase));
                    if (name == null) outcome.Missing.Add(handler);
                    else names.Add(name);
                }
                for (int i = 0; i < names.Count; i++)
                {
                    if (Cancellation.Requested) throw new OperationCanceledException("Cancelled.");
                    // Some cleaners read their settings from, and note what they did in, their own key.
                    try
                    {
                        RegistryKey key = null;
                        try
                        {
                            key = caches.OpenSubKey(names[i], writable: true);
                        }
                        catch (Exception ex) when (ex is System.Security.SecurityException || ex is UnauthorizedAccessException)
                        {
                            key = caches.OpenSubKey(names[i], writable: false);
                        }
                        using (key)
                            CleanOne(key, names[i], volume, new Share(i, names.Count), outcome, log);
                    }
                    catch (Exception ex) when (ex is System.Security.SecurityException || ex is UnauthorizedAccessException)
                    {
                        outcome.Failed.Add($"{names[i]} ({ex.Message})");
                    }
                }
            }
            return outcome;
        }

        private static void CleanOne(RegistryKey key, string name, string volume, Share share, Outcome outcome, Logger log)
        {
            if (!Guid.TryParse(key?.GetValue("") as string, out var clsid))
            {
                outcome.Failed.Add(name + " (no cleaner registered)");
                return;
            }
            object instance = null;
            try
            {
                instance = Activator.CreateInstance(Type.GetTypeFromCLSID(clsid, throwOnError: true));
                var handle = key.Handle.DangerousGetHandle();
                uint flags = UserConsentObtained;
                IntPtr display, description, button = IntPtr.Zero;
                int hr = instance is IEmptyVolumeCache2 cache2
                    ? cache2.InitializeEx(handle, volume, name, out display, out description, out button, ref flags)
                    : ((IEmptyVolumeCache)instance).Initialize(handle, volume, out display, out description, ref flags);
                var label = Take(display) ?? name;
                Take(description);
                Take(button);
                if (hr == SFalse)
                {
                    log.Detail($"  {label}: nothing to clean");
                    return;
                }
                if (hr < 0)
                {
                    outcome.Failed.Add($"{label} (0x{hr:X8})");
                    return;
                }

                var cache = (IEmptyVolumeCache)instance;
                var progress = new VolumeCacheProgress("Cleaning: " + label, share);
                Ui.Progress("Cleaning: " + label, share.Percent(0));
                hr = cache.GetSpaceUsed(out var used, progress);
                if (hr == EAbort) throw new OperationCanceledException("Cancelled.");
                if (hr < 0)
                {
                    outcome.Failed.Add($"{label} (0x{hr:X8})");
                    cache.Deactivate(out _);
                    return;
                }
                if (used == 0)
                {
                    log.Detail($"  {label}: nothing to clean");
                    cache.Deactivate(out _);
                    return;
                }
                hr = cache.Purge(used, progress);
                if (hr == EAbort) throw new OperationCanceledException("Cancelled.");
                cache.Deactivate(out _);
                if (hr < 0) outcome.Failed.Add($"{label} (0x{hr:X8})");
                else
                {
                    outcome.Cleaned.Add(label);
                    log.Detail($"  {label}: {Text.Gb((long)Math.Min(used, long.MaxValue))} cleaned");
                }
            }
            catch (Exception ex) when (ex is COMException || ex is InvalidCastException || ex is TypeLoadException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
            {
                outcome.Failed.Add($"{name} ({ex.Message})");
            }
            finally
            {
                if (instance != null && Marshal.IsComObject(instance)) Marshal.FinalReleaseComObject(instance);
            }
        }

        /// <summary>
        /// One cleaner's slice of the whole run's bar, so the bar fills once across all categories instead of once per category.
        /// </summary>
        internal readonly struct Share
        {
            private readonly int _index, _count;

            public Share(int index, int count)
            {
                _index = index;
                _count = Math.Max(1, count);
            }

            public int Percent(int within) => (_index * 100 + Math.Max(0, Math.Min(100, within))) / _count;
        }

        /// <summary>A string a cleaner allocated for us, read and freed.</summary>
        private static string Take(IntPtr text)
        {
            if (text == IntPtr.Zero) return null;
            try { return Marshal.PtrToStringUni(text); }
            finally { Marshal.FreeCoTaskMem(text); }
        }

        [ComImport, Guid("8fce5227-04da-11d1-a004-00805f8abe06"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IEmptyVolumeCache
        {
            [PreserveSig] int Initialize(IntPtr regKey, [MarshalAs(UnmanagedType.LPWStr)] string volume, out IntPtr displayName, out IntPtr description, ref uint flags);
            [PreserveSig] int GetSpaceUsed(out ulong spaceUsed, IEmptyVolumeCacheCallBack callback);
            [PreserveSig] int Purge(ulong spaceToFree, IEmptyVolumeCacheCallBack callback);
            [PreserveSig] int ShowProperties(IntPtr window);
            [PreserveSig] int Deactivate(out uint flags);
        }

        /// <summary>COM interfaces don't inherit in .NET: IEmptyVolumeCache's methods come first, in its order.</summary>
        [ComImport, Guid("02b7e3ba-4db3-11d2-b2d9-00c04f8eec8c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IEmptyVolumeCache2
        {
            [PreserveSig] int Initialize(IntPtr regKey, [MarshalAs(UnmanagedType.LPWStr)] string volume, out IntPtr displayName, out IntPtr description, ref uint flags);
            [PreserveSig] int GetSpaceUsed(out ulong spaceUsed, IEmptyVolumeCacheCallBack callback);
            [PreserveSig] int Purge(ulong spaceToFree, IEmptyVolumeCacheCallBack callback);
            [PreserveSig] int ShowProperties(IntPtr window);
            [PreserveSig] int Deactivate(out uint flags);
            [PreserveSig] int InitializeEx(IntPtr regKey, [MarshalAs(UnmanagedType.LPWStr)] string volume, [MarshalAs(UnmanagedType.LPWStr)] string keyName,
                out IntPtr displayName, out IntPtr description, out IntPtr buttonText, ref uint flags);
        }
    }

    /// <summary>How a cleaner reports what it scans and frees; the cleaner calls it, so it's public and visible to COM.</summary>
    [ComVisible(true), Guid("6e793361-73c6-11d0-8469-00aa00442901"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IEmptyVolumeCacheCallBack
    {
        [PreserveSig] int ScanProgress(ulong spaceUsed, uint flags, [MarshalAs(UnmanagedType.LPWStr)] string status);
        [PreserveSig] int PurgeProgress(ulong spaceFreed, ulong spaceToFree, uint flags, [MarshalAs(UnmanagedType.LPWStr)] string status);
    }

    /// <summary>A cleaner's progress under the step's circle; a cancel asks the cleaner to stop (E_ABORT).</summary>
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public sealed class VolumeCacheProgress : IEmptyVolumeCacheCallBack
    {
        private readonly string _label;
        private readonly VolumeCaches.Share _share;

        internal VolumeCacheProgress(string label, VolumeCaches.Share share)
        {
            _label = label;
            _share = share;
        }

        public int ScanProgress(ulong spaceUsed, uint flags, string status) =>
            Cancellation.Requested ? VolumeCaches.EAbort : 0;

        public int PurgeProgress(ulong spaceFreed, ulong spaceToFree, uint flags, string status)
        {
            if (spaceToFree > 0) Ui.Progress(_label, _share.Percent((int)Math.Min(100, spaceFreed * 100 / spaceToFree)));
            return Cancellation.Requested ? VolumeCaches.EAbort : 0;
        }
    }
}
