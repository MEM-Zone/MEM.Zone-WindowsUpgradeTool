using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Security;
using Microsoft.Win32;
using Win10Upgrade.Core;

namespace Win10Upgrade.Platform
{
    /// <summary>
    /// Where outcomes go: result.json and readiness.json in the work folder, a copy under results\COMPUTERNAME, and a
    /// registry key for ConfigMgr and Intune detection rules. Everything here is best effort and never fails a run.
    /// </summary>
    internal static class Results
    {
        public const string DetectionKey = @"SOFTWARE\MEM.Zone\Win10Upgrade";
        public const string WentBack = "WentBack";

        /// <summary>The ISO's result share, else a Results folder next to the exe the tool was started from.</summary>
        public static string Root(MediaManifest manifest) => !string.IsNullOrWhiteSpace(manifest?.ResultShare) ? manifest.ResultShare : StartFolder();

        /// <summary>Null when running from the work copy (the finish task): it records the start folder in state.json instead.</summary>
        public static string StartFolder() =>
            Fs.SamePath(Paths.RunningExe, Paths.ExeCopy) ? null : Path.Combine(Path.GetDirectoryName(Paths.RunningExe), "Results");

        public static void Publish(UpgradeResult result, string root, Logger log)
        {
            Directory.CreateDirectory(Paths.WorkDir);
            Json.WriteFile(Paths.Result, result);
            log.Info($"Result: {result.Outcome}{(string.IsNullOrEmpty(result.Detail) ? "" : " — " + result.Detail)}");
            Detection(log, key =>
            {
                key.SetValue("Stage", "Finished");
                key.SetValue("Outcome", result.Outcome ?? "");
                key.SetValue("Detail", result.Detail ?? "");
                key.SetValue("Lane", result.Lane ?? "");
                key.SetValue("FinalBuild", result.FinalBuild ?? "");
                key.SetValue("WindowsActivated", result.WindowsActivated ? 1 : 0, RegistryValueKind.DWord);
                key.SetValue("EsuActivated", result.EsuActivated ? 1 : 0, RegistryValueKind.DWord);
                key.SetValue("UpdatedUtc", result.FinishedUtc ?? "");
            });
            Copy(root, result.ComputerName, log, target =>
            {
                // After going back, the previous Windows reports "Failed" from its own old state; the operator's record stays.
                var shared = Path.Combine(target, "result.json");
                if (result.Outcome == "Failed" && TryRead<UpgradeResult>(shared)?.Outcome == WentBack)
                    log.Detail("Keeping the WentBack record in " + target);
                else
                    File.Copy(Paths.Result, shared, true);
                if (Directory.Exists(Paths.Logs)) Fs.CopyDirectory(Paths.Logs, Path.Combine(target, "Logs"));
            });
        }

        public static void PublishReadiness(ReadinessResult readiness, string root, Logger log)
        {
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
            Copy(root, readiness.ComputerName, log, target => File.WriteAllText(Path.Combine(target, "readiness.json"), json));
        }

        /// <summary>Marks a run in progress, so a "Success" left by an earlier run can't satisfy a detection rule.</summary>
        public static void MarkInProgress(string lane, Logger log) => Detection(log, key =>
        {
            key.SetValue("Stage", "InProgress");
            key.SetValue("Outcome", "InProgress");
            key.SetValue("Detail", "");
            key.SetValue("Lane", lane);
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

        private static void Copy(string root, string computer, Logger log, Action<string> write)
        {
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(computer)) return;
            var target = Path.Combine(root, computer);
            try
            {
                Directory.CreateDirectory(target);
                write(target);
                log.Detail("Copied to " + target);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                log.Warn($"Couldn't write to {target}: {ex.Message}");
            }
        }

        /// <summary>
        /// One line per device folder under <paramref name="root"/>. The files come from every device writing to the share,
        /// so each one is read defensively and a bad one only affects its own line.
        /// </summary>
        public static List<DeviceStatus> Read(string root)
        {
            var devices = new List<DeviceStatus>();
            foreach (var folder in new DirectoryInfo(root).EnumerateDirectories())
            {
                var result = TryRead<UpgradeResult>(Path.Combine(folder.FullName, "result.json"));
                var readiness = TryRead<ReadinessResult>(Path.Combine(folder.FullName, "readiness.json"));
                if (result == null && readiness == null) continue;
                devices.Add(FleetResults.Of(folder.Name, result, readiness));
            }
            return devices.OrderBy(d => d.Computer, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static T TryRead<T>(string path) where T : class
        {
            try
            {
                return File.Exists(path) ? Json.ReadFile<T>(path) : null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException || ex is InvalidCastException)
            {
                return null;
            }
        }
    }
}
