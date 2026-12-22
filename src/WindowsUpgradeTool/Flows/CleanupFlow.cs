using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Flows
{
    /// <summary>
    /// Frees space before an upgrade: a port of Start-WindowsCleanup's Windows 10 "Recommended" profile, in its order.
    /// A failed step is recorded and the next one still runs. Shadow copies, /ResetBase and Windows.old are not touched.
    /// </summary>
    internal static class CleanupFlow
    {
        internal sealed class StepResult
        {
            public string Status { get; set; }
            public string Detail { get; set; }
        }

        internal const string Completed = "Completed", Skipped = "Skipped", Failed = "Failed";

        private static readonly string[] PendingRebootKeys =
        {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending",
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootInProgress",
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired",
        };

        /// <summary>What the last cleanup freed on all fixed drives together, for the window's outcome; null before one ends.</summary>
        internal static long? Freed { get; private set; }

        public static int Run(Logger log) => Run(log, includeRollback: false);

        public static int Run(Options o, Logger log) => Run(log, includeRollback: o?.IncludeRollback == true);

        public static int Run(Logger log, bool includeRollback)
        {
            Freed = null;
            if (!SystemProbe.IsAdmin())
            {
                log.Error("cleanup needs an elevated prompt.");
                return ExitCode.Blocked;
            }
            // Disk Cleanup's setup handlers delete $WINDOWS.~BT: a staged upgrade or its post-upgrade stage would break.
            try
            {
                if (File.Exists(Paths.State) && !Json.ReadFile<FinishState>(Paths.State).Terminal)
                {
                    log.Error("An upgrade started by this tool isn't finished. Restart the device or let the post-upgrade stage finish, then clean up.");
                    return ExitCode.Blocked;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.Serialization.SerializationException)
            {
                log.Error("An upgrade started by this tool has an unreadable state.json. Run 'WindowsUpgradeTool unlock' if nothing is running.");
                return ExitCode.Blocked;
            }
            UpgradeFlow.ClearPreflightCache();
            // A local copy of a share ISO from an earlier check (5+ GB) and any leftover ESU downloads.
            try
            {
                Fs.DeleteDirectoryIfExists(Paths.MediaCache);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                log.Warn("Couldn't clear cached media: " + ex.Message);
            }
            try
            {
                Fs.DeleteDirectoryIfExists(Paths.EsuDownload);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                log.Warn("Couldn't clear cached ESU downloads: " + ex.Message);
            }

            var before = FixedVolumes();
            if (includeRollback && ConfirmFlow.RollbackPresent)
            {
                log.Info("Post-install cleanup: removing rollback files (Windows.old)…");
                if (ConfirmFlow.RemoveRollback(log)) log.Success("Rollback files removed.");
                else log.Warn(@"C:\Windows.old is still there; see the log.");
            }
            bool rebootRequired = RunSteps(log, storeSteps: true, asSteps: true, out var completed, includeRollback: includeRollback);
            if (completed) RepairFlow.CleanedUp(log);
            long freed = 0;
            foreach (var after in FixedVolumes())
            {
                if (!before.TryGetValue(after.Key, out var free)) continue;
                log.Info($"{after.Key} {Text.Gb(after.Value)} free, reclaimed {Text.Gb(after.Value - free)}");
                freed += after.Value - free;
            }
            Freed = Math.Max(0, freed);
            if (rebootRequired)
            {
                log.Warn("Component store changes apply after a restart. Restart before upgrading.");
                return ExitCode.RestartRequired;
            }
            return ExitCode.Ok;
        }

        /// <summary>
        /// The cleanup's steps, each optional: one that fails is a warning and the next still runs. The repair before Setup
        /// runs them as lines of its own step, before its scans and without the store's repair and cleanup, which follow its
        /// store scan. Whether a restart is needed.
        /// </summary>
        internal static bool RunSteps(Logger log, bool storeSteps, bool asSteps, out bool completed, bool includeRollback = false)
        {
            bool rollbackPresent = !includeRollback && ConfirmFlow.RollbackPresent;
            if (rollbackPresent)
                log.Info("Windows.old is present: the rollback files stay until the upgrade is confirmed ('WindowsUpgradeTool confirm' or the Status tab).");

            bool rebootRequired = false;
            var steps = new List<KeyValuePair<string, Func<StepResult>>>();
            if (storeSteps)
                steps.Add(Step("Component store repair", () =>
                {
                    var problem = RepairSourceProblem(log);
                    return problem == null
                        ? Dism("/RestoreHealth", "Component store repair", log, ref rebootRequired)
                        : new StepResult { Status = Skipped, Detail = "Repair needs Windows Update: " + problem };
                }));
            steps.Add(Step("Disk Cleanup", () => VolumeCache(CleanupRules.HandlersFor(rollbackPresent), log)));
            steps.Add(Step("Windows Update download cache", () => UpdateCache(log)));
            if (storeSteps) steps.Add(Step(ComponentCleanupStep, () => ComponentCleanup(log, ref rebootRequired)));
            steps.Add(Step("ConfigMgr cache", () => CcmCache(log)));

            // Every step is optional maintenance: one that doesn't complete is a warning, never the run's result.
            int incomplete = 0;
            using (new KeepAwake())
            {
                for (int i = 0; i < steps.Count; i++)
                {
                    if (asSteps) log.Step($"{steps[i].Key} ({i + 1}/{steps.Count})");
                    else
                    {
                        // A part of the caller's step: its ring moves on and its line says which.
                        log.Info(steps[i].Key + "…");
                        Ui.Part(steps[i].Key);
                    }
                    StepResult result;
                    try
                    {
                        result = steps[i].Value();
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException))
                    {
                        // Recoverable by design: the remaining steps still run, as in Start-WindowsCleanup.
                        log.Detail(ex.ToString());
                        result = new StepResult { Status = Failed, Detail = ex.Message };
                    }
                    if (result.Status == Failed) { incomplete++; log.Warn("  Didn't complete: " + result.Detail); }
                    else if (result.Status == Skipped) log.Warn("  Skipped: " + result.Detail);
                    else log.Success("  " + result.Detail);
                }
            }
            if (incomplete > 0) log.Warn((incomplete == 1 ? "One step" : $"{incomplete} steps") + " didn't complete; the others ran. Details are in the log.");
            completed = incomplete == 0 && !rebootRequired;
            return rebootRequired;
        }

        internal const string ComponentCleanupStep = "Component store cleanup";

        /// <summary>DISM /StartComponentCleanup; a damaged store or a pending restart makes it fail, so it follows both.</summary>
        internal static StepResult ComponentCleanup(Logger log, ref bool rebootRequired)
        {
            if (!RebootPending()) return Dism("/StartComponentCleanup", ComponentCleanupStep, log, ref rebootRequired);
            rebootRequired = true;
            return new StepResult { Status = Skipped, Detail = "Restart pending, component cleanup would fail. Restart and run again." };
        }

        /// <summary>One cleanup step on its own, as RunSteps reports it. Whether it didn't fail (skipped counts as done, as there).</summary>
        internal static bool RunStep(string name, Func<StepResult> run, Logger log)
        {
            log.Info(name + "…");
            Ui.Part(name);
            StepResult result;
            try
            {
                result = run();
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                log.Detail(ex.ToString());
                result = new StepResult { Status = Failed, Detail = ex.Message };
            }
            if (result.Status == Failed) log.Warn("  Didn't complete: " + result.Detail);
            else if (result.Status == Skipped) log.Warn("  Skipped: " + result.Detail);
            else log.Success("  " + result.Detail);
            return result.Status != Failed;
        }

        private static KeyValuePair<string, Func<StepResult>> Step(string name, Func<StepResult> run) =>
            new KeyValuePair<string, Func<StepResult>>(name, run);

        private static Dictionary<string, long> FixedVolumes() =>
            DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
                .ToDictionary(d => d.Name.TrimEnd('\\'), d => d.AvailableFreeSpace, StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Why /RestoreHealth can't reach its source, or null. It repairs from Windows Update unless policy gives a local
        /// source; WSUS has no repair content unless policy sends repairs to Windows Update directly.
        /// </summary>
        internal static string RepairSourceProblem(Logger log)
        {
            using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var servicing = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Servicing"))
            using (var au = hklm.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU"))
            {
                if (!string.IsNullOrWhiteSpace(servicing?.GetValue("LocalSourcePath") as string)) return null;
                if (servicing?.GetValue("UseWindowsUpdate") as int? == 2) return "policy doesn't allow Windows Update as a repair source";
                if (au?.GetValue("UseWUServer") as int? == 1 && servicing?.GetValue("RepairContentServerSource") as int? != 2)
                    return "the device uses WSUS, which has no repair content, and repairs aren't allowed to go to Windows Update";
            }
            return Network.HttpReachable("https://fe3.delivery.mp.microsoft.com/", log) ? null : "Windows Update isn't reachable";
        }

        internal static bool RebootPending()
        {
            using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            {
                foreach (var path in PendingRebootKeys)
                    using (var key = hklm.OpenSubKey(path))
                        if (key != null) return true;
            }
            return false;
        }

        #region Component store

        private static StepResult Dism(string operation, string description, Logger log, ref bool rebootRequired)
        {
            var r = DismWithBoost("/Online /Cleanup-Image " + operation, log);
            switch (r.Code)
            {
                case 0:
                    return new StepResult { Status = Completed, Detail = description + " completed" };
                case 3010:
                    rebootRequired = true;
                    return new StepResult { Status = Completed, Detail = description + " completed, restart required" };
                default:
                    var dismLog = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Logs\DISM\dism.log");
                    return new StepResult { Status = Failed, Detail = $"DISM exited with {r.Hex}, see {dismLog}" };
            }
        }

        /// <summary>Runs DISM and raises TiWorker.exe to High priority once it appears; gives up after two minutes.</summary>
        private static ProcResult DismWithBoost(string arguments, Logger log)
        {
            using (var stop = new CancellationTokenSource())
            {
                var boost = Task.Run(() => BoostWorker(stop.Token, log));
                try
                {
                    return Proc.Dism(arguments, log);
                }
                finally
                {
                    stop.Cancel();
                    boost.Wait();
                }
            }
        }

        private static void BoostWorker(CancellationToken stop, Logger log)
        {
            var deadline = DateTime.UtcNow.AddSeconds(120);
            while (!stop.IsCancellationRequested && DateTime.UtcNow < deadline)
            {
                var workers = Process.GetProcessesByName("TiWorker");
                try
                {
                    foreach (var worker in workers)
                    {
                        try
                        {
                            worker.PriorityClass = ProcessPriorityClass.High;
                            log.Detail($"TiWorker (PID {worker.Id}) raised to High priority");
                        }
                        catch (Exception ex) when (ex is Win32Exception || ex is InvalidOperationException)
                        {
                            log.Detail($"Couldn't raise TiWorker (PID {worker.Id}): {ex.Message}");
                        }
                    }
                    if (workers.Length > 0) return;
                }
                finally
                {
                    foreach (var worker in workers) worker.Dispose();
                }
                stop.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
            }
        }

        #endregion

        #region Disk Cleanup

        /// <summary>
        /// Runs Disk Cleanup's own cleaners for <paramref name="handlers"/> on the system drive, inside the tool: no Disk
        /// Cleanup window, each category under the step's circle. Categories this Windows doesn't have are skipped.
        /// </summary>
        internal static StepResult VolumeCache(string[] handlers, Logger log)
        {
            VolumeCaches.Outcome outcome;
            try
            {
                outcome = VolumeCaches.Clean(handlers, Paths.SystemDriveRoot, log);
            }
            catch (ToolException ex)
            {
                return new StepResult { Status = Failed, Detail = ex.Message };
            }
            if (outcome.Missing.Count > 0) log.Detail("Disk Cleanup categories not on this Windows, skipped: " + string.Join(", ", outcome.Missing));
            foreach (var failed in outcome.Failed) log.Warn("Disk Cleanup couldn't clean " + failed + ".");
            if (outcome.Cleaned.Count == 0 && outcome.Failed.Count > 0)
                return new StepResult { Status = Failed, Detail = $"{outcome.Failed.Count} categor{(outcome.Failed.Count == 1 ? "y" : "ies")} failed" };
            return new StepResult
            {
                Status = Completed,
                Detail = outcome.Cleaned.Count == 0 ? "nothing to clean" : $"{outcome.Cleaned.Count} categor{(outcome.Cleaned.Count == 1 ? "y" : "ies")} cleaned",
            };
        }

        /// <summary>
        /// Disk Cleanup itself (cleanmgr /sagerun, its own window), for when the tool's own run of its cleaners left
        /// something behind: deleting the previous Windows mustn't hinge on them alone. Enables only the given handlers for
        /// one sageset profile, cleared from every handler before and after, so a leftover flag can't re-enable Recycle Bin.
        /// </summary>
        internal static StepResult DiskCleanupProgram(string[] handlers, Logger log)
        {
            var cleanmgr = Path.Combine(Paths.System32, "cleanmgr.exe");
            if (!File.Exists(cleanmgr)) return new StepResult { Status = Failed, Detail = "cleanmgr.exe not found" };
            var flag = CleanupRules.StateFlagsName(CleanupRules.SageSet);

            using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var caches = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches", writable: true))
            {
                if (caches == null) return new StepResult { Status = Failed, Detail = "No Disk Cleanup handlers registered" };
                var present = caches.GetSubKeyNames();
                ClearProfile(caches, present, flag);
                try
                {
                    var enabled = new List<string>();
                    var missing = new List<string>();
                    foreach (var handler in handlers)
                    {
                        var name = present.FirstOrDefault(p => string.Equals(p, handler, StringComparison.OrdinalIgnoreCase));
                        if (name == null) { missing.Add(handler); continue; }
                        using (var key = caches.OpenSubKey(name, writable: true)) key.SetValue(flag, 2, RegistryValueKind.DWord);
                        enabled.Add(handler);
                    }
                    if (missing.Count > 0) log.Detail("Disk Cleanup handlers not on this build, skipped: " + string.Join(", ", missing));
                    if (enabled.Count == 0) return new StepResult { Status = Failed, Detail = "None of the Disk Cleanup handlers exist on this system" };
                    log.Detail("Disk Cleanup handlers: " + string.Join(", ", enabled));

                    // Disk Cleanup shows its own progress window, as Start-WindowsCleanup's does: it needs no input.
                    int exitCode;
                    using (var p = Process.Start(new ProcessStartInfo(cleanmgr, "/sagerun:" + CleanupRules.SageSet) { UseShellExecute = false }))
                    {
                        WaitOrCancel(p);
                        exitCode = p.ExitCode;
                    }
                    // cleanmgr can hand off to a second instance and return early.
                    foreach (var other in Process.GetProcessesByName("cleanmgr"))
                        using (other) WaitOrCancel(other);
                    if (exitCode != 0) return new StepResult { Status = Failed, Detail = $"cleanmgr.exe exited with {exitCode}." };
                    return new StepResult { Status = Completed, Detail = $"{enabled.Count} handler(s) run" };
                }
                finally
                {
                    // Never leave the profile behind for a later manual /sagerun.
                    ClearProfile(caches, present, flag);
                }
            }
        }

        /// <summary>Disk Cleanup only deletes cache files, so stopping it is safe; the finally block clears its profile.</summary>
        private static void WaitOrCancel(Process p)
        {
            while (!p.WaitForExit(500))
            {
                if (!Cancellation.Requested) continue;
                Proc.KillTree(p.Id);
                p.WaitForExit();
                throw new OperationCanceledException("Cancelled.");
            }
        }

        private static void ClearProfile(RegistryKey caches, IEnumerable<string> handlers, string flag)
        {
            foreach (var name in handlers)
                using (var key = caches.OpenSubKey(name, writable: true))
                    key?.DeleteValue(flag, throwOnMissingValue: false);
        }

        #endregion

        #region Windows Update download cache

        /// <summary>
        /// Stops the update orchestrator, the update agent and BITS, empties SoftwareDistribution\Download item by item and
        /// restarts only what it stopped. DataStore is left alone, so the update history survives.
        /// </summary>
        private static StepResult UpdateCache(Logger log)
        {
            var download = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"SoftwareDistribution\Download");
            if (!Directory.Exists(download)) return new StepResult { Status = Skipped, Detail = "Download cache folder not present" };

            var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var service in ServiceController.GetServices())
                using (service) installed.Add(service.ServiceName);
            var stopped = new List<string>();
            try
            {
                foreach (var name in new[] { "usosvc", "wuauserv", "bits" })
                {
                    if (!installed.Contains(name)) continue;
                    using (var service = new ServiceController(name))
                    {
                        if (service.Status != ServiceControllerStatus.Running) continue;
                        try
                        {
                            service.Stop();
                            service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromMinutes(2));
                            stopped.Add(name);
                        }
                        catch (Exception ex) when (ex is InvalidOperationException || ex is System.ServiceProcess.TimeoutException)
                        {
                            log.Warn($"Couldn't stop {name}: {ex.Message}");
                        }
                    }
                }

                int removed = 0, locked = 0;
                foreach (var entry in new DirectoryInfo(download).EnumerateFileSystemInfos())
                {
                    Cancellation.ThrowIfRequested();
                    try
                    {
                        if (entry is DirectoryInfo dir) dir.Delete(true);
                        else entry.Delete();
                        removed++;
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        locked++;
                        log.Detail($"Couldn't remove {entry.FullName}: {ex.Message}");
                    }
                }
                return new StepResult { Status = Completed, Detail = $"{removed} item(s) removed" + (locked > 0 ? $", {locked} in use" : "") };
            }
            finally
            {
                stopped.Reverse();
                foreach (var name in stopped)
                {
                    using (var service = new ServiceController(name))
                    {
                        try { service.Start(); }
                        catch (InvalidOperationException ex) { log.Warn($"Couldn't start {name}: {ex.Message}"); }
                    }
                }
            }
        }

        #endregion

        #region ConfigMgr cache

        /// <summary>
        /// Lets go of what the ConfigMgr client itself would, through its SDK, as Invoke-CCMCacheCleanup does: unreferenced
        /// items past the client's TombStoneDuration, referenced ones past its MaxCacheDuration. Pinned content stays: the
        /// delete isn't forced, and PersistInCache keeps an item too where a client still sets it. A peer cache source keeps
        /// its cache for the devices it serves. Items whose folder is gone and folders the client doesn't list go as well;
        /// files at the cache root (skpswi.dat) stay.
        /// </summary>
        private static StepResult CcmCache(Logger log)
        {
            var type = Type.GetTypeFromProgID("UIResource.UIResourceMgr");
            if (type == null) return new StepResult { Status = Skipped, Detail = "ConfigMgr client not installed" };
            if (PeerCacheSource(log)) return new StepResult { Status = Skipped, Detail = "This device is a peer cache source: its cache serves other devices" };

            object manager = Activator.CreateInstance(type);
            object cacheInfo = null;
            try
            {
                cacheInfo = Invoke(manager, "GetCacheInfo");
                var root = ((Get(cacheInfo, "Location") as string) ?? "").TrimEnd('\\');
                if (root.Length == 0) return new StepResult { Status = Failed, Detail = "ConfigMgr cache location is empty" };
                var tombStone = CleanupRules.CcmMinutes(Get(cacheInfo, "TombStoneDuration"));
                var maxCache = CleanupRules.CcmMinutes(Get(cacheInfo, "MaxCacheDuration"));
                log.Detail($"ConfigMgr cache: {root}, unreferenced items go after {tombStone?.TotalMinutes.ToString() ?? "?"} minutes, referenced after {maxCache?.TotalMinutes.ToString() ?? "?"}");

                var pinned = PersistedLocations(log);
                var elements = CacheElements(cacheInfo);
                int removed = 0, kept = 0, orphans = 0, failed = 0;
                var asked = new List<KeyValuePair<CacheElement, bool>>();
                foreach (var element in elements)
                {
                    Cancellation.ThrowIfRequested();
                    bool gone = !Directory.Exists(element.Location);
                    bool eligible = gone || !pinned.Contains(element.Location)
                        && CleanupRules.CcmEligible(element.ReferenceCount, element.LastReferenced, DateTime.Now, DateTime.UtcNow, tombStone, maxCache);
                    if (!eligible)
                    {
                        kept++;
                        continue;
                    }
                    try
                    {
                        Invoke(cacheInfo, "DeleteCacheElementEx", element.Id, false);
                        asked.Add(new KeyValuePair<CacheElement, bool>(element, gone));
                    }
                    catch (TargetInvocationException ex) when (ex.InnerException is COMException)
                    {
                        failed++;
                        log.Detail($"Couldn't delete cache item {element.ContentId}: {ex.InnerException.Message}");
                    }
                }

                // An unforced delete leaves pinned content in place without saying so: what the client still lists was pinned.
                if (asked.Count > 0)
                {
                    var still = new HashSet<string>(CacheElements(cacheInfo).Select(e => e.Id), StringComparer.OrdinalIgnoreCase);
                    foreach (var pair in asked)
                    {
                        var element = pair.Key;
                        if (still.Contains(element.Id))
                        {
                            kept++;
                            log.Detail($"Kept pinned cache item {element.ContentId} at {element.Location}");
                        }
                        else if (pair.Value)
                        {
                            orphans++;
                            log.Detail($"Removed cache item {element.ContentId}: its folder {element.Location} was gone");
                        }
                        else
                        {
                            removed++;
                            log.Detail($"Deleted cache item {element.ContentId} at {element.Location} (references: {element.ReferenceCount}, last used {element.LastReferenced:yyyy-MM-dd HH:mm})");
                        }
                    }
                }

                var known = new HashSet<string>(elements.Select(e => e.Location), StringComparer.OrdinalIgnoreCase);
                var orphanCutoff = DateTime.Now.AddHours(-CleanupRules.CcmOrphanMinAgeHours);
                if (Directory.Exists(root))
                {
                    foreach (var folder in new DirectoryInfo(root).EnumerateDirectories())
                    {
                        if (known.Contains(folder.FullName.TrimEnd('\\')) || folder.LastWriteTime > orphanCutoff) continue;
                        try
                        {
                            folder.Delete(true);
                            orphans++;
                            log.Detail("Removed orphaned cache folder " + folder.FullName);
                        }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                        {
                            failed++;
                            log.Detail($"Couldn't remove orphaned folder {folder.FullName}: {ex.Message}");
                        }
                    }
                }

                var detail = $"{removed} item(s) removed, {kept} kept, {orphans} orphaned removed" + (failed > 0 ? $", {failed} failed" : "");
                return new StepResult { Status = failed > 0 ? Failed : Completed, Detail = detail };
            }
            finally
            {
                if (cacheInfo != null) Marshal.ReleaseComObject(cacheInfo);
                Marshal.ReleaseComObject(manager);
            }
        }

        private sealed class CacheElement
        {
            public string Id, ContentId, Location;
            public int? ReferenceCount;
            public DateTime? LastReferenced;
        }

        /// <summary>
        /// The client's own list. Deletes take its ids ("{8DD386B2-…}"): CacheInfoEx's CacheId has no braces, and the client
        /// refuses it with "Invalid class string" (0x800401F3).
        /// </summary>
        private static List<CacheElement> CacheElements(object cacheInfo)
        {
            var list = new List<CacheElement>();
            var elements = Invoke(cacheInfo, "GetCacheElements");
            try
            {
                foreach (object element in (IEnumerable)elements)
                {
                    try
                    {
                        var id = Get(element, "CacheElementId") as string;
                        var location = ((Get(element, "Location") as string) ?? "").TrimEnd('\\');
                        if (string.IsNullOrEmpty(id) || location.Length == 0) continue;
                        var references = Get(element, "ReferenceCount");
                        list.Add(new CacheElement
                        {
                            Id = id,
                            ContentId = Get(element, "ContentId") as string,
                            Location = location,
                            ReferenceCount = references == null ? (int?)null : Convert.ToInt32(references, System.Globalization.CultureInfo.InvariantCulture),
                            LastReferenced = Get(element, "LastReferenceTime") as DateTime?,
                        });
                    }
                    finally
                    {
                        if (Marshal.IsComObject(element)) Marshal.ReleaseComObject(element);
                    }
                }
            }
            finally
            {
                if (elements != null && Marshal.IsComObject(elements)) Marshal.ReleaseComObject(elements);
            }
            return list;
        }

        /// <summary>Folders of items a client still marks PersistInCache (empty on current clients); none when WMI can't say.</summary>
        private static HashSet<string> PersistedLocations(Logger log)
        {
            var pinned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var searcher = new ManagementObjectSearcher(@"root\ccm\SoftMgmtAgent", "SELECT Location, PersistInCache FROM CacheInfoEx"))
                using (var items = searcher.Get())
                    foreach (ManagementObject item in items)
                        using (item)
                            if (Property(item, "PersistInCache") as bool? == true)
                                pinned.Add((Property(item, "Location") as string ?? "").TrimEnd('\\'));
            }
            catch (ManagementException ex)
            {
                log.Detail("ConfigMgr cache: PersistInCache unreadable, only the client's own pinning protects content: " + ex.Message);
            }
            return pinned;
        }

        /// <summary>A peer cache source serves its cache to other devices; WMI without the class means it isn't one.</summary>
        private static bool PeerCacheSource(Logger log)
        {
            try
            {
                using (var searcher = new ManagementObjectSearcher(@"root\ccm\Policy\Machine\ActualConfig", "SELECT CanBeSuperPeer FROM CCM_SuperPeerClientConfig"))
                using (var items = searcher.Get())
                    foreach (ManagementObject item in items)
                        using (item)
                            if (Property(item, "CanBeSuperPeer") as bool? == true) return true;
            }
            catch (ManagementException ex)
            {
                log.Detail("ConfigMgr peer cache setting unreadable: " + ex.Message);
            }
            return false;
        }

        private static object Invoke(object com, string method, params object[] args) =>
            com.GetType().InvokeMember(method, BindingFlags.InvokeMethod, null, com, args);

        private static object Get(object com, string property) =>
            com.GetType().InvokeMember(property, BindingFlags.GetProperty, null, com, null);

        /// <summary>Null when the client version doesn't have the property.</summary>
        private static object Property(ManagementObject item, string name) =>
            item.Properties.Cast<PropertyData>().Any(p => p.Name == name) ? item[name] : null;

        #endregion
    }
}
