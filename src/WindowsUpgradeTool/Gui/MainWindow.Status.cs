using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Flows;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Gui
{
    /// <summary>
    /// This device's upgrade, on This Device: how it went, what an operator can still do about it, and its logs. Upgrading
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

            if (pending)
                ShowStatusHero("GlyphRunning", "Upgrade in progress",
                    state.LastError ?? (state.RestartRequestedUtc != null ? "Waiting for a restart; the task continues afterwards." : "The post-upgrade steps run at startup and every hour."));
            else if (result?.Outcome == "Success")
                ShowStatusHero("GlyphPassed", "Upgrade complete",
                    $"{Targets.ProductName(Targets.FromStored(result.Target), result.TargetEdition)} {Targets.Release(Targets.FromStored(result.Target))} ({result.FinalBuild}) · {Activation(result)} · {Ago(Utc(result.FinishedUtc))}");
            else if (result?.Outcome == "Partial")
                ShowStatusHero("GlyphWarning", "Upgraded, not finished", $"{result.Detail} · {Ago(Utc(result.FinishedUtc))}");
            else if (result?.Outcome == "RolledBack" || result?.Outcome == "Failed")
                ShowStatusHero("GlyphProblem", result.Outcome == "RolledBack" ? "The upgrade failed and Windows rolled back" : "The upgrade failed",
                    string.Join(" · ", new[] { $"{Environment.MachineName} is on {result.FinalBuild}", Code(result.SetupExitCode), At(Utc(result.FinishedUtc)) }.Where(p => p != null)));
            else if (result?.Outcome == Results.WentBack)
                ShowStatusHero("GlyphRolledBack", "Went back to the previous Windows", $"{result.Detail} · {Ago(Utc(result.FinishedUtc))}");
            else
                ShowStatusHero("GlyphInfo", "No upgrade on this device yet", "Check it on This Device, then upgrade it from there.");
            BtnFinish.Visibility = Show(pending);

            SecLock.Visibility = Show(locked != null);
            if (locked != null) TxtLockSub.Text = $"Locked since {At(Utc(locked.LockedUtc))} · {Paths.Lock}";

            SecRollback.Visibility = Show(rollback && !pending);
            if (rollback) TxtRollbackSub.Text = RollbackEnds();

            var timeline = result?.Timeline?.Count > 0 ? result.Timeline : state?.Timeline;
            LstTimeline.ItemsSource = Timeline(timeline);
            SecTimeline.Visibility = Show(timeline?.Count > 0);

            var facts = Facts(state, result);
            LstDetails.ItemsSource = facts;
            SecDetails.Visibility = Show(facts.Count > 0);

            bool story = pending || locked != null || rollback || result != null;
            // The upgrade just staged here shows only its card, which holds the restart; a running device command shows
            // only its progress and steps.
            bool focus = _restartReason != null || (_busy && IsDeviceCommand(_runCommand));
            bool canUpgrade = (!pending && locked == null) || focus;
            PnlStatus.Visibility = Show(story && !focus);
            PnlUpgrade.Visibility = Show(canUpgrade);
            TxtUpgradeHeader.Visibility = Show(story && canUpgrade && !focus);

            bool failed = locked != null || result?.Outcome == "Failed" || result?.Outcome == "RolledBack";
            SecLogs.Visibility = Show(failed);
            if (failed) RefreshLogList(state?.TempDrive);
        }

        private void ShowStatusHero(string glyph, string title, string sub)
        {
            ImgStatus.Source = Glyph(glyph);
            TxtStatusTitle.Text = title;
            TxtStatusSub.Text = sub;
        }

        private static string Activation(UpgradeResult r) =>
            r.WindowsActivated && r.EsuActivated ? "Windows and ESU activated" : r.WindowsActivated ? "Windows activated" : "activation pending";

        private static string Code(string exitCode) => string.IsNullOrEmpty(exitCode) ? null : "Setup result " + exitCode;

        /// <summary>Windows removes Windows.old by itself when the uninstall window ends (10 days unless set; the tool sets 30).</summary>
        private static string RollbackEnds()
        {
            var old = Path.Combine(Paths.SystemDriveRoot, "Windows.old");
            int days = 10;
            using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var setup = hklm.OpenSubKey(@"SYSTEM\Setup"))
                if (setup?.GetValue("UninstallWindow") is int configured && configured > 0) days = configured;
            var ends = Directory.GetCreationTime(old).AddDays(days);
            return ends > DateTime.Now ? $"Windows removes it by itself on {ends:d MMMM}." : "Windows may remove it at any time now.";
        }

        private List<TimelineRow> Timeline(IEnumerable<TimelineEntry> entries) =>
            (entries ?? Enumerable.Empty<TimelineEntry>()).Select(t => new TimelineRow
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
            Add("Upgraded from", result?.SourceBuild != null ? $"Windows 10 {EditionName(result.SourceEdition)} {result.SourceBuild}"
                : state != null ? $"Windows 10 {EditionName(state.SourceEdition)} {state.SourceBuild}.{state.SourceUbr}" : null);
            Add("Method", StatusText.Method(result?.Lane ?? state?.Lane));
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

        /// <summary>The logs as they come: the list follows new files on each refresh and keeps the one being read.</summary>
        private void RefreshLogList(string tempDrive)
        {
            var logs = LogBundle.Viewable(new[] { Paths.Logs }.Concat(WinSetup.SetupFolders(tempDrive).Select(f => Path.Combine(f, @"Sources\Panther"))));
            var current = CmbLogs.ItemsSource as List<KeyValuePair<string, string>>;
            if (current != null && current.Select(l => l.Value).SequenceEqual(logs.Select(l => l.Value), StringComparer.OrdinalIgnoreCase)) return;
            var selected = CmbLogs.SelectedItem is KeyValuePair<string, string> log ? log.Value : null;
            CmbLogs.ItemsSource = logs;
            var index = logs.FindIndex(l => string.Equals(l.Value, selected, StringComparison.OrdinalIgnoreCase));
            CmbLogs.SelectedIndex = index >= 0 ? index : logs.Count > 0 ? 0 : -1;
        }

        private void CmbLogs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CmbLogs.SelectedItem is KeyValuePair<string, string> log) TxtLog.Text = ReadLog(log.Value);
        }

        private void BtnOpenLogFile_Click(object sender, RoutedEventArgs e)
        {
            if (CmbLogs.SelectedItem is KeyValuePair<string, string> log) Open(log.Value);
        }

        private void BtnFinish_Click(object sender, RoutedEventArgs e) => Start(new Options { Command = Command.Finish });

        private void BtnShowLog_Click(object sender, RoutedEventArgs e) => Open(_logFile ?? Path.Combine(Paths.Logs, "WindowsUpgradeTool.log"));

        private void BtnExportLogs_Click(object sender, RoutedEventArgs e)
        {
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
            if (SheetWindow.Ask(this, "Go back to the previous Windows?",
                    "Apps and settings changed since the upgrade are lost, and the device restarts now. The upgrade is locked afterwards.",
                    "Go Back", SheetRole.Destructive, Glyph("GlyphWarning")))
                Start(new Options { Command = Command.GoBack, Yes = true });
        }

        private void BtnConfirm_Click(object sender, RoutedEventArgs e)
        {
            if (SheetWindow.Ask(this, "Remove the previous Windows now?",
                    "This frees the space Windows.old takes. Going back is no longer possible afterwards.",
                    "Remove Rollback", SheetRole.Destructive, Glyph("GlyphWarning")))
                Start(new Options { Command = Command.Confirm, Yes = true });
        }
    }
}
