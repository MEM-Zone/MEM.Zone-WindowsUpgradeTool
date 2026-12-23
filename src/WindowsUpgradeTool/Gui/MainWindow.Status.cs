using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Flows;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Gui
{
    /// <summary>
    /// This device's upgrade, on Upgrade: how it went, what an operator can still do about it, and its logs. Upgrading
    /// again hides while an upgrade runs or is locked.
    /// </summary>
    internal partial class MainWindow
    {
        private void RefreshStatus()
        {
            FinishState state = null;
            UpgradeResult result = null;
            try
            {
                if (File.Exists(Paths.State)) state = Json.ReadFile<FinishState>(Paths.State);
                if (File.Exists(Paths.Result)) result = Json.ReadFile<UpgradeResult>(Paths.Result);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException)
            {
                ShowStatusHero("GlyphWarning", "Status can't be read", ex.Message);
                foreach (var element in new UIElement[] { BtnFinish, RowWarningsStatus, PnlStatusLogs, SecLock, SecRollback, SecTimeline, SecDetails, SecLogs })
                    element.Visibility = Visibility.Collapsed;
                PnlStatus.Visibility = Visibility.Visible;
                PnlUpgrade.Visibility = Visibility.Visible;
                return;
            }
            UpgradeLock locked;
            try
            {
                locked = LockFile.Read();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // The finish task may be writing it; the next refresh reads it.
                locked = null;
            }
            bool pending = state != null && !state.Terminal;
            bool rollback = ConfirmFlow.RollbackPresent;
            string lane = state?.Lane ?? result?.Lane;
            bool isUpdate = StatusText.IsUpdateLane(lane);

            if (pending && state.Waiting != null)
                ShowStatusHero("GlyphPassed", isUpdate ? "Updated" : $"Upgraded to {Targets.Name(Targets.FromStored(state.Target), state.TargetBuild.ToString())}", state.Waiting);
            else if (pending)
                ShowStatusHero("GlyphRunning", isUpdate ? StatusText.DetailTitle("InProgress", lane) : "Upgrade in progress",
                    state.LastError ?? (state.RestartRequestedUtc != null ? "Waiting for a restart; the task continues afterwards." : "Activation and updates finish automatically at startup and every hour."));
            else if (result?.Outcome == "Success")
                ShowStatusHero("GlyphPassed", isUpdate ? "Update complete" : "Upgrade complete",
                    $"{Targets.Name(Targets.FromStored(result.Target), result.FinalBuild)} {(result.TargetEdition == "Professional" ? "Pro" : result.TargetEdition)} ({result.FinalBuild}) · {Activation(result)} · {Ago(Utc(result.FinishedUtc))}");
            else if (result?.Outcome == "Partial")
                ShowStatusHero("GlyphWarning", StatusText.DetailTitle("Partial", result.Lane), $"{result.Detail} · {Ago(Utc(result.FinishedUtc))}");
            else if (result?.Outcome == "RolledBack" || result?.Outcome == "Failed")
                ShowStatusHero("GlyphProblem", result.Outcome == "RolledBack" ? "The upgrade failed and Windows rolled back" : StatusText.DetailTitle("Failed", result.Lane),
                    string.Join(" · ", new[] { $"{Environment.MachineName} is on {result.FinalBuild}", Code(result.SetupExitCode), At(Utc(result.FinishedUtc)) }.Where(p => p != null)));
            else if (result?.Outcome == Results.WentBack)
                ShowStatusHero("GlyphRolledBack", "Went back to the previous Windows", $"{result.Detail} · {Ago(Utc(result.FinishedUtc))}");
            else if (rollback && state == null && result == null)
                // Windows.old with no record of this tool's upgrade: never presented as its own.
                ShowStatusHero("GlyphInfo", "Not upgraded with this tool yet", $"Previous Windows from {PreviousWindowsCreated:d MMMM yyyy}, not from this tool.");
            else
                ShowStatusHero("GlyphInfo", "No upgrade on this device yet", "Check it on the Upgrade page, then upgrade it from there.");
            BtnFinish.Visibility = Show(pending);
            BtnFinish.Content = state?.Waiting != null ? "Try Now" : "Finish Now";
            RowWarningsStatus.Visibility = Show(result?.Outcome == "Failed" && StoppedByWarnings(result.Detail));

            RowLogsOnlyHere.Visibility = Show(!pending && LogsOnlyHere(state, result));

            SecLock.Visibility = Show(locked != null);
            if (locked != null) TxtLockSub.Text = $"Locked since {At(Utc(locked.LockedUtc))} · {Paths.Lock}";

            SecRollback.Visibility = Show(rollback && !pending);
            if (rollback && !pending) ShowPreviousWindows(state, result);

            var timeline = result?.Timeline?.Count > 0 ? result.Timeline : state?.Timeline;
            LstTimeline.ItemsSource = Timeline(timeline);
            SecTimeline.Visibility = Show(timeline?.Count > 0);

            var facts = Facts(state, result);
            LstDetails.ItemsSource = facts;
            SecDetails.Visibility = Show(facts.Count > 0);

            bool story = pending || locked != null || rollback || result != null;
            // The upgrade just staged here shows only its card, which holds the restart; a running device command shows
            // only its progress and steps.
            bool focus = _restartReason != null || (_busy && IsLocalDeviceCommand(_runCommand) && !_runElsewhere);
            bool canUpgrade = (!pending && locked == null) || focus;
            PnlStatus.Visibility = Show(story && !focus);
            PnlUpgrade.Visibility = Show(canUpgrade);
            TxtUpgradeHeader.Visibility = Show(story && canUpgrade && !focus);
            if (PnlStatus.Visibility == Visibility.Visible && RowWarningsStatus.Visibility == Visibility.Visible)
                RowWarningsScan.Visibility = Visibility.Collapsed;
            SyncResultsPathDisplays();

            bool failed = locked != null || result?.Outcome == "Failed" || result?.Outcome == "RolledBack";
            PnlStatusLogs.Visibility = Show(failed);
            // One filled button on the page: Export Logs… is it while the upgrade card, with its own, is hidden.
            BtnStatusExport.Style = (Style)FindResource(canUpgrade ? "Btn" : "BtnDefault");
            SecLogs.Visibility = Show(failed);
            if (failed) RefreshLogList(state?.TempDrive);
        }

        private void ShowStatusHero(string glyph, string title, string sub)
        {
            SetGlyph(ImgStatus, glyph);
            TxtStatusTitle.Text = title;
            TxtStatusSub.Text = sub;
        }

        private static string Activation(UpgradeResult r) =>
            r.WindowsActivated && r.EsuActivated ? "Windows and ESU activated" : r.WindowsActivated ? "Windows activated" : "activation pending";

        private static string Code(string exitCode) => string.IsNullOrEmpty(exitCode) ? null : "Setup result " + exitCode;

        #region The previous Windows

        private static string PreviousWindowsFolder => Path.Combine(Paths.SystemDriveRoot, "Windows.old");

        private static DateTime PreviousWindowsCreated => Directory.GetCreationTime(PreviousWindowsFolder);

        /// <summary>What going back returns to, for its sheet: the Windows this tool upgraded from, when it did.</summary>
        private string _previousWindows;
        /// <summary>Windows.old's size, measured once per folder (its creation time).</summary>
        private long _previousWindowsBytes;
        private DateTime? _previousWindowsMeasured;

        private void ShowPreviousWindows(FinishState state, UpgradeResult result)
        {
            var created = PreviousWindowsCreated;
            bool upgraded = result?.Outcome == "Success" || result?.Outcome == "Partial";
            _previousWindows = upgraded && result.SourceBuild != null ? $"Windows 10 {EditionName(result.SourceEdition)} {result.SourceBuild}"
                : result == null && state != null ? $"Windows 10 {EditionName(state.SourceEdition)} {state.SourceBuild}"
                : $"the previous Windows from {created:d MMMM yyyy}";
            var ends = PreviousWindowsEnds(created);
            TxtGoBackSub.Text = "Apps and settings changed since are lost; files stay. "
                                + (ends > DateTime.Now ? $"Possible until {ends:d MMMM}." : "Windows may delete it at any time now.");
            if (_previousWindowsMeasured != created) MeasurePreviousWindows(created);
            TxtDeleteSub.Text = Frees() + "You can't go back afterwards.";
        }

        private string Frees() => _previousWindowsBytes > 0 ? $"Frees about {Text.Gb(_previousWindowsBytes)} on C:. " : "";

        /// <summary>Windows removes Windows.old by itself when the uninstall window ends (10 days unless set; the tool sets 30).</summary>
        private static DateTime PreviousWindowsEnds(DateTime created)
        {
            int days = 10;
            try
            {
                using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (var setup = hklm.OpenSubKey(@"SYSTEM\Setup"))
                    if (setup?.GetValue("UninstallWindow") is int configured && configured > 0) days = configured;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is System.Security.SecurityException || ex is IOException)
            {
            }
            return created.AddDays(days);
        }

        /// <summary>Off the UI thread and once per folder: Windows.old holds hundreds of thousands of files.</summary>
        private async void MeasurePreviousWindows(DateTime created)
        {
            _previousWindowsMeasured = created;
            _previousWindowsBytes = 0;
            var folder = new DirectoryInfo(PreviousWindowsFolder);
            var bytes = await System.Threading.Tasks.Task.Run(() => FolderSize(folder));
            if (_previousWindowsMeasured != created) return;
            _previousWindowsBytes = bytes;
            TxtDeleteSub.Text = Frees() + "You can't go back afterwards.";
        }

        /// <summary>
        /// The files under a folder. Junctions aren't followed (Windows.old's point back into the live Windows) and a folder
        /// that can't be read is left out: the size is a guide. Hard links count once per name, so it can be a little high.
        /// </summary>
        private static long FolderSize(DirectoryInfo root)
        {
            long bytes = 0;
            var folders = new Stack<DirectoryInfo>();
            folders.Push(root);
            while (folders.Count > 0)
            {
                var folder = folders.Pop();
                try
                {
                    foreach (var entry in folder.EnumerateFileSystemInfos())
                    {
                        if (entry is FileInfo file) bytes += file.Length;
                        else if ((entry.Attributes & FileAttributes.ReparsePoint) == 0) folders.Push((DirectoryInfo)entry);
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // Skipped: the rest still adds up.
                }
            }
            return bytes;
        }

        #endregion

        private List<TimelineRow> Timeline(IEnumerable<TimelineEntry> entries) =>
            (entries ?? Enumerable.Empty<TimelineEntry>()).Where(t => t != null).Select(t => new TimelineRow
            {
                Glyph = Glyph(t.Kind == TimelineEntry.Failed ? "GlyphProblem" : t.Kind == TimelineEntry.RolledBack ? "GlyphRolledBack"
                    : t.Kind == TimelineEntry.Done ? "GlyphPassed" : "GlyphInfo"),
                Text = t.Text,
                When = At(Utc(t.Utc)),
                Weight = t.Kind == TimelineEntry.Failed ? FontWeights.SemiBold : FontWeights.Normal,
            }).ToList();

        private static List<KeyValuePair<string, string>> Facts(FinishState state, UpgradeResult result)
        {
            var facts = new List<KeyValuePair<string, string>>();
            void Add(string key, string value)
            {
                if (!string.IsNullOrWhiteSpace(value)) facts.Add(new KeyValuePair<string, string>(key, value));
            }
            string lane = result?.Lane ?? state?.Lane;
            Add(StatusText.FromLabel(lane), result?.SourceBuild != null ? $"Windows 10 {EditionName(result.SourceEdition)} {result.SourceBuild}"
                : state != null ? $"Windows 10 {EditionName(state.SourceEdition)} {state.SourceBuild}.{state.SourceUbr}" : null);
            Add("Method", StatusText.Method(lane));
            if (result != null && result.Outcome != "Failed" && result.Outcome != "RolledBack")
            {
                Add("Windows activation", result.WindowsActivated ? "Activated" : "Not activated yet");
                if (state?.EsuRequested == true || result.EsuActivated) Add("Extended Security Updates", result.EsuActivated ? "Activated" : "Not activated yet");
            }
            Add("Detail", result?.Detail);
            Add("Started", At(Utc(result?.StartedUtc ?? state?.StartedUtc)));
            Add("Finished", At(Utc(result?.FinishedUtc)));
            if (state != null && !state.Terminal) Add("Attempts", state.Attempts.ToString());
            Add("Results saved to", state?.ResultShare);
            return facts;
        }

        private int _statusLogListGen, _statusLogReadGen;

        /// <summary>The logs as they come: the list follows new files on each refresh and keeps the one being read.</summary>
        private async void RefreshLogList(string tempDrive)
        {
            int gen = ++_statusLogListGen;
            var logs = await Task.Run(() =>
                LogBundle.Viewable(new[] { Paths.Logs }.Concat(WinSetup.SetupFolders(tempDrive).Select(f => Path.Combine(f, @"Sources\Panther")))));
            if (gen != _statusLogListGen) return;
            var current = CmbLogs.ItemsSource as List<KeyValuePair<string, string>>;
            if (current != null && current.Select(l => l.Value).SequenceEqual(logs.Select(l => l.Value), StringComparer.OrdinalIgnoreCase)) return;
            var selected = CmbLogs.SelectedItem is KeyValuePair<string, string> log ? log.Value : null;
            CmbLogs.ItemsSource = logs;
            var index = logs.FindIndex(l => string.Equals(l.Value, selected, StringComparison.OrdinalIgnoreCase));
            CmbLogs.SelectedIndex = index >= 0 ? index : logs.Count > 0 ? 0 : -1;
        }

        private async void CmbLogs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!(CmbLogs.SelectedItem is KeyValuePair<string, string> log)) return;
            int gen = ++_statusLogReadGen;
            var path = log.Value;
            var text = await Task.Run(() => ReadLog(path));
            if (gen != _statusLogReadGen) return;
            if (CmbLogs.SelectedItem is KeyValuePair<string, string> still && still.Value == path) TxtLog.Text = text;
        }

        private void BtnOpenLogFile_Click(object sender, RoutedEventArgs e)
        {
            if (CmbLogs.SelectedItem is KeyValuePair<string, string> log)
                LogWindow.Open(this, "Logs · " + Environment.MachineName, (List<KeyValuePair<string, string>>)CmbLogs.ItemsSource, log.Value);
        }

        /// <summary>An upgrade that ended, with no share or stick holding its logs: only this device has them.</summary>
        private bool LogsOnlyHere(FinishState state, UpgradeResult result) =>
            !_settings.NoLogReminder && result != null && !RemoteRun.IsShare(state?.ResultShare) && string.IsNullOrEmpty(state?.StickVolume)
            && StickResults.Here() == null && result.StartedFrom != StartedFrom.Remote;

        private void BtnDontRemind_Click(object sender, RoutedEventArgs e)
        {
            _settings.NoLogReminder = true;
            _settings.Save();
            RowLogsOnlyHere.Visibility = Visibility.Collapsed;
        }

        private void BtnFinish_Click(object sender, RoutedEventArgs e) => Start(new Options { Command = Command.Finish });

        private async void BtnExportLogs_Click(object sender, RoutedEventArgs e)
        {
            if (sender == BtnOutcomeExport && _runRemoteComputer != null)
            {
                var remoteDir = Path.Combine(Paths.WorkDir, RemoteRun.Folder, _runRemoteComputer);
                var zipPath = PickZip($"{_runRemoteComputer}-logs-{DateTime.Now:yyyyMMdd-HHmm}.zip");
                if (zipPath == null) return;
                try
                {
                    await System.Threading.Tasks.Task.Run(() => LogBundle.ExportFolder(remoteDir, zipPath, QuietLog()));
                    ShowInExplorer(zipPath);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ToolException)
                {
                    Problem("The logs weren't exported", ex.Message);
                }
                return;
            }
            var zip = PickZip($"{Environment.MachineName}-logs-{DateTime.Now:yyyyMMdd-HHmm}.zip");
            if (zip != null) Start(new Options { Command = Command.ExportLogs, Out = zip });
        }

        private void BtnRemoveLock_Click(object sender, RoutedEventArgs e) => RemoveLock();

        private void RemoveLock()
        {
            if (SheetWindow.Ask(this, "Remove the lock and try again?",
                    "Only when the cause is fixed: otherwise the next run fails the same way. Check the device again before upgrading.",
                    "Remove Lock", glyph: Glyph("GlyphLock")))
                Start(new Options { Command = Command.Unlock });
        }

        private void BtnGoBack_Click(object sender, RoutedEventArgs e)
        {
            if (SheetWindow.Ask(this, $"Go back to {_previousWindows}?",
                    "Files stay. Apps and settings changed since are lost, and the device restarts now. " +
                    "The upgrade is locked afterwards, so it doesn't start again automatically.",
                    "Go Back", SheetRole.Destructive, Glyph("GlyphWarning")))
                Start(new Options { Command = Command.GoBack, Yes = true });
        }

        private void BtnConfirm_Click(object sender, RoutedEventArgs e)
        {
            if (SheetWindow.Ask(this, "Delete the previous Windows?",
                    Frees() + $"You can't go back to {_previousWindows} afterwards. This can't be undone.",
                    "Delete", SheetRole.Destructive, Glyph("GlyphWarning")))
                Start(new Options { Command = Command.Confirm, Yes = true });
        }
    }
}
