using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Flows;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Gui
{
    internal sealed class BulkTargetRow : INotifyPropertyChanged
    {
        private bool _isSelected;
        private bool _canSelect = true;
        private ImageSource _statusGlyph;
        private string _osAndSpace;
        private string _detail;
        private Brush _detailBrush;

        public string Computer { get; set; }
        public RemoteProbeResult Probe { get; set; }
        public DeviceStatus LastResult { get; set; }

        public bool IsSelected
        {
            get => _isSelected;
            set { if (_isSelected == value) return; _isSelected = value; Changed(nameof(IsSelected)); }
        }

        public bool CanSelect
        {
            get => _canSelect;
            set { if (_canSelect == value) return; _canSelect = value; Changed(nameof(CanSelect)); }
        }

        public ImageSource StatusGlyph
        {
            get => _statusGlyph;
            set { if (_statusGlyph == value) return; _statusGlyph = value; Changed(nameof(StatusGlyph)); }
        }

        public string OsAndSpace
        {
            get => _osAndSpace;
            set { if (_osAndSpace == value) return; _osAndSpace = value; Changed(nameof(OsAndSpace)); }
        }

        public string Detail
        {
            get => _detail;
            set { if (_detail == value) return; _detail = value; Changed(nameof(Detail)); }
        }

        public Brush DetailBrush
        {
            get => _detailBrush;
            set { if (_detailBrush == value) return; _detailBrush = value; Changed(nameof(DetailBrush)); }
        }

        public event PropertyChangedEventHandler PropertyChanged;
        private void Changed(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>Tools › Maintenance: local recovery/cleanup actions and bulk remote maintenance across multiple devices.</summary>
    internal partial class MainWindow
    {
        private enum BulkMode { Cleanup, Repair, Restart, Logs }

        private readonly List<BulkTargetRow> _bulkTargets = new List<BulkTargetRow>();
        private readonly ObservableCollection<StepRow> _bulkSteps = new ObservableCollection<StepRow>();
        private DateTime? _bulkProbeUtc;
        private bool _bulkProbing;
        private bool _bulkCollectingLogs;
        private bool _bulkBatchShown;
        private int _bulkProbeGen;
        private CancellationTokenSource _bulkProbeCts;

        private void InitMaintenance()
        {
            TxtBulkCurrentAccount.Text = CurrentAccountName();
            if (string.Equals(_settings.RemoteDefaultAuth, "Alternate", StringComparison.OrdinalIgnoreCase))
                SegBulkAuthAlt.IsChecked = true;
            else
                SegBulkAuthCurrent.IsChecked = true;
            SyncBulkAuthPanels();
            RadBulkCleanup.IsChecked = true;
            LstBulkSteps.ItemsSource = _bulkSteps;
            RefreshBulkUi();
        }

        private void PrepareMaintenance(bool bulk)
        {
            if (PnlMaintLocal == null || PnlMaintBulk == null) return;
            PnlMaintLocal.Visibility = Show(!bulk);
            PnlMaintBulk.Visibility = Show(bulk);
            if (!bulk)
            {
                RefreshLocalMaintenance();
            }
            else
            {
                ApplyRemoteListHeights();
                RefreshBulkUi();
                SyncBulkBatchProgress();
            }
            SyncRunCard();
        }

        private void RefreshLocalMaintenance()
        {
            TxtMaintDeviceName.Text = Environment.MachineName;
            TxtMaintDeviceOs.Text = TxtDeviceOs.Text;
            TxtMaintFree.Text = TxtFree.Text;

            bool rollback = ConfirmFlow.RollbackPresent;
            BtnMaintGoBack.Visibility = BtnMaintRemoveOld.Visibility = Show(rollback);
            BtnMaintGoBack.IsEnabled = BtnMaintRemoveOld.IsEnabled = rollback && !_busy;
            if (rollback)
            {
                var created = PreviousWindowsCreated;
                var ends = PreviousWindowsEnds(created);
                var sizePart = _previousWindowsMeasured == created && _previousWindowsBytes > 0
                    ? $"{Text.Gb(_previousWindowsBytes)} · " : "";
                TxtMaintRollbackSub.Text = sizePart + (ends > DateTime.Now
                    ? $"Previous Windows from {created:d MMMM yyyy} · rollback possible until {ends:d MMMM}."
                    : $"Previous Windows from {created:d MMMM yyyy} · Windows may delete it at any time.");
            }
            else
            {
                TxtMaintRollbackSub.Text = "No Windows.old backup detected.";
            }

            UpgradeLock locked;
            try { locked = LockFile.Read(); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { locked = null; }

            if (locked != null)
            {
                PillMaintLock.Style = StyleOf("PillWarn");
                TxtMaintLockPill.Text = "Locked";
                TxtMaintLockPill.SetResourceReference(TextBlock.ForegroundProperty, "WarningText");
                TxtMaintLockSub.Text = $"Locked since {At(Utc(locked.LockedUtc))} · {Paths.Lock}";
                BtnMaintRemoveLock.Visibility = Visibility.Visible;
                BtnMaintRemoveLock.IsEnabled = !_busy;
            }
            else
            {
                PillMaintLock.Style = StyleOf("PillLocal");
                TxtMaintLockPill.Text = "Unlocked";
                TxtMaintLockPill.SetResourceReference(TextBlock.ForegroundProperty, "Secondary");
                TxtMaintLockSub.Text = "Prevents automatic retries after an interrupted or failed upgrade.";
                BtnMaintRemoveLock.Visibility = Visibility.Collapsed;
            }

            TxtMaintLogPath.Text = Path.Combine(Paths.Logs, "WindowsUpgradeTool.log");
            SyncResultsPathDisplays();
        }

        private void BtnMaintPostCleanup_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            if (!SheetWindow.Ask(this, "Run Post-Install Cleanup?",
                    "Deletes Windows.old, cached/downloaded ISOs in Media\\ and EsuDownload\\, setup leftovers, and the update cache. You won't be able to roll back to the previous Windows afterwards.",
                    "Run Cleanup", SheetRole.Destructive, Glyph("GlyphWarning")))
                return;
            Start(new Options { Command = Command.Cleanup, IncludeRollback = true, Yes = true });
        }

        private void BtnMaintOpenResults_Click(object sender, RoutedEventArgs e)
        {
            var path = ResultsDisplayPath();
            try
            {
                if (!Directory.Exists(path) && !RemoteRun.IsShare(path))
                    Directory.CreateDirectory(path);
                if (!Directory.Exists(path))
                {
                    Problem("Location can't be reached", path);
                    return;
                }
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = false });
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.ComponentModel.Win32Exception)
            {
                Problem("Couldn't open results location", ex.Message);
            }
        }

        #region Bulk Maintenance

        private BulkMode CurrentBulkMode()
        {
            if (RadBulkRepair?.IsChecked == true) return BulkMode.Repair;
            if (RadBulkRestart?.IsChecked == true) return BulkMode.Restart;
            if (RadBulkLogs?.IsChecked == true) return BulkMode.Logs;
            return BulkMode.Cleanup;
        }

        private string EffectiveBulkUser() =>
            SegBulkAuthAlt?.IsChecked == true ? Optional(TxtBulkUser?.Text) : null;

        private void SyncBulkAuthPanels()
        {
            if (PnlBulkAuthCurrent == null || PnlBulkAuthAlt == null) return;
            bool alt = SegBulkAuthAlt.IsChecked == true;
            PnlBulkAuthCurrent.Visibility = Show(!alt);
            PnlBulkAuthAlt.Visibility = Show(alt);
        }

        private void BulkAuth_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) return;
            SyncBulkAuthPanels();
        }

        private void BulkAction_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) return;
            RefreshBulkUi();
        }

        private void TxtBulkName_TextChanged(object sender, TextChangedEventArgs e) { }

        private void TxtBulkName_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            BtnBulkAdd_Click(null, null);
            e.Handled = true;
        }

        private int AddBulkComputers(IEnumerable<string> rawNames, IDictionary<string, DeviceStatus> knownResults, out int skippedInvalid)
        {
            skippedInvalid = 0;
            int added = 0;
            foreach (var raw in rawNames ?? Enumerable.Empty<string>())
            {
                var clean = RemoteRun.Computer(raw);
                if (clean == null)
                {
                    if (!string.IsNullOrWhiteSpace(raw)) skippedInvalid++;
                    continue;
                }
                if (_bulkTargets.Any(r => Same(r.Computer, clean))) continue;
                DeviceStatus last = null;
                if (knownResults != null) knownResults.TryGetValue(clean.Split('.')[0], out last);
                _bulkTargets.Add(new BulkTargetRow
                {
                    Computer = clean,
                    LastResult = last,
                    IsSelected = true,
                    CanSelect = true,
                    StatusGlyph = Glyph(last != null ? StatusGlyph(last.Status) : "GlyphWaiting"),
                    OsAndSpace = last != null ? string.Join(" · ", new[] { last.Build, last.Method }.Where(s => !string.IsNullOrEmpty(s))) : "Not checked yet",
                    Detail = last != null ? StatusText.Label(last.Status, last.Lane) : "",
                    DetailBrush = (Brush)FindResource("Secondary"),
                });
                added++;
            }
            return added;
        }

        private void ApplyBulkProbe(BulkTargetRow row, RemoteProbeResult probe)
        {
            row.Probe = probe;
            if (probe == null) return;
            if (!probe.Reachable)
            {
                row.CanSelect = false;
                row.IsSelected = false;
                row.StatusGlyph = Glyph(probe.PendingRestart ? "GlyphWarning" : "GlyphProblem");
                row.OsAndSpace = probe.AccessDenied ? "Access denied"
                    : probe.PendingRestart ? "Restarting / unreachable"
                    : probe.Offline ? "Offline / unreachable" : "Unreachable";
                row.Detail = string.IsNullOrEmpty(probe.Detail) ? (probe.Error ?? "Unreachable") : probe.Detail;
                row.DetailBrush = (Brush)FindResource(probe.PendingRestart ? "WarningText" : "Destructive");
                return;
            }
            row.CanSelect = true;
            row.StatusGlyph = Glyph(probe.PendingRestart || probe.ActiveRun ? "GlyphWarning" : "GlyphPassed");
            var os = string.IsNullOrWhiteSpace(probe.OsDescription) ? "Reachable" : probe.OsDescription;
            var space = probe.FreeSpaceGb > 0 ? $" · {probe.FreeSpaceGb:0.#} GB free" : "";
            row.OsAndSpace = os + space;
            row.Detail = string.IsNullOrEmpty(probe.Detail) ? "Ready" : probe.Detail;
            row.DetailBrush = (Brush)FindResource(probe.PendingRestart || probe.ActiveRun ? "WarningText" : "PassedText");
        }

        private void RefreshBulkUi()
        {
            if (BtnBulkRun == null || LstBulkTargets == null) return;
            var mode = CurrentBulkMode();
            int total = _bulkTargets.Count;
            int selected = _bulkTargets.Count(r => r.IsSelected && r.CanSelect);
            int reachable = _bulkTargets.Count(r => r.Probe?.Reachable == true);
            int restart = _bulkTargets.Count(r => r.Probe?.PendingRestart == true);
            int unreachable = _bulkTargets.Count(r => r.Probe != null && !r.Probe.Reachable);
            int cleanupCount = _bulkTargets.Count(MatchesCleanup);
            int failedCount = _bulkTargets.Count(MatchesFailed);

            PillBulkCount.Visibility = Show(total > 0);
            TxtBulkCount.Text = total == 1 ? "1 device" : $"{total} devices";
            TxtBulkProbeAge.Text = _bulkProbing ? "Checking connectivity…"
                : _bulkProbeUtc.HasValue ? "Checked " + Ago(_bulkProbeUtc) : "";
            BtnBulkClear.IsEnabled = total > 0 && !_bulkProbing && !_bulkCollectingLogs;
            BtnBulkCheckConn.IsEnabled = total > 0 && !_bulkProbing && !_bulkCollectingLogs;
            if (BtnBulkImportCsv != null) BtnBulkImportCsv.IsEnabled = !_busy && !_bulkProbing && !_bulkCollectingLogs;
            if (SegBulkAuthCurrent != null) SegBulkAuthCurrent.IsEnabled = !_busy && !_bulkProbing && !_bulkCollectingLogs;
            if (SegBulkAuthAlt != null) SegBulkAuthAlt.IsEnabled = !_busy && !_bulkProbing && !_bulkCollectingLogs;

            BtnBulkFilterAll.Content = $"All ({total})";
            BtnBulkFilterReachable.Content = $"Reachable ({reachable})";
            BtnBulkFilterRestart.Content = $"Restart Needed ({restart})";
            BtnBulkFilterUnreachable.Content = $"Unreachable ({unreachable})";
            BarBulkFilters.Visibility = Show(total > 0);
            PnlBulkTable.Visibility = Show(total > 0);
            BtnBulkRemoveUnreachable.Visibility = Show(unreachable > 0 && !_bulkProbing);
            BtnBulkViewFullList.Visibility = Show(total > Math.Min(5, ConfiguredRemoteListRows()));

            // Contextual Quick Select chips
            BtnQuickCleanup.Visibility = Show(mode == BulkMode.Cleanup);
            BtnQuickRestart.Visibility = Show(mode == BulkMode.Restart || mode == BulkMode.Repair);
            BtnQuickFailed.Visibility = Show(mode == BulkMode.Repair || mode == BulkMode.Logs);
            BtnQuickCleanup.Content = $"All Needing Cleanup ({cleanupCount})";
            BtnQuickRestart.Content = $"All Needing Restart ({restart})";
            BtnQuickFailed.Content = $"All Failed ({failedCount})";
            BtnQuickReachable.Content = $"All Reachable ({reachable})";

            var filtered = _bulkTargets.Where(r =>
            {
                if (BtnBulkFilterReachable.IsChecked == true) return r.Probe?.Reachable == true;
                if (BtnBulkFilterRestart.IsChecked == true) return r.Probe?.PendingRestart == true;
                if (BtnBulkFilterUnreachable.IsChecked == true) return r.Probe != null && !r.Probe.Reachable;
                return true;
            }).ToList();
            if (!(LstBulkTargets.ItemsSource is List<BulkTargetRow> currentBulk)
                || currentBulk.Count != filtered.Count
                || !currentBulk.Select(r => r.Computer).SequenceEqual(filtered.Select(r => r.Computer), StringComparer.OrdinalIgnoreCase))
            {
                LstBulkTargets.ItemsSource = filtered;
            }
            ApplyRemoteListHeights();

            var selectable = filtered.Where(r => r.CanSelect).ToList();
            ChkBulkSelectAll.IsChecked = selectable.Count > 0 && selectable.All(r => r.IsSelected);

            switch (mode)
            {
                case BulkMode.Cleanup:
                    TxtBulkHeroTitle.Text = "Post-Install Cleanup";
                    TxtBulkHeroSub.Text = selected > 0
                        ? $"Removes Windows.old, cached ISOs, setup leftovers, and update caches on {selected} selected device{(selected == 1 ? "" : "s")}."
                        : "Select target computers below, check connectivity if needed, then run cleanup.";
                    BtnBulkRun.Content = selected > 0 ? $"Run Cleanup ({selected})…" : "Run Cleanup…";
                    break;
                case BulkMode.Repair:
                    TxtBulkHeroTitle.Text = "Repair Windows";
                    TxtBulkHeroSub.Text = selected > 0
                        ? $"Runs DISM component store repair and SFC on {selected} selected device{(selected == 1 ? "" : "s")}."
                        : "Select target computers below to repair system files, disk, WMI, and services.";
                    BtnBulkRun.Content = selected > 0 ? $"Repair Selected ({selected})…" : "Repair Selected…";
                    break;
                case BulkMode.Restart:
                    TxtBulkHeroTitle.Text = "Restart Devices";
                    TxtBulkHeroSub.Text = selected > 0
                        ? $"Restarts {selected} selected device{(selected == 1 ? "" : "s")}; signed-in users get 2 minutes to save work."
                        : "Select target computers below to schedule a remote restart with user notice.";
                    BtnBulkRun.Content = selected > 0 ? $"Restart Selected ({selected})…" : "Restart Selected…";
                    break;
                case BulkMode.Logs:
                    TxtBulkHeroTitle.Text = "Collect Logs";
                    TxtBulkHeroSub.Text = selected > 0
                        ? $"Gathers logs and results from {selected} selected device{(selected == 1 ? "" : "s")} into Results Path."
                        : "Select target computers below to gather their logs into Results Path.";
                    BtnBulkRun.Content = selected > 0 ? $"Collect Logs ({selected})…" : "Collect Logs…";
                    break;
            }
            BtnBulkRun.IsEnabled = selected > 0 && !_busy && !_bulkProbing && !_bulkCollectingLogs;
        }

        private static bool MatchesCleanup(BulkTargetRow r) =>
            (r.Probe?.Reachable == true && r.Probe.HasCleanupItems)
            || (r.Probe == null && r.LastResult?.Group == StatusGroup.Upgraded);

        private static bool MatchesFailed(BulkTargetRow r) =>
            (r.Probe?.Reachable == true && r.Probe.HasFailedResult)
            || (r.Probe == null && r.LastResult?.Group == StatusGroup.Attention);

        private void BtnBulkAdd_Click(object sender, RoutedEventArgs e)
        {
            var raw = TxtBulkName.Text;
            if (string.IsNullOrWhiteSpace(raw)) return;
            var map = BuildResultsLookup();
            int added = AddBulkComputers(RemoteRun.Computers(raw), map, out int skipped);
            TxtBulkName.Clear();
            RefreshBulkUi();
            if (added == 0 && skipped > 0)
                Problem("No valid computer names added", "Enter a valid hostname, FQDN, IPv4 address, or comma/newline-separated list.");
        }

        private async void BtnBulkImportCsv_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "Import Computers",
                Filter = "CSV and text files (*.csv;*.txt)|*.csv;*.txt|All files (*.*)|*.*",
                CheckFileExists = true,
                InitialDirectory = ExeDir,
            };
            if (dialog.ShowDialog(this) != true) return;
            List<string> computers;
            try { computers = ParseCsvComputers(dialog.FileName); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Problem("Couldn't read the file", ex.Message);
                return;
            }
            int added = AddBulkComputers(computers, BuildResultsLookup(), out _);
            RefreshBulkUi();
            if (added == 0)
            {
                Problem("No new computers found", "The file didn't contain any new valid hostnames.");
                return;
            }
            if (!_settings.NoRemoteAutoCheckCsv)
                await RunBulkConnectivityCheckAsync();
        }

        private async void BtnBulkCheckConn_Click(object sender, RoutedEventArgs e) =>
            await RunBulkConnectivityCheckAsync();

        private async Task RunBulkConnectivityCheckAsync()
        {
            if (_bulkProbing || _bulkTargets.Count == 0) return;
            var user = EffectiveBulkUser();
            var password = user != null ? PwdBulk.Password : null;
            if (user != null && string.IsNullOrEmpty(password))
            {
                Problem("Enter the password", $"Enter the password for {user} under Credentials before checking connectivity.");
                PwdBulk.Focus();
                return;
            }
            int gen = ++_bulkProbeGen;
            _bulkProbeCts?.Cancel();
            var cts = new CancellationTokenSource();
            _bulkProbeCts = cts;
            var token = cts.Token;
            _bulkProbing = true;
            var snapshot = _bulkTargets.ToList();
            foreach (var row in snapshot)
            {
                row.StatusGlyph = Glyph("GlyphRunning");
                row.OsAndSpace = "Checking…";
                row.Detail = "";
                row.DetailBrush = (Brush)FindResource("Secondary");
            }
            RefreshBulkUi();

            int sawAccessDenied = 0;
            var log = QuietLog();
            try
            {
                using (var gate = new SemaphoreSlim(8))
                {
                    var tasks = snapshot.Select(row => Task.Run(async () =>
                    {
                        await gate.WaitAsync(token);
                        try
                        {
                            if (token.IsCancellationRequested) return;
                            var probe = RemoteFlow.ProbeDevice(row.Computer, user, password, log);
                            if (probe.AccessDenied) Interlocked.Exchange(ref sawAccessDenied, 1);
                            if (token.IsCancellationRequested) return;
                            await Dispatcher.BeginInvoke((Action)(() =>
                            {
                                if (gen != _bulkProbeGen || token.IsCancellationRequested) return;
                                ApplyBulkProbe(row, probe);
                                RefreshBulkUi();
                            }));
                        }
                        finally
                        {
                            gate.Release();
                        }
                    }, token)).ToList();
                    await Task.WhenAll(tasks);
                }
            }
            catch (OperationCanceledException)
            {
                // Cleared or window closing.
            }
            finally
            {
                if (ReferenceEquals(_bulkProbeCts, cts)) _bulkProbeCts = null;
                cts.Dispose();
                if (gen == _bulkProbeGen)
                {
                    _bulkProbing = false;
                    _bulkProbeUtc = DateTime.UtcNow;
                    if (Volatile.Read(ref sawAccessDenied) != 0 && user != null && !_settings.NoRemoteClearBadPassword)
                        _passwords.TryRemove(user, out _);
                    RefreshBulkUi();
                }
            }
        }

        private void BtnBulkClear_Click(object sender, RoutedEventArgs e)
        {
            _bulkProbeGen++;
            _bulkProbeCts?.Cancel();
            _bulkProbing = false;
            _bulkTargets.Clear();
            _bulkProbeUtc = null;
            BtnBulkFilterAll.IsChecked = true;
            RefreshBulkUi();
        }

        private void BtnBulkRemoveRow_Click(object sender, RoutedEventArgs e)
        {
            if (!((sender as FrameworkElement)?.Tag is string computer)) return;
            _bulkTargets.RemoveAll(r => Same(r.Computer, computer));
            RefreshBulkUi();
        }

        private void BtnBulkRemoveUnreachable_Click(object sender, RoutedEventArgs e)
        {
            _bulkTargets.RemoveAll(r => r.Probe != null && !r.Probe.Reachable);
            if (BtnBulkFilterUnreachable.IsChecked == true) BtnBulkFilterAll.IsChecked = true;
            RefreshBulkUi();
        }

        private void BulkFilter_Checked(object sender, RoutedEventArgs e)
        {
            if (IsLoaded) RefreshBulkUi();
        }

        private void BtnBulkViewFullList_Click(object sender, RoutedEventArgs e)
        {
            int reachable = _bulkTargets.Count(r => r.Probe?.Reachable == true);
            int unreachable = _bulkTargets.Count(r => r.Probe != null && !r.Probe.Reachable);
            int selected = _bulkTargets.Count(r => r.IsSelected && r.CanSelect);
            var summary = $"{_bulkTargets.Count} total · {selected} selected"
                + (reachable > 0 ? $" · {reachable} reachable" : "")
                + (unreachable > 0 ? $" · {unreachable} unreachable" : "");
            var body = BuildFullTargetListBody(_bulkTargets.Select(r =>
                new KeyValuePair<string, string>(r.Computer,
                    string.Join(" · ", new[] { r.IsSelected ? "Selected" : null, r.OsAndSpace, r.Detail }.Where(s => !string.IsNullOrWhiteSpace(s))))));
            bool remove = unreachable > 0
                ? SheetWindow.Ask(this, $"Maintenance Targets ({_bulkTargets.Count} devices)", summary,
                    $"Remove {unreachable} Unreachable", SheetRole.Destructive, body: body, cancel: "Close")
                : !SheetWindow.Ask(this, $"Maintenance Targets ({_bulkTargets.Count} devices)", summary,
                    "Close", body: body, cancel: null);
            if (unreachable > 0 && remove) BtnBulkRemoveUnreachable_Click(null, null);
        }

        private void ChkBulkSelectAll_Click(object sender, RoutedEventArgs e)
        {
            bool select = ChkBulkSelectAll.IsChecked == true;
            if (LstBulkTargets.ItemsSource is IEnumerable<BulkTargetRow> shown)
            {
                foreach (var row in shown.Where(r => r.CanSelect))
                    row.IsSelected = select;
            }
            RefreshBulkUi();
        }

        private void ChkBulkRow_Click(object sender, RoutedEventArgs e)
        {
            if (sender is CheckBox cb && cb.DataContext is BulkTargetRow row)
                row.IsSelected = cb.IsChecked == true;
            RefreshBulkUi();
        }

        private void BtnQuickSelect_Click(object sender, RoutedEventArgs e)
        {
            var tag = (sender as FrameworkElement)?.Tag as string;
            foreach (var row in _bulkTargets)
            {
                if (!row.CanSelect)
                {
                    row.IsSelected = false;
                    continue;
                }
                switch (tag)
                {
                    case "Cleanup": row.IsSelected = MatchesCleanup(row); break;
                    case "Restart": row.IsSelected = row.Probe?.Reachable == true && row.Probe.PendingRestart; break;
                    case "Failed": row.IsSelected = MatchesFailed(row); break;
                    case "Reachable": row.IsSelected = row.Probe?.Reachable == true; break;
                    case "None": row.IsSelected = false; break;
                }
            }
            RefreshBulkUi();
        }

        private Dictionary<string, DeviceStatus> BuildResultsLookup()
        {
            var map = new Dictionary<string, DeviceStatus>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in LatestResultsSnapshot())
            {
                if (string.IsNullOrEmpty(item.Computer)) continue;
                map[item.Computer.Split('.')[0]] = item;
            }
            return map;
        }

        private async void BtnBulkLoadResults_Click(object sender, RoutedEventArgs e)
        {
            var results = LatestResultsSnapshot();
            if (results.Count == 0)
            {
                Problem("No results yet", "Results doesn't have any devices to load yet.");
                return;
            }
            var mode = CurrentBulkMode();
            var matched = mode == BulkMode.Cleanup
                ? results.Where(r => r.Group == StatusGroup.Upgraded).ToList()
                : mode == BulkMode.Repair || mode == BulkMode.Logs
                    ? results.Where(r => r.Group == StatusGroup.Attention).ToList()
                    : results.ToList();

            var rbMatched = new RadioButton
            {
                GroupName = "BulkLoad",
                Content = mode == BulkMode.Cleanup ? $"Completed devices ({matched.Count})"
                    : mode == BulkMode.Repair || mode == BulkMode.Logs ? $"Failed / Needs Attention ({matched.Count})"
                    : $"All devices ({matched.Count})",
                IsChecked = matched.Count > 0,
                IsEnabled = matched.Count > 0,
                Margin = new Thickness(0, 2, 0, 2),
            };
            var rbAll = new RadioButton
            {
                GroupName = "BulkLoad",
                Content = $"All devices in Results ({results.Count})",
                IsChecked = matched.Count == 0,
                Margin = new Thickness(0, 2, 0, 2),
            };
            var body = SheetWindow.Group(new StackPanel
            {
                Children =
                {
                    SheetWindow.Row(rbMatched, first: true),
                    SheetWindow.Row(rbAll, first: false),
                },
            });
            if (!SheetWindow.Ask(this, "Load computers from Results", "Choose which devices to add to the maintenance target list.", "Load", body: body))
                return;

            var chosen = rbMatched.IsChecked == true ? matched : results.ToList();
            int added = AddBulkComputers(chosen.Select(c => c.Computer), BuildResultsLookup(), out _);
            RefreshBulkUi();
            if (added > 0 && !_settings.NoRemoteAutoCheckCsv)
                await RunBulkConnectivityCheckAsync();
        }

        private void SyncBulkBatchProgress()
        {
            if (!_bulkBatchShown || _batch == null) return;
            PnlBulkSteps.Visibility = Visibility.Visible;
            TxtBulkStepsHeader.Text = _batch.Read(b => b.Summary());
            var devices = _batch.Read(b => b.Devices.ToList());
            _bulkSteps.Clear();
            var label = (Brush)FindResource("Label");
            var secondary = (Brush)FindResource("Secondary");
            foreach (var d in devices)
            {
                _bulkSteps.Add(new StepRow
                {
                    Name = d.Computer,
                    Glyph = Glyph(BatchGlyph(d.State)),
                    Status = d.State.ToString(),
                    Took = d.Words,
                    Weight = d.Active ? FontWeights.SemiBold : FontWeights.Normal,
                    Brush = d.Active || d.State == BatchState.Done || d.State == BatchState.Ready ? label : secondary,
                });
            }
            if (_batch.Read(b => b.Ended))
            {
                _bulkBatchShown = false;
                LoadResults();
            }
        }

        private async void BtnBulkRun_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || _bulkCollectingLogs) return;
            var selected = _bulkTargets.Where(r => r.IsSelected && r.CanSelect).Select(r => r.Computer).ToList();
            if (selected.Count == 0)
            {
                Problem("Select at least one computer", "Check the computers to run this maintenance action on.");
                return;
            }
            var user = EffectiveBulkUser();
            var password = user != null ? PwdBulk.Password : null;
            if (user != null && string.IsNullOrEmpty(password))
            {
                Problem("Enter the password", $"Enter the password for {user} under Credentials.");
                PwdBulk.Focus();
                return;
            }

            var mode = CurrentBulkMode();
            string actionTitle = mode == BulkMode.Cleanup ? "Post-Install Cleanup"
                : mode == BulkMode.Repair ? "Repair Windows"
                : mode == BulkMode.Restart ? "Restart Devices"
                : "Collect Logs";
            string detail = mode == BulkMode.Cleanup
                ? $"Deletes Windows.old, cached ISOs, setup leftovers, and update caches on {selected.Count} device{(selected.Count == 1 ? "" : "s")}. You won't be able to roll back afterwards."
                : mode == BulkMode.Repair
                    ? $"Runs DISM component store repair and SFC on {selected.Count} device{(selected.Count == 1 ? "" : "s")}."
                    : mode == BulkMode.Restart
                        ? $"Restarts {selected.Count} device{(selected.Count == 1 ? "" : "s")}. Signed-in users get 2 minutes to save work."
                        : $"Copies logs and result files from {selected.Count} device{(selected.Count == 1 ? "" : "s")} into {ResultsDisplayPath()}.";
            string confirmBtn = mode == BulkMode.Cleanup ? "Run Cleanup"
                : mode == BulkMode.Repair ? "Repair"
                : mode == BulkMode.Restart ? "Restart"
                : "Collect Logs";

            if (!SheetWindow.Ask(this, $"{actionTitle} on {selected.Count} device{(selected.Count == 1 ? "" : "s")}?",
                    detail, confirmBtn, mode == BulkMode.Cleanup ? SheetRole.Destructive : SheetRole.Default,
                    glyph: Glyph(mode == BulkMode.Cleanup || mode == BulkMode.Restart ? "GlyphWarning" : "GlyphInfo"),
                    body: SheetWindow.Facts(new[]
                    {
                        new KeyValuePair<string, string>("Devices", string.Join(", ", selected.Take(10)) + (selected.Count > 10 ? $" and {selected.Count - 10} more" : "")),
                        new KeyValuePair<string, string>("Credentials", user ?? CurrentAccountName()),
                    })))
                return;

            if (user != null) _passwords[user] = password;

            if (mode == BulkMode.Logs)
            {
                await RunBulkCollectLogsAsync(selected, user, password);
                return;
            }

            if (selected.Count > 1 && _batch?.Read(b => !b.Ended) == true)
            {
                Problem("A batch is already running", "Wait until the current remote batch finishes, or stop it first.");
                return;
            }

            var share = ResultsKind == KindShare ? ResultsRoot : null;
            var run = new Options
            {
                Command = mode == BulkMode.Cleanup ? Command.Cleanup
                    : mode == BulkMode.Repair ? Command.Repair
                    : Command.RemoteRestart,
                IncludeRollback = mode == BulkMode.Cleanup,
                ForceCheck = mode == BulkMode.Repair,
                AllAtOnce = selected.Count > 1,
                Computer = string.Join(",", selected),
                ResultShare = share ?? ResultsRoot,
                ResultsCopyTo = null,
                RemoteUser = user,
                RemotePassword = password,
                Yes = true,
            };

            if (selected.Count == 1)
            {
                if (mode == BulkMode.Restart)
                {
                    Start(new Options
                    {
                        Command = Command.Remote,
                        RestartRemote = true,
                        Computer = selected[0],
                        ResultShare = ResultsRoot,
                        RemoteUser = user,
                        RemotePassword = password,
                    });
                }
                else
                {
                    Start(run);
                }
            }
            else
            {
                _bulkBatchShown = true;
                StartBatchRun(run, 0, null, clearRemoteList: false);
                SyncBulkBatchProgress();
            }
        }

        private async Task RunBulkCollectLogsAsync(List<string> computers, string user, string password)
        {
            _bulkCollectingLogs = true;
            _bulkSteps.Clear();
            PnlBulkSteps.Visibility = Visibility.Visible;
            TxtBulkStepsHeader.Text = $"Collecting logs (0 of {computers.Count})";
            var rows = new List<StepRow>();
            var label = (Brush)FindResource("Label");
            var secondary = (Brush)FindResource("Secondary");
            foreach (var pc in computers)
            {
                var row = new StepRow { Name = pc, Glyph = Glyph("GlyphWaiting"), Status = "Waiting", Took = "Waiting", Brush = secondary };
                rows.Add(row);
                _bulkSteps.Add(row);
            }
            RefreshBulkUi();

            int ok = 0, failed = 0, done = 0, sawAccessDenied = 0;
            var root = ResultsRoot;
            var log = QuietLog();
            try
            {
                using (var gate = new SemaphoreSlim(8))
                {
                    var tasks = computers.Select((pc, i) => Task.Run(async () =>
                    {
                        await gate.WaitAsync();
                        try
                        {
                            var row = rows[i];
                            await Dispatcher.BeginInvoke((Action)(() =>
                            {
                                row.Glyph = Glyph("GlyphRunning");
                                row.Status = "Collecting";
                                row.Took = "Collecting…";
                                row.Weight = FontWeights.SemiBold;
                                row.Brush = label;
                            }));
                            int code = RemoteFlow.CollectLogsOnly(pc, user, password, root, log);
                            int doneNow = Interlocked.Increment(ref done);
                            if (code == Core.ExitCode.DeviceAccessDenied) Interlocked.Exchange(ref sawAccessDenied, 1);
                            if (code == Core.ExitCode.Ok) Interlocked.Increment(ref ok);
                            else Interlocked.Increment(ref failed);
                            await Dispatcher.BeginInvoke((Action)(() =>
                            {
                                if (code == Core.ExitCode.Ok)
                                {
                                    row.Glyph = Glyph("GlyphPassed");
                                    row.Status = "Collected";
                                    row.Took = "Collected";
                                }
                                else
                                {
                                    row.Glyph = Glyph(code == Core.ExitCode.DeviceNoAnswer ? "GlyphWarning" : "GlyphProblem");
                                    row.Status = "Failed";
                                    row.Took = code == Core.ExitCode.DeviceAccessDenied ? "Access denied"
                                        : code == Core.ExitCode.DeviceNoAnswer ? "Offline" : "Failed";
                                }
                                row.Weight = FontWeights.Normal;
                                TxtBulkStepsHeader.Text = $"Collecting logs ({doneNow} of {computers.Count})";
                            }));
                        }
                        finally
                        {
                            gate.Release();
                        }
                    })).ToList();
                    await Task.WhenAll(tasks);
                }
                if (Volatile.Read(ref sawAccessDenied) != 0 && user != null && !_settings.NoRemoteClearBadPassword)
                    _passwords.TryRemove(user, out _);
                LoadResults();
                SheetWindow.Ask(this, "Log collection finished",
                    $"Collected from {ok} device{(ok == 1 ? "" : "s")}" + (failed > 0 ? $"; {failed} failed." : ".") + $" Saved to {root}.",
                    "OK", glyph: Glyph(failed == 0 ? "GlyphPassed" : "GlyphWarning"), cancel: null);
            }
            finally
            {
                _bulkCollectingLogs = false;
                RefreshBulkUi();
            }
        }

        #endregion
    }
}
