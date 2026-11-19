using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>
    /// Windows' own ISO writer (the IMAPI2 file system image), for when the ADK's oscdimg.exe isn't installed: UDF 1.02
    /// like oscdimg -u2 -udfver102, bootable on BIOS (etfsboot.com) and UEFI (efisys.bin). It has no boot order file,
    /// which only a DVD of an image over 4.5 GB needs; USB sticks, VMs and the tool's own copies don't.
    /// </summary>
    internal static class IsoWriter
    {
        private const int FileSystemUdf = 4;
        private const int UdfRevision102 = 0x102;
        private const int PlatformX86 = 0;
        private const int PlatformEfi = 0xEF;
        private const int EmulationNone = 0;
        private const uint ReadShareDenyNone = 0x40;

        public static void Write(string media, string isoPath, string label, string biosBoot, string uefiBoot, Logger log)
        {
            log.Info("Writing the ISO with Windows' own image writer…");
            var com = new List<object>();
            object Keep(object o)
            {
                if (o != null && Marshal.IsComObject(o)) com.Add(o);
                return o;
            }
            try
            {
                var image = Keep(Create("IMAPI2FS.MsftFileSystemImage"));
                Set(image, "FileSystemsToCreate", FileSystemUdf);
                Set(image, "UDFRevision", UdfRevision102);
                // No size limit: the default is a CD's.
                Set(image, "FreeMediaBlocks", 0);
                Set(image, "VolumeName", label);
                var boot = new List<object>();
                if (biosBoot != null) boot.Add(BootOptions(biosBoot, PlatformX86, Keep));
                if (uefiBoot != null) boot.Add(BootOptions(uefiBoot, PlatformEfi, Keep));
                if (boot.Count == 1) Set(image, "BootImageOptions", boot[0]);
                else if (boot.Count > 1) Set(image, "BootImageOptionsArray", boot.ToArray());
                Call(Keep(Get(image, "Root")), "AddTree", media, false);
                var result = Keep(Call(image, "CreateResultImage"));
                var stream = (IStream)Keep(Get(result, "ImageStream"));
                long total = Convert.ToInt64(Get(result, "TotalBlocks")) * Convert.ToInt64(Get(result, "BlockSize"));
                Copy(stream, isoPath, total);
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                Fs.DeleteFileIfExists(isoPath);
                throw new ToolException("Windows' image writer couldn't write the ISO: " + ex.InnerException.Message, ex.InnerException);
            }
            catch (Exception ex) when (ex is COMException || ex is InvalidCastException || ex is IOException || ex is UnauthorizedAccessException)
            {
                Fs.DeleteFileIfExists(isoPath);
                throw new ToolException("Windows' image writer couldn't write the ISO: " + ex.Message, ex);
            }
            finally
            {
                // Released now, not at a later collection: until then the media's and the boot files stay open.
                foreach (var o in com) Marshal.FinalReleaseComObject(o);
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }

        private static object BootOptions(string file, int platform, Func<object, object> keep)
        {
            var options = keep(Create("IMAPI2FS.BootOptions"));
            Set(options, "PlatformId", platform);
            Set(options, "Emulation", EmulationNone);
            Set(options, "Manufacturer", "Microsoft Corporation");
            Call(options, "AssignBootImage", keep(SHCreateStreamOnFileEx(file, ReadShareDenyNone, 0, false, null)));
            return options;
        }

        private static void Copy(IStream image, string isoPath, long total)
        {
            var buffer = new byte[1 << 20];
            var read = Marshal.AllocCoTaskMem(sizeof(int));
            try
            {
                using (var output = new FileStream(isoPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                {
                    long done = 0;
                    int last = -1;
                    while (true)
                    {
                        Cancellation.ThrowIfRequested();
                        image.Read(buffer, buffer.Length, read);
                        int count = Marshal.ReadInt32(read);
                        if (count <= 0) break;
                        output.Write(buffer, 0, count);
                        done += count;
                        int percent = total > 0 ? (int)Math.Min(100, done * 100 / total) : 0;
                        if (percent != last) Ui.Progress("Writing the ISO", last = percent);
                    }
                }
            }
            finally
            {
                Marshal.FreeCoTaskMem(read);
            }
            Ui.EndProgress();
        }

        private static object Create(string progId)
        {
            var type = Type.GetTypeFromProgID(progId) ?? throw new ToolException($"Windows' image writer ({progId}) isn't available on this PC.");
            return Activator.CreateInstance(type);
        }

        private static object Get(object target, string name) => target.GetType().InvokeMember(name, BindingFlags.GetProperty, null, target, null);

        private static void Set(object target, string name, object value) =>
            target.GetType().InvokeMember(name, BindingFlags.SetProperty, null, target, new[] { value });

        private static object Call(object target, string name, params object[] args) =>
            target.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, target, args);

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        private static extern IStream SHCreateStreamOnFileEx(string file, uint mode, uint attributes, bool create, IStream template);
    }
}
