using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Security;
using Microsoft.Win32;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>
    /// Where outcomes go: result.json and readiness.json in the work folder, a copy under results\COMPUTERNAME, and a
    /// registry key for ConfigMgr and Intune detection rules. Everything here is best effort and never fails a run.
    /// </summary>
    internal static class Results
    {
        public const string DetectionKey = @"SOFTWARE\MEM.Zone\WindowsUpgradeTool";
        public const string WentBack = "WentBack";
        /// <summary>Where Results keeps every computer's results on this one, unless another place is chosen.</summary>
        public static string DefaultFolder => Path.Combine(Paths.WorkDir, "Results");

        /// <summary>The ISO's result share, else a Results folder next to the exe the tool was started from.</summary>
        /// <param name="lasting">For what the post-upgrade stage writes later, as SYSTEM and after restarts.</param>
        public static string Root(MediaManifest manifest, bool lasting = false) =>
            !string.IsNullOrWhiteSpace(manifest?.ResultShare) ? manifest.ResultShare : StartFolder(lasting);

        /// <summary>
        /// A Results folder next to the exe, or null where it can't be written: the work copy (the finish task records the
        /// start folder in state.json instead), read-only media such as a mounted ISO, and, when <paramref name="lasting"/>,
        /// removable or mapped drives whose letter may not mean the same thing after a restart.
        /// </summary>
        public static string StartFolder(bool lasting = false)
        {
            if (Fs.SamePath(Paths.RunningExe, Paths.ExeCopy)) return null;
            var dir = Path.GetDirectoryName(Paths.RunningExe);
            if (!dir.StartsWith(@"\\", StringComparison.Ordinal))
            {
                var type = new DriveInfo(Path.GetPathRoot(dir)).DriveType;
                bool ok = type == DriveType.Fixed || (!lasting && (type == DriveType.Removable || type == DriveType.Network));
                if (!ok) return null;
            }
            var results = Path.Combine(dir, "Results");
            try
            {
                Directory.CreateDirectory(results);
                return results;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>The folders this run's results and logs were copied to, for the line that says where they are.</summary>
        public static IReadOnlyList<string> Copies
        {
            get { lock (CopiesMade) return CopiesMade.ToList(); }
        }
        private static readonly List<string> CopiesMade = new List<string>();

        public static void NewRun()
        {
            lock (CopiesMade) CopiesMade.Clear();
        }

        public static void Copied(string folder)
        {
            lock (CopiesMade)
                if (!CopiesMade.Contains(folder, StringComparer.OrdinalIgnoreCase)) CopiesMade.Add(folder);
        }

        /// <summary>How this process was started; the stages after the restarts take it from state.json instead.</summary>
        public static string HowStarted()
        {
            if (Resume.Current?.StartedFrom is string before) return before;
            if (Environment.GetEnvironmentVariable(RemoteEvents.Variable) == "1") return StartedFrom.Remote;
            if (!Environment.UserInteractive) return StartedFrom.Unattended;
            if (StickResults.Here() != null) return StartedFrom.Stick;
            return Fs.IsNetworkPath(Paths.RunningExe) ? StartedFrom.Share : StartedFrom.Device;
        }

        public static void Publish(UpgradeResult result, string root, Logger log)
        {
            result.StartedFrom = TryRead<FinishState>(Paths.State)?.StartedFrom ?? HowStarted();
            Directory.CreateDirectory(Paths.WorkDir);
            Json.WriteFile(Paths.Result, result);
            LockFile.Write(result, log);
            log.Info($"Result: {result.Outcome}{(string.IsNullOrEmpty(result.Detail) ? "" : " — " + result.Detail)}");
            Detection(log, key =>
            {
                key.SetValue("Stage", "Finished");
                key.SetValue("Outcome", result.Outcome ?? "");
                key.SetValue("Detail", result.Detail ?? "");
                key.SetValue("Lane", result.Lane ?? "");
                key.SetValue("Target", Targets.FromStored(result.Target).ToString());
                key.SetValue("FinalBuild", result.FinalBuild ?? "");
                key.SetValue("WindowsActivated", result.WindowsActivated ? 1 : 0, RegistryValueKind.DWord);
                key.SetValue("EsuActivated", result.EsuActivated ? 1 : 0, RegistryValueKind.DWord);
                key.SetValue("UpdatedUtc", result.FinishedUtc ?? "");
            });
            Copy(root, result.ComputerName, log, target =>
            {
                // After going back, the previous Windows reports "Failed" or "RolledBack" from its own old state; the operator's
                // record stays.
                var shared = Path.Combine(target, "result.json");
                if ((result.Outcome == "Failed" || result.Outcome == "RolledBack") && TryRead<UpgradeResult>(shared)?.Outcome == WentBack)
                    log.Detail("Keeping the WentBack record in " + target);
                else
                    File.Copy(Paths.Result, shared, true);
                CopyLogs(target);
            });
        }

        /// <summary>The device's logs alone, after a failed compatibility scan: its result is readiness.json.</summary>
        public static void PublishLogs(string root, string computer, Logger log) => Copy(root, computer, log, CopyLogs);

        /// <summary>
        /// The tool's Logs, side by side in the device's folder under their flat names (LogNames): the tool's log, Setup's
        /// setupact.log and setuperr.log, SetupDiagResults.xml. Copies only add and overwrite: after going back, the previous
        /// Windows publishes from its older Logs, which mustn't take the newer Windows' logs off the share.
        /// </summary>
        private static void CopyLogs(string target)
        {
            var logs = Paths.Logs.TrimEnd('\\');
            if (!Directory.Exists(logs)) return;
            foreach (var file in Directory.GetFiles(logs, "*", SearchOption.AllDirectories))
                File.Copy(file, Path.Combine(target, LogNames.Flat(file.Substring(logs.Length + 1))), true);
        }

        /// <summary>The outcome this device last reported to the results location; null when there's none to read.</summary>
        public static UpgradeResult SharedResult(string root, string computer) =>
            string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(computer) ? null : TryRead<UpgradeResult>(Path.Combine(root, computer, "result.json"));

        public static void PublishReadiness(ReadinessResult readiness, string root, Logger log)
        {
            readiness.KeepScan(TryRead<ReadinessResult>(Paths.Readiness));
            readiness.StartedFrom = HowStarted();
            var json = Json.Serialize(readiness);
            if (SystemProbe.IsAdmin())
            {
                Directory.CreateDirectory(Paths.WorkDir);
                File.WriteAllText(Paths.Readiness, json);
                Detection(log, key =>
                {
                    key.SetValue("Readiness", readiness.Ready ? "Ready" : "Blocked");
                    key.SetValue("ReadinessUtc", readiness.CheckedUtc ?? "");
                });
            }
            Copy(root, readiness.ComputerName, log, target =>
            {
                File.WriteAllText(Path.Combine(target, "readiness.json"), json);
                if (File.Exists(log.File) && Path.GetFileName(log.File) == "WindowsUpgradeTool.log") File.Copy(log.File, Path.Combine(target, "WindowsUpgradeTool.log"), true);
            });
        }

        /// <summary>A start that failed before handing over: the key mustn't stay at InProgress. Setup failures already published.</summary>
        public static void MarkNotStarted(Logger log) => Detection(log, key =>
        {
            if ((key.GetValue("Outcome") as string) != "InProgress") return;
            key.SetValue("Stage", "Finished");
            key.SetValue("Outcome", "Failed");
            key.SetValue("Detail", "The upgrade didn't start; see the log.");
            key.SetValue("UpdatedUtc", Json.UtcNow());
        });

        /// <summary>Marks a run in progress, so a "Success" left by an earlier run can't satisfy a detection rule.</summary>
        public static void MarkInProgress(string lane, Target target, Logger log) => Detection(log, key =>
        {
            key.SetValue("Stage", "InProgress");
            key.SetValue("Outcome", "InProgress");
            key.SetValue("Detail", "");
            key.SetValue("Lane", lane);
            // Detection rules tell a Windows 11 deployment's success from an earlier Windows 10 one by this value.
            key.SetValue("Target", target.ToString());
            key.SetValue("UpdatedUtc", Json.UtcNow());
        });

        private static void Detection(Logger log, Action<RegistryKey> write)
        {
            try
            {
                using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (var key = hklm.CreateSubKey(DetectionKey))
                    write(key);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is SecurityException || ex is IOException)
            {
                log.Detail($"Detection key not written: {ex.Message}");
            }
        }

        public const string ProgressFile = "progress.json";

        /// <summary>
        /// Where the upgrade is, for Results while it goes on: progress.json (InProgress, with what it's doing and its
        /// timeline) and the tool's log, in the device's folder. Its result.json, written when it ends, is newer and wins.
        /// </summary>
        /// <param name="root">The results location; the state's own when null.</param>
        /// <param name="toolLog">The tool log to copy beside it; this device's when null.</param>
        public static void PublishProgress(FinishState state, string doing, Logger log, string root = null, string toolLog = null)
        {
            if (state == null) return;
            var progress = new UpgradeResult
            {
                ComputerName = state.ComputerName, Outcome = state.Waiting != null ? "Partial" : "InProgress", Detail = doing, Lane = state.Lane, Target = state.Target,
                SourceBuild = state.SourceBuild > 0 ? state.SourceBuild.ToString() : null, FinalBuild = state.SetupCompleted && state.TargetBuild > 0 ? state.TargetBuild.ToString() : null, StartedUtc = state.StartedUtc, FinishedUtc = Json.UtcNow(), Timeline = state.Timeline,
                StartedFrom = state.StartedFrom, Blocks = state.Blocks,
            };
            Copy(root ?? state.ResultShare, state.ComputerName, log, target =>
            {
                Json.WriteFile(Path.Combine(target, ProgressFile), progress);
                var logFile = toolLog ?? Path.Combine(Paths.Logs, "WindowsUpgradeTool.log");
                if (File.Exists(logFile)) File.Copy(logFile, Path.Combine(target, "WindowsUpgradeTool.log"), true);
            });
        }

        /// <summary>Into the results location, and onto the stick the tool runs from (or the upgrade was started from) as well.</summary>
        private static void Copy(string root, string computer, Logger log, Action<string> write)
        {
            if (string.IsNullOrWhiteSpace(computer)) return;
            foreach (var place in new[] { root, StickResults.Current() }.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.TrimEnd('\\'))
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var target = Path.Combine(place, computer);
                try
                {
                    Directory.CreateDirectory(target);
                    write(target);
                    Copied(target);
                    log.Detail("Copied to " + target);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
                {
                    log.Warn($"Couldn't write to {target}: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// The tool was opened from a stick on a device whose upgrade ended while the stick was out: the stick gets its result
        /// and logs now.
        /// </summary>
        public static void CatchUpStick(Logger log)
        {
            var stick = StickResults.Here();
            var local = new FileInfo(Paths.Result);
            if (stick == null || !local.Exists) return;
            var there = new FileInfo(Path.Combine(stick, Environment.MachineName, "result.json"));
            // FAT keeps times to two seconds.
            if (there.Exists && there.LastWriteTimeUtc.AddSeconds(2) >= local.LastWriteTimeUtc) return;
            Copy(null, Environment.MachineName, log, target =>
            {
                File.Copy(Paths.Result, Path.Combine(target, "result.json"), true);
                if (File.Exists(Paths.Readiness)) File.Copy(Paths.Readiness, Path.Combine(target, "readiness.json"), true);
                CopyLogs(target);
            });
        }

        private static readonly string[] Records = { "result.json", "readiness.json", ProgressFile };

        /// <summary>A device's folder in a results location: it holds one of its records, or nothing yet.</summary>
        public static bool IsDeviceFolder(string folder) =>
            Records.Any(r => File.Exists(Path.Combine(folder, r))) || !Directory.EnumerateFileSystemEntries(folder).Any();

        /// <summary>Whether the device's upgrade was going on a short while ago, by what it last reported to <paramref name="root"/>.</summary>
        public static bool RestartLikely(string root, string computer)
        {
            if (string.IsNullOrWhiteSpace(root)) return false;
            var folder = Path.Combine(root, computer);
            return FleetResults.RestartLikely(TryRead<UpgradeResult>(Path.Combine(folder, ProgressFile)), TryRead<UpgradeResult>(Path.Combine(folder, "result.json")), DateTime.UtcNow);
        }

        /// <summary>Deletes a computer's results and logs from a results location. What the computer keeps itself stays.</summary>
        public static void Delete(string root, string computer)
        {
            var record = Path.Combine(root, DeletedDevices.FileName);
            var deleted = TryRead<DeletedDevices>(record) ?? new DeletedDevices();
            deleted.Add(computer, DateTime.UtcNow);
            Json.WriteFileAtomic(record, deleted);
            var folder = Path.Combine(root, computer);
            // A link's own entry goes, not what it points to.
            Directory.Delete(folder, (File.GetAttributes(folder) & FileAttributes.ReparsePoint) == 0);
        }

        /// <summary>Another results location from now on: the devices listed so far come along, and those deleted stay deleted. Returns how many were added or updated.</summary>
        public static int Move(string from, string to, Logger log)
        {
            if (TryRead<DeletedDevices>(Path.Combine(from, DeletedDevices.FileName)) is DeletedDevices before)
            {
                if (Fs.SamePath(to, DefaultFolder)) Fs.EnsureSecureDir(Paths.WorkDir);
                Directory.CreateDirectory(to);
                var record = Path.Combine(to, DeletedDevices.FileName);
                var deleted = TryRead<DeletedDevices>(record) ?? new DeletedDevices();
                deleted.Take(before);
                Json.WriteFileAtomic(record, deleted);
            }
            return Merge(from, to, log);
        }

        /// <summary>
        /// Adds the devices of another results folder (a stick's, another computer's) to this one. Where both have a device,
        /// the newer report wins. Returns how many were added or updated.
        /// </summary>
        public static int Merge(string from, string to, Logger log)
        {
            int added = 0;
            if (Fs.SamePath(to, DefaultFolder)) Fs.EnsureSecureDir(Paths.WorkDir);
            var there = Directory.Exists(to) ? Read(to).ToDictionary(d => d.Computer, d => d.UpdatedUtc, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, DateTime?>(StringComparer.OrdinalIgnoreCase);
            var deleted = TryRead<DeletedDevices>(Path.Combine(to, DeletedDevices.FileName)) ?? new DeletedDevices();
            foreach (var device in Read(from))
            {
                if (there.TryGetValue(device.Computer, out var known) && known >= device.UpdatedUtc) continue;
                if (deleted.Covers(device.Computer, device.UpdatedUtc)) continue;
                var source = new DirectoryInfo(Path.Combine(from, device.Computer));
                if ((source.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                var target = Path.Combine(to, device.Computer);
                Directory.CreateDirectory(target);
                Fs.RefuseLink(target);
                // The records last: a copy that's cut short isn't taken for a complete one the next time.
                foreach (var file in source.GetFiles().Where(f => (f.Attributes & FileAttributes.ReparsePoint) == 0).OrderBy(f => Records.Contains(f.Name, StringComparer.OrdinalIgnoreCase)))
                {
                    var copy = Path.Combine(target, file.Name);
                    Fs.RefuseLink(copy);
                    file.CopyTo(copy, true);
                }
                added++;
                log.Info($"{device.Computer}: {device.Label}, added from {from}");
            }
            return added;
        }

        /// <summary>
        /// One line per device folder under <paramref name="root"/>. The files come from every device writing to the share,
        /// so each one is read defensively and a bad one only affects its own line.
        /// </summary>
        public static List<DeviceStatus> Read(string root)
        {
            var devices = new List<DeviceStatus>();
            var pending = Pending.Read();
            foreach (var folder in new DirectoryInfo(root).EnumerateDirectories())
            {
                var result = TryRead<UpgradeResult>(Path.Combine(folder.FullName, "result.json"));
                var readiness = TryRead<ReadinessResult>(Path.Combine(folder.FullName, "readiness.json"));
                var progress = TryRead<UpgradeResult>(Path.Combine(folder.FullName, ProgressFile));
                if (result == null && readiness == null && progress == null) continue;
                devices.Add(FleetResults.Of(folder.Name, result, readiness, progress, pending.Overdue(folder.Name, DateTime.UtcNow)));
            }
            return devices.OrderBy(d => d.Computer, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static T TryRead<T>(string path) where T : class
        {
            try
            {
                var file = new FileInfo(path);
                return file.Exists && file.Length <= 1024 * 1024 ? Json.ReadFile<T>(path) : null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException || ex is InvalidCastException)
            {
                return null;
            }
        }
    }
}
