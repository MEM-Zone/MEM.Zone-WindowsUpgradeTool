using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Gui
{
    /// <summary>Upgrade, This Device: who it is, whether it can upgrade (and the one-click fix for what stops it), the media, options.</summary>
    internal partial class MainWindow
    {
        private string _media;
        /// <summary>The operator's target for this device: Windows 10 22H2 + ESU (the default) or Windows 11 26H2. Each keeps its own media.</summary>
        private bool _win11;
        private PrereqFix _pendingFix;
        /// <summary>The running (or last) upgrade ignored failed checks.</summary>
        private bool _runIgnoredChecks;
        /// <summary>Free Up Space or Repair started from a failed check: what failed is checked again when it's done.</summary>
        private List<string> _recheckAfter;
        private string _mediaWin10;
        private string _mediaWin11;
        // What ShowScan last got, kept for switching the target.
        private ReadinessResult _readiness;
        private int _deviceBuild;
        private bool _checksStale;
        /// <summary>The running command's checks came in; a run refused or failed before them leaves the last ones stale.</summary>
        private bool _checksArrived;
        private List<CheckResult> _checks;
        private DateTime? _checkedUtc;
        /// <summary>"Windows 10 Pro 19045.5131": what the upgrade sheet says it upgrades from.</summary>
        private string _deviceWindows;
        /// <summary>A Home device becomes Pro with a typed key: the only one that needs one.</summary>
        private bool _needsProKey;
        /// <summary>The disk encryption driver folder Setup is given, when the check asks for one.</summary>
        private string _reflectDrivers;
        /// <summary>
        /// A temporary-files drive given on the command line. The window has no choice of its own: without one the
        /// upgrade picks a drive when C: is short.
        /// </summary>
        private string _tempDrive;
        private bool _syncingUpgradeOnline;

        private void InitDevice()
        {
            LoadDevice();
            // The kit the tool was started from comes first: a built ISO beside it is the one meant for this device, over one
            // remembered from an earlier run.
            _mediaWin10 = IsoFor(ExeDir, win11: false, builtOnly: true) ?? Existing(_settings.Media) ?? IsoFor(ExeDir, win11: false);
            _mediaWin11 = IsoFor(ExeDir, win11: true, builtOnly: true) ?? Existing(_settings.MediaWin11) ?? IsoFor(ExeDir, win11: true);
            ((KitTarget ?? _settings.Target) == "Win11" ? SegWin11 : SegWin10).IsChecked = true;
            _restartWhenReady = !_settings.NoRestartWhenReady;
            PwdProKey.PasswordChanged += (s, e) => Inputs_Changed();
            _restartTimer.Tick += RestartTick;
            SetDrivers(null);
            LoadLastReadiness();
            SyncUpgradeOnlineUi();
            UpdateGate();
        }

        private void SaveDeviceSettings()
        {
            _settings.Media = Optional(_mediaWin10);
            _settings.MediaWin11 = Optional(_mediaWin11);
            _settings.Target = _win11 ? "Win11" : "Win10";
        }

        private void PrefillDevice(Options o)
        {
            if (o.Command == Command.Check || o.Command == Command.Scan || o.Command == Command.Upgrade)
            {
                (o.Target == Target.Win11 ? SegWin11 : SegWin10).IsChecked = true;
                SetDrivers(o.ReflectDrivers);
            }
            else
            {
                if (o.Target != null) (o.Target == Target.Win11 ? SegWin11 : SegWin10).IsChecked = true;
                if (o.ReflectDrivers != null) SetDrivers(o.ReflectDrivers);
            }
            if (o.Iso != null) SetMedia(o.Iso);
            if (_needsProKey && o.ProKey != null) PwdProKey.Password = o.ProKey;
            _tempDrive = o.TempDrive;
            if (o.Resumed) _restartWhenReady = !o.HoldRestart;
            ChkSkipChecks.IsChecked = o.Command == Command.Upgrade && o.SkipChecks;
        }

        private void LoadDevice()
        {
            try
            {
                SystemProbe.ReadVersion(out var edition, out var installationType, out _deviceBuild, out var ubr, out var release);
                var language = new CultureInfo(Native.GetSystemDefaultUILanguage());
                var arch = SystemProbe.Architecture();
                TxtDeviceName.Text = Environment.MachineName;
                var windows = string.Equals(installationType, "Client", StringComparison.OrdinalIgnoreCase)
                    ? Targets.Windows(_deviceBuild >= Targets.Win11DeviceFirstBuild ? Target.Win11 : Target.Win10) : "Windows";
                var version = string.IsNullOrWhiteSpace(release) ? "" : " " + release;
                _deviceWindows = $"{windows} {EditionName(edition)}{version} (OS build {_deviceBuild}.{ubr})";
                TxtDeviceOs.Text = $"{_deviceWindows} · {arch} · {language.DisplayName}";
                TxtSysInfoOs.Text = _deviceWindows;
                TxtFree.Text = " · " + Text.Gb(new DriveInfo(Paths.SystemDriveRoot).AvailableFreeSpace) + " free on C:";
                // Home always takes the ISO lane, as Pro.
                _needsProKey = Routing.Classify(edition) == Family.Home;
                RowProKey.Visibility = Show(_needsProKey);
            }
            catch (ToolException ex)
            {
                TxtDeviceName.Text = Environment.MachineName;
                TxtDeviceOs.Text = ex.Message;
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

        private string TargetName => _win11 ? "11" : "10 22H2";

        /// <summary>
        /// The newest ISO in a folder for a target, built ones first (only those with <paramref name="builtOnly"/>). Build ISO
        /// names them Win10_… and Win11_….
        /// </summary>
        private static string IsoFor(string folder, bool win11, bool builtOnly = false)
        {
            foreach (var built in builtOnly ? new[] { true } : new[] { true, false })
            {
                try
                {
                    if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return null;
                    var iso = Directory.GetFiles(folder, "*.iso")
                        .Where(f => File.Exists(f + PackageIndex.ManifestSuffix) == built && IsWin11Name(f) == win11)
                        .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
                    if (iso != null) return iso;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    return null;
                }
            }
            return null;
        }

        private static bool IsWin11Name(string path) => Path.GetFileName(path).IndexOf("Win11", StringComparison.OrdinalIgnoreCase) >= 0;

        private void Target_Checked(object sender, RoutedEventArgs e)
        {
            ChkSkipChecks.IsChecked = false;
            _win11 = SegWin11.IsChecked == true;
            SetMedia(_win11 ? _mediaWin11 : _mediaWin10);
            LoadLastReadiness();
            SyncUpgradeOnlineUi();
        }

        private void SyncUpgradeOnlineUi()
        {
            if (ChkUpgradeOnline == null) return;
            _syncingUpgradeOnline = true;
            try
            {
                bool on = _settings.UpgradeOnlineUpdates;
                string pinned = !_win11 && UpdatePicker.TryParseMonth(_settings.EffectiveTargetRelease, out _)
                    ? _settings.EffectiveTargetRelease : null;
                ChkUpgradeOnline.IsChecked = on;
                PillUpgradeOnline.Style = (Style)FindResource(on ? "PillOnline" : "PillLocal");
                TxtUpgradeOnline.Text = !on ? "Offline"
                    : _win11 ? "Online · Latest"
                    : (pinned != null ? "Online · " + pinned : "Online · Latest");
                TxtUpgradeOnline.SetResourceReference(TextBlock.ForegroundProperty, on ? "PassedText" : "Label");
                TxtUpgradeOnlineSub.Text = !on ? "Uses updates from Installation Media only."
                    : _win11 ? "Downloads latest Windows 11 updates from Microsoft after upgrading."
                    : $"Downloads {UpdatePicker.FormatReleaseShort(pinned)} from Microsoft after upgrading.";
            }
            finally
            {
                _syncingUpgradeOnline = false;
            }
        }

        private void ChkUpgradeOnline_Click(object sender, RoutedEventArgs e)
        {
            if (_syncingUpgradeOnline) return;
            _settings.UpgradeOnlineUpdates = ChkUpgradeOnline.IsChecked == true;
            _settings.Save();
            SyncUpgradeOnlineUi();
            SyncSettingsFromPages();
        }

        private void SetMedia(string path)
        {
            if (_media != null && !string.Equals(path, _media, StringComparison.OrdinalIgnoreCase)) ChkSkipChecks.IsChecked = false;
            _media = Optional(path);
            if (_win11) _mediaWin11 = _media;
            else _mediaWin10 = _media;
            // Without media the main card asks for it, with its own button.
            BtnChangeMedia.Visibility = Show(_media != null);
            if (_media == null)
            {
                TxtMediaName.Text = "None chosen";
                TxtMediaSub.Text = "";
                TxtHeroMediaFolder.Text = "";
            }
            else
            {
                var trimmed = _media.TrimEnd('\\');
                bool built = File.Exists(MediaAccess.Beside(_media, PackageIndex.ManifestSuffix));
                bool keys = File.Exists(MediaAccess.Beside(_media, PackageIndex.EsuSuffix));
                var name = Path.GetFileName(trimmed);
                var dir = Path.GetDirectoryName(trimmed);
                TxtMediaName.Text = string.IsNullOrEmpty(name) ? trimmed : name;
                TxtHeroMediaFolder.Text = string.IsNullOrEmpty(dir) ? "" : "In " + dir;
                TxtMediaSub.Text = string.Join(" · ", new[]
                {
                    built ? "made with Build ISO" : Directory.Exists(_media) ? "media folder" : _win11 ? "stock media: no updates" : "stock media: no updates or ESU keys",
                    _win11 ? null : keys ? "ESU keys beside it" : null,
                }.Where(p => !string.IsNullOrEmpty(p)));
            }
            TxtMediaSub.Visibility = Show(TxtMediaSub.Text.Length > 0);
            TxtHeroMediaFolder.Visibility = Show(TxtHeroMediaFolder.Text.Length > 0);
            Inputs_Changed();
        }

        /// <summary>Anything the device run depends on changed: the last check no longer vouches for the upgrade.</summary>
        private void Inputs_Changed()
        {
            // Any change can fix what the last check found: Upgrade Now checks again anyway.
            if (_checks != null) _checksStale = true;
            UpdateGate();
        }

        private void MarkChecksStale()
        {
            _checksStale = _checks != null;
            RenderSummary();
        }

        private void UpdateGate()
        {
            RenderHero();
            RefreshRemote();
        }

        private static readonly Brush HeroGreen = Frozen(Color.FromRgb(0x1E, 0x8E, 0x3E));
        private static readonly Brush HeroOrange = Frozen(Color.FromRgb(0xC4, 0x6A, 0x00));

        private static Brush Frozen(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        /// <summary>
        /// The main card: what this device can do next, with one default button. Upgrade Now checks first, as the upgrade
        /// always does, so a separate check isn't needed; a problem the last check found blocks it until something changes.
        /// Windows 11's firmware changes come first, all in one restart; an upgrade Setup has staged asks for its restart.
        /// </summary>
        private void RenderHero()
        {
            if (TxtHeroTitle == null) return;
            SyncUpgradeOnlineUi();
            bool skip = ChkSkipChecks?.IsChecked == true;
            bool known = _checks != null && !_checksStale;
            var stops = known && !skip ? _checks.Where(c => c.Severity == Severity.Stop).ToList() : new List<CheckResult>();
            var firmware = _win11 ? Win11Fixes(stops) : PrereqFix.None;
            var other = stops.Where(c => !IsFirmwareFix(CheckFixes.For(c))).ToList();
            bool restart = _restartReason != null;
            bool esu = !_win11 && _media != null && File.Exists(MediaAccess.Beside(_media, PackageIndex.EsuSuffix));
            Brush tile = null;
            string title, text;
            if (_restarting)
            {
                title = "Restarting…";
                text = _repairRestart ? "Windows restarts in a few seconds. " + RepairRestartText(Command.Upgrade)
                    : "Windows restarts in a few seconds; the upgrade finishes during the restart. " + RestartWords.UpgradeTakes;
                tile = HeroGreen;
            }
            else if (restart && _repairRestart)
            {
                title = _restartTimer.IsEnabled ? $"Restarting in 0:{_restartSecondsLeft:00}" : "Restart to continue the upgrade";
                text = RepairRestartText(Command.Upgrade);
                tile = HeroOrange;
            }
            else if (restart)
            {
                title = _restartTimer.IsEnabled ? $"Restarting in 0:{_restartSecondsLeft:00}" : "Restart to finish the upgrade";
                text = _restartTimer.IsEnabled
                    ? "Setup is ready. Save your work: the upgrade finishes during the restart. " + RestartWords.UpgradeTakes
                    : "Setup is ready. The upgrade finishes during the restart; until then the device keeps its current Windows. " + RestartWords.UpgradeTakes;
                tile = HeroGreen;
            }
            else if (AlreadyThere)
            {
                // Windows 10 22H2 already: nothing to upgrade; ESU and the newest updates have their own page.
                title = _win11 ? "Already on Windows 11" : "Already on Windows 10 22H2";
                text = _win11 ? "Windows 11 gets its new versions from Windows Update or WSUS."
                    : "Nothing to upgrade. ESU and the newest updates are installed from ESU and Updates.";
            }
            else if (_media == null)
            {
                title = "Choose Installation Media";
                text = $"Windows {TargetName} Installation Media made with Build ISO, or a stock one from Microsoft. Nothing changes until you upgrade.";
            }
            else if (other.Count > 0)
            {
                title = other.Count == 1 ? "Fix 1 problem first" : $"Fix {other.Count} problems first";
                text = CheckWords.For(other[0]).Title + (other.Count > 1 ? $", and {other.Count - 1} more below." : ".");
                tile = HeroOrange;
            }
            else if (firmware != PrereqFix.None)
            {
                var changes = FirmwareChanges(firmware);
                title = "Windows 11";
                text = $"This device needs {(changes.Count == 1 ? "a firmware change" : changes.Count + " firmware changes")} first: " +
                       $"{string.Join(", ", changes)}. Prepare for Windows 11 makes {(changes.Count == 1 ? "it" : "them")} together; the device restarts to apply {(changes.Count == 1 ? "it" : "them")}.";
            }
            else
            {
                title = _win11 ? "Windows 11" : esu ? "Windows 10 22H2 with Extended Security Updates" : "Windows 10 22H2";
                text = "Repair or In-Place Upgrade preserving apps, files, and settings."
                       + (skip ? " Upgrade Now skips the tool’s checks." : known && _checks.Count > 0 ? " Checked: ready to upgrade." : "");
            }
            TxtHeroTitle.Text = title;
            TxtHeroText.Text = text;
            // The brand's colour as a live reference, so a new branding shows at once; green and orange are the states' own.
            if (tile == null)
            {
                HeroTile.SetResourceReference(Border.BackgroundProperty, "Accent");
                HeroIcon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "OnAccent");
            }
            else
            {
                HeroTile.Background = tile;
                HeroIcon.Stroke = Brushes.White;
            }
            bool before = !restart && !_restarting && !AlreadyThere;
            BtnOpenEsu.Visibility = Show(!restart && !_restarting && AlreadyThere && !_win11);
            BtnChooseMedia.Visibility = Show(before && _media == null);
            BtnUpgrade.Content = $"Upgrade to Windows {TargetName}…";
            BtnUpgrade.Visibility = Show(before && _media != null && (other.Count > 0 || firmware == PrereqFix.None));
            BtnUpgrade.IsEnabled = !_busy && other.Count == 0;
            BtnPrepare.Visibility = Show(before && _media != null && other.Count == 0 && firmware != PrereqFix.None);
            BtnIgnoreChecks.Visibility = Show(before && _media != null && stops.Count > 0 && stops.All(c => PreflightReport.Ignorable(c.Id)));
            BtnIgnoreChecks.IsEnabled = !_busy;
            BtnPrepare.IsEnabled = !_busy;
            BtnRestartNow.Visibility = Show(restart && !_restarting);
            BtnRestartLater.Visibility = Show(restart && !_restarting && _restartTimer.IsEnabled);
            // The progress card stays in view whatever the page is scrolled to, and on every page: the countdown shows there too.
            bool countdown = !_busy && (_restartTimer.IsEnabled || _restarting);
            TxtCountdown.Visibility = Show(countdown);
            if (!countdown) return;
            TxtCountdown.Text = _restarting ? "Windows restarts in a few seconds." : $"The device restarts in 0:{_restartSecondsLeft:00}. Save open work.";
            _runOwnerPage = Page.Device;
            SetRunCard(true);
        }

        /// <summary>This device already runs what the target installs: Windows 10 22H2, or any Windows 11.</summary>
        private bool AlreadyThere => _win11 ? _deviceBuild >= Targets.Win11DeviceFirstBuild : _deviceBuild == Thresholds.TargetBuild;

        private void BtnOpenEsu_Click(object sender, RoutedEventArgs e) => NavEsu.IsChecked = true;

        /// <summary>The firmware changes the check asked for, as one prepare-win11 run: GPT brings Secure Boot with it.</summary>
        private static PrereqFix Win11Fixes(IEnumerable<CheckResult> stops)
        {
            var fix = PrereqFix.None;
            foreach (var c in stops)
            {
                switch (CheckFixes.For(c))
                {
                    case CheckFix.EnableTpm: fix |= PrereqFix.Tpm; break;
                    case CheckFix.EnableSecureBoot: fix |= PrereqFix.SecureBoot; break;
                    case CheckFix.ConvertToGpt: fix |= PrereqFix.Gpt | PrereqFix.SecureBoot; break;
                }
            }
            return fix;
        }

        private static bool IsFirmwareFix(CheckFix fix) => fix == CheckFix.EnableTpm || fix == CheckFix.EnableSecureBoot || fix == CheckFix.ConvertToGpt;

        private static List<string> FirmwareChanges(PrereqFix fix)
        {
            var changes = new List<string>();
            if (fix.HasFlag(PrereqFix.Tpm)) changes.Add("turn on the TPM");
            if (fix.HasFlag(PrereqFix.SecureBoot)) changes.Add("turn on Secure Boot");
            if (fix.HasFlag(PrereqFix.Gpt)) changes.Add("convert the disk to GPT");
            return changes;
        }

        private void BtnPrepare_Click(object sender, RoutedEventArgs e) =>
            PrepareWin11(Win11Fixes((_checks ?? new List<CheckResult>()).Where(c => c.Severity == Severity.Stop)));

        private static bool IsLocalDeviceCommand(Command c) =>
            c == Command.Check || c == Command.Scan || c == Command.Upgrade || c == Command.Cleanup || c == Command.Repair || c == Command.PrepareWin11;

        private static bool IsDeviceCommand(Command c) =>
            IsLocalDeviceCommand(c) || c == Command.Remote || c == Command.RemoteRestart;

        /// <summary>
        /// The main card returns. A check, scan, upgrade or firmware change that ended as expected says so there and in
        /// Readiness, so its progress card goes; a failure, a stop or a warning stays on the progress card to be read.
        /// </summary>
        private void AfterDeviceRun(Command command, int exitCode)
        {
            HeroDevice.Visibility = PnlRemote.Visibility = Visibility.Visible;
            PnlDeviceSteps.Visibility = PnlRemoteSteps.Visibility = Visibility.Collapsed;
            if (command == Command.Remote || command == Command.RemoteRestart)
            {
                if (Flows.RemoteFlow.NeedsRestart && !string.IsNullOrEmpty(Flows.RemoteFlow.Computer))
                {
                    _remoteRestartComputer = Flows.RemoteFlow.Computer;
                    _remoteRestartAccount = Flows.RemoteFlow.RestartAccount;
                    _remoteRestartForRepairs = Flows.RemoteFlow.RestartForRepairs;
                    _remoteRestartResumes = Flows.RemoteFlow.RestartResumes;
                }
                else if (_remoteRestartComputer != null
                         && Same(_remoteRestartComputer, Flows.RemoteFlow.Computer ?? _runRemoteComputer)
                         && (exitCode == Core.ExitCode.Ok || exitCode == Core.ExitCode.RestartRequired || !(_runOptions?.RestartRemote == true || _runOptions?.WatchRemote == true)))
                {
                    ClearRemoteRestart();
                }
                RefreshRemote();
                ShowRemoteRuns();
            }
            if (command == Command.Upgrade && exitCode == Core.ExitCode.RestartRequired)
            {
                // Setup staged it: the main card asks for the restart, counting down only when the sheet's choice and the
                // flow's own offer (not /NoRestart) both say so.
                bool offered = _restartReason != null;
                _restartReason = _restartReason ?? (_repairRestart ? Flows.RepairFlow.RestartReason : "finish the upgrade");
                // Before the sheet was seen nobody chose that: the main card waits for a click.
                if (offered && _restartWhenReady && _runOptions.Confirmed)
                {
                    _restartSecondsLeft = 60;
                    // The countdown must be seen: Show Me steps aside.
                    EndTour();
                    _restartTimer.Start();
                    CallAttention();
                }
            }
            // With the restart known: which of the device's story and its upgrade show.
            RefreshStatus();
            // The card goes only when what it would say is on the page: Blocked when Readiness shows why. A refused firmware
            // change, a warning, or a result while the upgrade section is hidden stays on the card.
            bool upgradeShown = PnlUpgrade.Visibility == Visibility.Visible;
            bool stopsShown = upgradeShown && _checks != null && !_checksStale && _checks.Any(c => c.Severity == Severity.Stop);
            bool expected = (exitCode == Core.ExitCode.Blocked && stopsShown)
                            || ((exitCode == Core.ExitCode.Ok || exitCode == Core.ExitCode.RestartRequired) && _lastProblem == null && upgradeShown);
            // The countdown keeps the card: it says when the device restarts.
            // A run on another device keeps its card: nothing on this page says how it went.
            if (expected && command != Command.Cleanup && command != Command.Remote && command != Command.RemoteRestart && !_restartTimer.IsEnabled) SetRunCard(false);
            RenderHero();
        }

        /// <summary>The device restarts in a minute: the window comes forward on Upgrade, or flashes when Windows won't let it.</summary>
        private void CallAttention()
        {
            ShowPage(Page.Device);
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            Native.FlashUntilFront(new System.Windows.Interop.WindowInteropHelper(this).Handle);
        }

        #region The restart after Setup

        private const string UpgradeRestartQuestion = "Restart now to ";
        /// <summary>Set when Setup staged the upgrade and the flow offered its restart: the main card takes the question.</summary>
        private string _restartReason;
        /// <summary>The last upgrade stopped for the repair's restart before Setup started.</summary>
        private bool _repairRestart;
        /// <summary>The upgrade sheet's choice: restart by itself, after a minute's countdown, when Setup is ready.</summary>
        private bool _restartWhenReady = true;
        private bool _restarting;
        private int _restartSecondsLeft;
        private readonly DispatcherTimer _restartTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };

        /// <summary>The upgrade's "Restart now to …?": answered by the main card after the run, not by a second sheet.</summary>
        private bool OfferUpgradeRestart(string question)
        {
            _restartReason = question.Substring(UpgradeRestartQuestion.Length).TrimEnd('?');
            return false;
        }

        private void ClearRestart()
        {
            _restartTimer.Stop();
            _restartReason = null;
            _restarting = false;
        }

        private void RestartTick(object sender, EventArgs e)
        {
            if (--_restartSecondsLeft > 0)
            {
                RenderHero();
                return;
            }
            _restartTimer.Stop();
            RestartForUpgrade();
        }

        private void BtnRestartNow_Click(object sender, RoutedEventArgs e)
        {
            _restartTimer.Stop();
            RestartForUpgrade();
        }

        private void BtnRestartLater_Click(object sender, RoutedEventArgs e)
        {
            _restartTimer.Stop();
            RenderHero();
        }

        private void RestartForUpgrade()
        {
            try
            {
                Tasks.Restart(new Logger(Program.LogFile(new Options { Command = Command.Upgrade })), 15, _restartReason ?? "finish the upgrade");
                _restarting = true;
            }
            catch (Exception ex) when (ex is ToolException || ex is IOException || ex is UnauthorizedAccessException)
            {
                Problem("The restart didn't start", ex.Message);
            }
            RenderHero();
        }

        #endregion

        /// <summary>The last check or scan this device ran, from readiness.json, so the page opens with what's known.</summary>
        private void LoadLastReadiness()
        {
            var readiness = ReadReadiness();
            var target = _win11 ? Target.Win11 : Target.Win10;
            if (readiness == null || Targets.FromStored(readiness.Target) != target)
            {
                ShowChecks(null);
                ShowScan(readiness);
                return;
            }
            var checks = (readiness.Checks ?? new List<ReadinessCheck>())
                .Select(c => new CheckResult(c.Id, Enum.TryParse(c.Severity, out Severity s) ? s : Severity.Info, c.Title, c.Detail ?? ""))
                .ToList();
            ShowChecks(checks);
            _checkedUtc = Utc(readiness.CheckedUtc);
            // Only the upgrade flow can verify the full media fingerprint and current launch inputs.
            _checksStale = true;
            RenderSummary();
            ShowScan(readiness);
        }

        private static ReadinessResult ReadReadiness()
        {
            try
            {
                var saved = File.Exists(Paths.Readiness) ? Json.ReadFile<ReadinessResult>(Paths.Readiness) : null;
                return string.Equals(saved?.ComputerName, Environment.MachineName, StringComparison.OrdinalIgnoreCase) ? saved : null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException)
            {
                return null;
            }
        }

        private void ShowChecks(IList<CheckResult> checks)
        {
            _checks = checks?.ToList();
            _checkedUtc = DateTime.UtcNow;
            _checksStale = false;
            var all = _checks ?? new List<CheckResult>();
            var issues = all.Where(c => c.Severity == Severity.Stop).Concat(all.Where(c => c.Severity == Severity.Warn))
                .Select(c => CheckWords.For(c)).Select(c => new IssueRow
                {
                    Glyph = Glyph(c.Severity == Severity.Stop ? "GlyphProblem" : "GlyphWarning"),
                    GlyphName = c.Severity == Severity.Stop ? "Problem" : "Warning",
                    Title = c.Title,
                    Detail = c.Detail,
                    Fix = CheckFixes.For(c),
                }).ToList();
            LstIssues.ItemsSource = issues;
            var infoNotes = all.Where(c => c.Severity == Severity.Info).Select(c => CheckWords.For(c)).Select(c => new IssueRow
            {
                Glyph = Glyph("GlyphInfo"),
                GlyphName = "Information",
                Title = c.Title,
                Detail = c.Detail,
            }).ToList();
            LstInfoNotes.ItemsSource = infoNotes;
            LstInfoNotes.Visibility = Show(infoNotes.Count > 0);
            var passed = all.Where(c => c.Severity == Severity.Pass).Select(c => CheckWords.For(c)).Select(c => new IssueRow
            {
                Glyph = Glyph("GlyphPassed"),
                GlyphName = "Passed",
                Title = c.Title,
                Detail = c.Detail,
            }).ToList();
            LstPassed.ItemsSource = passed;
            TxtPassedHeader.Text = $"Passed Checks ({passed.Count})";
            TxtPassed.Text = "Hardware and Compatibility checks passed";
            RowPassed.Visibility = Show(passed.Count > 0);
            TxtActionRequiredHeader.Text = issues.Count > 0 ? $"Action Required ({issues.Count})" : "Action Required";
            RowDrivers.Visibility = Show(all.Any(c => c.Id == "encryption") || _reflectDrivers != null);
            bool showAction = _checks == null || issues.Count > 0
                || RowDrivers.Visibility == Visibility.Visible
                || RowScan.Visibility == Visibility.Visible
                || RowWarningsScan.Visibility == Visibility.Visible;
            SecActionRequired.Visibility = Show(showAction);
            SyncResultsPathDisplays();
            RenderSummary();
        }

        private void RenderSummary()
        {
            if (_checks == null)
            {
                SetGlyph(ImgSummary, "GlyphInfo");
                TxtSummary.Text = "Not checked yet";
                TxtSummarySub.Text = "Check Device runs the readiness checks now. A successful result can be reused for the upgrade.";
                BtnCheckOnly.Content = "Check Device";
                BtnCheckPassed.Content = "Check Device";
                SecActionRequired.Visibility = Visibility.Visible;
                TxtActionRequiredHeader.Text = "Action Required";
                UpdateGate();
                return;
            }
            int stops = _checks.Count(c => c.Severity == Severity.Stop);
            int warns = _checks.Count(c => c.Severity == Severity.Warn);
            int passed = _checks.Count(c => c.Severity == Severity.Pass);
            SetGlyph(ImgSummary, stops > 0 ? "GlyphAction" : warns > 0 ? "GlyphWarning" : "GlyphPassed");
            TxtSummary.Text = _checksStale ? "Previous readiness check" : stops > 0 ? $"Fix {stops} problem{(stops == 1 ? "" : "s")} before upgrading"
                : warns > 0 ? $"Ready to upgrade, with {warns} warning{(warns == 1 ? "" : "s")}" : "Ready to upgrade";
            TxtSummarySub.Text = string.Join(" · ", new[]
            {
                stops > 0 ? $"{stops} problem{(stops == 1 ? "" : "s")}" : null,
                warns > 0 ? $"{warns} warning{(warns == 1 ? "" : "s")}" : null,
                $"{passed} check{(passed == 1 ? "" : "s")} passed",
                "checked " + Ago(_checkedUtc),
            }.Where(p => p != null));
            BtnCheckOnly.Content = FailedChecks() != null ? "Check Failed Again" : "Re-run Checks";
            BtnCheckPassed.Content = "Re-run Checks";
            int issueCount = stops + warns;
            TxtActionRequiredHeader.Text = issueCount > 0 ? $"Action Required ({issueCount})" : "Action Required";
            bool showAction = issueCount > 0
                || RowDrivers.Visibility == Visibility.Visible
                || RowScan.Visibility == Visibility.Visible
                || RowWarningsScan.Visibility == Visibility.Visible;
            SecActionRequired.Visibility = Show(showAction);
            UpdateGate();
        }

        /// <summary>
        /// The ids of the checks that failed in the current result; null when none did or it's stale. Not warnings: most
        /// (antivirus, KMS, Windows 11 capable) don't change, and re-reading them is nearly the whole check.
        /// </summary>
        private List<string> FailedChecks()
        {
            if (_checks == null || _checksStale) return null;
            var ids = _checks.Where(c => c.Severity == Severity.Stop).Select(c => c.Id).Distinct().ToList();
            return ids.Count > 0 ? ids : null;
        }

        /// <summary>Only what failed is checked again; Check under device tools checks everything.</summary>
        private void BtnCheckOnly_Click(object sender, RoutedEventArgs e) => CheckFailedAgain(FailedChecks());

        private void CheckFailedAgain(List<string> failed)
        {
            if (failed == null) RunDevice(Command.Check, null, forceCheck: true);
            else RunDevice(Command.Check, null, recheck: failed);
        }

        private void BtnIgnoreChecks_Click(object sender, RoutedEventArgs e)
        {
            var failed = _checks.Where(c => c.Severity == Severity.Stop && PreflightReport.Ignorable(c.Id)).Select(c => CheckWords.For(c).Title).ToList();
            if (!SheetWindow.Ask(this, "Upgrade anyway?",
                    "These checks failed: " + string.Join("; ", failed) + $". The upgrade may fail because of {(failed.Count == 1 ? "it" : "them")}.",
                    "Upgrade Anyway", SheetRole.Destructive, Glyph("GlyphWarning")))
                return;
            RunDevice(Command.Upgrade, null, ignoreFailedChecks: true);
        }

        private void ShowScan(ReadinessResult readiness)
        {
            _readiness = readiness;
            var target = _win11 ? Target.Win11 : Target.Win10;
            // A check or scan for the other target says nothing about this one.
            if (readiness != null && Targets.FromStored(readiness.Target) != target) readiness = null;
            bool hasScan = Targets.HasScan(target, _deviceBuild);
            var scan = hasScan ? readiness?.ScanResult : null;
            SetGlyph(ImgScan, scan == null ? "GlyphWaiting" : scan.StartsWith("Passed", StringComparison.Ordinal) ? "GlyphPassed" : "GlyphProblem");
            bool setupLane = readiness == null || readiness.Lane == null || readiness.Lane == nameof(Lane.Iso);
            TxtScanSub.Text = _deviceBuild >= Targets.Win11DeviceFirstBuild ? "This device already runs Windows 11; it gets feature updates from Windows Update or WSUS."
                : !hasScan ? "Only for upgrades to Windows 11. A Windows 10 upgrade runs the same check when it starts."
                : !setupLane ? "Only for upgrades with Windows Setup; this device takes another way."
                : scan == null ? "Not run yet · takes about 20 minutes and changes nothing"
                : $"{scan.Replace("Passed: ", "").Replace("Failed: ", "")} · last run {Ago(Utc(readiness.ScanUtc))} · takes about 20 minutes";
            BtnScan.IsEnabled = hasScan && setupLane;
            bool statusWarnShown = PnlStatus.Visibility == Visibility.Visible && RowWarningsStatus.Visibility == Visibility.Visible;
            RowWarningsScan.Visibility = Show(hasScan && setupLane && scan != null && !scan.StartsWith("Passed", StringComparison.Ordinal) && StoppedByWarnings(scan) && !statusWarnShown);
            // Only where a scan applies: Windows 10 to Windows 11.
            RowScan.Visibility = Show(hasScan);
            RenderSummary();
        }

        private void RefreshReadiness(Command command, int exitCode)
        {
            // An upgrade ran: the device isn't what was checked any more.
            if (command == Command.Upgrade)
            {
                ChkSkipChecks.IsChecked = false;
            }
            // A stopped or blocked upgrade changed nothing: its check still describes the device. Checks from an earlier run do not.
            // Ignored checks came back as warnings: the page mustn't read them as a pass.
            _checksStale = !_checksArrived || _runIgnoredChecks
                           || (command == Command.Upgrade && exitCode != Core.ExitCode.Cancelled && exitCode != Core.ExitCode.Blocked);
            ShowScan(ReadReadiness());
            RenderSummary();
        }

        private void TglPassed_Changed(object sender, RoutedEventArgs e)
        {
            bool open = TglPassed.IsChecked == true;
            LstPassed.Visibility = Show(open);
            TglPassed.Content = open ? "Hide" : "Show";
        }

        private void SkipChecks_Changed(object sender, RoutedEventArgs e) => UpdateGate();

        private void BtnCheck_Click(object sender, RoutedEventArgs e) => RunDevice(Command.Check, null, forceCheck: true);

        private void BtnScan_Click(object sender, RoutedEventArgs e) => RunDevice(Command.Scan, null, forceCheck: true);

        private void BtnUpgrade_Click(object sender, RoutedEventArgs e) => RunDevice(Command.Upgrade, null);


        private void BtnFreeUpSpace_Click(object sender, RoutedEventArgs e) => FreeUpSpace(null);

        /// <summary>Windows' own cleanup and a component store repair: long, and it removes files, so it asks first.</summary>
        /// <param name="recheckAfter">From a failed check: these are checked again when it's done.</param>
        private void FreeUpSpace(List<string> recheckAfter)
        {
            if (!SheetWindow.Ask(this, "Free up space on C:?",
                    "Runs Disk Cleanup's safe set (temporary files, update leftovers, error reports), checks and repairs the Windows component store and cleans it up. It can take 30 minutes or more. The previous Windows, when one is kept, isn't touched.",
                    "Free Up Space", glyph: Glyph("GlyphInfo")))
                return;
            _recheckAfter = recheckAfter;
            Start(new Options { Command = Command.Cleanup });
        }

        private void BtnRepair_Click(object sender, RoutedEventArgs e) => RepairWindows(null);

        /// <param name="recheckAfter">From a failed check: these are checked again when it's done.</param>
        private void RepairWindows(List<string> recheckAfter)
        {
            if (!SheetWindow.Ask(this, "Repair Windows now?",
                    "Checks and repairs system files, disk, WMI and services again, even if a previous repair succeeded. " +
                    "Up to an hour; it may need a restart. Nothing is upgraded.",
                    "Repair", glyph: Glyph("GlyphInfo")))
                return;
            _recheckAfter = recheckAfter;
            Start(new Options { Command = Command.Repair, ForceCheck = true });
        }

        private void BtnIso_Click(object sender, RoutedEventArgs e)
        {
            if (_page == Page.Remote && _remoteForUpdates) BtnEsuSource_Click(sender, e);
            else ChooseMedia();
        }

        private bool ChooseMedia()
        {
            var iso = PickIso(_media, $"Windows {TargetName} Installation Media");
            if (iso != null) SetMedia(iso);
            return iso != null;
        }

        private void BtnReflectDrivers_Click(object sender, RoutedEventArgs e)
        {
            var folder = PickFolder(_reflectDrivers, "Folder with the disk encryption driver (.inf) from its vendor");
            if (folder != null) SetDrivers(folder);
        }

        private void SetDrivers(string folder)
        {
            _reflectDrivers = Optional(folder);
            TxtDriversSub.Text = _reflectDrivers ?? "Setup needs your encryption vendor's driver folder.";
            if (_reflectDrivers != null) RowDrivers.Visibility = Visibility.Visible;
            Inputs_Changed();
        }

        private void BtnFix_Click(object sender, RoutedEventArgs e)
        {
            switch ((sender as Button)?.Tag as CheckFix? ?? CheckFix.None)
            {
                case CheckFix.FreeUpSpace: FreeUpSpace(FailedChecks()); break;
                case CheckFix.Restart: RestartNow(); break;
                case CheckFix.CheckAgain: CheckFailedAgain(FailedChecks()); break;
                case CheckFix.ChooseMedia: BtnIso_Click(sender, e); break;
                case CheckFix.Repair: RepairWindows(FailedChecks()); break;
                case CheckFix.EnterKey: PwdProKey.Focus(); break;
                // The drive came from the command line and won't do: the upgrade picks one itself.
                case CheckFix.ChooseTempDrive: _tempDrive = null; CheckFailedAgain(FailedChecks()); break;
                case CheckFix.RemoveLock: RemoveLock(); break;
                case CheckFix.ChooseDrivers: BtnReflectDrivers_Click(sender, e); break;
                case CheckFix.EnableTpm: PrepareWin11(PrereqFix.Tpm); break;
                case CheckFix.EnableSecureBoot: PrepareWin11(PrereqFix.SecureBoot); break;
                case CheckFix.ConvertToGpt: PrepareWin11(PrereqFix.Gpt | PrereqFix.SecureBoot); break;
            }
        }

        private void RestartNow()
        {
            if (!SheetWindow.Ask(this, "Restart this device now?", "Pending changes finish during the restart. The tool opens and checks again when you sign in. Save your work first.", "Restart",
                    glyph: Glyph("GlyphWarning")))
                return;
            try
            {
                var log = new Logger(Program.LogFile(new Options { Command = Command.Check }));
                const string reason = "finish pending changes before the upgrade";
                var check = new Options { Command = Command.Check, Iso = _media, Target = _win11 ? Target.Win11 : Target.Win10, TempDrive = _tempDrive, ReflectDrivers = _reflectDrivers };
                if (_media != null) Resume.Save(check, reason, null, null, log);
                Tasks.Restart(log, 15, reason);
            }
            catch (Exception ex) when (ex is ToolException || ex is IOException || ex is UnauthorizedAccessException)
            {
                Problem("The restart didn't start", ex.Message);
            }
        }

        /// <param name="launch">The command-line options when the window was started with this command; their /Yes, /NoRestart and /IgnoreWarnings apply.</param>
        /// <param name="ignoreWarnings">Upgrade Anyway: Setup continues past the compatibility warnings it can dismiss.</param>
        /// <param name="recheck">Check Failed Again: only these checks run again.</param>
        /// <param name="ignoreFailedChecks">Upgrade Anyway: the failed checks PreflightReport.Ignorable names don't stop it.</param>
        private void RunDevice(Command command, Options launch, bool ignoreWarnings = false, bool passLock = false, bool forceCheck = false,
            List<string> recheck = null, bool ignoreFailedChecks = false)
        {
            // Choosing the media is the next step, not an error: the run goes on with what was chosen.
            if (_media == null && !ChooseMedia()) return;
            // Going on right after a restart, the flow waits for the network or the stick.
            if (launch?.Resumed != true && !File.Exists(_media) && !Directory.Exists(_media))
            {
                Problem("Media not found", _media);
                return;
            }
            // The flow would prompt for the key; the window has a box for it instead.
            if (command != Command.Check && _needsProKey && PwdProKey.Password.Trim().Length == 0)
            {
                Problem("Enter the Pro key", "This Home device becomes Pro: it needs a Windows 10 Pro product key from IT.");
                PwdProKey.Focus();
                return;
            }
            Start(new Options
            {
                Command = command,
                Iso = _media,
                ProKey = _needsProKey ? PwdProKey.Password : null,
                TempDrive = _tempDrive,
                IgnoreWarnings = ignoreWarnings || launch?.IgnoreWarnings == true,
                SkipRepair = launch?.SkipRepair == true,
                PassLock = passLock || launch?.PassLock == true,
                ForceCheck = forceCheck || launch?.ForceCheck == true,
                Recheck = recheck,
                IgnoreFailedChecks = ignoreFailedChecks || launch?.IgnoreFailedChecks == true,
                SkipChecks = command == Command.Upgrade && ChkSkipChecks.IsChecked == true,
                OnlineUpdates = command == Command.Upgrade && _settings.UpgradeOnlineUpdates,
                UpdateMonth = command == Command.Upgrade && _settings.UpgradeOnlineUpdates && !_win11 && UpdatePicker.TryParseMonth(_settings.EffectiveTargetRelease, out _)
                    ? _settings.EffectiveTargetRelease : null,
                NoDotNet = command == Command.Upgrade && _settings.UpgradeOnlineUpdates && _settings.EsuNoDotNet,
                ReflectDrivers = _reflectDrivers,
                Target = _win11 ? Target.Win11 : Target.Win10,
                Yes = launch?.Yes == true,
                NoRestart = launch?.NoRestart == true,
                Resumed = launch?.Resumed == true,
                Confirmed = launch?.Confirmed == true,
                HoldRestart = launch?.HoldRestart == true,
                ResultShare = launch?.ResultShare,
                NoResultShare = launch?.NoResultShare ?? false,
            });
        }

        #region Continuing past Setup's warnings

        /// <summary>SetupExitCodes' titles for the two outcomes Setup's /IgnoreWarnings can get past, when the warnings are dismissible.</summary>
        private static bool StoppedByWarnings(string outcome) =>
            outcome != null && (outcome.Contains("Compatibility block") || outcome.Contains("Compatibility issues stopped Setup"));

        private void BtnUpgradeAnyway_Click(object sender, RoutedEventArgs e)
        {
            bool locked = File.Exists(Paths.Lock);
            if (!SheetWindow.Ask(this, "Continue past Setup's warnings?",
                    "The upgrade runs again, and Setup dismisses the compatibility warnings it can. An app or driver that truly blocks " +
                    "the upgrade still stops it. Only when IT says the warnings don't apply." + (locked ? " The upgrade lock is removed once you confirm the upgrade." : ""),
                    "Continue", glyph: Glyph("GlyphWarning")))
                return;
            // A lock goes only when the upgrade's own confirmation is accepted: cancelling there keeps the device locked.
            RunDevice(Command.Upgrade, null, ignoreWarnings: true, passLock: locked);
        }

        #endregion

        /// <summary>
        /// Windows 11 prerequisites through the device's firmware: each asks first; converting the disk is irreversible, so
        /// its sheet is destructive and Cancel is the default. The flow asks nothing more (Yes) and doesn't restart by itself
        /// (NoRestart): the window offers the restart when it's done.
        /// </summary>
        private void PrepareWin11(PrereqFix fix, string biosPassword = null)
        {
            if (biosPassword == null)
            {
                bool go = fix.HasFlag(PrereqFix.Gpt)
                    ? SheetWindow.Ask(this, "Convert the disk to GPT and switch the firmware to UEFI?",
                        "Files and apps stay. It can't be undone, and the device restarts. The tool first checks that this model's firmware can be switched to UEFI, because the device wouldn't start otherwise. At the next start the firmware may ask to confirm the boot mode change: type the code it shows, never ESC.",
                        "Convert and Restart", SheetRole.Destructive, Glyph("GlyphWarning"), SheetWindow.Facts(new[]
                        {
                            new KeyValuePair<string, string>("1", "Check the disk can be converted (MBR2GPT /validate)"),
                            new KeyValuePair<string, string>("2", "Suspend BitLocker for the restarts"),
                            new KeyValuePair<string, string>("3", "Convert the system disk to GPT"),
                            new KeyValuePair<string, string>("4", fix.HasFlag(PrereqFix.Tpm)
                                ? "Firmware: TPM on, legacy support off, UEFI and Secure Boot on"
                                : "Firmware: legacy support off, UEFI and Secure Boot on"),
                            new KeyValuePair<string, string>("5", "Restart; check again afterwards"),
                        }))
                    : SheetWindow.Ask(this, fix == (PrereqFix.Tpm | PrereqFix.SecureBoot) ? "Turn on the TPM and Secure Boot in the firmware?"
                        : fix == PrereqFix.Tpm ? "Turn on the TPM in the firmware?" : "Turn on Secure Boot in the firmware?",
                        "The change takes effect at the next start; the firmware may ask for a key press to confirm it.",
                        "Turn On", glyph: Glyph("GlyphInfo"));
                if (!go) return;
            }
            _pendingFix = fix;
            _passwordSent = biosPassword != null;
            Start(new Options { Command = Command.PrepareWin11, Fix = fix, BiosPassword = biosPassword, Yes = true, NoRestart = true });
        }

        /// <summary>Passwords the firmware refused in a row: two at most from here, since HP locks after three until a restart.</summary>
        private int _passwordRefusals;
        private bool _passwordSent;

        /// <summary>After prepare-win11: ask for the firmware's password when it needs one, or offer the restart.</summary>
        private void AfterPrepareWin11(int exitCode)
        {
            var fix = _pendingFix;
            _pendingFix = PrereqFix.None;
            if (exitCode == Core.ExitCode.BiosPasswordNeeded)
            {
                if (_passwordSent) _passwordRefusals++;
                if (_passwordRefusals >= 2)
                {
                    _passwordRefusals = 0;
                    Problem("The firmware refused the password twice",
                        "Check the setup password before trying again: another wrong one can lock the firmware until a restart (HP locks after three).");
                    return;
                }
                var password = new PasswordBox { Style = (Style)FindResource("SecretField"), Width = 300 };
                if (SheetWindow.Ask(this, _passwordRefusals == 0 ? "Enter the BIOS setup password" : "The firmware refused that password",
                        _passwordRefusals == 0
                            ? "The firmware asks for it before changing these settings. It's used once and never saved. Several wrong tries can lock the firmware until a restart."
                            : "This is the last try from here: another wrong password can lock the firmware until a restart. It's used once and never saved.",
                        "Continue", glyph: Glyph("GlyphLock"), body: SheetWindow.Group(SheetWindow.Field("Setup password", password, true)),
                        validate: () => password.Password.Length == 0 ? "Enter the password." : null))
                    PrepareWin11(fix, password.Password);
                else _passwordRefusals = 0;
                return;
            }
            _passwordRefusals = 0;
            if (exitCode == Core.ExitCode.FirmwareSetupNeeded)
            {
                if (SheetWindow.Ask(this, "Turn on Secure Boot in the firmware settings",
                        "This model's firmware can't be changed from Windows. Restart into its settings, turn Secure Boot on (Boot or Security page), then save and exit.",
                        "Restart into Settings", glyph: Glyph("GlyphInfo"), cancel: "Not Now"))
                {
                    try
                    {
                        Tasks.RestartToFirmware(new Logger(Program.LogFile(new Options { Command = Command.PrepareWin11 })));
                    }
                    catch (Exception ex) when (ex is ToolException || ex is IOException || ex is UnauthorizedAccessException)
                    {
                        Problem("The restart didn't start", ex.Message);
                    }
                }
                return;
            }
            if (exitCode != Core.ExitCode.Ok && exitCode != Core.ExitCode.RestartRequired) return;
            if (SheetWindow.Ask(this, "Restart to finish",
                    "The firmware changes take effect at the next start. Check this device again once Windows is back.",
                    "Restart Now", glyph: Glyph("GlyphPassed"), cancel: "Not Now"))
                RestartFirmware();
        }

        private void RestartFirmware()
        {
            try
            {
                Tasks.Restart(new Logger(Program.LogFile(new Options { Command = Command.PrepareWin11 })), 15, "apply the firmware changes for Windows 11");
            }
            catch (Exception ex) when (ex is ToolException || ex is IOException || ex is UnauthorizedAccessException)
            {
                Problem("The restart didn't start", ex.Message);
            }
        }

        /// <summary>
        /// The upgrade sheet, from the flow's "Label: value" lines, before anything changes: from what to what, how long it
        /// takes and what stays. The plan, image, key and updates fold away under Technical Details.
        /// </summary>
        private bool ConfirmUpgrade(string details)
        {
            var facts = Facts(details);
            string Fact(string key) => facts.Where(f => f.Key == key).Select(f => f.Value).FirstOrDefault();
            KeyValuePair<string, string> Pair(string key, string value) => new KeyValuePair<string, string>(key, value);
            var plan = Fact("Plan") ?? "";
            var target = _win11 ? Target.Win11 : Target.Win10;
            // "Image: #6 Professional x64 10.0.26100.1742 en-US": the version is the media's. The other lanes end on 22H2.
            var build = System.Text.RegularExpressions.Regex.Match(Fact("Image") ?? "", @" 10\.0\.(\d+)\.").Groups[1].Value;
            var to = Targets.Name(target, build) + (plan.Contains("Home → Pro") ? " Pro" : "");
            // Only the ISO lane has a key line: it repairs, then Setup restarts the device. The fast lane installs one package.
            var takes = Fact("Key") != null ? "An hour or more for Setup, then 2–3 restarts"
                : plan.StartsWith("Fast lane", StringComparison.Ordinal) ? "A few minutes, then a restart"
                : "Minutes for the updates, then a restart if they need one";
            var summary = new List<KeyValuePair<string, string>>
            {
                Pair("Upgrade", $"{_deviceWindows ?? Fact("Device")} → {to}"),
                Pair("Takes about", takes),
                Pair("Apps and files", "Stay"),
            };
            if (Fact("ESU") is string esu) summary.Add(Pair("Security updates", esu));
            if (Fact("Warnings") is string warnings) summary.Add(Pair("Warnings", warnings));

            // An in-place upgrade (Setup, the ISO lane) reminds about backups where apps and files are promised to stay.
            var backup = new DockPanel { Margin = new Thickness(4, 12, 0, 0), Visibility = Show(Fact("Backup") != null) };
            var backupGlyph = new Image { Source = Glyph("GlyphWarning"), Width = 16, Height = 16, Margin = new Thickness(0, 1, 10, 0), VerticalAlignment = VerticalAlignment.Top };
            System.Windows.Automation.AutomationProperties.SetName(backupGlyph, "Warning");
            DockPanel.SetDock(backupGlyph, Dock.Left);
            backup.Children.Add(backupGlyph);
            backup.Children.Add(new TextBlock { Text = Fact("Backup") ?? "", TextWrapping = TextWrapping.Wrap });

            var technical = SheetWindow.Facts(facts.Where(f => f.Key != "Device" && f.Key != "ESU" && f.Key != "Warnings" && f.Key != "Backup")
                .Select(f => f.Key == "Afterwards" ? Pair("Updates afterwards", f.Value) : f));
            technical.Visibility = Visibility.Collapsed;
            var disclosure = new ToggleButton { Content = "Technical Details", Style = (Style)FindResource("Disclosure") };
            disclosure.Checked += (s, e) => technical.Visibility = Visibility.Visible;
            disclosure.Unchecked += (s, e) => technical.Visibility = Visibility.Collapsed;

            var restart = new CheckBox { Content = "Restart automatically when Setup is ready", IsChecked = !_settings.NoRestartWhenReady, Margin = new Thickness(2, 14, 0, 0) };
            var warning = SheetWindow.Note("Save open work: the device restarts automatically.");
            warning.Margin = new Thickness(22, 4, 0, 0);
            warning.Visibility = Show(restart.IsChecked == true);
            restart.Checked += (s, e) => warning.Visibility = Visibility.Visible;
            restart.Unchecked += (s, e) => warning.Visibility = Visibility.Collapsed;

            bool go = SheetWindow.Ask(this, $"Upgrade {Environment.MachineName} to Windows {TargetName}?",
                "Nothing changes until you choose Upgrade. Updates and activation follow automatically.",
                "Upgrade", body: new StackPanel { Children = { SheetWindow.Facts(summary), backup, disclosure, technical, restart, warning } });
            if (go)
            {
                _restartWhenReady = restart.IsChecked == true;
                _runOptions.HoldRestart = !_restartWhenReady;
            }
            return go;
        }
    }
}
