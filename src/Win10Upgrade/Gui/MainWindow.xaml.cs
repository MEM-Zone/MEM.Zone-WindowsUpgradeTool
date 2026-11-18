using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Win10Upgrade.Core;
using Win10Upgrade.Flows;
using Win10Upgrade.Platform;

namespace Win10Upgrade.Gui
{
    internal sealed class CheckRow
    {
        public string Tag { get; set; }
        public string Title { get; set; }
        public string Detail { get; set; }
        public Brush Brush { get; set; }
        public Visibility DetailVisibility => string.IsNullOrEmpty(Detail) ? Visibility.Collapsed : Visibility.Visible;
        public CheckFix Fix { get; set; }
        public string FixLabel => CheckFixes.Label(Fix);
        public Visibility FixVisibility => Fix == CheckFix.None ? Visibility.Collapsed : Visibility.Visible;
    }

    internal sealed class ActivityRow : INotifyPropertyChanged
    {
        private string _text;

        public string Text
        {
            get => _text;
            set { _text = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Text))); }
        }

        public Brush Brush { get; set; }
        public FontWeight Weight { get; set; } = FontWeights.Normal;

        public event PropertyChangedEventHandler PropertyChanged;
    }

    internal sealed class ResultRow
    {
        public string Computer { get; set; }
        public string Status { get; set; }
        public string Build { get; set; }
        public string Updated { get; set; }
        public string Detail { get; set; }
        public Brush Brush { get; set; }
    }

    internal sealed class FieldRow
    {
        public string Label { get; set; }
        public string Value { get; set; }
    }

    /// <summary>
    /// The window for the technician's commands. Each command runs Program.Execute on one worker thread, start to finish
    /// (KeepAwake and the finish mutex belong to that thread); messages, progress, checks and prompts come back through
    /// this sink and the Dispatcher. Choices are remembered per user; keys live in PasswordBoxes only and are never saved.
    /// </summary>
    internal partial class MainWindow : Window, IUiSink
    {
        private static readonly Brush AccentBrush = Frozen(0x14, 0xF0, 0xC5);
        private static readonly Brush MintBrush = Frozen(0xDE, 0xF9, 0xF3);
        private static readonly Brush WarningBrush = Frozen(0xFF, 0xC8, 0x57);
        private static readonly Brush ErrorBrush = Frozen(0xFF, 0x8A, 0x8A);

        private readonly Options _launch;
        private readonly WindowSettings _settings = WindowSettings.Load();
        private readonly ObservableCollection<CheckRow> _checks = new ObservableCollection<CheckRow>();
        private readonly ObservableCollection<ActivityRow> _activity = new ObservableCollection<ActivityRow>();
        private string _logFile;
        private bool _busy;
        /// <summary>The last Check passed and no input changed since: Scan and Upgrade unlock.</summary>
        private bool _checkPassed;
        private readonly System.Windows.Threading.DispatcherTimer _clock = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private readonly System.Windows.Threading.DispatcherTimer _statusTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        private DateTime _runStarted;
        private ActivityRow _step;
        private DateTime _stepStarted;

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
                MessageBox.Show(e.Exception.Message, "Win10Upgrade", MessageBoxButton.OK, MessageBoxImage.Error);
                e.Handled = true;
            };
            try
            {
                app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Win10Upgrade;component/Gui/Theme.xaml") });
                var window = new MainWindow(launch);
                Ui.Sink = window;
                app.Run(window);
                return window.ExitCode;
            }
            catch (Exception ex)
            {
                // The console is gone, so this is the only place a startup failure can show.
                MessageBox.Show("The window couldn't start:\n\n" + ex, "Win10Upgrade", MessageBoxButton.OK, MessageBoxImage.Error);
                return Core.ExitCode.Error;
            }
        }

        private MainWindow(Options launch)
        {
            _launch = launch;
            InitializeComponent();
            Logo.Source = BitmapDecoder.Create(new Uri("pack://application:,,,/Win10Upgrade;component/Assets/MEM.Zone.ico"),
                BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames.OrderByDescending(f => f.PixelWidth).First();
            TxtVersion.Text = "v" + Program.Version;
            LstChecks.ItemsSource = _checks;
            LstActivity.ItemsSource = _activity;
            var year = Keys.EsuYearFor(DateTime.Today);
            TxtEsuHint.Text = $"ESU is cumulative: enter Year 1 and every later year bought. Year {year} is in effect now. " +
                              "The keys are saved scrambled beside the ISO (…iso.esu.dat), never inside it; anyone with that file and this exe can recover them.";
            LoadDevice();
            LoadTempDrives();
            ApplySettings();
            TxtIso.TextChanged += Inputs_Changed;
            PwdProKey.PasswordChanged += Inputs_Changed;
            ChkIgnoreWarnings.Checked += Inputs_Changed;
            ChkIgnoreWarnings.Unchecked += Inputs_Changed;
            foreach (var box in new Control[] { TxtSourceIso, TxtOut, TxtMsuFolder })
                ((TextBox)box).TextChanged += ClearError;
            foreach (var box in new[] { PwdEsu1, PwdEsu2, PwdEsu3 })
                box.PasswordChanged += ClearError;
            if (launch != null) Prefill(launch);
            MsuFolder_Changed(null, null);
            RefreshStatus();
            _clock.Tick += (s, e) => TxtElapsed.Text = Duration(DateTime.Now - _runStarted);
            // The finish task works in the background: keep the Status tab current while it's on screen.
            _statusTimer.Tick += (s, e) =>
            {
                if (!_busy && PanelStatus.Visibility == Visibility.Visible) RefreshStatus();
            };
            _statusTimer.Start();
            Loaded += (s, e) =>
            {
                FitScreen();
                // Fixed from here on: later text (paths, errors, results) wraps or scrolls instead of resizing the window.
                SizeToContent = SizeToContent.Manual;
                AutoRun();
            };
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_busy)
            {
                MessageBox.Show(this, "Still working. Use Cancel to stop and clean up first; Windows Setup can't be stopped.", Title,
                    MessageBoxButton.OK, MessageBoxImage.Information);
                e.Cancel = true;
            }
            else SaveSettings();
            base.OnClosing(e);
        }

        /// <summary>WPF doesn't keep a window on screen; on a 1366x768 display give up the fit rather than the bottom rows.</summary>
        private void FitScreen()
        {
            var area = SystemParameters.WorkArea;
            if (ActualHeight <= area.Height) return;
            SizeToContent = SizeToContent.Width;
            Height = area.Height;
            Top = area.Top;
        }

        #region Tabs, defaults and remembered choices

        private void Tab_Checked(object sender, RoutedEventArgs e)
        {
            if (PanelDevice == null) return;
            PanelDevice.Visibility = RbTabDevice.IsChecked == true ? Visibility.Visible : Visibility.Hidden;
            PanelBuild.Visibility = RbTabBuild.IsChecked == true ? Visibility.Visible : Visibility.Hidden;
            PanelStatus.Visibility = RbTabStatus.IsChecked == true ? Visibility.Visible : Visibility.Hidden;
            PanelResults.Visibility = RbTabResults.IsChecked == true ? Visibility.Visible : Visibility.Hidden;
            if (RbTabResults.IsChecked == true) LoadResults();
        }

        private static string ExeDir => Path.GetDirectoryName(Paths.RunningExe);

        private static string Existing(string path) =>
            !string.IsNullOrWhiteSpace(path) && (File.Exists(path) || Directory.Exists(path)) ? path : null;

        /// <summary>The media this exe sits in (media\Win10Upgrade\Win10Upgrade.exe, as Build ISO stages it), or null.</summary>
        private static string MediaOfExe()
        {
            if (!string.Equals(Path.GetFileName(ExeDir), Paths.MediaToolFolder, StringComparison.OrdinalIgnoreCase)) return null;
            var root = Path.GetDirectoryName(ExeDir);
            return root != null && File.Exists(Path.Combine(root, "setup.exe")) ? root : null;
        }

        /// <summary>The newest ISO next to the exe: a built one (with its manifest) for upgrading, a stock one for building.</summary>
        private static string IsoNextToExe(bool built)
        {
            try
            {
                return Directory.GetFiles(ExeDir, "*.iso")
                    .Where(f => File.Exists(f + PackageIndex.ManifestSuffix) == built)
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>Remembered choices first, then what sits next to the exe. Media the exe runs from always wins.</summary>
        private void ApplySettings()
        {
            TxtIso.Text = MediaOfExe() ?? Existing(_settings.Media) ?? IsoNextToExe(built: true) ?? IsoNextToExe(built: false) ?? "";
            ChkIgnoreWarnings.IsChecked = _settings.IgnoreWarnings;
            TxtSourceIso.Text = Existing(_settings.SourceIso) ?? IsoNextToExe(built: false) ?? "";
            TxtOut.Text = Existing(_settings.Out) ?? ExeDir;
            var strip = _settings.StripEditions ?? new List<string>();
            ChkKeepPro.IsChecked = !strip.Contains("Professional");
            ChkKeepEnterprise.IsChecked = !strip.Contains("Enterprise");
            ChkMsuFolder.IsChecked = _settings.UseMsuFolder;
            ChkMsuOnly.IsChecked = _settings.MsuFolderOnly;
            TxtMsuFolder.Text = _settings.MsuFolder ?? "";
            ChkNoDotNet.IsChecked = _settings.NoDotNet;
            ChkEsu.IsChecked = _settings.Esu;
            TxtResultShare.Text = _settings.ResultShare ?? "";
            SelectRestarts(_settings.Restarts);
            TxtResultsFolder.Text = Existing(_settings.ResultsFolder) ?? Path.Combine(ExeDir, "Results");
            if (_settings.Tab == "Build") RbTabBuild.IsChecked = true;
            else if (_settings.Tab == "Status") RbTabStatus.IsChecked = true;
            else if (_settings.Tab == "Results") RbTabResults.IsChecked = true;
            else RbTabDevice.IsChecked = true;
        }

        private void SaveSettings()
        {
            _settings.Tab = RbTabBuild.IsChecked == true ? "Build" : RbTabStatus.IsChecked == true ? "Status"
                : RbTabResults.IsChecked == true ? "Results" : "Device";
            _settings.ResultsFolder = Optional(TxtResultsFolder.Text);
            _settings.Media = Optional(TxtIso.Text);
            _settings.IgnoreWarnings = ChkIgnoreWarnings.IsChecked == true;
            _settings.SourceIso = Optional(TxtSourceIso.Text);
            _settings.Out = Optional(TxtOut.Text);
            _settings.StripEditions = new[] { "Professional", "Enterprise" }.Where(e => !SelectedEditions().Contains(e)).ToList();
            _settings.UseMsuFolder = ChkMsuFolder.IsChecked == true;
            _settings.MsuFolderOnly = ChkMsuOnly.IsChecked == true;
            _settings.MsuFolder = Optional(TxtMsuFolder.Text);
            _settings.NoDotNet = ChkNoDotNet.IsChecked == true;
            _settings.Esu = ChkEsu.IsChecked == true;
            _settings.ResultShare = Optional(TxtResultShare.Text);
            _settings.Restarts = SelectedRestarts();
            _settings.Save();
        }

        private string SelectedRestarts() =>
            RbRestartAnyTime.IsChecked == true ? RestartPolicy.AnyTime : RbRestartNever.IsChecked == true ? RestartPolicy.Never : RestartPolicy.WhenSignedOut;

        private void SelectRestarts(string policy)
        {
            (policy == RestartPolicy.AnyTime ? RbRestartAnyTime : policy == RestartPolicy.Never ? RbRestartNever : RbRestartSignedOut).IsChecked = true;
        }

        private List<string> SelectedEditions()
        {
            var editions = new List<string>();
            if (ChkKeepPro.IsChecked == true) editions.Add("Professional");
            if (ChkKeepEnterprise.IsChecked == true) editions.Add("Enterprise");
            return editions;
        }

        /// <summary>The folder row keeps its space while hidden, so the fixed window doesn't move.</summary>
        private void MsuFolder_Changed(object sender, RoutedEventArgs e)
        {
            var shown = ChkMsuFolder.IsChecked == true ? Visibility.Visible : Visibility.Hidden;
            LblMsuFolder.Visibility = TxtMsuFolder.Visibility = BtnMsuFolder.Visibility = ChkMsuOnly.Visibility = shown;
        }

        #endregion

        #region What the window shows

        private void LoadDevice()
        {
            try
            {
                SystemProbe.ReadVersion(out var edition, out _, out var build, out var ubr);
                var language = new CultureInfo(Native.GetSystemDefaultUILanguage()).Name;
                var arch = Environment.Is64BitOperatingSystem ? "x64" : "x86";
                var free = Text.Gb(new DriveInfo(Paths.SystemDriveRoot).AvailableFreeSpace);
                TxtDevice.Text = $"{Environment.MachineName}: Windows 10 {EditionName(edition)} {build}.{ubr}, {arch}, {language}. C: has {free} free.";
                bool home = Routing.Classify(edition) == Family.Home;
                PwdProKey.IsEnabled = home;
                TxtProKeyHint.Text = home ? "This Home device becomes Pro: a retail or MAK Pro key." : "Only for Home devices; this one keeps its edition.";
            }
            catch (ToolException ex)
            {
                TxtDevice.Text = ex.Message;
            }
        }

        private static string EditionName(string editionId)
        {
            switch (Routing.Classify(editionId))
            {
                case Family.Home: return "Home";
                case Family.Pro: return "Pro";
                case Family.Enterprise: return "Enterprise";
                case Family.Ltsc: return "Enterprise LTSB/LTSC";
                default: return editionId;
            }
        }

        private void LoadTempDrives()
        {
            PnlTempDrive.Children.Add(new RadioButton { Content = "None", Tag = null, GroupName = "TempDrive", IsChecked = true });
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                if (string.Equals(drive.Name, Paths.SystemDriveRoot, StringComparison.OrdinalIgnoreCase)) continue;
                var letter = drive.Name.Substring(0, 1).ToUpperInvariant();
                PnlTempDrive.Children.Add(new RadioButton { Content = $"{letter}: ({Text.Gb(drive.AvailableFreeSpace)} free)", Tag = letter, GroupName = "TempDrive" });
            }
            foreach (var radio in PnlTempDrive.Children.OfType<RadioButton>()) radio.Checked += Inputs_Changed;
        }

        /// <summary>Any change to what the device run uses invalidates the last Check.</summary>
        private void Inputs_Changed(object sender, RoutedEventArgs e)
        {
            _checkPassed = false;
            UpdateGate();
            ClearError(sender, e);
        }

        private void UpdateGate() => BtnScan.IsEnabled = BtnUpgrade.IsEnabled = _checkPassed;

        private static void ClearError(object sender, RoutedEventArgs e) => (sender as Control)?.ClearValue(Control.BorderBrushProperty);

        /// <summary>Marks the field and says why in Activity; returns false so callers can stop.</summary>
        private bool Flag(Control field, string message)
        {
            // No focus: the template's focus border would paint over the red one.
            field.BorderBrush = ErrorBrush;
            AddActivity(MessageLevel.Error, message);
            return false;
        }

        private string SelectedTempDrive() =>
            PnlTempDrive.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)?.Tag as string;

        /// <summary>Command-line values win over remembered ones.</summary>
        private void Prefill(Options o)
        {
            switch (o.Command)
            {
                case Command.Confirm:
                    // The confirm task: show the rollback card, but leave the decision to the operator.
                    RbTabStatus.IsChecked = true;
                    return;
                case Command.PatchIso:
                    RbTabBuild.IsChecked = true;
                    TxtSourceIso.Text = o.Iso ?? TxtSourceIso.Text;
                    TxtOut.Text = o.Out ?? TxtOut.Text;
                    if (o.Editions != null)
                    {
                        ChkKeepPro.IsChecked = o.Editions.Contains("Professional");
                        ChkKeepEnterprise.IsChecked = o.Editions.Contains("Enterprise");
                    }
                    if (o.MsuFolder != null)
                    {
                        ChkMsuFolder.IsChecked = true;
                        TxtMsuFolder.Text = o.MsuFolder;
                    }
                    ChkMsuOnly.IsChecked = o.NoCatalog;
                    ChkNoDotNet.IsChecked = o.NoDotNet;
                    ChkEsu.IsChecked = o.Esu;
                    TxtResultShare.Text = o.ResultShare ?? TxtResultShare.Text;
                    if (o.Restarts != null) SelectRestarts(o.Restarts);
                    return;
                default:
                    RbTabDevice.IsChecked = true;
                    TxtIso.Text = o.Iso ?? TxtIso.Text;
                    if (PwdProKey.IsEnabled && o.ProKey != null) PwdProKey.Password = o.ProKey;
                    ChkIgnoreWarnings.IsChecked = o.IgnoreWarnings || ChkIgnoreWarnings.IsChecked == true;
                    if (o.TempDrive == null) return;
                    var radio = PnlTempDrive.Children.OfType<RadioButton>().FirstOrDefault(r => (r.Tag as string) == o.TempDrive);
                    if (radio == null)
                    {
                        radio = new RadioButton { Content = $"{o.TempDrive}: (not ready)", Tag = o.TempDrive, GroupName = "TempDrive" };
                        PnlTempDrive.Children.Add(radio);
                    }
                    radio.IsChecked = true;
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
                case Command.PatchIso:
                    RunBuild();
                    break;
            }
        }

        private void RefreshStatus()
        {
            var stage = new List<FieldRow>();
            var result = new List<FieldRow>();
            bool pending = false;
            try
            {
                if (File.Exists(Paths.State))
                {
                    var s = Json.ReadFile<FinishState>(Paths.State);
                    pending = !s.Terminal;
                    stage.Add(Field("Lane", s.Lane));
                    stage.Add(Field("Started (UTC)", s.StartedUtc));
                    stage.Add(Field("From", $"{s.SourceEdition} {s.SourceBuild}.{s.SourceUbr}"));
                    stage.Add(Field("To", $"{s.TargetEdition} 22H2"));
                    stage.Add(Field("ESU", s.EsuRequested ? "Requested" : "Not requested"));
                    stage.Add(Field("Attempts", s.Attempts.ToString(CultureInfo.InvariantCulture)));
                    stage.Add(Field("Steps done", s.Done.Count > 0 ? string.Join(", ", s.Done) : "None yet"));
                    if (!string.IsNullOrEmpty(s.RestartRequestedUtc)) stage.Add(Field("Restart requested", s.RestartRequestedUtc));
                    if (!string.IsNullOrEmpty(s.LastError)) stage.Add(Field("Last error", s.LastError));
                    stage.Add(Field("State", s.Terminal ? "Finished" : "Pending: the task retries at boot and hourly"));
                }
                else stage.Add(Field("State", "No upgrade was started on this device."));

                if (File.Exists(Paths.Result))
                {
                    var r = Json.ReadFile<UpgradeResult>(Paths.Result);
                    result.Add(Field("Outcome", r.Outcome));
                    if (!string.IsNullOrEmpty(r.Detail)) result.Add(Field("Detail", r.Detail));
                    result.Add(Field("Build", r.FinalBuild));
                    result.Add(Field("Windows activated", r.WindowsActivated ? "Yes" : "No"));
                    result.Add(Field("ESU activated", r.EsuActivated ? "Yes" : "No"));
                    if (!string.IsNullOrEmpty(r.SetupExitCode)) result.Add(Field("Setup exit code", r.SetupExitCode));
                    result.Add(Field("Finished (UTC)", r.FinishedUtc));
                }
                else result.Add(Field("Outcome", "None yet."));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException)
            {
                stage.Add(Field("Error", ex.Message));
            }
            LstStage.ItemsSource = stage;
            LstResult.ItemsSource = result;
            BtnFinish.IsEnabled = pending;

            bool rollback = ConfirmFlow.RollbackPresent;
            BtnConfirm.IsEnabled = BtnGoBack.IsEnabled = rollback;
            TxtRollback.Text = rollback
                ? @"The previous Windows is kept in C:\Windows.old. Once the device works as expected, confirm the upgrade to remove it and free the space; if it doesn't, go back."
                : "No rollback files on this device: nothing to confirm or undo.";
        }

        private static FieldRow Field(string label, string value) => new FieldRow { Label = label, Value = value ?? "" };

        private async void LoadResults()
        {
            var root = TxtResultsFolder.Text.Trim();
            if (root.Length == 0 || !Directory.Exists(root))
            {
                LstResults.ItemsSource = null;
                TxtResultsSummary.Text = "No results yet: devices create the folder when they report.";
                return;
            }
            TxtResultsSummary.Text = "Reading…";
            try
            {
                var devices = await Task.Run(() => Results.Read(root));
                LstResults.ItemsSource = devices.Select(d => new ResultRow
                {
                    Computer = d.Computer, Status = d.Status, Build = d.Build, Updated = d.Updated, Detail = d.Detail, Brush = StatusBrush(d.Status),
                }).ToList();
                TxtResultsSummary.Text = FleetResults.Summary(devices);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException
                                       || ex is NotSupportedException || ex is System.Security.SecurityException)
            {
                LstResults.ItemsSource = null;
                TxtResultsSummary.Text = "Can't read the folder: " + ex.Message;
            }
        }

        private static Brush StatusBrush(string status)
        {
            switch (status)
            {
                case "Success": case "Ready": return AccentBrush;
                case "Partial": case "Blocked": case "InProgress": return WarningBrush;
                case "Failed": case "RolledBack": case "WentBack": return ErrorBrush;
                default: return MintBrush;
            }
        }

        #endregion

        #region Buttons

        private void BtnCheck_Click(object sender, RoutedEventArgs e) => RunDevice(Command.Check, null);

        private void BtnScan_Click(object sender, RoutedEventArgs e) => RunDevice(Command.Scan, null);

        private void BtnUpgrade_Click(object sender, RoutedEventArgs e) => RunDevice(Command.Upgrade, null);

        private void BtnCleanup_Click(object sender, RoutedEventArgs e) => Start(new Options { Command = Command.Cleanup });

        private void BtnBuild_Click(object sender, RoutedEventArgs e) => RunBuild();

        private void BtnFinish_Click(object sender, RoutedEventArgs e) => Start(new Options { Command = Command.Finish });

        private void BtnConfirm_Click(object sender, RoutedEventArgs e) => Start(new Options { Command = Command.Confirm });

        private void BtnGoBack_Click(object sender, RoutedEventArgs e) => Start(new Options { Command = Command.GoBack });

        private void BtnCopyActivity_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Clipboard.SetText(string.Join(Environment.NewLine, _activity.Select(a => a.Text)));
            }
            catch (System.Runtime.InteropServices.ExternalException ex)
            {
                // Another program holds the clipboard.
                AddActivity(MessageLevel.Warning, "Couldn't copy: " + ex.Message);
            }
        }

        private void BtnRefresh_Click(object sender, RoutedEventArgs e) => RefreshStatus();

        private void BtnFix_Click(object sender, RoutedEventArgs e)
        {
            switch ((sender as Button)?.Tag as CheckFix? ?? CheckFix.None)
            {
                case CheckFix.FreeUpSpace: Start(new Options { Command = Command.Cleanup }); break;
                case CheckFix.Restart: RestartNow(); break;
                case CheckFix.CheckAgain: RunDevice(Command.Check, null); break;
                case CheckFix.ChooseMedia: PickIso(TxtIso, "Windows 10 22H2 ISO"); break;
                case CheckFix.EnterKey: PwdProKey.Focus(); break;
                case CheckFix.ChooseTempDrive: PnlTempDrive.Children.OfType<RadioButton>().Skip(1).FirstOrDefault()?.Focus(); break;
            }
        }

        private void RestartNow()
        {
            if (MessageBox.Show(this, "Restart the device now? Save your work first.", Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            try
            {
                Tasks.Restart(new Logger(Program.LogFile(new Options { Command = Command.Check })), 15, "finish pending changes before the upgrade");
            }
            catch (Exception ex) when (ex is ToolException || ex is IOException || ex is UnauthorizedAccessException)
            {
                AddActivity(MessageLevel.Error, ex.Message);
            }
        }

        private void BtnResultsRefresh_Click(object sender, RoutedEventArgs e) => LoadResults();

        private void BtnResultsFolder_Click(object sender, RoutedEventArgs e)
        {
            PickFolder(TxtResultsFolder, "Results folder or result share");
            LoadResults();
        }

        /// <summary>Opens a device's folder in Explorer; only a folder directly under the results root, whatever the files say.</summary>
        private void BtnDeviceFolder_Click(object sender, RoutedEventArgs e)
        {
            var name = (sender as Button)?.Tag as string;
            var root = TxtResultsFolder.Text.Trim();
            if (string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return;
            var folder = Path.Combine(root, name);
            if (!Directory.Exists(folder)) return;
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + folder + "\"") { UseShellExecute = false });
        }

        private void BtnIso_Click(object sender, RoutedEventArgs e) => PickIso(TxtIso, "Windows 10 22H2 ISO");

        private void BtnSourceIso_Click(object sender, RoutedEventArgs e) => PickIso(TxtSourceIso, "Stock Windows 10 22H2 ISO");

        private void BtnMediaFolder_Click(object sender, RoutedEventArgs e) => PickFolder(TxtIso, "Folder with the Windows 10 22H2 media (setup.exe)");

        private void BtnOut_Click(object sender, RoutedEventArgs e) => PickFolder(TxtOut, "Output folder for the patched ISO");

        private void BtnMsuFolder_Click(object sender, RoutedEventArgs e) => PickFolder(TxtMsuFolder, "Folder with update packages (.msu)");

        private void BtnOpenOut_Click(object sender, RoutedEventArgs e) => Open(TxtOut.Text.Trim());

        private void BtnOpenWork_Click(object sender, RoutedEventArgs e) => Open(Paths.WorkDir);

        private void BtnOpenLog_Click(object sender, RoutedEventArgs e) => Open(_logFile ?? Path.Combine(Paths.Logs, "Win10Upgrade.log"));

        /// <summary>Starts where the box points, else in the exe's folder.</summary>
        private static string StartFolder(TextBox box)
        {
            var text = box.Text.Trim();
            if (Directory.Exists(text)) return text;
            var parent = text.Length > 0 ? Path.GetDirectoryName(text) : null;
            return parent != null && Directory.Exists(parent) ? parent : ExeDir;
        }

        private void PickIso(TextBox target, string title)
        {
            var dialog = new OpenFileDialog { Title = title, Filter = "ISO image (*.iso)|*.iso", InitialDirectory = StartFolder(target) };
            if (dialog.ShowDialog(this) == true) target.Text = dialog.FileName;
        }

        private static void PickFolder(TextBox target, string description)
        {
            using (var dialog = new System.Windows.Forms.FolderBrowserDialog { Description = description, SelectedPath = StartFolder(target) })
            {
                if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK) target.Text = dialog.SelectedPath;
            }
        }

        private void Open(string path)
        {
            if (string.IsNullOrEmpty(path) || !(File.Exists(path) || Directory.Exists(path)))
            {
                AddActivity(MessageLevel.Warning, "Not there yet: " + path);
                return;
            }
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }

        #endregion

        #region Running a command

        /// <param name="launch">The command-line options when the window was started with this command; their /Yes and /NoRestart apply.</param>
        private void RunDevice(Command command, Options launch)
        {
            var media = TxtIso.Text.Trim();
            if (media.Length == 0)
            {
                Flag(TxtIso, "Choose the installation media: a Windows 10 22H2 ISO or a media folder.");
                return;
            }
            if (!File.Exists(media) && !Directory.Exists(media))
            {
                Flag(TxtIso, "Media not found: " + media);
                return;
            }
            var o = new Options
            {
                Command = command,
                Iso = media,
                ProKey = PwdProKey.IsEnabled ? PwdProKey.Password : null,
                TempDrive = SelectedTempDrive(),
                IgnoreWarnings = ChkIgnoreWarnings.IsChecked == true,
                Yes = launch?.Yes == true,
                NoRestart = launch?.NoRestart == true,
            };
            // The flow would prompt for the key; the window has a box for it instead.
            if (command != Command.Check && PwdProKey.IsEnabled && PwdProKey.Password.Trim().Length == 0)
            {
                Flag(PwdProKey, "Enter the Pro key: this Home device becomes Pro.");
                return;
            }
            Start(o);
        }

        private void RunBuild()
        {
            bool esu = ChkEsu.IsChecked == true;
            bool folder = ChkMsuFolder.IsChecked == true;
            var o = new Options
            {
                Command = Command.PatchIso,
                Iso = TxtSourceIso.Text.Trim(),
                Out = TxtOut.Text.Trim(),
                // Both ticked is the default: keep whichever of the two the ISO has.
                Editions = SelectedEditions().Count == 2 ? null : SelectedEditions(),
                MsuFolder = folder ? Optional(TxtMsuFolder.Text) : null,
                NoCatalog = folder && ChkMsuOnly.IsChecked == true,
                NoDotNet = ChkNoDotNet.IsChecked == true,
                Esu = esu,
                ResultShare = Optional(TxtResultShare.Text),
                Restarts = SelectedRestarts(),
            };
            if (o.Iso.Length == 0)
            {
                var language = new CultureInfo(Native.GetSystemDefaultUILanguage()).Name;
                var arch = Environment.Is64BitOperatingSystem ? "x64" : "x86";
                if (MessageBox.Show(this,
                        "No stock ISO is chosen. As a last resort, download Microsoft's public Windows 10 22H2 business image instead?\n\n" +
                        $"Build 19045.3803 (December 2023), {language} {arch}, about 4 GB. It is verified, then patched like any ISO.\n" +
                        "For another language, run: Win10Upgrade patch-iso /FromMicrosoft /Language xx-xx /Out <folder>",
                        Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                {
                    Flag(TxtSourceIso, "Choose the stock Windows 10 22H2 ISO.");
                    return;
                }
                o.Iso = null;
                o.FromMicrosoft = true;
            }
            else if (!File.Exists(o.Iso))
            {
                Flag(TxtSourceIso, "ISO not found: " + o.Iso);
                return;
            }
            if (o.Out.Length == 0)
            {
                Flag(TxtOut, "Choose the output folder.");
                return;
            }
            if (folder && (o.MsuFolder == null || !Directory.Exists(o.MsuFolder)))
            {
                Flag(TxtMsuFolder, "Choose the folder with the .msu packages, or untick 'Add packages from a folder'.");
                return;
            }
            if (esu)
            {
                // Trailing empty years are fine; a gap isn't: ESU is cumulative.
                o.EsuMaks = new[] { PwdEsu1.Password, PwdEsu2.Password, PwdEsu3.Password }.Select(k => k.Trim()).ToList();
                while (o.EsuMaks.Count > 0 && o.EsuMaks[o.EsuMaks.Count - 1].Length == 0) o.EsuMaks.RemoveAt(o.EsuMaks.Count - 1);
                var problem = EsuBlob.Problem(o.EsuMaks);
                if (problem != null)
                {
                    var boxes = new[] { PwdEsu1, PwdEsu2, PwdEsu3 };
                    int bad = o.EsuMaks.FindIndex(k => !Keys.IsWellFormed(k));
                    Flag(boxes[Math.Max(0, bad)], problem);
                    return;
                }
            }
            Start(o);
        }

        private static string Optional(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

        private async void Start(Options o)
        {
            if (_busy) return;
            var error = CommandLine.Validate(o);
            if (error != null)
            {
                AddActivity(MessageLevel.Error, error);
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
                AddActivity(MessageLevel.Error, ex.Message);
                return;
            }

            SaveSettings();
            _logFile = log.File;
            _activity.Clear();
            if (o.Command == Command.Check || o.Command == Command.Scan || o.Command == Command.Upgrade) _checks.Clear();
            TxtChecksEmpty.Visibility = _checks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Cancellation.Reset();
            SetBusy(true);
            _runStarted = DateTime.Now;
            TxtElapsed.Text = "";
            TxtStep.Text = "Starting…";
            TxtStep.Foreground = MintBrush;
            _clock.Start();
            log.Detail($"Win10Upgrade {Program.Version} {o.Command} (window) on {Environment.MachineName}");
            try
            {
                ExitCode = await Task.Run(() => Program.Execute(o, log));
            }
            finally
            {
                log.Detail("Log: " + log.File);
                if (o.Command == Command.Check) _checkPassed = ExitCode == Core.ExitCode.Ok;
                else if (o.Command == Command.Cleanup) _checkPassed = false;
                UpdateGate();
                CloseStep();
                _clock.Stop();
                AddActivity(MessageLevel.Info, $"Finished in {Duration(DateTime.Now - _runStarted)}.");
                ShowOutcome(ExitCode);
                SetBusy(false);
                LoadDevice();
                RefreshStatus();
            }
        }

        private void SetBusy(bool busy)
        {
            _busy = busy;
            PnlBody.IsEnabled = PnlTabs.IsEnabled = !busy;
            PbProgress.Visibility = BtnCancel.Visibility = busy ? Visibility.Visible : Visibility.Hidden;
            BtnCancel.IsEnabled = busy;
            PbProgress.IsIndeterminate = busy;
            TxtPercent.Text = "";
            if (busy) TxtProgress.Text = "";
        }

        /// <summary>The status line says how the last run ended, in words and colour, until the next one starts.</summary>
        private void ShowOutcome(int exitCode)
        {
            string text, detail = "";
            Brush brush;
            switch (exitCode)
            {
                case Core.ExitCode.Ok: text = "Done"; brush = AccentBrush; break;
                case Core.ExitCode.RestartRequired: text = "Done: restart to continue"; brush = AccentBrush; break;
                case Core.ExitCode.Cancelled: text = "Cancelled"; detail = "Partial work was cleaned up; start again when ready."; brush = WarningBrush; break;
                case Core.ExitCode.Blocked: text = "Blocked"; detail = "Fix the [STOP] items, then run it again."; brush = WarningBrush; break;
                default: text = "Didn't finish"; detail = "See Activity and the log."; brush = ErrorBrush; break;
            }
            TxtStep.Text = text;
            TxtStep.Foreground = brush;
            TxtProgress.Text = detail;
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            if (!Cancellation.Request(out var message))
            {
                AddActivity(MessageLevel.Warning, message);
                return;
            }
            BtnCancel.IsEnabled = false;
            TxtStep.Text = "Cancelling…";
            TxtStep.Foreground = WarningBrush;
            TxtProgress.Text = message;
        }

        private static string Duration(TimeSpan t) =>
            t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";

        private void BeginStep(string name)
        {
            CloseStep();
            if (!Cancellation.Requested)
            {
                TxtStep.Text = name;
                TxtPercent.Text = "";
                TxtProgress.Text = "";
            }
            _step = new ActivityRow { Text = name, Brush = AccentBrush, Weight = FontWeights.SemiBold };
            _stepStarted = DateTime.Now;
            _activity.Add(_step);
            LstActivity.ScrollIntoView(_step);
        }

        /// <summary>The finished step shows how long it took.</summary>
        private void CloseStep()
        {
            if (_step == null) return;
            _step.Text += $"  ({Duration(DateTime.Now - _stepStarted)})";
            _step = null;
        }

        private void AddActivity(MessageLevel level, string text)
        {
            var row = new ActivityRow { Text = text, Brush = LevelBrush(level) };
            _activity.Add(row);
            LstActivity.ScrollIntoView(row);
        }

        private static Brush LevelBrush(MessageLevel level)
        {
            switch (level)
            {
                case MessageLevel.Success: return AccentBrush;
                case MessageLevel.Warning: return WarningBrush;
                case MessageLevel.Error: return ErrorBrush;
                default: return MintBrush;
            }
        }

        private static Brush SeverityBrush(Severity severity)
        {
            switch (severity)
            {
                case Severity.Pass: return AccentBrush;
                case Severity.Warn: return WarningBrush;
                case Severity.Stop: return ErrorBrush;
                default: return MintBrush;
            }
        }

        private static Brush Frozen(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        #endregion

        #region IUiSink: called from the worker thread

        bool IUiSink.Interactive => true;

        void IUiSink.Message(MessageLevel level, string text) => Dispatcher.BeginInvoke((Action)(() => AddActivity(level, text)));

        void IUiSink.Step(string name) => Dispatcher.BeginInvoke((Action)(() => BeginStep(name)));

        void IUiSink.Progress(string label, int percent) => Dispatcher.BeginInvoke((Action)(() =>
        {
            if (!_busy) return;
            TxtProgress.Text = label.Trim();
            TxtPercent.Text = $"{Math.Max(0, Math.Min(100, percent))}%";
            PbProgress.IsIndeterminate = false;
            PbProgress.Value = percent;
        }));

        void IUiSink.EndProgress() => Dispatcher.BeginInvoke((Action)(() =>
        {
            if (!_busy) return;
            TxtPercent.Text = "";
            if (!Cancellation.Requested) TxtProgress.Text = "";
            PbProgress.IsIndeterminate = true;
        }));

        bool IUiSink.Confirm(string question, string details) => Dispatcher.Invoke(() => details != null
            ? ConfirmWindow.Ask(this, question, details, "Start upgrade")
            : MessageBox.Show(this, question, Title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes);

        string IUiSink.ReadSecret(string prompt) => throw new ToolException("Type the key in the window, then run again.");

        void IUiSink.Checks(IList<CheckResult> checks) => Dispatcher.BeginInvoke((Action)(() =>
        {
            _checks.Clear();
            foreach (var c in checks)
                _checks.Add(new CheckRow { Tag = Ui.Tag(c.Severity), Title = c.Title, Detail = c.Detail, Brush = SeverityBrush(c.Severity), Fix = CheckFixes.For(c) });
            TxtChecksEmpty.Visibility = _checks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }));

        void IUiSink.Plan(IList<string> steps) { }

        void IUiSink.Output(string line) { }

        #endregion
    }
}
