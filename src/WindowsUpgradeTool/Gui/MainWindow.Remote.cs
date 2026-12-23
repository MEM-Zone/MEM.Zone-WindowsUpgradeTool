using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Flows;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Gui
{
    internal sealed class RemoteRunRow : INotifyPropertyChanged
    {
        public const string FollowAction = "Follow", LogAction = "View Log";

        public string Computer { get; set; }
        public string Doing { get; set; }
        public ImageSource Glyph { get; set; }
        /// <summary>The row's button: Follow, or the log of a device that didn't get that far; null without one.</summary>
        public string Action { get; set; } = FollowAction;
        public Visibility ActionVisibility => Action == null ? Visibility.Collapsed : Visibility.Visible;
        public bool CanDismiss { get; set; }
        public Visibility DismissVisibility => CanDismiss ? Visibility.Visible : Visibility.Collapsed;

        public event PropertyChangedEventHandler PropertyChanged;

        /// <summary>In place: a list that's replaced every second would lose the click on its buttons.</summary>
        public void Take(RemoteRunRow other)
        {
            if (Doing == other.Doing && Glyph == other.Glyph && Action == other.Action && CanDismiss == other.CanDismiss) return;
            Doing = other.Doing;
            Glyph = other.Glyph;
            Action = other.Action;
            CanDismiss = other.CanDismiss;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }
    }

    internal sealed class RemoteTargetRow : INotifyPropertyChanged
    {
        private bool _isPilot;
        private bool _canPilot = true;
        private Visibility _showPilotColumn = Visibility.Collapsed;
        private ImageSource _statusGlyph;
        private string _osAndStatus;
        private string _detail;
        private Brush _detailBrush;

        public string Computer { get; set; }
        public RemoteProbeResult Probe { get; set; }

        public bool IsPilot
        {
            get => _isPilot;
            set { if (_isPilot == value) return; _isPilot = value; Changed(nameof(IsPilot)); }
        }

        public bool CanPilot
        {
            get => _canPilot;
            set { if (_canPilot == value) return; _canPilot = value; Changed(nameof(CanPilot)); }
        }

        public Visibility ShowPilotColumn
        {
            get => _showPilotColumn;
            set { if (_showPilotColumn == value) return; _showPilotColumn = value; Changed(nameof(ShowPilotColumn)); }
        }

        public ImageSource StatusGlyph
        {
            get => _statusGlyph;
            set { if (_statusGlyph == value) return; _statusGlyph = value; Changed(nameof(StatusGlyph)); }
        }

        public string OsAndStatus
        {
            get => _osAndStatus;
            set { if (_osAndStatus == value) return; _osAndStatus = value; Changed(nameof(OsAndStatus)); }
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

    /// <summary>Another Device (shared by Upgrade and Updates): remote target table, probes, pilot waves, and runs in progress.</summary>
    internal partial class MainWindow
    {
        private enum RemoteAction { Upgrade, Follow, Restart }

        private bool _remoteForUpdates;
        /// <summary>The running command only follows a remote run: closing the window doesn't stop anything.</summary>
        private bool _runWatching;
        /// <summary>The running command works on another device: its progress is on Another Device.</summary>
        private bool _runElsewhere;
        /// <summary>The remote computer of the running or last command; null for local commands or watching this device.</summary>
        private string _runRemoteComputer;
        /// <summary>The last remote run that ended waiting for a restart, for the contextual Restart Now buttons.</summary>
        private string _remoteRestartComputer, _remoteRestartAccount;
        private bool _remoteRestartForRepairs, _remoteRestartResumes;
        /// <summary>Stop was chosen while following this device's remote run: it isn't shown again until the window reopens.</summary>
        private bool _watchHereStopped;
        /// <summary>Timestamp of the failed remote run whose bad cached password was already cleared once.</summary>
        private DateTime _clearedAccessDeniedForRun;

        private readonly List<RemoteTargetRow> _remoteTargets = new List<RemoteTargetRow>();
        private readonly HashSet<string> _manualPilots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private DateTime? _remoteProbeUtc;
        private bool _remoteProbing;
        private int _remoteProbeGen;
        private CancellationTokenSource _remoteProbeCts;
        private PendingDevices _pendingCache;
        private DateTime _pendingCacheUtc;
        private bool? _lastNoRemotePilot;
        private string _lastRemoteDefaultAuth;

        private PendingDevices CachedPending(bool force = false)
        {
            if (force || _pendingCache == null || DateTime.UtcNow - _pendingCacheUtc > TimeSpan.FromSeconds(2))
            {
                _pendingCache = Pending.Read();
                _pendingCacheUtc = DateTime.UtcNow;
            }
            return _pendingCache;
        }

        /// <summary>Several devices at once, beside whatever else the window does; null before the first, or once cleared.</summary>
        private BatchRun _batch;
        private bool _batchForUpdates;
        private bool _syncingRemoteOnline;
        private readonly DispatcherTimer _batchTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private bool _batchSettled;
        /// <summary>Passwords typed for other accounts, until the window closes: their devices are collected from without asking again.</summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _passwords =
            new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private void InitRemote()
        {
            _batchTimer.Tick += (s, e) => BatchTick();
            LstRemoteSteps.ItemsSource = _steps;
            KeyFields.Attach(PwdRemoteKey);
            TxtCurrentAccount.Text = CurrentAccountName();
            SizeChanged += (s, e) => ApplyRemoteListHeights();
            SyncRemoteSettingsDefaults();
            RefreshRemote();
        }

        private static string CurrentAccountName() =>
            string.IsNullOrEmpty(Environment.UserDomainName)
                ? Environment.UserName
                : Environment.UserDomainName + "\\" + Environment.UserName;

        private void OpenRemote(bool forUpdates)
        {
            _remoteForUpdates = forUpdates;
            PrepareRemote();
            SegThere.IsChecked = true;
            ShowPage(Page.Remote);
        }

        private void PrepareRemote()
        {
            if (TxtRemoteTitle == null) return;
            bool remoteRunHere = _busy && _runElsewhere
                && (_runCommand == Command.Remote || _runCommand == Command.RemoteRestart)
                && _runOwnerRemoteUpdates == _remoteForUpdates;
            PnlRemote.Visibility = Show(!remoteRunHere);
            PnlRemoteSteps.Visibility = Show(remoteRunHere);
            TxtCurrentAccount.Text = CurrentAccountName();
            SyncRemoteSettingsDefaults();
            SyncResultsPathDisplays();
            RefreshRemote();
            ShowRemoteRuns();
            SyncRunCard();
        }

        private void SyncRemoteSettingsDefaults()
        {
            if (TxtRemotePilotSub == null) return;
            if (_lastNoRemotePilot != _settings.NoRemotePilot)
            {
                _lastNoRemotePilot = _settings.NoRemotePilot;
                ChkRemoteTest.IsChecked = !_settings.NoRemotePilot;
            }
            string desiredAuth = string.Equals(_settings.RemoteDefaultAuth, "Alternate", StringComparison.OrdinalIgnoreCase)
                ? "Alternate" : "Current";
            if (!string.Equals(_lastRemoteDefaultAuth, desiredAuth, StringComparison.OrdinalIgnoreCase))
            {
                _lastRemoteDefaultAuth = desiredAuth;
                if (desiredAuth == "Alternate") SegRemoteAuthAlt.IsChecked = true;
                else SegRemoteAuthCurrent.IsChecked = true;
                SyncRemoteAuthPanels();
            }
            BtnResetPilot.Content = $"Reset to {_settings.EffectivePilotCount}";
            ApplyRemoteListHeights();
            RefreshRemoteTargetsView();
        }

        private int ConfiguredRemoteListRows()
        {
            switch ((_settings.RemoteListRows ?? "Auto").Trim())
            {
                case "5": return 5;
                case "10": return 10;
                case "15": return 15;
                case "20": return 20;
                default: return ActualHeight > 0 && ActualHeight <= 680 ? 5 : 10;
            }
        }

        private void ApplyRemoteListHeights()
        {
            int rows = ConfiguredRemoteListRows();
            if (ScrollRemoteTargets != null)
                ScrollRemoteTargets.MaxHeight = _remoteTargets.Count <= 1 ? 46 : rows * 38 + 6;
            if (ScrollBulkTargets != null)
                ScrollBulkTargets.MaxHeight = _bulkTargets.Count <= 1 ? 46 : rows * 38 + 6;
        }

        private string EffectiveRemoteUser() =>
            SegRemoteAuthAlt?.IsChecked == true ? Optional(TxtRemoteUser?.Text) : null;

        private void SyncRemoteAuthPanels()
        {
            if (PnlRemoteAuthCurrent == null || PnlRemoteAuthAlt == null) return;
            bool alt = SegRemoteAuthAlt.IsChecked == true;
            PnlRemoteAuthCurrent.Visibility = Show(!alt);
            PnlRemoteAuthAlt.Visibility = Show(alt);
        }

        private void RemoteAuth_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) return;
            SyncRemoteAuthPanels();
            RefreshRemote();
        }

        /// <summary>Replaces the remote target list from Results (Retry / Upgrade Remotely / Update Remotely).</summary>
        private void LoadRemoteTargets(IEnumerable<string> computers, bool forUpdates)
        {
            _remoteForUpdates = forUpdates;
            _remoteTargets.Clear();
            _manualPilots.Clear();
            _remoteProbeUtc = null;
            TxtRemoteName.Clear();
            AddRemoteComputers(computers, out _);
            RefreshRemoteTargetsView();
            RefreshRemote();
        }

        private int AddRemoteComputers(IEnumerable<string> rawNames, out int skippedInvalid)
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
                if (_remoteTargets.Any(r => Same(r.Computer, clean))) continue;
                _remoteTargets.Add(CreateUnprobedRemoteRow(clean));
                added++;
            }
            return added;
        }

        private RemoteTargetRow CreateUnprobedRemoteRow(string computer) => new RemoteTargetRow
        {
            Computer = computer,
            CanPilot = true,
            IsPilot = _manualPilots.Contains(computer),
            ShowPilotColumn = Show(_remoteTargets.Count > 1),
            StatusGlyph = Glyph("GlyphWaiting"),
            OsAndStatus = "Not checked yet",
            Detail = "",
            DetailBrush = (Brush)FindResource("Secondary"),
        };

        private void ApplyRemoteProbe(RemoteTargetRow row, RemoteProbeResult probe)
        {
            row.Probe = probe;
            if (probe == null)
            {
                row.CanPilot = true;
                row.StatusGlyph = Glyph("GlyphWaiting");
                row.OsAndStatus = "Not checked yet";
                row.Detail = "";
                row.DetailBrush = (Brush)FindResource("Secondary");
                return;
            }
            if (!probe.Reachable)
            {
                row.CanPilot = false;
                row.IsPilot = false;
                _manualPilots.Remove(row.Computer);
                row.StatusGlyph = Glyph(probe.PendingRestart ? "GlyphWarning" : "GlyphProblem");
                row.OsAndStatus = probe.AccessDenied ? "Access denied"
                    : probe.PendingRestart ? "Restarting / unreachable"
                    : probe.Offline ? "Offline / unreachable" : "Unreachable";
                row.Detail = CombineProbeDetail(probe.Detail, probe.RebootStatus, probe.Error ?? "Unreachable");
                row.DetailBrush = (Brush)FindResource(probe.PendingRestart ? "WarningText" : "Destructive");
                return;
            }
            row.CanPilot = true;
            row.StatusGlyph = Glyph(probe.PendingRestart || probe.ActiveRun ? "GlyphWarning" : "GlyphPassed");
            var os = string.IsNullOrWhiteSpace(probe.OsDescription) ? "Reachable" : probe.OsDescription;
            var space = probe.FreeSpaceGb > 0 ? $" · {probe.FreeSpaceGb:0.#} GB free" : "";
            row.OsAndStatus = os + space;
            row.Detail = CombineProbeDetail(probe.Detail, probe.RebootStatus, "Ready");
            row.DetailBrush = (Brush)FindResource(probe.PendingRestart || probe.ActiveRun ? "WarningText" : "PassedText");
        }

        private static string CombineProbeDetail(string detail, string rebootStatus, string fallback)
        {
            if (string.IsNullOrEmpty(rebootStatus))
                return string.IsNullOrEmpty(detail) ? fallback : detail;
            if (string.IsNullOrEmpty(detail) || string.Equals(detail, fallback, StringComparison.OrdinalIgnoreCase))
                return rebootStatus;
            if (detail.IndexOf(rebootStatus, StringComparison.OrdinalIgnoreCase) >= 0)
                return detail;
            return $"{rebootStatus} · {detail}";
        }

        private List<string> ActiveRemoteComputers()
        {
            if (_remoteTargets.Count > 0) return _remoteTargets.Select(r => r.Computer).ToList();
            return RemoteRun.Computers(TxtRemoteName?.Text)
                .Where(c => RemoteRun.Computer(c) != null)
                .ToList();
        }

        private string EsuRemoteSource()
        {
            if (!string.IsNullOrWhiteSpace(_settings.EsuSource) && File.Exists(_settings.EsuSource)) return _settings.EsuSource;
            return EsuFlow.KitIso();
        }

        private void ClearRemoteRestart()
        {
            _remoteRestartComputer = _remoteRestartAccount = null;
            _remoteRestartForRepairs = _remoteRestartResumes = false;
        }

        private void ClearBadCachedPasswordOnce()
        {
            if (_busy || _runCommand != Command.Remote || ExitCode != Core.ExitCode.DeviceAccessDenied) return;
            if (_settings.NoRemoteClearBadPassword || _clearedAccessDeniedForRun == _runStarted) return;
            var account = _runOptions?.RemoteUser;
            if (!string.IsNullOrEmpty(account))
            {
                _passwords.TryRemove(account, out _);
                _clearedAccessDeniedForRun = _runStarted;
            }
        }

        private RemoteAction RemoteActionFor(List<string> computers)
        {
            if (computers.Count != 1) return RemoteAction.Upgrade;
            var pc = computers[0];
            if (_remoteRestartComputer != null && Same(pc, _remoteRestartComputer)) return RemoteAction.Restart;
            if (CachedPending().Find(pc) != null
                || _devices.Any(d => Same(d.Computer, pc.Split('.')[0]) && (d.Status == "InProgress" || d.Status == StatusText.NoContact))
                || _batch?.Read(b => b.Devices.Any(d => Same(d.Computer, pc) && d.State == BatchState.Upgrading)) == true)
                return RemoteAction.Follow;
            return RemoteAction.Upgrade;
        }

        /// <summary>What a remote run started now would use, in words, plus target counts, filters, and pilot state.</summary>
        private void RefreshRemote()
        {
            if (TxtRemoteTitle == null || TxtRemoteMedia == null) return;
            ClearBadCachedPasswordOnce();

            var computers = ActiveRemoteComputers();
            int count = computers.Count;
            int totalRows = _remoteTargets.Count;
            int batches = RemoteRun.BatchCount(count);
            bool multi = count > 1;
            bool multiBatch = count > Batch.MaxDevices;
            int defaultPilot = _settings.EffectivePilotCount;
            bool pilotEnabled = ChkRemoteTest.IsChecked == true;
            int manualCount = _manualPilots.Count(p => computers.Any(c => Same(c, p)));
            int activePilotCount = manualCount > 0 ? manualCount : Math.Min(defaultPilot, count);
            bool showPilot = multi && pilotEnabled && (manualCount > 0 || count > defaultPilot);

            PillRemoteCount.Visibility = Show(totalRows > 0);
            TxtRemoteCount.Text = totalRows == 1 ? "1 device"
                : !multiBatch ? $"{totalRows} devices"
                : $"{totalRows} devices · {batches} batches";
            TxtRemoteProbeAge.Text = _remoteProbing ? "Checking connectivity…"
                : _remoteProbeUtc.HasValue ? "Checked " + Ago(_remoteProbeUtc) : "";
            BtnRemoteClear.IsEnabled = totalRows > 0 && !_remoteProbing;
            BtnRemoteCheckConn.IsEnabled = totalRows > 0 && !_remoteProbing;
            if (BtnRemoteImportCsv != null) BtnRemoteImportCsv.IsEnabled = !_busy && !_remoteProbing;
            if (SegRemoteAuthCurrent != null) SegRemoteAuthCurrent.IsEnabled = !_busy && !_remoteProbing;
            if (SegRemoteAuthAlt != null) SegRemoteAuthAlt.IsEnabled = !_busy && !_remoteProbing;

            BoxRemoteBatchWarn.Visibility = Show(multiBatch);
            if (multiBatch)
                TxtRemoteBatchWarn.Text = $"{count} devices queued (limit is {Batch.MaxDevices} per batch). The rest proceed automatically in {batches} batches of up to {Batch.MaxDevices}.";

            // Pilot indicators & override subtext
            PillManualPilot.Visibility = Show(manualCount > 0 && multi);
            TxtManualPilot.Text = $"Pilot: {manualCount} manual";
            BtnResetPilot.Visibility = Show(manualCount > 0 && multi);
            BtnResetPilot.Content = $"Reset to {defaultPilot}";
            TxtRemotePilotSub.Text = !multi ? "Applies when targeting multiple devices"
                : !pilotEnabled ? "All devices start without a pilot wave"
                : manualCount > 0 ? $"Using {manualCount} manually selected pilot device{(manualCount == 1 ? "" : "s")}"
                : $"Test on {defaultPilot} device{(defaultPilot == 1 ? "" : "s")} first";

            // Update vs Upgrade labels & hero icon
            if (IconRemoteHero != null && TryFindResource(_remoteForUpdates ? "IconShield" : "IconDevice") is Geometry heroIcon)
                IconRemoteHero.Data = heroIcon;
            RowRemoteProKey.Visibility = Show(!_remoteForUpdates);
            ChkRemoteSkip.IsEnabled = !_remoteForUpdates;
            ChkRemoteIgnore.IsEnabled = !_remoteForUpdates;
            TxtRemoteMediaLabel.Text = _remoteForUpdates ? "Update Media" : "Installation Media";
            string effectiveRelease = _settings.EffectiveTargetRelease;
            string pinnedMonth = UpdatePicker.TryParseMonth(effectiveRelease, out _) ? effectiveRelease : null;
            bool esuBuildOnly = _settings.EsuBuildOnly;
            string esuPinnedMonth = !esuBuildOnly ? pinnedMonth : null;
            string esuShortRelease = UpdatePicker.FormatReleaseShort(esuPinnedMonth);
            string esuBuildTarget = null;
            bool onlineOn = _remoteForUpdates ? !esuBuildOnly : _settings.UpgradeOnlineUpdates;
            string onlinePinned = _remoteForUpdates ? esuPinnedMonth : (_win11 ? null : pinnedMonth);
            if (ChkRemoteOnline != null)
            {
                _syncingRemoteOnline = true;
                try
                {
                    ChkRemoteOnline.IsChecked = onlineOn;
                    PillRemoteOnline.Style = (Style)FindResource(onlineOn ? "PillOnline" : "PillLocal");
                    TxtRemoteOnline.Text = !onlineOn ? "Offline"
                        : onlinePinned != null ? "Online · " + onlinePinned
                        : "Online · Latest";
                    TxtRemoteOnline.SetResourceReference(TextBlock.ForegroundProperty, onlineOn ? "PassedText" : "Label");
                    TxtRemoteOnlineSub.Text = _remoteForUpdates
                        ? (onlineOn ? $"Downloads {UpdatePicker.FormatReleaseShort(esuPinnedMonth)} from Microsoft."
                            : "Uses updates from Update Media only.")
                        : (!onlineOn ? "Uses updates from Installation Media only."
                            : _win11 ? "Downloads latest Windows 11 updates from Microsoft after upgrading."
                            : $"Downloads {UpdatePicker.FormatReleaseShort(pinnedMonth)} from Microsoft after upgrading.");
                }
                finally
                {
                    _syncingRemoteOnline = false;
                }
            }
            if (BtnRemoteMediaClear != null)
                BtnRemoteMediaClear.Visibility = Show(_remoteForUpdates && (!string.IsNullOrEmpty(_settings.EsuSource) || _esuSource != null));
            BtnRemoteMedia.Content = "Choose Media…";
            if (_remoteForUpdates)
            {
                var esuSrc = EsuRemoteSource();
                TxtRemoteMedia.Text = esuSrc != null
                    ? (esuBuildOnly ? $"Offline: {esuSrc}"
                        : $"{Path.GetFileName(esuSrc)} · keys and fallback")
                    : (esuBuildOnly ? "No Update Media selected (required for offline mode)"
                        : "Optional — prompts for missing ESU keys if not selected");
                if (esuBuildOnly && esuSrc != null)
                {
                    var newest = EsuStatus.NewestIn(ReadShared<MediaManifest>(esuSrc + PackageIndex.ManifestSuffix));
                    if (newest != null && newest.Ubr > 0) esuBuildTarget = $"{Thresholds.TargetBuild}.{newest.Ubr}";
                }
            }
            else
            {
                TxtRemoteMedia.Text = _media ?? "None selected";
            }

            string targetLabel = _win11 ? "Windows 11" : "Windows 10";
            var action = RemoteActionFor(computers);
            if (action == RemoteAction.Restart)
            {
                BtnRemote.Content = "Restart Now";
                System.Windows.Automation.AutomationProperties.SetName(BtnRemote, "Restart this device now");
                TxtRemoteTitle.Text = $"{computers[0]} needs a restart";
                TxtRemoteSubtitle.Text = _remoteRestartForRepairs && !_remoteRestartResumes
                    ? "Its repairs need a restart before the tool can continue."
                    : "Signed-in users get 2 minutes to save their work. The run continues automatically after the restart.";
                BtnRemote.IsEnabled = !_busy && !_remoteProbing;
            }
            else if (action == RemoteAction.Follow)
            {
                BtnRemote.Content = _remoteForUpdates ? "Follow Update" : "Follow Upgrade";
                System.Windows.Automation.AutomationProperties.SetName(BtnRemote, "Follow this device's remote run");
                TxtRemoteTitle.Text = _remoteForUpdates ? $"Follow {computers[0]}'s update" : $"Follow {computers[0]}'s upgrade";
                TxtRemoteSubtitle.Text = "A run is already active on this device. Follow its progress here.";
                BtnRemote.IsEnabled = !_busy && !_remoteProbing;
            }
            else if (_remoteForUpdates)
            {
                string modeWords = esuBuildOnly ? "Update from Media"
                    : esuPinnedMonth != null ? $"Update to {esuPinnedMonth}"
                    : "Update to Latest";
                string targetSuffix = esuBuildOnly
                    ? (esuBuildTarget != null ? $" to {esuBuildTarget} · Offline" : " · Offline")
                    : esuPinnedMonth != null ? $" to {esuShortRelease}"
                    : " · Windows 10 22H2";
                TxtRemoteTitle.Text = multi ? $"Update {count} devices{targetSuffix}"
                    : esuBuildOnly ? (esuBuildTarget != null ? $"Update another device to {esuBuildTarget} · Offline" : "Update another device from Media")
                    : esuPinnedMonth != null ? $"Update another device to {esuShortRelease}"
                    : "Update another device";
                TxtRemoteSubtitle.Text = multi
                    ? $"{modeWords} runs unattended. {(showPilot ? $"Starts with {activePilotCount} pilot device{(activePilotCount == 1 ? "" : "s")}." : "You can follow progress here.")}"
                    : $"{modeWords} on a Windows 10 22H2 device, activating ESU if needed.";
                BtnRemote.Content = showPilot ? $"Start Pilot ({activePilotCount})…"
                    : multi ? $"Update {count} Devices…"
                    : esuBuildOnly ? "Update from Media…"
                    : esuPinnedMonth != null ? $"Update to {esuPinnedMonth}…"
                    : "Update to Latest…";
                System.Windows.Automation.AutomationProperties.SetName(BtnRemote, "Update remote devices");
                BtnRemote.IsEnabled = !_busy && !_remoteProbing && count > 0;
            }
            else
            {
                TxtRemoteTitle.Text = multi ? $"Upgrade {count} devices to {targetLabel}" : $"Upgrade another device to {targetLabel}";
                TxtRemoteSubtitle.Text = multi
                    ? $"Unattended upgrade to {targetLabel}. {(showPilot ? $"Starts with {activePilotCount} pilot device{(activePilotCount == 1 ? "" : "s")}." : "You can follow progress here.")}"
                    : $"Connects to upgrade the device to {targetLabel}, or follows a run already active there.";
                BtnRemote.Content = showPilot ? $"Start Pilot ({activePilotCount})…"
                    : multi ? $"Upgrade {count} Devices…"
                    : "Upgrade Now…";
                System.Windows.Automation.AutomationProperties.SetName(BtnRemote, "Upgrade remote devices");
                BtnRemote.IsEnabled = !_busy && !_remoteProbing && count > 0;
            }

            ChkRemoteTest.IsEnabled = multi;
            RefreshRemoteTargetsView();
        }

        private void RefreshRemoteTargetsView()
        {
            if (LstRemoteTargets == null || BarRemoteFilters == null) return;
            int total = _remoteTargets.Count;
            int reachable = _remoteTargets.Count(r => r.Probe?.Reachable == true);
            int restart = _remoteTargets.Count(r => r.Probe?.PendingRestart == true);
            int unreachable = _remoteTargets.Count(r => r.Probe != null && !r.Probe.Reachable);

            BtnFilterAll.Content = $"All ({total})";
            BtnFilterReachable.Content = $"Reachable ({reachable})";
            BtnFilterRestart.Content = $"Restart Needed ({restart})";
            BtnFilterUnreachable.Content = $"Unreachable ({unreachable})";

            BarRemoteFilters.Visibility = Show(total > 1 || _remoteProbeUtc.HasValue);
            PnlRemoteTable.Visibility = Show(total > 0);
            BtnRemoveUnreachable.Visibility = Show(unreachable > 0 && !_remoteProbing);
            BtnViewFullList.Visibility = Show(total > Math.Min(5, ConfiguredRemoteListRows()));

            bool showPilotCol = total > 1;
            TxtColPilot.Visibility = showPilotCol ? Visibility.Visible : Visibility.Collapsed;
            foreach (var row in _remoteTargets)
            {
                row.ShowPilotColumn = Show(showPilotCol);
                row.IsPilot = _manualPilots.Contains(row.Computer);
            }

            var filtered = _remoteTargets.Where(r =>
            {
                if (BtnFilterReachable.IsChecked == true) return r.Probe?.Reachable == true;
                if (BtnFilterRestart.IsChecked == true) return r.Probe?.PendingRestart == true;
                if (BtnFilterUnreachable.IsChecked == true) return r.Probe != null && !r.Probe.Reachable;
                return true;
            }).ToList();

            if (!(LstRemoteTargets.ItemsSource is List<RemoteTargetRow> current)
                || current.Count != filtered.Count
                || !current.Select(r => r.Computer).SequenceEqual(filtered.Select(r => r.Computer), StringComparer.OrdinalIgnoreCase))
            {
                LstRemoteTargets.ItemsSource = filtered;
            }
            ApplyRemoteListHeights();
        }

        /// <summary>The share the device reports to itself: the one Results reads, else the one its build names; null when its results are collected here.</summary>
        private string RemoteShare()
        {
            if (ResultsKind == KindShare) return ResultsRoot;
            var media = _remoteForUpdates ? EsuRemoteSource() : _media;
            if (!string.IsNullOrEmpty(_settings.ResultsFolder) || media == null) return null;
            if (_namedShareFor != media)
            {
                _namedShareFor = media;
                var named = ReadShared<MediaManifest>(MediaAccess.Beside(media, PackageIndex.ManifestSuffix))?.ResultShare;
                _namedShare = RemoteRun.IsShare(named)
                              && !RemoteRun.IsOtherOperatorShare(named, Environment.MachineName, Paths.RunningExe)
                              && !RemoteFlow.IsDeadLocalShare(named)
                    ? named : null;
            }
            return _namedShare;
        }

        /// <summary>The share the chosen media's build names, read once per media: it may be on a slow share itself.</summary>
        private string _namedShare, _namedShareFor;

        private void TxtRemoteName_TextChanged(object sender, TextChangedEventArgs e) => RefreshRemote();

        private void TxtRemoteName_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            BtnRemoteAdd_Click(null, null);
            e.Handled = true;
        }

        private void RemoteOptions_Changed(object sender, TextChangedEventArgs e) => RefreshRemote();

        private void RemoteOptions_Clicked(object sender, RoutedEventArgs e) => RefreshRemote();

        private void ChkRemoteOnline_Click(object sender, RoutedEventArgs e)
        {
            if (_syncingRemoteOnline) return;
            if (_remoteForUpdates) _settings.EsuBuildOnly = ChkRemoteOnline.IsChecked != true;
            else _settings.UpgradeOnlineUpdates = ChkRemoteOnline.IsChecked == true;
            _settings.Save();
            SyncSettingsFromPages();
            PrepareRemote();
        }

        private void BtnRemoteMediaClear_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            _esuSource = null;
            _settings.EsuSource = null;
            _settings.Save();
            SyncSettingsFromPages();
            PrepareRemote();
        }

        private void BtnRemoteAdd_Click(object sender, RoutedEventArgs e)
        {
            var raw = TxtRemoteName.Text;
            if (string.IsNullOrWhiteSpace(raw)) return;
            var parsed = RemoteRun.Computers(raw);
            int added = AddRemoteComputers(parsed, out int skipped);
            TxtRemoteName.Clear();
            RefreshRemote();
            if (added == 0 && skipped > 0)
                Problem("No valid computer names added", "Enter a valid hostname, FQDN, IPv4 address, or comma/newline-separated list.");
        }

        private async void BtnRemoteImportCsv_Click(object sender, RoutedEventArgs e)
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
            try
            {
                computers = ParseCsvComputers(dialog.FileName);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Problem("Couldn't read the file", ex.Message);
                return;
            }
            int added = AddRemoteComputers(computers, out _);
            RefreshRemote();
            if (added == 0)
            {
                Problem("No new computers found", "The file didn't contain any new valid hostnames.");
                return;
            }
            if (!_settings.NoRemoteAutoCheckCsv)
                await RunRemoteConnectivityCheckAsync();
        }

        internal static List<string> ParseCsvComputers(string path)
        {
            var lines = File.ReadAllLines(path)
                .Select(l => l.Trim())
                .Where(l => l.Length > 0 && !l.StartsWith("#", StringComparison.Ordinal))
                .ToList();
            if (lines.Count == 0) return new List<string>();

            var headerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "computer", "hostname", "computername", "device", "devicename", "name", "fqdn", "machine", "server", "host",
            };
            var firstFields = SplitCsvLine(lines[0]);
            int col = -1;
            for (int i = 0; i < firstFields.Count; i++)
            {
                if (headerNames.Contains(firstFields[i].Trim()))
                {
                    col = i;
                    break;
                }
            }
            var found = new List<string>();
            if (col >= 0)
            {
                foreach (var line in lines.Skip(1))
                {
                    var fields = SplitCsvLine(line);
                    if (col < fields.Count)
                    {
                        var clean = RemoteRun.Computer(fields[col]);
                        if (clean != null) found.Add(clean);
                    }
                }
            }
            else
            {
                foreach (var line in lines)
                {
                    foreach (var item in RemoteRun.Computers(line))
                    {
                        var clean = RemoteRun.Computer(item);
                        if (clean != null) found.Add(clean);
                    }
                }
            }
            return found.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static List<string> SplitCsvLine(string line)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(line)) return result;
            var current = new System.Text.StringBuilder();
            bool inQuotes = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '"')
                {
                    if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                    {
                        current.Append('"');
                        i++;
                    }
                    else inQuotes = !inQuotes;
                }
                else if (!inQuotes && (c == ',' || c == ';' || c == '\t'))
                {
                    result.Add(current.ToString().Trim());
                    current.Clear();
                }
                else current.Append(c);
            }
            result.Add(current.ToString().Trim());
            return result;
        }

        private async void BtnRemoteCheckConn_Click(object sender, RoutedEventArgs e) =>
            await RunRemoteConnectivityCheckAsync();

        private async Task RunRemoteConnectivityCheckAsync()
        {
            if (_remoteProbing || _remoteTargets.Count == 0) return;
            var user = EffectiveRemoteUser();
            var password = user != null ? PwdRemote.Password : null;
            if (user != null && string.IsNullOrEmpty(password))
            {
                Problem("Enter the password", $"Enter the password for {user} under Credentials before checking connectivity.");
                PwdRemote.Focus();
                return;
            }
            int gen = ++_remoteProbeGen;
            _remoteProbeCts?.Cancel();
            var cts = new CancellationTokenSource();
            _remoteProbeCts = cts;
            var token = cts.Token;
            _remoteProbing = true;
            var snapshot = _remoteTargets.ToList();
            foreach (var row in snapshot)
            {
                row.StatusGlyph = Glyph("GlyphRunning");
                row.OsAndStatus = "Checking…";
                row.Detail = "";
                row.DetailBrush = (Brush)FindResource("Secondary");
            }
            RefreshRemote();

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
                                if (gen != _remoteProbeGen || token.IsCancellationRequested) return;
                                ApplyRemoteProbe(row, probe);
                                RefreshRemoteTargetsView();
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
                if (ReferenceEquals(_remoteProbeCts, cts)) _remoteProbeCts = null;
                cts.Dispose();
                if (gen == _remoteProbeGen)
                {
                    _remoteProbing = false;
                    _remoteProbeUtc = DateTime.UtcNow;
                    if (Volatile.Read(ref sawAccessDenied) != 0 && user != null && !_settings.NoRemoteClearBadPassword)
                        _passwords.TryRemove(user, out _);
                    RefreshRemote();
                }
            }
        }

        private void BtnRemoteClear_Click(object sender, RoutedEventArgs e)
        {
            _remoteProbeGen++;
            _remoteProbeCts?.Cancel();
            _remoteProbing = false;
            _remoteTargets.Clear();
            _manualPilots.Clear();
            _remoteProbeUtc = null;
            BtnFilterAll.IsChecked = true;
            RefreshRemote();
        }

        private void BtnRemoteRemoveRow_Click(object sender, RoutedEventArgs e)
        {
            if (!((sender as FrameworkElement)?.Tag is string computer)) return;
            _remoteTargets.RemoveAll(r => Same(r.Computer, computer));
            _manualPilots.Remove(computer);
            RefreshRemote();
        }

        private void BtnRemoveUnreachable_Click(object sender, RoutedEventArgs e)
        {
            var removed = _remoteTargets.Where(r => r.Probe != null && !r.Probe.Reachable).Select(r => r.Computer).ToList();
            _remoteTargets.RemoveAll(r => r.Probe != null && !r.Probe.Reachable);
            foreach (var pc in removed) _manualPilots.Remove(pc);
            if (BtnFilterUnreachable.IsChecked == true) BtnFilterAll.IsChecked = true;
            RefreshRemote();
        }

        private void RemoteFilter_Checked(object sender, RoutedEventArgs e)
        {
            if (IsLoaded) RefreshRemoteTargetsView();
        }

        private void ChkRemotePilot_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is CheckBox cb) || !(cb.DataContext is RemoteTargetRow row)) return;
            bool checkedNow = cb.IsChecked == true;
            row.IsPilot = checkedNow;
            if (checkedNow)
            {
                _manualPilots.Add(row.Computer);
                if (ChkRemoteTest.IsChecked != true) ChkRemoteTest.IsChecked = true;
            }
            else _manualPilots.Remove(row.Computer);
            RefreshRemote();
        }

        private void BtnResetPilot_Click(object sender, RoutedEventArgs e)
        {
            _manualPilots.Clear();
            RefreshRemote();
        }

        private void BtnViewFullList_Click(object sender, RoutedEventArgs e)
        {
            int reachable = _remoteTargets.Count(r => r.Probe?.Reachable == true);
            int restart = _remoteTargets.Count(r => r.Probe?.PendingRestart == true);
            int unreachable = _remoteTargets.Count(r => r.Probe != null && !r.Probe.Reachable);
            int uncheckedCount = _remoteTargets.Count(r => r.Probe == null);
            var summary = string.Join(" · ", new[]
            {
                $"{_remoteTargets.Count} total",
                reachable > 0 ? $"{reachable} reachable" : null,
                restart > 0 ? $"{restart} restart needed" : null,
                unreachable > 0 ? $"{unreachable} unreachable" : null,
                uncheckedCount > 0 ? $"{uncheckedCount} not checked" : null,
            }.Where(s => s != null));

            var body = BuildFullTargetListBody(_remoteTargets.Select(r =>
                new KeyValuePair<string, string>(r.Computer, string.IsNullOrEmpty(r.Detail) ? r.OsAndStatus : $"{r.OsAndStatus} · {r.Detail}")));
            bool remove = unreachable > 0
                ? SheetWindow.Ask(this, $"Target List ({_remoteTargets.Count} devices)", summary,
                    $"Remove {unreachable} Unreachable", SheetRole.Destructive, body: body, cancel: "Close")
                : !SheetWindow.Ask(this, $"Target List ({_remoteTargets.Count} devices)", summary,
                    "Close", body: body, cancel: null);
            if (unreachable > 0 && remove) BtnRemoveUnreachable_Click(null, null);
        }

        private UIElement BuildFullTargetListBody(IEnumerable<KeyValuePair<string, string>> rows)
        {
            var stack = new StackPanel();
            int index = 0;
            foreach (var item in rows)
            {
                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(194) });
                grid.ColumnDefinitions.Add(new ColumnDefinition());
                var nameDock = new DockPanel { HorizontalAlignment = HorizontalAlignment.Left, LastChildFill = true };
                var copyBtn = new Button
                {
                    Style = StyleOf("BtnCopySmall"),
                    Tag = item.Key,
                    ToolTip = "Copy device name",
                    Margin = new Thickness(2, 0, 0, 0),
                };
                AutomationProperties.SetName(copyBtn, "Copy device name");
                copyBtn.Click += BtnCopyPath_Click;
                DockPanel.SetDock(copyBtn, Dock.Right);
                nameDock.Children.Add(copyBtn);
                nameDock.Children.Add(new TextBox
                {
                    Style = StyleOf("CopyNameBox"),
                    Text = item.Key,
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                grid.Children.Add(nameDock);
                var status = new TextBlock { Text = item.Value, Style = StyleOf("Sub"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(status, 1);
                grid.Children.Add(status);
                var row = SheetWindow.Row(grid, index++ == 0);
                row.Background = Brushes.Transparent;
                var menuItem = new MenuItem { Header = "Copy Device Name", Tag = item.Key };
                menuItem.Click += BtnCopyPath_Click;
                row.ContextMenu = new ContextMenu { Items = { menuItem } };
                stack.Children.Add(row);
            }
            return new ScrollViewer
            {
                MaxHeight = 420,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = SheetWindow.Group(stack),
            };
        }

        private void BtnRemote_Click(object sender, RoutedEventArgs e)
        {
            if (_remoteTargets.Count == 0 && !string.IsNullOrWhiteSpace(TxtRemoteName.Text))
            {
                AddRemoteComputers(RemoteRun.Computers(TxtRemoteName.Text), out _);
                TxtRemoteName.Clear();
                RefreshRemote();
            }
            var computers = ActiveRemoteComputers();
            if (computers.Count == 0)
            {
                Problem("Add a computer first", "Type a hostname or import a CSV of computers.");
                return;
            }
            var action = RemoteActionFor(computers);
            if (action == RemoteAction.Restart)
            {
                RestartRemoteDevice(computers[0]);
                return;
            }
            if (action == RemoteAction.Follow)
            {
                Follow(computers[0]);
                return;
            }
            var user = EffectiveRemoteUser();
            var password = user != null ? PwdRemote.Password : null;
            if (user != null && string.IsNullOrEmpty(password))
            {
                Problem("Enter the password", $"Enter the password for {user} under Credentials.");
                PwdRemote.Focus();
                return;
            }
            var share = RemoteShare();
            bool several = computers.Count > 1;
            bool usePilot = several && ChkRemoteTest.IsChecked == true;
            var manualPilot = usePilot && _manualPilots.Count > 0
                ? _manualPilots.Where(p => computers.Any(c => Same(c, p))).ToList()
                : null;
            int pilotCount = usePilot ? _settings.EffectivePilotCount : 0;

            Options run;
            string remoteTargetRelease = _settings.EffectiveTargetRelease;
            string remotePinnedMonth = UpdatePicker.TryParseMonth(remoteTargetRelease, out _) ? remoteTargetRelease : null;
            if (_remoteForUpdates)
            {
                var esuSource = EsuRemoteSource();
                if (_settings.EsuBuildOnly && esuSource == null)
                {
                    Problem("Choose Windows 10 Update Media first", "Turn on Use online updates, or choose Windows 10 Update Media.");
                    return;
                }
                run = new Options
                {
                    Command = Command.Esu,
                    Computer = string.Join(",", computers),
                    AllAtOnce = several && !usePilot,
                    Iso = esuSource,
                    NoCatalog = _settings.EsuBuildOnly,
                    NoDotNet = _settings.EsuNoDotNet,
                    UpdateMonth = _settings.EsuBuildOnly ? null : remotePinnedMonth,
                    NoRestart = ChkRemoteNoRestart.IsChecked == true,
                    ResultShare = share ?? ResultsRoot,
                    ResultsCopyTo = share != null && ResultsKind != KindShare ? ResultsRoot : null,
                    RemoteUser = user,
                    RemotePassword = password,
                };
            }
            else
            {
                if (_media == null)
                {
                    Problem("The upgrade can't start yet", "Select Installation Media first.");
                    return;
                }
                run = new Options
                {
                    Command = Command.Upgrade,
                    Computer = string.Join(",", computers),
                    AllAtOnce = several && !usePilot,
                    Iso = _media,
                    Target = _win11 ? Target.Win11 : Target.Win10,
                    ProKey = Optional(PwdRemoteKey.Password),
                    SkipChecks = ChkRemoteSkip.IsChecked == true,
                    IgnoreFailedChecks = ChkRemoteIgnore.IsChecked == true,
                    OnlineUpdates = _settings.UpgradeOnlineUpdates,
                    UpdateMonth = _settings.UpgradeOnlineUpdates && !_win11 ? remotePinnedMonth : null,
                    NoDotNet = _settings.UpgradeOnlineUpdates && _settings.EsuNoDotNet,
                    NoRestart = ChkRemoteNoRestart.IsChecked == true,
                    ResultShare = share ?? ResultsRoot,
                    ResultsCopyTo = share != null && ResultsKind != KindShare ? ResultsRoot : null,
                    RemoteUser = user,
                    RemotePassword = password,
                };
            }

            var problem = CommandLine.Validate(run);
            if (problem != null)
            {
                Problem(_remoteForUpdates ? "The update can't start yet" : "The upgrade can't start yet", problem);
                return;
            }
            if (several && _batch?.Read(b => !b.Ended) == true)
            {
                Problem("A batch is already running", "Wait until the runs below have started, or stop them first.");
                return;
            }

            int batches = RemoteRun.BatchCount(computers.Count);
            string targetLabel = _win11 ? "Windows 11" : "Windows 10";
            string title = _remoteForUpdates
                ? (several ? $"Update {computers.Count} devices?" : $"Update {computers[0]}?")
                : (several ? $"Upgrade {computers.Count} devices to {targetLabel}?" : $"Upgrade {computers[0]} to {targetLabel}?");
            string message = _remoteForUpdates
                ? "Installs ESU (if needed) and updates unattended."
                : "Apps, files and settings are kept. " + RestartWords.UpgradeTakes;
            string orderText = !several ? null
                : manualPilot != null && manualPilot.Count > 0 ? $"Manual pilot: {manualPilot.Count} device{(manualPilot.Count == 1 ? "" : "s")} first ({string.Join(", ", manualPilot.Take(5))}{(manualPilot.Count > 5 ? "…" : "")})."
                : usePilot && computers.Count > pilotCount ? $"Pilot wave: {pilotCount} device{(pilotCount == 1 ? "" : "s")} first, then the rest."
                : $"All, up to {(!RemoteFlow.NeedsIso(run) || RemoteRun.IsShare(run.Iso) ? Batch.CopiesFromShare : Batch.CopiesFromHere)} at a time.";

            string optionsSummary = string.Join(" · ", new[]
            {
                user != null ? "Connect as " + user : "Current account",
                _remoteForUpdates ? null : (ChkRemoteSkip.IsChecked == true ? "checks skipped" : ChkRemoteIgnore.IsChecked == true ? "some failed checks ignored" : "all checks"),
                ChkRemoteNoRestart.IsChecked == true ? "no restart" : several ? "restart when no user is signed in" : "restart when ready",
            }.Where(s => s != null));

            if (!SheetWindow.Ask(this, title, message, _remoteForUpdates ? "Update" : "Upgrade",
                    body: SheetWindow.Facts(new[]
                    {
                        new KeyValuePair<string, string>("Devices", !several ? null : string.Join(", ", computers.Take(10)) + (computers.Count > 10 ? $" and {computers.Count - 10} more" : "")),
                        new KeyValuePair<string, string>("Batches", computers.Count <= Batch.MaxDevices ? null
                            : $"{batches} batches of up to {Batch.MaxDevices} ({computers.Count} devices total)"),
                        new KeyValuePair<string, string>("Order", orderText),
                        new KeyValuePair<string, string>(_remoteForUpdates ? "Update Media" : "Installation Media", TxtRemoteMedia.Text),
                        new KeyValuePair<string, string>("Online updates", _remoteForUpdates
                            ? (_settings.EsuBuildOnly ? "Off (media only)" : UpdatePicker.FormatReleaseShort(remotePinnedMonth))
                            : (!_settings.UpgradeOnlineUpdates ? "Off (media only)"
                                : _win11 ? "Latest available" : UpdatePicker.FormatReleaseShort(remotePinnedMonth))),
                        new KeyValuePair<string, string>("Options", optionsSummary),
                        new KeyValuePair<string, string>("Results and logs", TxtRemoteLogs.Text),
                    }.Where(f => f.Value != null))))
                return;

            if (user != null) _passwords[user] = password;
            if (several)
            {
                _bulkBatchShown = false;
                StartBatchRun(run, pilotCount, manualPilot, clearRemoteList: true);
            }
            else Start(run);
        }

        private void StartBatchRun(Options run, int pilotCount, ICollection<string> manualPilot, bool clearRemoteList)
        {
            _batch?.Dispose();
            Fs.EnsureSecureDir(Paths.WorkDir);
            _batchForUpdates = _remoteForUpdates;
            _batch = new BatchRun(run, new Logger(Path.Combine(Paths.WorkDir, RemoteRun.Folder, "batch.log"), echo: false), pilotCount, manualPilot);
            _batchSettled = false;
            if (clearRemoteList)
            {
                _remoteTargets.Clear();
                _manualPilots.Clear();
                _remoteProbeUtc = null;
                TxtRemoteName.Clear();
                RefreshRemote();
            }
            _batchTimer.Start();
            BatchTick();
        }

        /// <summary>The devices' progress while any of them is worked on here. Once they've restarted, the list is kept current by Results.</summary>
        private void BatchTick()
        {
            if (_batch == null) return;
            ShowRemoteRuns();
            SyncBulkBatchProgress();
            bool settled = _batch.Read(b => b.Settled);
            if (settled && !_batchSettled) LoadResults();
            _batchSettled = settled;
            if (_batch.Read(b => b.Ended)) _batchTimer.Stop();
        }

        private void ShowBatch()
        {
            bool mine = _batch != null && !_bulkBatchShown && _batchForUpdates == _remoteForUpdates;
            BoxBatch.Visibility = Show(mine);
            if (!mine) return;
            bool held = _batch.Read(b => b.Held), ended = _batch.Read(b => b.Ended);
            TxtBatch.Text = _batch.Read(b => b.Summary());
            TxtBatchNote.Text = held ? "Several devices failed, so the others weren't started. Check the logs first."
                : ended ? "Devices that are ready restart when no user is signed in. Results lists every device that was started."
                : _batch.Read(b => b.Settled) ? "Offline devices start when they're back online, as long as this window is open."
                : "Keep this window open until every device has started.";
            BtnBatchContinue.Visibility = Show(held);
            BtnBatchStop.Content = ended ? "Clear" : "Stop…";
        }

        private void BtnBatchContinue_Click(object sender, RoutedEventArgs e)
        {
            _batch?.Continue();
            _batchTimer.Start();
            BatchTick();
        }

        private void BtnBatchStop_Click(object sender, RoutedEventArgs e)
        {
            if (_batch == null) return;
            if (_batch.Read(b => b.Ended))
            {
                _batch.Dispose();
                _batch = null;
                ShowRemoteRuns();
                return;
            }
            if (!MayStopBatch("Stop")) return;
            _batch?.Stop();
            BatchTick();
        }

        /// <summary>What stopping does to each device is said first; true when there's nothing to lose.</summary>
        private bool MayStopBatch(string button) =>
            _batch == null || _batch.Read(b => b.Ended) || SheetWindow.Ask(this, "Stop the runs that haven't started?",
                "Devices that are waiting, offline or copying the ISO won't start. Runs already executing on a device continue there, and their results are collected later.",
                button, SheetRole.Destructive, Glyph("GlyphWarning"));

        private static string BatchGlyph(BatchState state)
        {
            switch (state)
            {
                case BatchState.Waiting: return "GlyphWaiting";
                case BatchState.Offline:
                case BatchState.NeedsRestart:
                case BatchState.Stopped:
                case BatchState.Blocked: return "GlyphWarning";
                case BatchState.Failed: return "GlyphProblem";
                case BatchState.Done: return "GlyphPassed";
                default: return "GlyphRunning";
            }
        }

        /// <summary>Remote runs not finished yet: started from this computer, or reported as in progress by any other.</summary>
        private void ShowRemoteRuns()
        {
            var pending = CachedPending(force: true);
            var activeBatchNames = _batch?.Read(b => b.Devices
                .Where(d => d.Active)
                .Select(d => (d.Computer ?? "").Split('.')[0])
                .ToList()) ?? new List<string>();
            bool IsActiveInBatch(string computer)
            {
                var shortName = (computer ?? "").Split('.')[0];
                return activeBatchNames.Any(n => Same(n, shortName));
            }

            var rows = _devices.Where(d => (d.Status == "InProgress" || d.Status == StatusText.NoContact) && d.Started == StartedFrom.Label(StartedFrom.Remote))
                .Select(d => new RemoteRunRow
                {
                    Computer = d.Computer, Glyph = Glyph(StatusGlyph(d.Status)),
                    Doing = d.Status == StatusText.NoContact ? NoContact(pending.Devices.FirstOrDefault(p => Same(p.Name ?? p.Computer.Split('.')[0], d.Computer))) : d.Detail,
                    CanDismiss = pending.Find(d.Computer) != null && !IsActiveInBatch(d.Computer),
                }).ToList();
            foreach (var device in pending.Devices.Where(d => !rows.Any(r => Same(r.Computer, d.Name ?? d.Computer.Split('.')[0]))))
            {
                var upgraded = _devices.FirstOrDefault(d => d.Status == "Partial" && Same(d.Computer, device.Name ?? device.Computer.Split('.')[0]));
                bool lost = upgraded == null && pending.Overdue(device.Computer, DateTime.UtcNow);
                rows.Add(new RemoteRunRow
                {
                    Computer = device.Computer, Glyph = Glyph(upgraded != null || lost ? "GlyphWarning" : "GlyphRunning"),
                    Doing = upgraded != null ? StatusText.Label(upgraded.Status, upgraded.Lane) + ". " + upgraded.Detail
                        : lost ? NoContact(device)
                        : device.Account == null || _passwords.ContainsKey(device.Account) ? "Started " + Ago(Utc(device.StartedUtc))
                        : $"Started {Ago(Utc(device.StartedUtc))} as {device.Account}. Follow it to collect its results.",
                    CanDismiss = !IsActiveInBatch(device.Computer),
                });
            }
            var batch = _batch?.Read(b => b.Devices.Where(d => d.State != BatchState.Ready && d.State != BatchState.Done
                                                           && !(d.Resumes && pending.Find(d.Computer) == null)).Select(d => new RemoteRunRow
            {
                Computer = d.Computer, Doing = d.Words, Glyph = Glyph(BatchGlyph(d.State)),
                Action = d.State == BatchState.Upgrading ? RemoteRunRow.FollowAction
                    : d.State == BatchState.Failed || d.State == BatchState.Blocked || d.State == BatchState.NeedsRestart ? RemoteRunRow.LogAction : null,
                CanDismiss = !d.Active && pending.Find(d.Computer) != null,
            }).ToList()) ?? new List<RemoteRunRow>();
            rows = batch.Concat(rows.Where(r => !batch.Any(b => Same(b.Computer.Split('.')[0], r.Computer.Split('.')[0])))).ToList();
            ShowBatch();
            if (LstRemoteRuns.ItemsSource is List<RemoteRunRow> shown && shown.Select(r => r.Computer).SequenceEqual(rows.Select(r => r.Computer)))
            {
                for (int i = 0; i < rows.Count; i++) shown[i].Take(rows[i]);
                return;
            }
            LstRemoteRuns.ItemsSource = rows;
            TxtNoRemoteRuns.Visibility = Show(rows.Count == 0);
        }

        private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private static string NoContact(PendingDevice device) =>
            (device == null ? "No contact for over an hour" : $"No contact since {At(Utc(device.SeenUtc ?? device.StartedUtc))}") + ". Check the device: it may be stuck, turned off, waiting for input, or blocking port 445.";

        private void BtnRemoteRowDismiss_Click(object sender, RoutedEventArgs e)
        {
            if (!((sender as FrameworkElement)?.Tag is RemoteRunRow row)) return;
            Pending.Change(p => p.Remove(row.Computer));
            if (_remoteRestartComputer != null && Same(row.Computer, _remoteRestartComputer))
                ClearRemoteRestart();
            ShowRemoteRuns();
            RefreshRemote();
        }

        private void BtnRemoteRow_Click(object sender, RoutedEventArgs e)
        {
            if (!((sender as FrameworkElement)?.Tag is RemoteRunRow row)) return;
            if (row.Action == RemoteRunRow.FollowAction) Follow(row.Computer);
            else
            {
                var log = Path.Combine(Paths.WorkDir, RemoteRun.Folder, row.Computer, "launcher.log");
                LogWindow.Open(this, "Logs · " + row.Computer, new[] { new KeyValuePair<string, string>("Remote run", log) }, log);
            }
        }

        private void BtnDeviceWatch_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrEmpty(_detailComputer)) Follow(_detailComputer);
        }

        /// <summary>For a device that isn't listed: started from another computer, or not reporting here.</summary>
        private void BtnRemoteWatch_Click(object sender, RoutedEventArgs e)
        {
            var computer = new TextBox { Style = StyleOf("Field"), Width = 260, Text = TxtRemoteName.Text.Trim() };
            if (!SheetWindow.Ask(this, "Follow a remote run", "Shows the progress from the beginning, including after restarts.", "Follow",
                    body: SheetWindow.Group(SheetWindow.Field("Computer", computer, true)),
                    validate: () => RemoteRun.Computer(computer.Text) == null ? "Enter a computer name." : null))
                return;
            Follow(RemoteRun.Computer(computer.Text));
        }

        private void BtnRemoteRestart_Click(object sender, RoutedEventArgs e)
        {
            var computer = RemoteFlow.NeedsRestart && !string.IsNullOrEmpty(RemoteFlow.Computer) ? RemoteFlow.Computer : _remoteRestartComputer;
            if (!string.IsNullOrEmpty(computer)) RestartRemoteDevice(computer);
        }

        private void RestartRemoteDevice(string computer)
        {
            if (_busy) return;
            bool tracked = Same(computer, _remoteRestartComputer);
            bool forRepairs = tracked && _remoteRestartForRepairs;
            bool resumes = tracked && _remoteRestartResumes;
            var message = forRepairs && !resumes
                ? "Signed-in users get 2 minutes to save their work. Run the tool again after the restart."
                : forRepairs
                    ? "Signed-in users get 2 minutes to save their work. Its repairs and the run continue automatically after the restart."
                    : "Signed-in users get 2 minutes to save their work. The run continues automatically after the restart.";
            if (!SheetWindow.Ask(this, $"Restart {computer} now?", message, "Restart", glyph: Glyph("GlyphWarning"), cancel: "Not Now"))
                return;
            var typed = EffectiveRemoteUser();
            var account = typed ?? (tracked ? _remoteRestartAccount : null) ?? Pending.Read().Find(computer)?.Account;
            var reason = Same(account, typed)
                ? $"Enter the password for {account}, switch to another account, or use your Windows credentials."
                : $"The last connection used {account}. Enter its password, switch to another account, or use your Windows credentials.";
            if (!TryGetRemoteCredentials(computer, ref account, reason, out var password))
                return;
            Start(new Options
            {
                Command = Command.Remote,
                RestartRemote = true,
                Computer = computer,
                ResultShare = ResultsRoot,
                RemoteUser = account,
                RemotePassword = account == null ? null : password,
            });
        }

        private bool TryGetRemoteCredentials(string computer, ref string account, string reason, out string password, bool forcePrompt = false)
        {
            password = null;
            if (account == null) return true;
            if (!forcePrompt)
            {
                var typed = EffectiveRemoteUser();
                if (Same(account, typed) && PwdRemote.Password.Length > 0)
                {
                    password = PwdRemote.Password;
                    _passwords[account] = password;
                    return true;
                }
                if (_passwords.TryGetValue(account, out var known) && known.Length > 0)
                {
                    password = known;
                    return true;
                }
            }
            var currentUser = CurrentAccountName();
            var rbWindows = new RadioButton
            {
                GroupName = "RemoteAuth",
                Content = new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = "Use my Windows credentials" },
                        new TextBlock { Text = currentUser, Style = StyleOf("Sub") },
                    },
                },
                Margin = new Thickness(0, 2, 0, 2),
            };
            var rbOther = new RadioButton
            {
                GroupName = "RemoteAuth",
                Content = "Use another account",
                IsChecked = true,
                Margin = new Thickness(0, 2, 0, 2),
            };
            var userBox = new TextBox { Style = StyleOf("Field"), Width = 260, Text = account };
            var pwdBox = new PasswordBox { Style = TryFindResource("SecretField") as Style, Width = 260 };
            void SyncEnabled()
            {
                bool other = rbOther.IsChecked == true;
                userBox.IsEnabled = other;
                pwdBox.IsEnabled = other;
            }
            rbWindows.Checked += (s, e) => SyncEnabled();
            rbOther.Checked += (s, e) => SyncEnabled();
            SyncEnabled();
            var rows = new StackPanel
            {
                Children =
                {
                    SheetWindow.Row(rbWindows, first: true),
                    SheetWindow.Row(rbOther, first: false),
                    SheetWindow.Field("Account", userBox, first: false),
                    SheetWindow.Field("Password", pwdBox, first: false),
                },
            };
            if (!SheetWindow.Ask(this, $"Connect to {computer}", reason, "Connect",
                    body: SheetWindow.Group(rows),
                    validate: () =>
                    {
                        if (rbWindows.IsChecked == true) return null;
                        if (!RemoteRun.SplitAccount(userBox.Text, out _, out _)) return "Give the account as DOMAIN\\user or user@domain.";
                        if (pwdBox.Password.Length == 0) return "Enter the password.";
                        return null;
                    }))
                return false;
            if (rbWindows.IsChecked == true)
            {
                account = null;
                password = null;
                return true;
            }
            account = userBox.Text.Trim();
            password = pwdBox.Password;
            _passwords[account] = password;
            return true;
        }

        /// <summary>Shows a device's run from its start, with the account it was started with: its password isn't kept, so it's asked for.</summary>
        private void Follow(string computer)
        {
            if (_busy) return;
            var typed = EffectiveRemoteUser();
            var account = typed ?? Pending.Read().Find(computer)?.Account;
            var reason = Same(account, typed)
                ? $"Enter the password for {account}, switch to another account, or use your Windows credentials."
                : $"The last connection used {account}. Enter its password, switch to another account, or use your Windows credentials.";
            if (!TryGetRemoteCredentials(computer, ref account, reason, out var password))
                return;
            if (_remoteTargets.Count == 0 && string.IsNullOrWhiteSpace(TxtRemoteName.Text)) TxtRemoteName.Text = computer;
            Start(new Options
            {
                Command = Command.Remote, WatchRemote = true, Computer = computer, ResultShare = ResultsRoot,
                RemoteUser = account, RemotePassword = account == null ? null : password,
            });
        }

        /// <summary>This device is being upgraded from another computer: its window shows the run as the launcher's does.</summary>
        private void WatchLocalRun()
        {
            if (_busy || _watchHereStopped || !RemoteHost.LocalRunActive()) return;
            if (File.Exists(Path.Combine(Paths.WorkDir, RemoteRun.Folder, RemoteRun.ExitFile))) return;
            Start(new Options { Command = Command.Remote, WatchRemote = true });
        }

        /// <summary>"ADMIN01", from the remote run's from.txt; null when unknown.</summary>
        private static string RemoteRunFrom()
        {
            try
            {
                var from = File.ReadAllText(Path.Combine(Paths.WorkDir, RemoteRun.Folder, RemoteRun.FromFile)).Trim();
                return from.Length > 0 ? from : null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return null;
            }
        }
    }
}
