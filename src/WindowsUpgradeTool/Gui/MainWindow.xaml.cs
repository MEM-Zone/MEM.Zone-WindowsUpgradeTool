using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Gui
{
    internal enum Page { Device, Status, ResultsSetup, Results, DeviceDetail, BuildSetup, BuildRunning, BuildReady, Esu, Remote, Maintenance, Settings, About }

    internal sealed class IssueRow
    {
        public ImageSource Glyph { get; set; }
        /// <summary>What the glyph says, for screen readers.</summary>
        public string GlyphName { get; set; }
        public string Title { get; set; }
        public string Detail { get; set; }
        public Visibility DetailVisibility => string.IsNullOrEmpty(Detail) ? Visibility.Collapsed : Visibility.Visible;
        public CheckFix Fix { get; set; }
        public string FixLabel => CheckFixes.Label(Fix);
        /// <summary>Several rows can offer the same fix: the name says which problem it's for.</summary>
        public string FixName => $"{FixLabel?.TrimEnd('…')}: {Title}";
        public Visibility FixVisibility => Fix == CheckFix.None ? Visibility.Collapsed : Visibility.Visible;
    }

    internal sealed class TimelineRow
    {
        public ImageSource Glyph { get; set; }
        public string Text { get; set; }
        public string When { get; set; }
        public FontWeight Weight { get; set; } = FontWeights.Normal;
    }

    internal sealed class StepRow : INotifyPropertyChanged
    {
        private string _took;
        private ImageSource _glyph;
        private bool _spinning;
        public string Name { get; set; }
        /// <summary>Notifies, as do Took and Spinning: the running step's circle and time follow its progress and the clock.</summary>
        public ImageSource Glyph
        {
            get => _glyph;
            set { if (_glyph == value) return; _glyph = value; Changed(nameof(Glyph)); }
        }
        public string Took
        {
            get => _took;
            set { _took = value; Changed(nameof(Took)); }
        }
        public bool Spinning
        {
            get => _spinning;
            set { if (_spinning == value) return; _spinning = value; Changed(nameof(Spinning)); }
        }
        public event PropertyChangedEventHandler PropertyChanged;
        private void Changed(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
        public FontWeight Weight { get; set; } = FontWeights.Normal;
        public Brush Brush { get; set; }
        /// <summary>What the circle says, for screen readers.</summary>
        public string Status { get; set; }
    }

    /// <summary>
    /// The window for the technician's commands. Each command runs Program.Execute on one worker thread, start to finish
    /// (KeepAwake and the finish mutex belong to that thread); messages, progress, checks and prompts come back through
    /// this sink and the Dispatcher. Choices are remembered per user; keys live in PasswordBoxes only and are never saved.
    /// </summary>
    internal partial class MainWindow : Window, IUiSink
    {
        private readonly Options _launch;
        private readonly WindowSettings _settings = WindowSettings.Load();
        private readonly DispatcherTimer _clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private readonly DispatcherTimer _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        private readonly ObservableCollection<StepRow> _steps = new ObservableCollection<StepRow>();
        private readonly Dictionary<string, TimeSpan> _stepTook = new Dictionary<string, TimeSpan>();
        /// <summary>Steps in the order they started, for commands without a plan.</summary>
        private readonly List<string> _stepOrder = new List<string>();
        private Page _page = Page.Device;
        private string _logFile;
        /// <summary>The running command's log, for what the window itself says during the run (a refused cancel).</summary>
        private Logger _runLog;
        private bool _busy;
        private static readonly TimeSpan PendingPoll = TimeSpan.FromMinutes(5);
        /// <summary>When the results were last read, and the devices still upgrading looked at.</summary>
        private DateTime _resultsRead;
        private DateTime _runStarted;
        private List<string> _plan;
        private int _stepIndex = -1;
        private string _stepName;
        private DateTime _stepStarted;
        /// <summary>The step a failed, blocked or stopped run ended in: its circle says so instead of a check.</summary>
        private string _stoppedStep;
        private bool _runSpinning;
        private static readonly Dictionary<int, ImageSource> Rings = new Dictionary<int, ImageSource>();
        /// <summary>The furthest the current step got: DISM reports several 0–100% runs per step, the overall bar only moves forward.</summary>
        private int _stepPeak;
        /// <summary>The command running, or the last one that ran.</summary>
        private Command _runCommand;
        private Page _runOwnerPage = Page.Device;
        private bool _runOwnerRemoteUpdates;
        private bool _runOwnerMaintBulk;
        private bool _runCardShown;
        /// <summary>Its options: the upgrade's sheet notes the operator's choices there, for a run that goes on after a restart.</summary>
        private Options _runOptions;
        /// <summary>The current step's parts, when its flow counted them; null: each DISM run has its own bar.</summary>
        private StepParts _parts;
        /// <summary>When the running DISM last showed activity; null when none runs.</summary>
        private DateTime? _dismActive;
        private string _lastProblem;

        private readonly Dictionary<System.Windows.Controls.Button, CopyFeedback> _copyFeedback =
            new Dictionary<System.Windows.Controls.Button, CopyFeedback>();
        private sealed class CopyFeedback
        {
            public DispatcherTimer Timer { get; set; }
            public object OriginalTip { get; set; }
            public object OriginalForeground { get; set; }
            public System.Windows.Controls.ToolTip Popup { get; set; }
        }

        /// <summary>The exit code of the last command, returned when the window closes.</summary>
        public int ExitCode { get; private set; }

        public static int Run(Options launch)
        {
            // Started from Explorer: the console subsystem gave us a console window nobody needs.
            if (ConsoleSink.OwnsConsole()) Native.FreeConsole();
            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            // An exception on the UI thread must not end the process while Setup or DISM runs on the worker.
            app.DispatcherUnhandledException += (s, e) =>
            {
                var logPath = Path.Combine(Path.GetTempPath(), "WindowsUpgradeTool-window.log");
                try
                {
                    File.AppendAllText(logPath, $"{DateTime.Now:s} {e.Exception}{Environment.NewLine}");
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // Nowhere to write it; the message below still shows.
                }
                MessageBox.Show(e.Exception.Message + "\n\nDetails were saved to:\n" + logPath, Branding.Current?.Tool ?? Branding.DefaultTool, MessageBoxButton.OK, MessageBoxImage.Error);
                e.Handled = true;
            };
            try
            {
                app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/WindowsUpgradeTool;component/Gui/Theme.xaml") });
                var window = new MainWindow(launch);
                Ui.Sink = window;
                app.Run(window);
                return window.ExitCode;
            }
            catch (Exception ex)
            {
                // The console is gone, so this is the only place a startup failure can show.
                MessageBox.Show("The window couldn't start:\n\n" + ex, Branding.Current.Tool, MessageBoxButton.OK, MessageBoxImage.Error);
                return Core.ExitCode.Error;
            }
        }

        private MainWindow(Options launch)
        {
            _launch = launch;
            InitializeComponent();
            FocusCues.Track(this);
            InitHelp();
            SwitchRows.Track(this);
            foreach (var box in new[] { PwdProKey, PwdEsu1, PwdEsu2, PwdEsu3 }) KeyFields.Attach(box);
            LstSteps.ItemsSource = _steps;
            LstDeviceSteps.ItemsSource = _steps;
            LstEsuSteps.ItemsSource = _steps;
            FollowAttention();
            InitDevice();
            InitBuild();
            InitResults();
            InitRemote();
            InitMaintenance();
            InitSettings();
            InitEsu();
            if (Enum.TryParse(_settings.Page, out Page remembered) && remembered != Page.BuildRunning && remembered != Page.DeviceDetail)
                _page = remembered;
            if (launch != null) Prefill(launch);
            _clock.Tick += (s, e) =>
            {
                TxtElapsed.Text = Words(DateTime.Now - _runStarted) + " so far"
                                  + (_dismActive is DateTime active
                                      ? " · " + DismActivity.Describe(DateTime.UtcNow - active, image: _runCommand == Command.PatchIso || _runCommand == Command.UpdateBoot)
                                      : "");
                var running = _busy ? _steps.FirstOrDefault(r => r.Name == _stepName) : null;
                if (running != null) running.Took = Clock(DateTime.Now - _stepStarted);
            };
            // The finish task works in the background: keep Status current while it's on screen.
            _statusTimer.Tick += (s, e) =>
            {
                if (!_busy && _page == Page.Device) RefreshStatus();
                // A remote run started on this device while the window is open shows too.
                WatchLocalRun();
                // Devices upgraded from here are collected once they've finished, whichever page is open.
                if (!_busy && DateTime.UtcNow - _resultsRead > PendingPoll && Pending.Read().Devices.Count > 0) LoadResults();
            };
            _statusTimer.Start();
            Loaded += (s, e) =>
            {
                FitScreen();
                FitLogBoxes();
                ShowPage(_page == Page.ResultsSetup ? Page.Results : _page);
                AutoRun();
                WatchLocalRun();
                StartQuietly();
            };
        }

        /// <summary>What the window does in the background when it opens; none of it is worth a message when it can't.</summary>
        private void StartQuietly()
        {
            if (!_settings.NoUpdateCheck && _launch == null) CheckForUpdate(asked: false);
            // Devices upgraded from here that have finished since, whichever page is open.
            if (_page != Page.Results && Pending.Read().Devices.Count > 0) LoadResults();
            Task.Run(() =>
            {
                Updater.RemoveOld();
                try
                {
                    Results.CatchUpStick(QuietLog());
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // The stick was pulled out: the next start from it copies the result.
                }
            });
        }

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            if (_tourLayer == null && e.Key == Key.OemComma && Keyboard.Modifiers == ModifierKeys.Control)
            {
                ShowPage(Page.Settings);
                e.Handled = true;
                return;
            }
            base.OnPreviewKeyDown(e);
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            // Following a remote run stops nothing when the window closes.
            if (_busy && !_runWatching && !Flows.RemoteFlow.FollowingOnly)
            {
                Problem("Still working", "Use Cancel to stop and clean up first. Windows Setup can't be stopped once it runs.");
                e.Cancel = true;
            }
            else if (_bulkCollectingLogs)
            {
                Problem("Still working", "Wait for bulk log collection to finish before closing.");
                e.Cancel = true;
            }
            else if (!MayStopBatch("Stop and Close")) e.Cancel = true;
            else
            {
                _remoteProbeCts?.Cancel();
                _bulkProbeCts?.Cancel();
                _batch?.Dispose();
                SaveSettings();
            }
            base.OnClosing(e);
        }

        private void MainColumn_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            FitRunCard();
            FitLogBoxes();
        }

        /// <summary>The progress card takes about half the column at most, so the page below keeps room and scrolls.</summary>
        private void FitRunCard() => RunCard.MaxHeight = Math.Max(150, MainColumn.ActualHeight * 0.55);

        private void DetailLayout_SizeChanged(object sender, SizeChangedEventArgs e) => FitLogBoxes();

        private void FitLogBoxes()
        {
            if (MainColumn == null || MainColumn.ActualHeight <= 0) return;
            if (TxtDetailLog != null)
            {
                double viewport = PnlDeviceDetail != null && PnlDeviceDetail.ActualHeight > 0
                    ? PnlDeviceDetail.ActualHeight
                    : Math.Max(0, MainColumn.ActualHeight - 220);
                double headerH = SecDetailLogsHeader != null && SecDetailLogsHeader.ActualHeight > 0
                    ? SecDetailLogsHeader.ActualHeight + 28
                    : 54;
                double footerH = TxtDetailLogsFooter != null && TxtDetailLogsFooter.ActualHeight > 0
                    ? TxtDetailLogsFooter.ActualHeight + 8
                    : 26;
                double logsChrome = headerH + 22 + footerH + 8;
                double maxFit = Math.Max(80, Math.Floor(viewport - logsChrome));
                double above = PnlDetailAboveLogs != null && PnlDetailAboveLogs.ActualHeight > 0
                    ? PnlDetailAboveLogs.ActualHeight
                    : 0;
                double remaining = Math.Floor(viewport - above - logsChrome);
                double detailHeight = (above > 0 && remaining >= 180) ? remaining : maxFit;
                if (double.IsNaN(TxtDetailLog.Height) || Math.Abs(TxtDetailLog.Height - detailHeight) >= 1)
                    TxtDetailLog.Height = detailHeight;
            }
            if (TxtLog != null)
            {
                double statusViewport = PageDevice != null && PageDevice.ActualHeight > 0
                    ? PageDevice.ActualHeight
                    : MainColumn.ActualHeight;
                double statusMaxFit = Math.Max(80, Math.Floor(statusViewport - 150));
                double logHeight = Math.Min(statusMaxFit, Math.Max(140, Math.Round(statusViewport * 0.45)));
                if (double.IsNaN(TxtLog.Height) || Math.Abs(TxtLog.Height - logHeight) >= 1)
                    TxtLog.Height = logHeight;
            }
        }

        /// <summary>WPF doesn't keep a window on screen: on a small display the window shrinks and its pages scroll.</summary>
        private void FitScreen()
        {
            var area = SystemParameters.WorkArea;
            // A small or scaled screen wins over the minimum size too.
            MinWidth = Math.Min(MinWidth, area.Width);
            MinHeight = Math.Min(MinHeight, area.Height);
            Width = Math.Min(Width, area.Width);
            Height = Math.Min(Height, area.Height);
            Left = area.Left + (area.Width - Width) / 2;
            Top = area.Top + (area.Height - Height) / 2;
        }

        #region Pages

        private void Nav_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) return;
            if (sender == NavDevice && _page != Page.Device && !(_page == Page.Remote && !_remoteForUpdates))
            {
                if (SegThere.IsChecked == true) OpenRemote(false);
                else ShowPage(Page.Device);
            }
            else if (sender == NavEsu && _page != Page.Esu && !(_page == Page.Remote && _remoteForUpdates))
            {
                if (SegThere.IsChecked == true) OpenRemote(true);
                else ShowPage(Page.Esu);
            }
            else if (sender == NavResults && _page != Page.Results && _page != Page.ResultsSetup && _page != Page.DeviceDetail)
                ShowPage(Page.Results);
            else if (sender == NavBuild && _page != Page.BuildSetup && _page != Page.BuildRunning && _page != Page.BuildReady)
            {
                ShowPage(BuildPage());
                SyncBuildModeHeader();
            }
            else if (sender == NavMaint && _page != Page.Maintenance)
                ShowPage(Page.Maintenance);
            else if (sender == NavSettings && _page != Page.Settings) ShowPage(Page.Settings);
            else if (sender == NavAbout && _page != Page.About) ShowPage(Page.About);
        }

        private void Where_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) return;
            bool remote = SegThere.IsChecked == true;
            if (_page == Page.Device || (_page == Page.Remote && !_remoteForUpdates))
            {
                if (remote && (_page != Page.Remote || _remoteForUpdates)) OpenRemote(false);
                else if (!remote && _page != Page.Device) ShowPage(Page.Device);
            }
            else if (_page == Page.Esu || (_page == Page.Remote && _remoteForUpdates))
            {
                if (remote && (_page != Page.Remote || !_remoteForUpdates)) OpenRemote(true);
                else if (!remote && _page != Page.Esu) ShowPage(Page.Esu);
            }
            else if (_page == Page.Maintenance)
            {
                PrepareMaintenance(remote);
            }
        }

        private void ShowPage(Page page)
        {
            // Status is part of Upgrade: an older setting or the confirm task still asks for it by name.
            if (page == Page.Status) page = Page.Device;
            _page = page;
            var nav = (page == Page.Device || (page == Page.Remote && !_remoteForUpdates)) ? NavDevice
                : (page == Page.Esu || (page == Page.Remote && _remoteForUpdates)) ? NavEsu
                : page == Page.Maintenance ? NavMaint
                : page == Page.Settings ? NavSettings
                : page == Page.About ? NavAbout
                : page == Page.Results || page == Page.ResultsSetup || page == Page.DeviceDetail ? NavResults
                : NavBuild;
            if (nav.IsChecked != true) nav.IsChecked = true;
            if ((page == Page.Device || page == Page.Esu) && SegHere.IsChecked != true) SegHere.IsChecked = true;
            if (page == Page.Remote && SegThere.IsChecked != true) SegThere.IsChecked = true;

            PageDevice.Visibility = Show(page == Page.Device);
            PageResultsSetup.Visibility = Show(page == Page.ResultsSetup);
            PageResults.Visibility = Show(page == Page.Results);
            PageBuildSetup.Visibility = Show(page == Page.BuildSetup);
            PageBuildRunning.Visibility = Show(page == Page.BuildRunning);
            PageBuildReady.Visibility = Show(page == Page.BuildReady);
            PageEsu.Visibility = Show(page == Page.Esu);
            PageRemote.Visibility = Show(page == Page.Remote);
            PageMaintenance.Visibility = Show(page == Page.Maintenance);
            PageSettings.Visibility = Show(page == Page.Settings);
            PageAbout.Visibility = Show(page == Page.About);

            TxtTitle.Text = (page == Page.Device || (page == Page.Remote && !_remoteForUpdates)) ? "Upgrade"
                : (page == Page.Esu || (page == Page.Remote && _remoteForUpdates)) ? "Updates"
                : page == Page.ResultsSetup || page == Page.Results || page == Page.DeviceDetail ? "Results"
                : page == Page.Maintenance ? "Maintenance"
                : page == Page.Settings ? "Settings"
                : page == Page.About ? "About"
                : "Build ISO";
            BoxWhere.Visibility = Show(page == Page.Device || page == Page.Esu || page == Page.Remote || page == Page.Maintenance);
            BoxTarget.Visibility = Show(page == Page.Device || (page == Page.Remote && !_remoteForUpdates));
            BoxBuildMode.Visibility = Show(page == Page.BuildSetup || page == Page.BuildReady);
            BoxBuildTarget.Visibility = Show(page == Page.BuildSetup);
            BoxSettingsPane.Visibility = Show(page == Page.Settings);
            BoxSearch.Visibility = BtnResultsRefresh.Visibility = Show(page == Page.Results);
            BtnNewBuild.Visibility = Show(page == Page.BuildReady);
            SyncRunCard();

            if (page == Page.Device) RefreshStatus();
            if (page == Page.Results) LoadResults();
            if (page == Page.ResultsSetup) PrepareResultsSetup();
            if (page == Page.BuildSetup) { RefreshBuildSetup(); SyncBuildModeHeader(); }
            if (page == Page.BuildReady) { RefreshBuildReady(); SyncBuildModeHeader(); }
            if (page == Page.Esu) RefreshEsuPage();
            if (page == Page.Maintenance) PrepareMaintenance(SegThere.IsChecked == true);
            if (page == Page.Settings) PrepareSettings();
            if (page == Page.Remote) PrepareRemote();
        }

        private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

        private void SetRunCard(bool visible)
        {
            _runCardShown = visible;
            SyncRunCard();
        }

        private Page DetermineRunOwner(Options o, Command shown)
        {
            switch (shown)
            {
                case Command.PatchIso:
                case Command.WriteIso:
                case Command.UpdateIso:
                case Command.UpdateBoot:
                case Command.Stick:
                case Command.BootStick:
                    return Page.BuildSetup;
                case Command.Share:
                    return _page == Page.BuildReady || _page == Page.BuildSetup || _page == Page.BuildRunning
                        ? Page.BuildSetup : Page.Results;
                case Command.Unshare:
                    return Page.Results;
                case Command.Remote:
                case Command.RemoteRestart:
                    if (o.Computer == null && o.WatchRemote) return Page.Device;
                    if (_page == Page.Maintenance && o.Computer != null)
                    {
                        _runOwnerMaintBulk = true;
                        return Page.Maintenance;
                    }
                    _runOwnerRemoteUpdates = o.Command == Command.Esu || _remoteForUpdates;
                    return Page.Remote;
                case Command.Esu:
                    if (o.Computer != null)
                    {
                        _runOwnerRemoteUpdates = true;
                        return Page.Remote;
                    }
                    return Page.Esu;
                case Command.Update:
                    return _page;
                case Command.Cleanup:
                case Command.Repair:
                case Command.GoBack:
                case Command.Confirm:
                case Command.Unlock:
                    if (_page == Page.Maintenance)
                    {
                        _runOwnerMaintBulk = o.Computer != null;
                        return Page.Maintenance;
                    }
                    if (o.Computer != null)
                    {
                        _runOwnerRemoteUpdates = _remoteForUpdates;
                        return Page.Remote;
                    }
                    return Page.Device;
                default:
                    if (o.Computer != null)
                    {
                        _runOwnerRemoteUpdates = _remoteForUpdates;
                        return Page.Remote;
                    }
                    return Page.Device;
            }
        }

        private bool BannerBelongsToCurrentPage()
        {
            if (_runOwnerPage == Page.BuildSetup || _runOwnerPage == Page.BuildRunning || _runOwnerPage == Page.BuildReady)
                return _page == Page.BuildSetup || _page == Page.BuildRunning || _page == Page.BuildReady;
            if (_runOwnerPage == Page.Results || _runOwnerPage == Page.ResultsSetup || _runOwnerPage == Page.DeviceDetail)
                return _page == Page.Results || _page == Page.ResultsSetup || _page == Page.DeviceDetail;
            if (_runOwnerPage == Page.Remote)
                return _page == Page.Remote && _remoteForUpdates == _runOwnerRemoteUpdates;
            if (_runOwnerPage == Page.Maintenance)
                return _page == Page.Maintenance && (SegThere?.IsChecked == true) == _runOwnerMaintBulk;
            if (_runOwnerPage == Page.About || _runOwnerPage == Page.Settings)
            {
                if (_runCommand == Command.Update)
                    return _page == Page.About || (_page == Page.Settings && SegSetGeneral?.IsChecked == true);
                return _page == _runOwnerPage;
            }
            return _page == _runOwnerPage;
        }

        private void SyncRunCard()
        {
            if (RunCard == null) return;
            RunCard.Visibility = Show(_runCardShown && BannerBelongsToCurrentPage());
        }

        /// <summary>
        /// Results' attention count, wherever the results code writes it: a pill when there is one, and in the item's
        /// name, which is all a screen reader hears of the sidebar.
        /// </summary>
        private void FollowAttention() =>
            DependencyPropertyDescriptor.FromProperty(System.Windows.Controls.TextBlock.TextProperty, typeof(System.Windows.Controls.TextBlock))
                .AddValueChanged(TxtAttention, (s, e) =>
                {
                    int.TryParse(TxtAttention.Text, out var count);
                    PillAttention.Visibility = Show(count > 0);
                    System.Windows.Automation.AutomationProperties.SetName(NavResults,
                        count > 0 ? $"Results, {count} need{(count == 1 ? "s" : "")} attention" : "Results");
                });

        #endregion

        #region Remembered choices and the command line

        private static string ExeDir => Path.GetDirectoryName(Paths.RunningExe);

        private static string Existing(string path) =>
            !string.IsNullOrWhiteSpace(path) && (File.Exists(path) || Directory.Exists(path)) ? path : null;

        private static string Optional(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

        /// <summary>The newest ISO in a folder: a built one (with its manifest) for upgrading, a stock one for building.</summary>
        private static string IsoIn(string folder, bool built)
        {
            try
            {
                return !string.IsNullOrEmpty(folder) && Directory.Exists(folder)
                    ? Directory.GetFiles(folder, "*.iso").Where(f => File.Exists(f + PackageIndex.ManifestSuffix) == built)
                        .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
                    : null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return null;
            }
        }

        private void SaveSettings()
        {
            _settings.Page = _page.ToString();
            SaveDeviceSettings();
            SaveBuildSettings();
            _settings.Save();
        }

        /// <summary>Command-line values win over remembered ones.</summary>
        private void Prefill(Options o)
        {
            switch (o.Command)
            {
                case Command.Confirm:
                    // The confirm task: show the rollback, but leave the decision to the operator.
                    _page = Page.Device;
                    return;
                case Command.PatchIso:
                    _page = Page.BuildSetup;
                    PrefillBuild(o);
                    return;
                default:
                    _page = Page.Device;
                    PrefillDevice(o);
                    return;
            }
        }

        /// <summary>A command on the command line runs once the window is up, with its /Yes and /NoRestart. Confirm waits for a click.</summary>
        private void AutoRun()
        {
            if (_launch == null) return;
            switch (_launch.Command)
            {
                case Command.Check:
                case Command.Scan:
                case Command.Upgrade:
                    RunDevice(_launch.Command, _launch);
                    break;
                case Command.Cleanup:
                    Start(new Options { Command = Command.Cleanup });
                    break;
                case Command.Repair:
                    Start(new Options { Command = Command.Repair, ForceCheck = _launch.ForceCheck, TempDrive = _launch.TempDrive, Yes = _launch.Yes, NoRestart = _launch.NoRestart, Resumed = _launch.Resumed });
                    break;
                case Command.PatchIso:
                    RunBuild(_launch.FromMicrosoft, _launch);
                    break;
            }
        }

        #endregion

        #region Running a command

        private async void Start(Options o)
        {
            if (_busy) return;
            var error = CommandLine.Validate(o);
            if (error != null)
            {
                Problem("That can't start", error);
                return;
            }

            Logger log;
            try
            {
                log = new Logger(Program.LogFile(o));
            }
            catch (Exception ex) when (ex is ToolException || ex is IOException || ex is UnauthorizedAccessException
                                       || ex is ArgumentException || ex is NotSupportedException)
            {
                Problem("The log can't be written", ex.Message);
                return;
            }

            SaveSettings();
            _logFile = log.File;
            // Following this device's remote run: its own log, written live by the tool running it, is the one to read.
            if (o.WatchRemote && o.Computer == null) _logFile = Path.Combine(Paths.Logs, "WindowsUpgradeTool.log");
            _runLog = log;
            _lastProblem = null;
            // A run on another device is the window's own kind: this device's page and story stay as they are.
            var shown = o.Command == Command.RemoteRestart ? Command.RemoteRestart
                : o.Computer != null ? Command.Remote : o.Command;
            _runOwnerPage = DetermineRunOwner(o, shown);
            _runCommand = shown;
            _runWatching = o.WatchRemote;
            _runElsewhere = o.Computer != null;
            _runRemoteComputer = o.Computer != null ? RemoteRun.Computer(o.Computer) : null;
            if (_runRemoteComputer != null && !o.RestartRemote && !o.WatchRemote && Same(_runRemoteComputer, _remoteRestartComputer))
                ClearRemoteRestart();
            _runIgnoredChecks = o.IgnoreFailedChecks;
            _runOptions = o;
            // Nothing restarts the device under a running command; a device command starts the device's story afresh.
            _restartTimer.Stop();
            if (IsLocalDeviceCommand(shown) && o.Computer == null && !o.WatchRemote) ClearRestart();
            // The same progress screen for a run here or on another device; the page header says which (LoadDevice puts it back).
            TxtStepsHeader.Text = o.WatchRemote ? "Started remotely" + (RemoteRunFrom() is string from ? " from " + from : "")
                : "Running on this device";
            if (o.WatchRemote && o.Computer == null)
            {
                ShowLocalSections(false);
                ShowPage(Page.Device);
            }
            if (o.Computer != null && _runOwnerPage == Page.Remote)
            {
                TxtRemoteStepsHeader.Text = o.RestartRemote ? "Restarting " + _runRemoteComputer
                    : o.WatchRemote ? "Following " + _runRemoteComputer
                    : "Running on " + _runRemoteComputer;
                ShowPage(Page.Remote);
            }
            _checksArrived = false;
            _plan = null;
            _stepIndex = -1;
            _stepName = null;
            _stepTook.Clear();
            _stepOrder.Clear();
            _stoppedStep = null;
            _steps.Clear();
            Cancellation.Reset();
            SetBusy(true);
            _runStarted = DateTime.Now;
            SetGlyph(RunGlyph, "GlyphRunning");
            TxtStep.Text = "Starting…";
            TxtStepDetail.Text = "";
            WrapStepDetail(false);
            TxtCountdown.Visibility = TxtWhereLogs.Visibility = TxtSupport.Visibility = Visibility.Collapsed;
            PnlOutcomeLogs.Visibility = Visibility.Collapsed;
            BtnRunLog.Visibility = Visibility.Visible;
            TxtElapsed.Text = "";
            _clock.Start();
            _buildRunning = o.Command == Command.PatchIso;
            if (_buildRunning)
            {
                ShowBuildFacts(o);
                ShowPage(Page.BuildRunning);
            }
            log.Detail($"Windows Upgrade Tool {Program.Version} {o.Command} (window) on {Environment.MachineName}");
            try
            {
                ExitCode = await Task.Run(() => Program.Execute(o, log));
            }
            finally
            {
                // The window comes back first: nothing after this may leave it busy.
                _buildRunning = false;
                var lastStep = _stepName;
                CloseStep();
                _clock.Stop();
                SetBusy(false);
                log.Detail("Log: " + log.File);
                _stoppedStep = ExitCode == Core.ExitCode.Ok || ExitCode == Core.ExitCode.RestartRequired ? null : lastStep;
                // A 3010 from the repairs: nothing was staged, and the run goes on after the restart.
                _repairRestart = shown != Command.Remote && ExitCode == Core.ExitCode.RestartRequired && Flows.RepairFlow.RestartAsked
                                 && (shown == Command.Upgrade || shown == Command.Check || shown == Command.Scan || shown == Command.Repair);
                RefreshSteps();
                if (o.WatchRemote && o.Computer == null && ExitCode == Core.ExitCode.Cancelled) _watchHereStopped = true;
                ShowOutcome(shown, ExitCode);
                AfterRun(shown, ExitCode);
            }
        }

        /// <summary>This computer's readiness: hidden while the page shows a run on another device.</summary>
        private void ShowLocalSections(bool show)
        {
            foreach (var element in new UIElement[] { TxtReadinessHeader, GrpReadiness })
                element.Visibility = Show(show);
        }

        private void SetBusy(bool busy)
        {
            _busy = busy;
            // Show Me never stands in front of work starting or ending.
            EndTour();
            // Only what starts or changes something: the pages still scroll, and their logs and lists can still be read.
            // Controls whose IsEnabled is set elsewhere (Scan, Upgrade, Prepare) are disabled through their row or follow
            // _busy in RenderHero.
            foreach (var element in new UIElement[]
                     {
                         BtnFinish, BtnStatusExport, BtnRemoveLock, BtnGoBack, BtnDeleteOld, BtnChooseMedia, BtnChangeMedia, BtnRestartNow, BtnRestartLater,
                         BtnCheckOnly, BtnCheckPassed, ChkSkipChecks, ChkUpgradeOnline, LstIssues, PnlRemote, BtnRemoteMediaClear, ChkRemoteOnline, BtnRemoveShare, BtnAddResults, BtnChangeLocation,
                         BtnDeviceWatch, BtnDeviceRetry, BtnUpgradeReady, BtnUpdate, BtnUpdateRestart, BtnSaveLogs,
                         RowScan, RowProKey, RowDrivers, RowWarningsScan, RowWarningsStatus, PnlMaintLocal, PnlMaintBulk,
                         BoxTarget, BoxBuildTarget, BtnBuild, BtnNewBuild,
                         BtnEsuInstall, BtnEsuCheck, BtnEsuCheckPassed, BtnEsuSource, BtnEsuSourceClear, ChkEsuOnline,
                         BtnSetUpdateCheck, BtnSetUpdateInstall, BtnSetUpdateRestart,
                     })
                element.IsEnabled = !busy;
            // The other pages' own content, inside their scroll viewers.
            foreach (var page in new[] { PageResultsSetup, PageBuildSetup, PageBuildReady })
                ((UIElement)page.Content).IsEnabled = !busy;
            UpdateGate();
            SyncUpdateUi();
            SetRunCard(true);
            // A device command's progress takes the main card's place, with its step circles; the card comes back after.
            if (busy && IsLocalDeviceCommand(_runCommand) && !_runElsewhere)
            {
                HeroDevice.Visibility = Visibility.Collapsed;
                PnlDeviceSteps.Visibility = Visibility.Visible;
                RefreshStatus();
            }
            else if (busy && _runOwnerPage == Page.Remote && (_runCommand == Command.Remote || _runCommand == Command.RemoteRestart))
            {
                PnlRemote.Visibility = Visibility.Collapsed;
                PnlRemoteSteps.Visibility = Visibility.Visible;
            }
            else if (busy && _runCommand == Command.Esu && !_runElsewhere)
            {
                PnlEsuSteps.Visibility = Visibility.Visible;
            }
            BtnCancel.Visibility = Show(busy);
            BtnCancel.IsEnabled = busy;
            if (busy)
            {
                BtnRunRetry.Visibility = Visibility.Collapsed;
                BtnRemoteRestart.Visibility = Visibility.Collapsed;
            }
            BtnDismiss.Visibility = Show(!busy);
            PbProgress.Visibility = Show(busy);
            ResetStepBar();
            UpdateRings();
        }

        private static string StoppedDetail(Command command)
        {
            switch (command)
            {
                case Command.PatchIso: return "No image left mounted and no half-written ISO; downloads are kept. Start again when ready.";
                case Command.UpdateBoot: return "The ISO is unchanged. Start again when ready.";
                case Command.UpdateIso: return "The ISO is unchanged. Keys that were already added are kept. Start again when ready.";
                case Command.WriteIso: return "The media folder is unchanged. Start again when ready.";
                case Command.BootStick: return "The stick may be half written: make it again before using it.";
                case Command.Stick: return "The copy on the stick may be incomplete: copy it again before using it.";
                case Command.Share: return "The folder may be half copied or not shared yet: create the share again.";
                case Command.Remote:
                case Command.RemoteRestart:
                    return Flows.RemoteFlow.Leftovers?.Summary() ?? (Flows.RemoteFlow.Started
                        ? "The run continues on the device. Only the progress display was stopped."
                        : "Nothing was started on the device.");
                default: return "See the details for what was done before it stopped.";
            }
        }

        /// <summary>What happens after the restart the repairs need.</summary>
        private string RepairRestartText(Command command) =>
            "The repairs need a restart" + (command == Command.Upgrade ? "; the upgrade hasn't started. " : ". ")
            + (Flows.RepairFlow.Resumes ? "The tool opens and goes on when an administrator signs in." : "Open the tool again afterwards.");

        /// <summary>The card says how the run ended, in a glyph and words, until it's dismissed or the next run starts.</summary>
        private void ShowOutcome(Command command, int exitCode)
        {
            string glyph, title, detail;
            switch (exitCode)
            {
                case Core.ExitCode.Ok:
                    // A run can succeed with something to look at (a warning): it stays on the card.
                    glyph = "GlyphPassed"; title = Done(command); detail = _lastProblem ?? "";
                    if (command == Command.Remote && Flows.RemoteFlow.Waiting is string waiting)
                    {
                        title = $"{Flows.RemoteFlow.Computer} is {(_runOptions?.Command == Command.Esu ? "updated" : "upgraded")}";
                        detail = waiting + " Its result is collected when it's done.";
                    }
                    else if (command == Command.RemoteRestart || (command == Command.Remote && _runOptions?.RestartRemote == true))
                    {
                        title = $"Restarted {Flows.RemoteFlow.Computer ?? _runRemoteComputer ?? "the device"}";
                        detail = _lastProblem ?? "Signed-in users get 2 minutes to save their work.";
                    }
                    break;
                case Core.ExitCode.RestartRequired:
                    // The repair before Setup stopped the upgrade for a restart: nothing was staged yet.
                    if (_repairRestart)
                    {
                        glyph = "GlyphAction"; title = "Restart to continue"; detail = RepairRestartText(command);
                    }
                    else if (command == Command.Remote && Flows.RemoteFlow.LostContact)
                    {
                        glyph = "GlyphPassed"; title = "The device is restarting"; detail = _lastProblem ?? "";
                    }
                    else if (command == Command.Remote && Flows.RemoteFlow.FinishRestartPending)
                    {
                        glyph = "GlyphAction"; title = "Waiting for restart to finish updates";
                        detail = Flows.RemoteFlow.NeedsRestart
                            ? "Updates are installed. Click Restart Now to restart the device and finish them."
                            : "Updates are installed. The updates finish after the device restarts.";
                    }
                    else if (command == Command.Remote && Flows.RemoteFlow.Staged)
                    {
                        glyph = "GlyphPassed"; title = "Upgrade started on the device";
                        detail = Flows.RemoteFlow.NeedsRestart
                            ? "Setup is ready. Click Restart Now to restart the device and continue."
                            : "Setup is ready. The upgrade continues after the device restarts.";
                    }
                    else if (command == Command.Remote && Flows.RemoteFlow.RestartSent)
                    {
                        glyph = "GlyphPassed";
                        title = $"{Flows.RemoteFlow.Computer ?? "The device"} is restarting";
                        detail = Flows.RemoteFlow.RestartResumes
                            ? "Signed-in users get 2 minutes to save their work. The upgrade continues automatically after the restart."
                            : "Signed-in users get 2 minutes to save their work. Run the upgrade again after the restart.";
                    }
                    else if (command == Command.Remote)
                    {
                        glyph = "GlyphAction"; title = "The device needs a restart";
                        detail = Flows.RemoteFlow.NeedsRestart
                            ? Flows.RemoteFlow.RestartForRepairs
                                ? Flows.RemoteFlow.RestartResumes
                                    ? "Its repairs need a restart first. Click Restart Now to restart and continue automatically."
                                    : "Its repairs need a restart first. Click Restart Now to restart the device."
                                : string.Join(" ", new[] { "Click Restart Now to restart the device.", _lastProblem }.Where(s => !string.IsNullOrEmpty(s)))
                            : "Its repairs need a restart first. " + (_lastProblem ?? "");
                    }
                    else
                    {
                        glyph = "GlyphPassed"; title = Done(command); detail = "Restart the device to continue.";
                    }
                    break;
                case Core.ExitCode.Cancelled:
                    glyph = "GlyphWarning"; title = "Stopped"; detail = StoppedDetail(command); break;
                case Core.ExitCode.Blocked:
                    glyph = "GlyphAction";
                    title = command == Command.Check || command == Command.Scan || command == Command.Upgrade || command == Command.Remote
                        ? "Can't upgrade yet" : $"{CommandName(command)} couldn't start";
                    detail = _lastProblem ?? (command == Command.Remote ? "The device's checks failed; its lines in the log say which." : "Fix the problems shown, then try again.");
                    break;
                case Core.ExitCode.BiosPasswordNeeded:
                    glyph = "GlyphLock"; title = "The firmware needs its setup password"; detail = _lastProblem ?? ""; break;
                case Core.ExitCode.FirmwareSetupNeeded:
                    glyph = "GlyphAction"; title = "Change it in the firmware settings"; detail = _lastProblem ?? ""; break;
                default:
                    glyph = "GlyphProblem";
                    title = command == Command.Scan ? "The compatibility scan found problems" : $"{CommandName(command)} didn't finish";
                    detail = _lastProblem ?? "See the details and the log.";
                    break;
            }
            // Freeing up space says how much it freed, then anything to look at.
            if (command == Command.Cleanup && (exitCode == Core.ExitCode.Ok || exitCode == Core.ExitCode.RestartRequired) && Flows.CleanupFlow.Freed is long freed)
                detail = string.Join(" ", new[] { FreedWords(freed), detail }.Where(s => !string.IsNullOrEmpty(s)));
            // A build that couldn't write its ISO kept the media as a folder: finished, but not what was asked.
            if (command == Command.PatchIso && exitCode == Core.ExitCode.Ok && LastMediaFolder() != null)
            {
                glyph = "GlyphWarning";
                title = "Media folder built, not an ISO";
                detail = (_lastProblem ?? "The ISO couldn't be written.") + " Write ISO on Build ISO makes it without building again.";
            }
            // A remote run says what's known about the device, and no more: not reaching it is not its upgrade failing.
            if (command == Command.Remote && exitCode != Core.ExitCode.Ok && exitCode != Core.ExitCode.RestartRequired && exitCode != Core.ExitCode.Cancelled)
                RemoteOutcome(exitCode, out glyph, out title, out detail);
            ShowWhereLogs(command);
            if (glyph == "GlyphProblem") BrandingLook.ShowContacts(TxtSupport, Branding.Current);
            else TxtSupport.Visibility = Visibility.Collapsed;
            SetGlyph(RunGlyph, glyph);
            TxtStep.Text = title;
            TxtStepDetail.Text = detail;
            WrapStepDetail(true);
            TxtElapsed.Text = "Took " + Words(DateTime.Now - _runStarted);
            BtnRemoteRestart.Visibility = Show((command == Command.Remote || command == Command.RemoteRestart) && Flows.RemoteFlow.NeedsRestart && !string.IsNullOrEmpty(Flows.RemoteFlow.Computer));
            BtnRunRetry.Visibility = Show(CanRetryRun(exitCode) && BtnRemoteRestart.Visibility != Visibility.Visible);
            PnlOutcomeLogs.Visibility = Show(glyph == "GlyphProblem");
            BtnRunLog.Visibility = Show(glyph != "GlyphProblem");
            // The bundle holds this device's logs or the remote computer's collected folder: offered when one of them is there.
            var remoteDir = _runRemoteComputer != null ? Path.Combine(Paths.WorkDir, RemoteRun.Folder, _runRemoteComputer) : null;
            BtnOutcomeExport.Visibility = Show((_logFile != null && _logFile.StartsWith(Paths.Logs, StringComparison.OrdinalIgnoreCase))
                                               || (remoteDir != null && Directory.Exists(remoteDir)));
        }

        /// <summary>Where this run's logs are, on the device and elsewhere: only places they were really written to.</summary>
        private void ShowWhereLogs(Command command)
        {
            bool remote = command == Command.Remote && _runElsewhere;
            if (!remote && command != Command.Check && command != Command.Scan && command != Command.Upgrade || remote && !Flows.RemoteFlow.Started)
            {
                TxtWhereLogs.Visibility = Visibility.Collapsed;
                return;
            }
            var places = new List<string>();
            if (remote) places.Add(Path.Combine(Paths.WorkDir, RemoteRun.Folder, Flows.RemoteFlow.Computer));
            else places.Add(Paths.Logs);
            places.AddRange(Results.Copies);
            TxtWhereLogs.Text = "Logs: " + string.Join(" · ", places.Distinct(StringComparer.OrdinalIgnoreCase));
            TxtWhereLogs.Visibility = Visibility.Visible;
        }

        /// <summary>No tuples on .NET Framework 4.6 without a package: out parameters.</summary>
        private void RemoteOutcome(int exitCode, out string glyph, out string title, out string detail)
        {
            var pc = Flows.RemoteFlow.Computer ?? "the device";
            detail = _lastProblem ?? "See the log.";
            glyph = "GlyphWarning";
            if (!Flows.RemoteFlow.Started) title = Flows.RemoteFlow.NotReached ?? $"Couldn't connect to {pc}";
            else if (Flows.RemoteFlow.LostContact) title = $"Lost contact with {pc}";
            else if (Flows.RemoteFlow.DeviceExitCode == null) title = $"Couldn't tell how the run on {pc} ended";
            else if (exitCode == Core.ExitCode.Blocked)
            {
                glyph = "GlyphAction";
                title = $"Can't upgrade {pc} yet";
            }
            else
            {
                glyph = "GlyphProblem";
                title = exitCode == Core.ExitCode.Failed ? $"The upgrade on {pc} failed" : $"The tool on {pc} stopped with an error";
            }
        }

        /// <summary>"Freed 3.2 GB; C: now has 41.0 GB free."</summary>
        private static string FreedWords(long freed)
        {
            var system = new DriveInfo(Paths.SystemDriveRoot);
            var now = $"{system.Name.TrimEnd('\\')} now has {Core.Text.Gb(system.AvailableFreeSpace)} free.";
            return freed < Core.Thresholds.GiB / 10 ? "There was little to clean; " + now : $"Freed {Core.Text.Gb(freed)}; {now}";
        }

        /// <summary>While a command runs its detail is one line that changes often; how it ended is read in full.</summary>
        private void WrapStepDetail(bool wrap)
        {
            TxtStepDetail.TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
            TxtStepDetail.TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis;
        }

        private static string CommandName(Command c)
        {
            switch (c)
            {
                case Command.Check: return "The check";
                case Command.Scan: return "The compatibility scan";
                case Command.Upgrade: return "The upgrade";
                case Command.Cleanup: return "Freeing up space";
                case Command.Repair: return "Repairing the device";
                case Command.Esu: return "Installing ESU and updates";
                case Command.PatchIso: return "The build";
                case Command.Finish: return "The post-upgrade steps";
                case Command.Confirm: return "Deleting the previous Windows";
                case Command.GoBack: return "Going back";
                case Command.Unlock: return "Removing the lock";
                case Command.Share: return "Creating the share";
                case Command.Unshare: return "Removing the share";
                case Command.Update: return "The update";
                case Command.Stick: return "Copying to the stick";
                case Command.UpdateBoot: return "Updating the boot image";
                case Command.UpdateIso: return "Updating ESU keys and updates";
                case Command.WriteIso: return "Writing the ISO";
                case Command.BootStick: return "Making the bootable stick";
                case Command.ExportLogs: return "Exporting the logs";
                case Command.PrepareWin11: return "Preparing for Windows 11";
                case Command.Remote: return "The remote upgrade";
                case Command.RemoteRestart: return "Restarting the device";
                default: return c.ToString();
            }
        }

        private static string Done(Command c)
        {
            switch (c)
            {
                case Command.Check: return "Check finished";
                case Command.Scan: return "No compatibility problems found";
                case Command.Upgrade: return "Upgrade started";
                case Command.Cleanup: return "Cleanup complete";
                case Command.Repair: return "Repairs complete";
                case Command.Esu: return "Update complete";
                case Command.PatchIso: return "ISO built";
                case Command.Finish: return "Post-upgrade steps ran";
                case Command.Confirm: return "Previous installation removed";
                case Command.GoBack: return "Going back to the previous Windows";
                case Command.Unlock: return "Lock removed";
                case Command.Share: return "Share created";
                case Command.Unshare: return "Share removed";
                case Command.Update: return "Tool updated";
                case Command.Stick: return "Upgrade stick ready";
                case Command.UpdateBoot: return "Boot image updated";
                case Command.UpdateIso: return "ESU keys and updates up to date";
                case Command.WriteIso: return "ISO written";
                case Command.BootStick: return "Bootable stick ready";
                case Command.ExportLogs: return "Logs exported";
                case Command.PrepareWin11: return "Firmware changes made";
                case Command.Remote: return "Finished on the device";
                case Command.RemoteRestart: return "Restarted";
                default: return "Done";
            }
        }

        private void AfterRun(Command command, int exitCode)
        {
            LoadDevice();
            RefreshStatus();
            if (command == Command.Check || command == Command.Scan || command == Command.Upgrade) RefreshReadiness(command, exitCode);
            if (command == Command.Cleanup || command == Command.Repair || command == Command.Unlock || command == Command.PrepareWin11) MarkChecksStale();
            if (command == Command.Remote || command == Command.RemoteRestart)
            {
                ShowLocalSections(true);
                LoadResults();
            }
            // Free Up Space or Repair from a failed check: what failed is checked again, the rest kept.
            var recheck = _recheckAfter;
            _recheckAfter = null;
            if ((command == Command.Cleanup || (command == Command.Repair && !_repairRestart)) && recheck != null && (exitCode == Core.ExitCode.Ok || exitCode == Core.ExitCode.RestartRequired))
                Dispatcher.BeginInvoke(new Action(() => CheckFailedAgain(recheck)));
            if (IsDeviceCommand(command)) AfterDeviceRun(command, exitCode);
            // update-iso, patch-iso, or write-iso changed or replaced the built ISO: ESU updates check runs again.
            if (command == Command.UpdateIso || command == Command.PatchIso || command == Command.WriteIso) _esuCheckFor = null;
            if (command == Command.Esu) PnlEsuSteps.Visibility = Visibility.Collapsed;
            // What changes ESU or the updates: the ESU page checks again, now if it's open, else when it next opens.
            if (command == Command.Esu || command == Command.Upgrade || command == Command.Finish || command == Command.GoBack)
            {
                ForgetEsuCheck();
                if (_page == Page.Esu) RefreshEsuPage(force: true);
            }
            if (command == Command.UpdateBoot || command == Command.UpdateIso) RefreshBuildReady();
            if (command == Command.WriteIso)
            {
                _readyIso = exitCode == Core.ExitCode.Ok ? LastBuild() : _readyIso;
                ShowPage(exitCode == Core.ExitCode.Ok && _readyIso != null ? Page.BuildReady : Page.BuildSetup);
            }
            if (command == Command.PatchIso && exitCode == Core.ExitCode.Ok)
            {
                _readyIso = LastBuild();
                // The keys just typed are the new build's: the next build reuses them.
                _enteringKeys = false;
            }
            if (command == Command.PatchIso) ShowPage(exitCode == Core.ExitCode.Ok && _readyIso != null ? Page.BuildReady : Page.BuildSetup);
            if (command == Command.Unshare) AfterUnshare(exitCode);
            if (command == Command.Update) AfterUpdate();
            if (command == Command.Share && exitCode == Core.ExitCode.Ok) AfterShareCreated();
            if (command == Command.PrepareWin11) AfterPrepareWin11(exitCode);
            if (_page == Page.Results) LoadResults();
            if (_page == Page.BuildReady) RefreshBuildReady();
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            // A build is mostly downloads and image work: one click shouldn't throw it away. It may end while the sheet is open.
            if (_runCommand == Command.PatchIso
                && (!SheetWindow.Ask(this, "Stop the build?", "Downloads are kept.", "Stop Build", SheetRole.Destructive, Glyph("GlyphWarning"), cancel: "Keep Building")
                    || !_busy))
                return;
            if (!Cancellation.Request(out var message))
            {
                _runLog?.Info(message);
                TxtStepDetail.Text = message;
                return;
            }
            _runLog?.Info("Cancel asked. " + message);
            BtnCancel.IsEnabled = false;
            TxtStep.Text = "Cancelling…";
            TxtStepDetail.Text = message;
        }

        private bool CanRetryRun(int exitCode) =>
            _runOptions != null
            && !(_runOptions.WatchRemote && _runOptions.Computer == null)
            && exitCode != Core.ExitCode.Ok
            && exitCode != Core.ExitCode.RestartRequired;

        private void BtnRunRetry_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || _runOptions == null) return;
            var retry = _runOptions.Clone();
            if (!string.IsNullOrEmpty(retry.Computer))
            {
                bool accessDenied = ExitCode == Core.ExitCode.DeviceAccessDenied;
                var computer = RemoteRun.Computer(retry.Computer) ?? retry.Computer;
                var account = retry.RemoteUser ?? EffectiveRemoteUser();
                if (accessDenied && account != null) _passwords.TryRemove(account, out _);
                if (accessDenied || (account != null && string.IsNullOrEmpty(retry.RemotePassword)))
                {
                    if (account != null)
                    {
                        var reason = accessDenied
                            ? $"Access was denied for {account}. Enter its password, switch to another account, or use your Windows credentials."
                            : $"Enter the password for {account}, switch to another account, or use your Windows credentials.";
                        if (!TryGetRemoteCredentials(computer, ref account, reason, out var password, forcePrompt: accessDenied))
                            return;
                        retry.RemoteUser = account;
                        retry.RemotePassword = account == null ? null : password;
                    }
                }
            }
            Start(retry);
        }

        private void BtnDismiss_Click(object sender, RoutedEventArgs e) => SetRunCard(false);

        private void BtnOpenLog_Click(object sender, RoutedEventArgs e)
        {
            bool forRemote = (sender == BtnRunLog || sender == BtnOutcomeLog) && _runRemoteComputer != null;
            ShowLogs(forRemote || _runRemoteComputer == null ? _logFile : null, forRemote);
        }

        /// <summary>
        /// This device's logs (or the last remote run's) in the log reader, with <paramref name="select"/> shown first.
        /// </summary>
        private void ShowLogs(string select, bool forRemote = false)
        {
            var logs = new List<KeyValuePair<string, string>>();
            if (forRemote && _runRemoteComputer != null)
            {
                var remoteDir = Path.Combine(Paths.WorkDir, RemoteRun.Folder, _runRemoteComputer);
                var launcher = Path.Combine(remoteDir, "launcher.log");
                var output = Path.Combine(remoteDir, RemoteRun.OutputFile);
                if (File.Exists(launcher)) logs.Add(new KeyValuePair<string, string>("Remote run", launcher));
                if (File.Exists(output)) logs.Add(new KeyValuePair<string, string>("Device output", output));
                if (!string.IsNullOrEmpty(_logFile) && File.Exists(_logFile)
                    && !logs.Any(l => string.Equals(l.Value, _logFile, StringComparison.OrdinalIgnoreCase)))
                    logs.Add(new KeyValuePair<string, string>("Last run: " + Path.GetFileName(_logFile), _logFile));
                if (Directory.Exists(remoteDir))
                    foreach (var log in LogBundle.Viewable(new[] { remoteDir }))
                        if (!logs.Any(l => string.Equals(l.Value, log.Value, StringComparison.OrdinalIgnoreCase))) logs.Add(log);
                LogWindow.Open(this, "Logs · " + _runRemoteComputer, logs, select ?? _logFile);
                return;
            }
            // A build's or ISO update's log sits beside its ISO, not in the work folder.
            if (!string.IsNullOrEmpty(select) && File.Exists(select)) logs.Add(new KeyValuePair<string, string>("Last run: " + Path.GetFileName(select), select));
            var tempDrive = WinSetup.RecordedTempDrive();
            foreach (var log in LogBundle.Viewable(new[] { Paths.Logs }.Concat(WinSetup.SetupFolders(tempDrive).Select(f => Path.Combine(f, @"Sources\Panther")))))
                if (!logs.Any(l => string.Equals(l.Value, log.Value, StringComparison.OrdinalIgnoreCase))) logs.Add(log);
            LogWindow.Open(this, "Logs · " + Environment.MachineName, logs, select);
        }

        private void BeginStep(string name, int parts)
        {
            CloseStep();
            _stepName = name;
            _parts = parts > 0 ? new StepParts(parts) : null;
            _stepStarted = DateTime.Now;
            if (!_stepOrder.Contains(name)) _stepOrder.Add(name);
            _stepIndex = _plan?.IndexOf(name) ?? -1;
            if (!Cancellation.Requested)
            {
                TxtStep.Text = name;
                TxtStepDetail.Text = StepOf();
            }
            _stepPeak = 0;
            ResetStepBar();
            RefreshSteps();
        }

        private void CloseStep()
        {
            if (_stepName == null) return;
            _stepTook[_stepName] = DateTime.Now - _stepStarted;
            _stepName = null;
        }

        private string StepOf() => _stepIndex >= 0 ? $"Step {_stepIndex + 1} of {_plan.Count}" : "";

        /// <summary>"Step 4 of 10 · Adding KB5136493 · part 4 of 8": the step, what runs now, and how far into the step.</summary>
        private string Detail(string what)
        {
            var part = _parts != null && _parts.Number > 0 ? $"part {_parts.Number} of {_parts.Count}" : null;
            return string.Join(" · ", new[] { StepOf(), what?.Trim(), part }.Where(s => !string.IsNullOrEmpty(s)));
        }

        private void ShowParts()
        {
            PbProgress.IsIndeterminate = false;
            PbProgress.Value = _parts.Value;
            TxtPercent.Text = _parts.Value + "%";
            _stepPeak = _parts.Value;
        }

        /// <summary>The card's bar is the current step: empty and pulsing until the step reports progress.</summary>
        private void ResetStepBar()
        {
            PbProgress.IsIndeterminate = _busy;
            PbProgress.Value = 0;
            TxtPercent.Text = "";
        }

        /// <summary>
        /// The running step's circle, in its row and on the card: filled to the step's progress like the bar below it,
        /// spinning while the step has none to report.
        /// </summary>
        private void UpdateRings()
        {
            if (!_busy)
            {
                SpinRunGlyph(false);
                return;
            }
            bool spin = PbProgress.IsIndeterminate;
            var glyph = spin ? Glyph("GlyphRunning") : Ring((int)PbProgress.Value);
            RunGlyph.Source = glyph;
            SpinRunGlyph(spin);
            var running = _steps.FirstOrDefault(r => r.Name == _stepName);
            if (running == null) return;
            running.Glyph = glyph;
            running.Spinning = spin;
        }

        private void SpinRunGlyph(bool spin)
        {
            if (spin == _runSpinning) return;
            _runSpinning = spin;
            var turn = spin ? new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1)) { RepeatBehavior = RepeatBehavior.Forever } : null;
            ((RotateTransform)RunGlyph.RenderTransform).BeginAnimation(RotateTransform.AngleProperty, turn);
        }

        /// <summary>A progress circle filled clockwise from the top, drawn like GlyphRunning; one per percent, kept.</summary>
        private static ImageSource Ring(int percent)
        {
            percent = Math.Max(0, Math.Min(100, percent));
            if (Rings.TryGetValue(percent, out var cached)) return cached;
            var centre = new Point(12, 12);
            var group = new DrawingGroup();
            group.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 24, 24))));
            group.Children.Add(new GeometryDrawing(null, new Pen(new SolidColorBrush(Color.FromRgb(0xE5, 0xE5, 0xEA)), 3), new EllipseGeometry(centre, 9, 9)));
            var accent = new Pen(new SolidColorBrush(Color.FromRgb(0x00, 0x63, 0xD1)), 3) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            if (percent == 100) group.Children.Add(new GeometryDrawing(null, accent, new EllipseGeometry(centre, 9, 9)));
            else if (percent > 0)
            {
                var angle = percent * 3.6 * Math.PI / 180;
                var figure = new PathFigure { StartPoint = new Point(12, 3) };
                figure.Segments.Add(new ArcSegment(new Point(12 + 9 * Math.Sin(angle), 12 - 9 * Math.Cos(angle)), new Size(9, 9), 0, percent > 50,
                    SweepDirection.Clockwise, true));
                group.Children.Add(new GeometryDrawing(null, accent, new PathGeometry(new[] { figure })));
            }
            var ring = new DrawingImage(group);
            ring.Freeze();
            Rings[percent] = ring;
            return ring;
        }

        /// <summary>The circle of the step a run ended in when it didn't succeed, as the card's glyph says it.</summary>
        private string StoppedGlyph() =>
            ExitCode == Core.ExitCode.Cancelled ? "GlyphWarning"
            : ExitCode == Core.ExitCode.Blocked || ExitCode == Core.ExitCode.FirmwareSetupNeeded ? "GlyphAction"
            : ExitCode == Core.ExitCode.BiosPasswordNeeded ? "GlyphLock"
            : "GlyphProblem";

        private void RefreshSteps()
        {
            _steps.Clear();
            var label = (Brush)FindResource("Label");
            var secondary = (Brush)FindResource("Secondary");
            foreach (var name in StepOrder.Merge(_stepOrder, _plan))
            {
                bool current = _busy && name == _stepName;
                bool stopped = !_busy && name == _stoppedStep;
                bool done = _stepTook.ContainsKey(name) && !current;
                var glyph = current ? "GlyphRunning" : stopped ? StoppedGlyph() : done ? "GlyphPassed" : "GlyphWaiting";
                _steps.Add(new StepRow
                {
                    Name = name,
                    Glyph = Glyph(glyph),
                    Status = GlyphWord(glyph),
                    // A step the plan arrived after ran unseen: no time.
                    Took = done ? (_stepTook[name] > TimeSpan.Zero ? Clock(_stepTook[name]) : "") : current ? Clock(DateTime.Now - _stepStarted) : "",
                    Weight = current || stopped ? FontWeights.SemiBold : FontWeights.Normal,
                    Brush = done || current ? label : secondary,
                });
            }
            UpdateRings();
        }

        #endregion

        #region Shared helpers

        public static ImageSource Glyph(string key) => (ImageSource)Application.Current.FindResource(key);

        /// <summary>A status glyph, with the word a screen reader says for it.</summary>
        private static void SetGlyph(System.Windows.Controls.Image image, string key)
        {
            image.Source = Glyph(key);
            System.Windows.Automation.AutomationProperties.SetName(image, GlyphWord(key));
        }

        private static string GlyphWord(string key)
        {
            switch (key)
            {
                case "GlyphPassed": return "Passed";
                case "GlyphProblem": return "Problem";
                case "GlyphWarning": return "Warning";
                case "GlyphAction": return "Needs action";
                case "GlyphRunning": return "In progress";
                case "GlyphWaiting": return "Not started";
                case "GlyphLock": return "Locked";
                case "GlyphRolledBack": return "Went back";
                default: return "Information";
            }
        }

        private static string Clock(TimeSpan t) =>
            t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";

        private static string Words(TimeSpan t)
        {
            if (t.TotalMinutes < 1)
            {
                int secs = Math.Max(1, t.Seconds);
                return $"{secs} second{(secs == 1 ? "" : "s")}";
            }
            var minutes = $"{t.Minutes} minute{(t.Minutes == 1 ? "" : "s")}";
            if (t.TotalHours < 1) return $"{minutes} {t.Seconds} second{(t.Seconds == 1 ? "" : "s")}";
            return $"{(int)t.TotalHours} hour{((int)t.TotalHours == 1 ? "" : "s")} {minutes}";
        }

        /// <summary>"just now", "3 minutes ago", "2 hours ago", "yesterday at 09:12", "16 November at 11:46".</summary>
        private static string Ago(DateTime? utc)
        {
            if (utc == null) return "";
            var local = utc.Value.ToLocalTime();
            var span = DateTime.Now - local;
            if (span.TotalMinutes < 1) return "just now";
            if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes} minute{((int)span.TotalMinutes == 1 ? "" : "s")} ago";
            if (local.Date == DateTime.Today) return $"{(int)span.TotalHours} hour{((int)span.TotalHours == 1 ? "" : "s")} ago";
            if (local.Date == DateTime.Today.AddDays(-1)) return "yesterday at " + local.ToString("HH:mm");
            if (span.TotalDays < 7) return $"{(int)Math.Ceiling(span.TotalDays)} days ago";
            return local.ToString("d MMMM 'at' HH:mm");
        }

        /// <summary>For a list's narrow column: "14:03" today, "9 Dec" before.</summary>
        private static string Short(DateTime? utc) =>
            utc == null ? "" : utc.Value.ToLocalTime().Date == DateTime.Today ? utc.Value.ToLocalTime().ToString("HH:mm") : utc.Value.ToLocalTime().ToString("d MMM");

        private static string At(DateTime? utc) => utc == null ? "" : utc.Value.ToLocalTime().ToString(utc.Value.ToLocalTime().Date == DateTime.Today ? "HH:mm" : "d MMM HH:mm");

        private static DateTime? Utc(string value)
        {
            try
            {
                return FinishPlanner.ParseUtc(value);
            }
            catch (FormatException)
            {
                return null;
            }
        }

        private void BtnCopyPath_Click(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.MenuItem mi)
            {
                var menuText = mi.Tag as string;
                if (string.IsNullOrWhiteSpace(menuText)) return;
                e.Handled = true;
                try
                {
                    Clipboard.SetText(menuText.Trim());
                }
                catch (System.Runtime.InteropServices.COMException)
                {
                }
                return;
            }
            if (!(sender is System.Windows.Controls.Button btn)) return;
            var text = btn.Tag as string;
            if (string.IsNullOrWhiteSpace(text)) return;
            e.Handled = true;
            try
            {
                Clipboard.SetText(text.Trim());
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                return;
            }
            if (_copyFeedback.TryGetValue(btn, out var existing))
            {
                existing.Timer.Stop();
                if (existing.Popup != null) existing.Popup.IsOpen = false;
                btn.ToolTip = existing.OriginalTip;
                RestoreLocalForeground(btn, existing.OriginalForeground);
                _copyFeedback.Remove(btn);
            }
            var origTip = btn.ToolTip;
            var origFg = btn.ReadLocalValue(System.Windows.Controls.Control.ForegroundProperty);
            var popup = new System.Windows.Controls.ToolTip
            {
                Content = "Copied",
                PlacementTarget = btn,
                Placement = PlacementMode.Top,
                IsOpen = true,
            };
            btn.ToolTip = popup;
            if (TryFindResource("PassedText") is Brush passed) btn.Foreground = passed;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
            var feedback = new CopyFeedback { Timer = timer, OriginalTip = origTip, OriginalForeground = origFg, Popup = popup };
            _copyFeedback[btn] = feedback;
            timer.Tick += (s, args) =>
            {
                timer.Stop();
                popup.IsOpen = false;
                btn.ToolTip = origTip;
                RestoreLocalForeground(btn, origFg);
                if (_copyFeedback.TryGetValue(btn, out var cur) && cur == feedback) _copyFeedback.Remove(btn);
            };
            timer.Start();
        }

        private static void RestoreLocalForeground(System.Windows.Controls.Control control, object originalValue)
        {
            if (originalValue == DependencyProperty.UnsetValue) control.ClearValue(System.Windows.Controls.Control.ForegroundProperty);
            else control.Foreground = originalValue as Brush;
        }

        private void Problem(string title, string message) =>
            SheetWindow.Ask(this, title, message, "OK", glyph: Glyph("GlyphWarning"), cancel: null);

        private void Open(string path)
        {
            if (string.IsNullOrEmpty(path) || !(File.Exists(path) || Directory.Exists(path)))
            {
                Problem("Not there yet", path ?? "");
                return;
            }
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }

        private static void ShowInExplorer(string path)
        {
            var args = File.Exists(path) ? "/select,\"" + path + "\"" : "\"" + path + "\"";
            Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = false });
        }

        private static string PickFolder(string start, string description)
        {
            using (var dialog = new System.Windows.Forms.FolderBrowserDialog { Description = description, SelectedPath = Directory.Exists(start) ? start : ExeDir })
                return dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK ? dialog.SelectedPath : null;
        }

        /// <summary>Images are chosen as .iso files only; a typed name that isn't one is refused.</summary>
        private string PickIso(string start, string title)
        {
            var folder = Directory.Exists(start) ? start : File.Exists(start) ? Path.GetDirectoryName(start) : ExeDir;
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = title,
                Filter = "Disc image (*.iso)|*.iso",
                DefaultExt = ".iso",
                CheckFileExists = true,
                Multiselect = false,
                InitialDirectory = folder,
            };
            if (dialog.ShowDialog(this) != true) return null;
            if (string.Equals(Path.GetExtension(dialog.FileName), ".iso", StringComparison.OrdinalIgnoreCase)) return dialog.FileName;
            Problem("Choose an ISO file", Path.GetFileName(dialog.FileName) + " isn't a disc image (.iso).");
            return null;
        }

        private string PickZip(string name)
        {
            var dialog = new Microsoft.Win32.SaveFileDialog { Title = "Export Logs", Filter = "Zip archive (*.zip)|*.zip", FileName = name };
            return dialog.ShowDialog(this) == true ? dialog.FileName : null;
        }

        /// <summary>The end of a log for the log boxes; a file another process writes is read as it stands.</summary>
        private static string ReadLog(string path)
        {
            try
            {
                return LogBundle.Tail(path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return "Can't read " + path + ": " + ex.Message;
            }
        }

        #endregion

        #region IUiSink: called from the worker thread

        bool IUiSink.Interactive => true;

        void IUiSink.Message(MessageLevel level, string text)
        {
            if (level == MessageLevel.Error || level == MessageLevel.Warning) Dispatcher.BeginInvoke((Action)(() => _lastProblem = text));
        }

        void IUiSink.Step(string name, int parts) => Dispatcher.BeginInvoke((Action)(() => BeginStep(name, parts)));

        void IUiSink.Activity(DateTime? lastActiveUtc) => Dispatcher.BeginInvoke((Action)(() => _dismActive = _busy ? lastActiveUtc : null));

        void IUiSink.Part(string what) => Dispatcher.BeginInvoke((Action)(() =>
        {
            if (!_busy) return;
            if (_parts != null)
            {
                _parts.Start();
                ShowParts();
            }
            else ResetStepBar();
            if (!Cancellation.Requested) TxtStepDetail.Text = Detail(what);
            UpdateRings();
        }));

        void IUiSink.Plan(IList<string> steps)
        {
            // A copy now: the flow keeps changing its list after this returns.
            var copy = steps.ToList();
            Dispatcher.BeginInvoke((Action)(() => ShowPlan(copy)));
        }

        private void ShowPlan(List<string> steps)
        {
            _plan = steps;
            _stepIndex = _stepName == null ? -1 : _plan.IndexOf(_stepName);
            // Steps that ran before the plan was known count as done.
            foreach (var earlier in _plan.Take(Math.Max(0, _stepIndex)).Where(s => !_stepTook.ContainsKey(s))) _stepTook[earlier] = TimeSpan.Zero;
            TxtStepDetail.Text = StepOf();
            UpdateRings();
            RefreshSteps();
        }

        void IUiSink.Progress(string label, int? percent) => Dispatcher.BeginInvoke((Action)(() =>
        {
            if (!_busy) return;
            if (_parts != null)
            {
                _parts.Progress(percent);
                ShowParts();
            }
            else if (percent == null)
            {
                PbProgress.IsIndeterminate = true;
                TxtPercent.Text = "";
            }
            else
            {
                var value = Math.Max(0, Math.Min(100, percent.Value));
                PbProgress.IsIndeterminate = false;
                PbProgress.Value = value;
                TxtPercent.Text = value + "%";
                _stepPeak = Math.Max(_stepPeak, value);
            }
            if (!Cancellation.Requested) TxtStepDetail.Text = Detail(label);
            UpdateRings();
        }));

        void IUiSink.EndProgress() => Dispatcher.BeginInvoke((Action)(() =>
        {
            // A counted step's bar carries on into its next part.
            if (!_busy || _parts != null) return;
            ResetStepBar();
            UpdateRings();
            if (!Cancellation.Requested) TxtStepDetail.Text = StepOf();
        }));

        bool IUiSink.Confirm(string question, string details) => Dispatcher.Invoke(() =>
            details == null && _runCommand == Command.Upgrade && question.StartsWith(UpgradeRestartQuestion, StringComparison.Ordinal)
                ? OfferUpgradeRestart(question)
            // A restart with what it means, as a message: the remote run's offer to restart its device.
            : details != null && question.StartsWith("Restart", StringComparison.Ordinal)
                ? SheetWindow.Ask(this, question, details, "Restart", glyph: Glyph("GlyphWarning"), cancel: "Not Now")
            : details == null
                ? SheetWindow.Ask(this, question, null, question.StartsWith("Restart", StringComparison.Ordinal) ? "Restart" : "Continue",
                    glyph: Glyph(question.StartsWith("Restart", StringComparison.Ordinal) ? "GlyphWarning" : "GlyphInfo"), cancel: "Not Now")
            : question.StartsWith("Start the upgrade", StringComparison.Ordinal) ? ConfirmUpgrade(details)
            : SheetWindow.Ask(this, question, null, "Continue", body: SheetWindow.Facts(Facts(details))));

        /// <summary>A flow's "Label: value" lines.</summary>
        private static List<KeyValuePair<string, string>> Facts(string details) =>
            details.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.IndexOf(':') > 0)
                .Select(l => new KeyValuePair<string, string>(l.Substring(0, l.IndexOf(':')), l.Substring(l.IndexOf(':') + 1).Trim())).ToList();

        string IUiSink.ReadSecret(string prompt) => throw new ToolException("Type the key in the window, then run again.");

        void IUiSink.Checks(IList<CheckResult> checks) => Dispatcher.BeginInvoke((Action)(() =>
        {
            if (_runCommand == Command.PrepareWin11) return;
            // A skipped preflight reports only launch requirements. Surface blockers, but keep the last full readiness result otherwise.
            if (_runCommand == Command.Upgrade && ChkSkipChecks.IsChecked == true && !checks.Any(c => c.Severity == Severity.Stop)) return;
            _checksArrived = true;
            ShowChecks(checks);
        }));

        #endregion
    }
}
