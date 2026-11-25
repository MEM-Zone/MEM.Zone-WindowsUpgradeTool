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
    /// <summary>This Device: who it is, whether it can upgrade (and the one-click fix for what stops it), the media, options.</summary>
    internal partial class MainWindow
    {
        private string _media;
        /// <summary>The operator's target for this device: Windows 10 22H2 + ESU (the default) or Windows 11 26H2. Each keeps its own media.</summary>
        private bool _win11;
        private PrereqFix _pendingFix;
        private string _mediaWin10;
        private string _mediaWin11;
        /// <summary>The last check passed and nothing it depends on changed since: Upgrade unlocks.</summary>
        private bool _checkPassed;
        // What ShowScan last got, kept for switching the target.
        private ReadinessResult _readiness;
        private readonly int _deviceBuild = SystemProbe.CurrentBuild(out _);
        private bool _checksStale;
        /// <summary>The running command's checks came in; a run refused or failed before them leaves the last ones stale.</summary>
        private bool _checksArrived;
        private List<CheckResult> _checks;
        private DateTime? _checkedUtc;

        private void InitDevice()
        {
            LoadDevice();
            LoadTempDrives();
            // The kit the tool was started from comes first: a built ISO beside it is the one meant for this device, over one
            // remembered from an earlier run.
            _mediaWin10 = IsoFor(ExeDir, win11: false, builtOnly: true) ?? Existing(_settings.Media) ?? IsoFor(ExeDir, win11: false);
            _mediaWin11 = IsoFor(ExeDir, win11: true, builtOnly: true) ?? Existing(_settings.MediaWin11) ?? IsoFor(ExeDir, win11: true);
            (_settings.Target == "Win11" ? SegWin11 : SegWin10).IsChecked = true;
            ChkIgnoreWarnings.IsChecked = _settings.IgnoreWarnings;
            PwdProKey.PasswordChanged += (s, e) => Inputs_Changed();
            ChkIgnoreWarnings.Checked += (s, e) => Inputs_Changed();
            ChkIgnoreWarnings.Unchecked += (s, e) => Inputs_Changed();
            CmbTempDrive.SelectionChanged += (s, e) => Inputs_Changed();
            TxtReflectDrivers.TextChanged += (s, e) => Inputs_Changed();
            _restartTimer.Tick += RestartTick;
            if (PwdProKey.IsEnabled) TglOptions.IsChecked = true;
            LoadLastReadiness();
            RenderOptionsSummary();
            UpdateGate();
        }

        private void SaveDeviceSettings()
        {
            _settings.Media = Optional(_mediaWin10);
            _settings.MediaWin11 = Optional(_mediaWin11);
            _settings.Target = _win11 ? "Win11" : "Win10";
            _settings.IgnoreWarnings = ChkIgnoreWarnings.IsChecked == true;
        }

        private void PrefillDevice(Options o)
        {
            if (o.Target != null) (o.Target == Target.Win11 ? SegWin11 : SegWin10).IsChecked = true;
            if (o.Iso != null) SetMedia(o.Iso);
            if (PwdProKey.IsEnabled && o.ProKey != null) PwdProKey.Password = o.ProKey;
            if (o.IgnoreWarnings) ChkIgnoreWarnings.IsChecked = true;
            if (o.ReflectDrivers != null) TxtReflectDrivers.Text = o.ReflectDrivers;
            if (o.TempDrive == null) return;
            var item = CmbTempDrive.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (i.Tag as string) == o.TempDrive);
            if (item == null)
            {
                item = new ComboBoxItem { Content = $"On {o.TempDrive}: (not ready)", Tag = o.TempDrive };
                CmbTempDrive.Items.Add(item);
            }
            CmbTempDrive.SelectedItem = item;
        }

        private void LoadDevice()
        {
            try
            {
                SystemProbe.ReadVersion(out var edition, out _, out var build, out var ubr);
                var language = new CultureInfo(Native.GetSystemDefaultUILanguage());
                var arch = SystemProbe.Architecture();
                TxtDeviceName.Text = Environment.MachineName;
                TxtDeviceOs.Text = $"Windows 10 {EditionName(edition)} {build}.{ubr} · {arch} · {language.DisplayName}";
                TxtFree.Text = Text.Gb(new DriveInfo(Paths.SystemDriveRoot).AvailableFreeSpace) + " free on C:";
                bool home = Routing.Classify(edition) == Family.Home;
                PwdProKey.IsEnabled = home;
                TxtProKeyHint.Text = home ? "This Home device becomes Pro: a retail or MAK Pro key." : "Only needed when a Home device becomes Pro.";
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

        private void LoadTempDrives()
        {
            CmbTempDrive.Items.Add(new ComboBoxItem { Content = "On C:", Tag = null });
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                if (string.Equals(drive.Name, Paths.SystemDriveRoot, StringComparison.OrdinalIgnoreCase)) continue;
                var letter = drive.Name.Substring(0, 1).ToUpperInvariant();
                CmbTempDrive.Items.Add(new ComboBoxItem { Content = $"On {letter}: ({Text.Gb(drive.AvailableFreeSpace)} free)", Tag = letter });
            }
            CmbTempDrive.SelectedIndex = 0;
        }

        private string TargetName => _win11 ? "11 26H2" : "10 22H2";

        private string SelectedTempDrive() => (CmbTempDrive.SelectedItem as ComboBoxItem)?.Tag as string;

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
            _win11 = SegWin11.IsChecked == true;
            SetMedia(_win11 ? _mediaWin11 : _mediaWin10);
            // The last check was for the other target.
            MarkChecksStale();
            ShowScan(_readiness);
        }

        private void SetMedia(string path)
        {
            _media = Optional(path);
            if (_win11) _mediaWin11 = _media;
            else _mediaWin10 = _media;
            if (_media == null)
            {
                TxtMediaName.Text = "No installation media chosen";
                TxtMediaSub.Text = $"A Windows {TargetName} ISO made with Build ISO, or a stock one.";
            }
            else
            {
                var trimmed = _media.TrimEnd('\\');
                bool built = File.Exists(trimmed + PackageIndex.ManifestSuffix);
                bool keys = File.Exists(trimmed + PackageIndex.EsuSuffix);
                TxtMediaName.Text = Path.GetFileName(trimmed);
                TxtMediaSub.Text = string.Join(" · ", new[]
                {
                    Path.GetDirectoryName(trimmed),
                    built ? "made with Build ISO" : Directory.Exists(_media) ? "media folder" : _win11 ? "stock ISO: no updates" : "stock ISO: no updates or ESU keys",
                    _win11 ? "no ESU needed: Windows 11 26H2 gets updates until October 2028" : keys ? "ESU keys beside it" : null,
                }.Where(p => !string.IsNullOrEmpty(p)));
            }
            Inputs_Changed();
        }

        /// <summary>Anything the device run depends on changed: the last check no longer vouches for the upgrade.</summary>
        private void Inputs_Changed()
        {
            // Any change can fix what the last check found: Upgrade Now checks again anyway.
            if (_checks != null) _checksStale = true;
            _checkPassed = false;
            RenderOptionsSummary();
            UpdateGate();
        }

        private void MarkChecksStale()
        {
            _checksStale = _checks != null;
            _checkPassed = false;
            UpdateGate();
        }

        private void UpdateGate() => RenderHero();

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
            bool known = _checks != null && !_checksStale;
            var stops = known ? _checks.Where(c => c.Severity == Severity.Stop).ToList() : new List<CheckResult>();
            var firmware = _win11 ? Win11Fixes(stops) : PrereqFix.None;
            var other = stops.Where(c => !IsFirmwareFix(CheckFixes.For(c))).ToList();
            bool restart = _restartReason != null;
            bool esu = !_win11 && _media != null && File.Exists(_media.TrimEnd('\\') + PackageIndex.EsuSuffix);
            Brush tile = (Brush)FindResource("Accent");
            string title, text;
            if (_restarting)
            {
                title = "Restarting…";
                text = "Windows restarts in a few seconds; the upgrade finishes during the restart.";
                tile = HeroGreen;
            }
            else if (restart)
            {
                title = _restartTimer.IsEnabled ? $"Restarting in 0:{_restartSecondsLeft:00}" : "Restart to finish the upgrade";
                text = _restartTimer.IsEnabled
                    ? "Setup is ready. Save your work: the upgrade finishes during the restart."
                    : "Setup is ready. The upgrade finishes during the restart; until then the device keeps its current Windows.";
                tile = HeroGreen;
            }
            else if (other.Count > 0)
            {
                title = other.Count == 1 ? "Fix 1 problem first" : $"Fix {other.Count} problems first";
                text = other[0].Title + (other.Count > 1 ? $", and {other.Count - 1} more below." : ".");
                tile = HeroOrange;
            }
            else if (firmware != PrereqFix.None)
            {
                var changes = FirmwareChanges(firmware);
                title = "Windows 11 26H2";
                text = $"This device needs {(changes.Count == 1 ? "a firmware change" : changes.Count + " firmware changes")} first: " +
                       $"{string.Join(", ", changes)}. Prepare for Windows 11 makes {(changes.Count == 1 ? "it" : "them")} in one go; the device restarts to apply {(changes.Count == 1 ? "it" : "them")}.";
            }
            else
            {
                title = _win11 ? "Windows 11 26H2" : esu ? "Windows 10 22H2 with Extended Security Updates" : "Windows 10 22H2";
                text = (_win11 ? "Apps, files and settings stay; Windows is activated and gets its newest update afterwards."
                           : esu ? "Apps, files and settings stay; ESU is activated and the newest updates install afterwards."
                           : "Apps, files and settings stay; the newest public updates install afterwards.")
                       + (known && _checks.Count > 0 ? " Checked: ready to upgrade." : " Upgrade Now checks the device first.");
            }
            TxtHeroTitle.Text = title;
            TxtHeroText.Text = text;
            HeroTile.Background = tile;
            bool before = !restart && !_restarting;
            BtnUpgrade.Visibility = Show(before && (other.Count > 0 || firmware == PrereqFix.None));
            BtnUpgrade.IsEnabled = !_busy && other.Count == 0;
            BtnPrepare.Visibility = Show(before && other.Count == 0 && firmware != PrereqFix.None);
            BtnPrepare.IsEnabled = !_busy;
            BtnRestartNow.Visibility = Show(restart && !_restarting);
            BtnRestartLater.Visibility = Show(restart && !_restarting && _restartTimer.IsEnabled);
        }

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

        private static bool IsDeviceCommand(Command c) =>
            c == Command.Check || c == Command.Scan || c == Command.Upgrade || c == Command.Cleanup || c == Command.Repair || c == Command.PrepareWin11;

        /// <summary>
        /// The main card returns. A check, scan, upgrade or firmware change that ended as expected says so there and in
        /// Readiness, so its progress card goes; a failure, a stop or a warning stays on the progress card to be read.
        /// </summary>
        private void AfterDeviceRun(Command command, int exitCode)
        {
            HeroDevice.Visibility = Visibility.Visible;
            PnlDeviceSteps.Visibility = Visibility.Collapsed;
            if (command == Command.Upgrade && exitCode == Core.ExitCode.RestartRequired)
            {
                // Setup staged it: the main card asks for the restart, counting down only when the sheet's choice and the
                // flow's own offer (not /NoRestart) both say so.
                bool offered = _restartReason != null;
                _restartReason = _restartReason ?? (_repairRestart ? Flows.RepairFlow.RestartReason : "finish the upgrade");
                if (offered && _restartWhenReady)
                {
                    _restartSecondsLeft = 60;
                    _restartTimer.Start();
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
            if (expected && command != Command.Cleanup) RunCard.Visibility = Visibility.Collapsed;
            RenderHero();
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

        #region Options and the menu

        private void RenderOptionsSummary()
        {
            if (TxtOptionsSummary == null) return;
            var key = !PwdProKey.IsEnabled ? "Pro key not needed" : PwdProKey.Password.Trim().Length > 0 ? "Pro key entered" : "Pro key needed";
            var drive = SelectedTempDrive();
            TxtOptionsSummary.Text = string.Join(" · ", new[]
            {
                key,
                $"temporary files on {drive ?? "C"}:",
                Optional(TxtReflectDrivers.Text) != null ? "disk encryption driver chosen" : null,
                ChkIgnoreWarnings.IsChecked == true ? "ignores dismissible warnings" : null,
            }.Where(p => p != null));
        }

        private void TglOptions_Changed(object sender, RoutedEventArgs e)
        {
            bool open = TglOptions.IsChecked == true;
            PnlOptions.Visibility = Show(open);
            TglOptions.Content = open ? "Hide" : "Edit";
        }

        private void BtnMore_Click(object sender, RoutedEventArgs e)
        {
            var menu = BtnMore.ContextMenu;
            menu.PlacementTarget = BtnMore;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        }

        #endregion

        /// <summary>The last check or scan this device ran, from readiness.json, so the page opens with what's known.</summary>
        private void LoadLastReadiness()
        {
            var readiness = ReadReadiness();
            if (readiness == null)
            {
                ShowChecks(null);
                ShowScan(null);
                return;
            }
            var checks = (readiness.Checks ?? new List<ReadinessCheck>())
                .Select(c => new CheckResult(c.Id, Enum.TryParse(c.Severity, out Severity s) ? s : Severity.Info, c.Title, c.Detail ?? ""))
                .ToList();
            ShowChecks(checks);
            _checkedUtc = Utc(readiness.CheckedUtc);
            _checksStale = true;
            RenderSummary();
            ShowScan(readiness);
        }

        private static ReadinessResult ReadReadiness()
        {
            try
            {
                return File.Exists(Paths.Readiness) ? Json.ReadFile<ReadinessResult>(Paths.Readiness) : null;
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
            LstIssues.ItemsSource = all.Where(c => c.Severity == Severity.Stop).Concat(all.Where(c => c.Severity == Severity.Warn))
                .Select(c => new IssueRow
                {
                    Glyph = Glyph(c.Severity == Severity.Stop ? "GlyphProblem" : "GlyphWarning"),
                    Title = c.Title,
                    Detail = c.Detail,
                    Fix = CheckFixes.For(c),
                }).ToList();
            var passed = all.Where(c => c.Severity == Severity.Pass || c.Severity == Severity.Info).ToList();
            LstPassed.ItemsSource = passed.Select(c => new IssueRow
            {
                Glyph = Glyph(c.Severity == Severity.Info ? "GlyphInfo" : "GlyphPassed"),
                Title = c.Title,
                Detail = c.Detail,
            }).ToList();
            TxtPassed.Text = $"{passed.Count} check{(passed.Count == 1 ? "" : "s")} passed";
            RowPassed.Visibility = Show(passed.Count > 0);
            RowDrivers.Visibility = Show(all.Any(c => c.Id == "encryption") || TxtReflectDrivers.Text.Trim().Length > 0);
            RenderSummary();
        }

        private void RenderSummary()
        {
            if (_checks == null)
            {
                ImgSummary.Source = Glyph("GlyphInfo");
                TxtSummary.Text = "Not checked yet";
                TxtSummarySub.Text = "Upgrade Now checks the device first. A check alone takes a few seconds and changes nothing.";
                BtnCheckOnly.Content = "Check Only";
                UpdateGate();
                return;
            }
            int stops = _checks.Count(c => c.Severity == Severity.Stop);
            int warns = _checks.Count(c => c.Severity == Severity.Warn);
            int passed = _checks.Count - stops - warns;
            ImgSummary.Source = Glyph(stops > 0 ? "GlyphAction" : "GlyphPassed");
            TxtSummary.Text = stops > 0 ? $"Fix {stops} problem{(stops == 1 ? "" : "s")} before upgrading"
                : warns > 0 ? $"Ready to upgrade, with {warns} warning{(warns == 1 ? "" : "s")}" : "Ready to upgrade";
            TxtSummarySub.Text = string.Join(" · ", new[]
            {
                stops > 0 ? $"{stops} problem{(stops == 1 ? "" : "s")}" : null,
                warns > 0 ? $"{warns} warning{(warns == 1 ? "" : "s")}" : null,
                $"{passed} check{(passed == 1 ? "" : "s")} passed",
                "checked " + Ago(_checkedUtc),
            }.Where(p => p != null));
            BtnCheckOnly.Content = "Check Again";
            UpdateGate();
        }

        private void ShowScan(ReadinessResult readiness)
        {
            _readiness = readiness;
            var target = _win11 ? Target.Win11 : Target.Win10;
            // A check or scan for the other target says nothing about this one.
            if (readiness != null && Targets.FromStored(readiness.Target) != target) readiness = null;
            bool hasScan = Targets.HasScan(target, _deviceBuild);
            var scan = hasScan ? readiness?.ScanResult : null;
            ImgScan.Source = Glyph(scan == null ? "GlyphWaiting" : scan.StartsWith("Passed", StringComparison.Ordinal) ? "GlyphPassed" : "GlyphProblem");
            bool setupLane = readiness == null || readiness.Lane == null || readiness.Lane == nameof(Lane.Iso);
            TxtScanSub.Text = _deviceBuild >= Targets.Win11DeviceFirstBuild ? "This device already runs Windows 11; it gets feature updates from Windows Update or WSUS."
                : !hasScan ? "Only for upgrades to Windows 11. A Windows 10 upgrade runs the same check when it starts."
                : !setupLane ? "Only for upgrades with Windows Setup; this device takes another way."
                : scan == null ? "Not run yet · takes about 20 minutes and changes nothing"
                : $"{scan.Replace("Passed: ", "").Replace("Failed: ", "")} · last run {Ago(Utc(readiness.ScanUtc))} · takes about 20 minutes";
            BtnScan.IsEnabled = hasScan && setupLane;
            // Only where a scan applies: Windows 10 to Windows 11.
            RowScan.Visibility = Show(hasScan);
        }

        private void RefreshReadiness(Command command, int exitCode)
        {
            if (command == Command.Check) _checkPassed = exitCode == Core.ExitCode.Ok;
            // An upgrade ran: the device isn't what was checked any more.
            if (command == Command.Upgrade) _checkPassed = false;
            // A stopped or blocked upgrade changed nothing: its check still describes the device. Checks from an earlier run do not.
            _checksStale = !_checksArrived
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

        private void BtnCheck_Click(object sender, RoutedEventArgs e) => RunDevice(Command.Check, null);

        private void BtnScan_Click(object sender, RoutedEventArgs e) => RunDevice(Command.Scan, null);

        private void BtnUpgrade_Click(object sender, RoutedEventArgs e) => RunDevice(Command.Upgrade, null);

        private void BtnCleanup_Click(object sender, RoutedEventArgs e) => FreeUpSpace();

        /// <summary>Windows' own cleanup and a component store repair: long, and it removes files, so it asks first.</summary>
        private void FreeUpSpace()
        {
            if (SheetWindow.Ask(this, "Free up space on C:?",
                    "Runs Disk Cleanup's safe set (temporary files, update leftovers, error reports), checks and repairs the Windows component store and cleans it up. It can take 30 minutes or more. The previous Windows, when one is kept, isn't touched.",
                    "Free Up Space", glyph: Glyph("GlyphInfo")))
                Start(new Options { Command = Command.Cleanup });
        }

        private void BtnRepair_Click(object sender, RoutedEventArgs e)
        {
            if (SheetWindow.Ask(this, "Repair the device before the upgrade?",
                    "What the upgrade runs before Setup, now, ahead of the upgrade window: it checks and repairs the component store, system files, " +
                    "the file system and WMI, turns disabled services Setup needs back on, removes earlier upgrade attempts' files and cleans caches. " +
                    "It can take an hour, and may ask for a restart.",
                    "Repair", glyph: Glyph("GlyphInfo")))
                Start(new Options { Command = Command.Repair });
        }

        private void BtnIso_Click(object sender, RoutedEventArgs e)
        {
            var iso = PickIso(_media, $"Windows {TargetName} ISO");
            if (iso != null) SetMedia(iso);
        }

        private void BtnReflectDrivers_Click(object sender, RoutedEventArgs e)
        {
            var folder = PickFolder(TxtReflectDrivers.Text, "Folder with the disk encryption driver (.inf) from its vendor");
            if (folder != null) TxtReflectDrivers.Text = folder;
        }

        private void BtnFix_Click(object sender, RoutedEventArgs e)
        {
            switch ((sender as Button)?.Tag as CheckFix? ?? CheckFix.None)
            {
                case CheckFix.FreeUpSpace: FreeUpSpace(); break;
                case CheckFix.Restart: RestartNow(); break;
                case CheckFix.CheckAgain: RunDevice(Command.Check, null); break;
                case CheckFix.ChooseMedia: BtnIso_Click(sender, e); break;
                case CheckFix.EnterKey: TglOptions.IsChecked = true; PwdProKey.Focus(); break;
                case CheckFix.ChooseTempDrive: TglOptions.IsChecked = true; CmbTempDrive.Focus(); CmbTempDrive.IsDropDownOpen = true; break;
                case CheckFix.RemoveLock: RemoveLock(); break;
                case CheckFix.ChooseDrivers:
                    TglOptions.IsChecked = true;
                    RowDrivers.Visibility = Visibility.Visible;
                    BtnReflectDrivers_Click(sender, e);
                    break;
                case CheckFix.EnableTpm: PrepareWin11(PrereqFix.Tpm); break;
                case CheckFix.EnableSecureBoot: PrepareWin11(PrereqFix.SecureBoot); break;
                case CheckFix.ConvertToGpt: PrepareWin11(PrereqFix.Gpt | PrereqFix.SecureBoot); break;
            }
        }

        private void RestartNow()
        {
            if (!SheetWindow.Ask(this, "Restart this device now?", "Pending changes finish during the restart. Save your work first.", "Restart",
                    glyph: Glyph("GlyphWarning")))
                return;
            try
            {
                Tasks.Restart(new Logger(Program.LogFile(new Options { Command = Command.Check })), 15, "finish pending changes before the upgrade");
            }
            catch (Exception ex) when (ex is ToolException || ex is IOException || ex is UnauthorizedAccessException)
            {
                Problem("The restart didn't start", ex.Message);
            }
        }

        /// <param name="launch">The command-line options when the window was started with this command; their /Yes and /NoRestart apply.</param>
        private void RunDevice(Command command, Options launch)
        {
            if (_media == null)
            {
                Problem("Choose the installation media", $"A Windows {TargetName} ISO made with Build ISO, or a stock one.");
                return;
            }
            if (!File.Exists(_media) && !Directory.Exists(_media))
            {
                Problem("The media isn't there", _media);
                return;
            }
            // The flow would prompt for the key; the window has a box for it instead.
            if (command != Command.Check && PwdProKey.IsEnabled && PwdProKey.Password.Trim().Length == 0)
            {
                Problem("Enter the Pro key", "This Home device becomes Pro: a retail or MAK Pro key is needed.");
                TglOptions.IsChecked = true;
                PwdProKey.Focus();
                return;
            }
            Start(new Options
            {
                Command = command,
                Iso = _media,
                ProKey = PwdProKey.IsEnabled ? PwdProKey.Password : null,
                TempDrive = SelectedTempDrive(),
                IgnoreWarnings = ChkIgnoreWarnings.IsChecked == true,
                ReflectDrivers = Optional(TxtReflectDrivers.Text),
                Target = _win11 ? Target.Win11 : Target.Win10,
                Yes = launch?.Yes == true,
                NoRestart = launch?.NoRestart == true,
            });
        }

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
                        "Restart into Settings", glyph: Glyph("GlyphInfo"), cancel: "Later"))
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
                    "Restart Now", glyph: Glyph("GlyphPassed"), cancel: "Restart Later"))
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

        /// <summary>The upgrade sheet: what happens next, from the flow's "Label: value" lines, before anything changes.</summary>
        private bool ConfirmUpgrade(string details)
        {
            var facts = details.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.IndexOf(':') > 0)
                .Select(l => new KeyValuePair<string, string>(l.Substring(0, l.IndexOf(':')), l.Substring(l.IndexOf(':') + 1).Trim()))
                .Where(f => f.Key != "Device").ToList();
            var restart = new CheckBox { Content = "Restart by itself when Setup is ready", IsChecked = _restartWhenReady, Margin = new Thickness(2, 14, 0, 0) };
            bool go = SheetWindow.Ask(this, $"Upgrade {Environment.MachineName} to Windows {TargetName}?",
                "Nothing changes until you choose Upgrade. Setup works in the background, then the device restarts 2–3 times; updates and activation follow by themselves.",
                "Upgrade", body: new StackPanel { Children = { SheetWindow.Facts(facts), restart } });
            if (go) _restartWhenReady = restart.IsChecked == true;
            return go;
        }
    }
}
