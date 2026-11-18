using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace Win10Upgrade.Platform
{
    /// <summary>One .zip with what a failed upgrade is diagnosed from: Setup's and SetupDiag's logs, the tool's log and records.</summary>
    internal static class LogBundle
    {
        /// <summary>This device: the tool's work folder plus Setup's live logs, which may still be in use.</summary>
        public static void ExportThisDevice(string zipPath, Logger log)
        {
            var sources = new List<KeyValuePair<string, string>>
            {
                Entry("Tool", Paths.Logs),
                Entry(@"Setup\Panther", Path.Combine(Paths.WindowsBt, @"Sources\Panther")),
                Entry(@"Setup\Rollback", Path.Combine(Paths.WindowsBt, @"Sources\Rollback")),
                Entry(@"Windows\Panther", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Panther")),
                Entry("SetupDiag", Paths.SetupDiagResults),
            };
            foreach (var record in new[] { Paths.Result, Paths.State, Paths.Readiness, Paths.Lock })
                sources.Add(Entry("Records", record));
            Write(zipPath, sources, log);
        }

        /// <summary>A device's folder in the results location, as it reported it.</summary>
        public static void ExportFolder(string folder, string zipPath, Logger log) =>
            Write(zipPath, new List<KeyValuePair<string, string>> { Entry(Path.GetFileName(folder.TrimEnd('\\')), folder) }, log);

        private static KeyValuePair<string, string> Entry(string name, string path) => new KeyValuePair<string, string>(name, path);

        private static void Write(string zipPath, IEnumerable<KeyValuePair<string, string>> sources, Logger log)
        {
            var partial = zipPath + ".partial";
            int added = 0;
            try
            {
            using (var stream = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                foreach (var source in sources)
                {
                    var files = File.Exists(source.Value) ? new List<string> { source.Value } : FilesUnder(source.Value, log);
                    foreach (var file in files)
                    {
                        var relative = File.Exists(source.Value) ? Path.GetFileName(file) : file.Substring(source.Value.TrimEnd('\\').Length + 1);
                        try
                        {
                            // Setup and the tool may still be writing: read what's there.
                            using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                            using (var output = zip.CreateEntry(Path.Combine(source.Key, relative).Replace('\\', '/'), CompressionLevel.Optimal).Open())
                                input.CopyTo(output);
                            added++;
                        }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                        {
                            log.Detail($"Not in the bundle: {file} ({ex.Message})");
                        }
                    }
                }
            }
            if (File.Exists(zipPath)) File.Delete(zipPath);
            File.Move(partial, zipPath);
            }
            finally
            {
                if (File.Exists(partial)) File.Delete(partial);
            }
            log.Success($"{added} log file(s) saved to {zipPath}");
        }

        /// <summary>Every file under <paramref name="folder"/>, skipping (and noting) folders that can't be listed.</summary>
        private static List<string> FilesUnder(string folder, Logger log)
        {
            var files = new List<string>();
            if (!Directory.Exists(folder)) return files;
            var pending = new Stack<string>();
            pending.Push(folder);
            while (pending.Count > 0)
            {
                var dir = pending.Pop();
                try
                {
                    files.AddRange(Directory.GetFiles(dir));
                    foreach (var sub in Directory.GetDirectories(dir)) pending.Push(sub);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    log.Detail($"Not in the bundle: {dir} ({ex.Message})");
                }
            }
            return files;
        }

        /// <summary>The logs the window offers to show, newest of each kind, from a device's log folder (local or on the share).</summary>
        public static List<KeyValuePair<string, string>> Viewable(IEnumerable<string> folders)
        {
            var files = new List<FileInfo>();
            foreach (var folder in folders.Where(Directory.Exists))
            {
                try
                {
                    files.AddRange(Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(f => new FileInfo(f)));
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // Setup's folders hold files only SYSTEM may list; show what can be read.
                }
            }
            var shown = new List<KeyValuePair<string, string>>();
            foreach (var kind in new[] { new[] { "SetupDiag summary", "SetupDiagResults.xml" }, new[] { "setupact.log", "setupact.log" },
                         new[] { "setuperr.log", "setuperr.log" }, new[] { "Tool log", "WindowsUpgradeTool.log" } })
            {
                var newest = files.Where(f => f.Name.Equals(kind[1], StringComparison.OrdinalIgnoreCase)).OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
                if (newest != null) shown.Add(new KeyValuePair<string, string>(kind[0], newest.FullName));
            }
            return shown;
        }

        /// <summary>The end of a log, for the window; logs grow to many megabytes.</summary>
        public static string Tail(string path, int maxBytes = 64 * 1024)
        {
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (input.Length > maxBytes) input.Seek(-maxBytes, SeekOrigin.End);
                using (var reader = new StreamReader(input, detectEncodingFromByteOrderMarks: true))
                    return reader.ReadToEnd();
            }
        }
    }
}
