using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Flows;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Gui
{
    internal sealed class DeviceRow
    {
        public DeviceStatus Status { get; set; }
        public string Computer => Status.Computer;
        public string Label => Status.Label;
        public ImageSource Glyph { get; set; }
        public string Build => Status.Build;
        public string Method => Status.Method;
        public string Updated { get; set; }
        public string Summary => string.Join(" · ", new[] { Label, Build }.Where(p => !string.IsNullOrEmpty(p)));
        /// <summary>What a screen reader says for a row it hasn't drawn yet, instead of the type's name.</summary>
        public override string ToString() => Computer;
    }

    /// <summary>
    /// All Devices: where every device reports (a share, a USB stick or the folder next to the tool) and what they said.
    /// Everything read from there was written by devices: paths stay under the location, reads are capped.
    /// </summary>
    internal partial class MainWindow
    {
        public const string KindShare = "Share", KindUsb = "Usb", KindTool = "Tool";
        private List<DeviceStatus> _devices = new List<DeviceStatus>();
        private string _detailComputer = "";
        private int _resultsGen, _detailGen, _shareTestGen, _locTestGen;
        /// <summary>Set while the share sheet's command runs: the location to use when it succeeds.</summary>
        private string _pendingShare;

        private bool ResultsConfigured => !string.IsNullOrEmpty(_settings.ResultsFolder) || KitResultShare.Length > 0;

        /// <summary>The location chosen here, else the one the build beside the tool sends its devices' results to.</summary>
        private string ResultsRoot => !string.IsNullOrEmpty(_settings.ResultsFolder) ? _settings.ResultsFolder : KitResultShare;

        /// <summary>Nothing was chosen here: All Devices reads where the build beside the tool sends results, without remembering it.</summary>
        private bool ResultsFromKit => string.IsNullOrEmpty(_settings.ResultsFolder) && KitResultShare.Length > 0;

        private List<MediaManifest> _kitBuilds;

        /// <summary>
        /// The builds beside the tool (ISOs with their manifest), newest first: the kit it was started from. Read once, as
        /// the tool may run from a slow share.
        /// </summary>
        private List<MediaManifest> KitBuilds => _kitBuilds ?? (_kitBuilds = ReadKitBuilds());

        private static List<MediaManifest> ReadKitBuilds()
        {
            try
            {
                return Directory.GetFiles(ExeDir, "*.iso").Where(iso => File.Exists(iso + PackageIndex.ManifestSuffix))
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .Select(iso => ReadShared<MediaManifest>(iso + PackageIndex.ManifestSuffix)).Where(m => m != null).ToList();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return new List<MediaManifest>();
            }
        }

        private string KitResultShare => KitBuilds.Select(m => m.ResultShare).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? "";

        /// <summary>"Win10" or "Win11" when exactly one build sits beside the tool: the device is most likely meant for it.</summary>
        private string KitTarget => KitBuilds.Count == 1 ? Targets.FromStored(KitBuilds[0].Target).ToString() : null;

        private void InitResults()
        {
            TxtToolResults.Text = Path.Combine(ExeDir, "Results");
            TxtSharePath.TextChanged += (s, e) => TxtShareTest.Text = "Not tested yet.";
            UpdateAttentionBadge();
        }

        private void PrepareResultsSetup()
        {
            TxtSetupTitle.Text = ResultsConfigured ? "Change where results are kept" : "No results location yet";
            BtnResultsSetupCancel.Visibility = Show(ResultsConfigured);
            CmbResultsUsb.ItemsSource = DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Removable && d.IsReady)
                .Select(d => new ComboBoxItem { Content = $"{d.Name.TrimEnd('\\')} {d.VolumeLabel} · {Text.Gb(d.AvailableFreeSpace)} free", Tag = d.Name }).ToList();
            CmbResultsUsb.SelectedIndex = CmbResultsUsb.Items.Count > 0 ? 0 : -1;
            switch (ResultsFromKit ? KindShare : _settings.ResultsKind)
            {
                case KindShare: RbResultsShare.IsChecked = true; TxtSharePath.Text = ResultsRoot ?? ""; break;
                case KindUsb: RbResultsUsb.IsChecked = true; break;
                default: RbResultsTool.IsChecked = true; break;
            }
            ResultsKind_Checked(null, null);
        }

        private void ResultsKind_Checked(object sender, RoutedEventArgs e)
        {
            if (RowSharePath == null) return;
            RowSharePath.IsEnabled = RbResultsShare.IsChecked == true;
            RowUsb.IsEnabled = RbResultsUsb.IsChecked == true;
            RowToolResults.IsEnabled = RbResultsTool.IsChecked == true;
        }

        private void BtnSharePath_Click(object sender, RoutedEventArgs e)
        {
            var folder = PickFolder(TxtSharePath.Text, "Results folder on a share every device can write to");
            if (folder != null) TxtSharePath.Text = folder;
        }

        private async void BtnTestShare_Click(object sender, RoutedEventArgs e)
        {
            var path = TxtSharePath.Text.Trim();
            if (path.Length == 0) return;
            int gen = ++_shareTestGen;
            TxtShareTest.Text = "Testing…";
            var access = await Task.Run(() => ResultsAccess.Test(path));
            if (gen != _shareTestGen) return;
            TxtShareTest.Text = access.Summary + " · tested just now";
        }

        private void BtnResultsSetupCancel_Click(object sender, RoutedEventArgs e) => ShowPage(Page.Results);

        private void BtnUseLocation_Click(object sender, RoutedEventArgs e)
        {
            string kind, folder;
            if (RbResultsShare.IsChecked == true)
            {
                folder = TxtSharePath.Text.Trim();
                kind = KindShare;
                if (!folder.StartsWith(@"\\", StringComparison.Ordinal))
                {
                    Problem("Enter a share path", @"Devices reach it by its network path, for example \\server\share\Results.");
                    return;
                }
            }
            else if (RbResultsUsb.IsChecked == true)
            {
                if (!(CmbResultsUsb.SelectedItem is ComboBoxItem usb))
                {
                    Problem("Plug in the USB stick", "No USB stick is ready. Plug it in, then choose it here.");
                    return;
                }
                folder = Path.Combine((string)usb.Tag, "Results");
                kind = KindUsb;
            }
            else
            {
                folder = Path.Combine(ExeDir, "Results");
                kind = KindTool;
            }
            UseLocation(kind, folder);
        }

        private void UseLocation(string kind, string folder)
        {
            _settings.ResultsKind = kind;
            _settings.ResultsFolder = folder;
            _settings.Save();
            if (_page == Page.ResultsSetup) ShowPage(Page.Results);
            RefreshBuildSetup();
        }

        private void BtnChangeLocation_Click(object sender, RoutedEventArgs e) => ShowPage(Page.ResultsSetup);

        private async void BtnTestLocation_Click(object sender, RoutedEventArgs e)
        {
            int gen = ++_locTestGen;
            TxtLocAccess.Text = "Testing…";
            var root = ResultsRoot;
            var access = await Task.Run(() => ResultsAccess.Test(root));
            if (gen != _locTestGen) return;
            TxtLocAccess.Text = access.Summary + " · tested just now";
        }

        /// <summary>A share on this computer for results only, or the whole deployment folder when a build is ready.</summary>
        private void BtnCreateShare_Click(object sender, RoutedEventArgs e)
        {
            var folder = new TextBox { Style = (Style)FindResource("Field"), Width = 300, Text = DeployFlow.DefaultShareFolder };
            var name = new TextBox { Style = (Style)FindResource("Field"), Width = 300, Text = DeployFlow.DefaultShareName };
            var unc = new TextBlock { FontFamily = new FontFamily("Consolas") };
            void Preview() => unc.Text = $@"\\{Environment.MachineName}\{name.Text.Trim()}";
            name.TextChanged += (s, a) => Preview();
            Preview();
            var iso = _page == Page.BuildReady ? _readyIso : null;
            var body = new StackPanel();
            body.Children.Add(SheetWindow.Group(new StackPanel
            {
                Children =
                {
                    SheetWindow.Field("Folder", folder, true),
                    SheetWindow.Field("Share name", name, false),
                    SheetWindow.Field("Path for devices", unc, false),
                },
            }));
            body.Children.Add(new Border { Height = 12 });
            body.Children.Add(SheetWindow.Facts(new[]
            {
                new KeyValuePair<string, string>("Devices and users", iso != null ? "Read the tool, the ISO and the keys" : "Read the folder"),
                new KeyValuePair<string, string>("Devices and users", @"Write results in Results\"),
                new KeyValuePair<string, string>("Administrators", "Full control"),
            }));
            body.Children.Add(SheetWindow.Note(iso != null
                ? "Copies the deployment folder. Anyone who can read the share can recover the ESU keys with this tool. All Devices reads results from the new share."
                : "All Devices reads results from the new share; builds made afterwards point devices at it."));
            if (!SheetWindow.Ask(this, $"Share {(iso != null ? "the deployment folder" : "a results folder")} from {Environment.MachineName}?",
                    "Devices reach it by its network path and write their results back to it.", "Create Share", body: body,
                    validate: () =>
                    {
                        var folderPath = folder.Text.Trim();
                        bool emptyOrOurs = folderPath.IndexOfAny(Path.GetInvalidPathChars()) < 0
                                           && Path.IsPathRooted(folderPath)
                                           && DeployFlow.EmptyOrOurs(folderPath);
                        return DeploymentRules.ShareNameProblem(name.Text.Trim())
                               ?? DeploymentRules.ShareFolderProblem(folderPath, emptyOrOurs);
                    }))
                return;
            _pendingShare = $@"\\{Environment.MachineName}\{name.Text.Trim()}\Results";
            if (iso != null) _pendingDeployShare = new KeyValuePair<string, string>(folder.Text.Trim(), name.Text.Trim());
            Start(new Options { Command = Command.Share, Iso = iso, Out = folder.Text.Trim(), ShareName = name.Text.Trim() });
        }

        private void AfterShareCreated()
        {
            if (_pendingDeployShare is KeyValuePair<string, string> deploy)
            {
                _settings.DeployShareFolder = deploy.Key;
                _settings.DeployShareName = deploy.Value;
                _pendingDeployShare = null;
            }
            if (_pendingShare == null) return;
            UseLocation(KindShare, _pendingShare);
            _pendingShare = null;
        }

        /// <summary>A deployment share created with Create Share…, waiting for the run to succeed before it's remembered.</summary>
        private KeyValuePair<string, string>? _pendingDeployShare;

        private async void LoadResults()
        {
            if (!ResultsConfigured) return;
            int gen = ++_resultsGen;
            var root = ResultsRoot;
            TxtLocKind.Text = "Results location · " + (ResultsFromKit ? "named by the build beside the tool"
                : _settings.ResultsKind == KindShare ? "network share" : _settings.ResultsKind == KindUsb ? "USB stick" : "next to the tool");
            TxtLocPath.Text = root;
            TxtLocAccess.Text = "Reading…";
            try
            {
                bool exists = await Task.Run(() => Directory.Exists(root));
                if (gen != _resultsGen) return;
                // A missing Results folder is normal before the first report; a share that can't be reached isn't.
                var parent = Path.GetDirectoryName(root.TrimEnd('\\'));
                bool reachable = exists || string.IsNullOrEmpty(parent) || await Task.Run(() => Directory.Exists(parent));
                if (gen != _resultsGen) return;
                var devices = exists ? await Task.Run(() => Results.Read(root)) : new List<DeviceStatus>();
                if (gen != _resultsGen) return;
                _devices = devices;
                TxtLocAccess.Text = exists ? $"{_devices.Count} result(s) · read just now"
                    : reachable ? "No results yet: devices create the folder when they first report."
                    : $"Can't reach {parent}: check the network, the share's name and its permissions, then Refresh.";
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException
                                       || ex is NotSupportedException || ex is System.Security.SecurityException)
            {
                if (gen != _resultsGen) return;
                _devices = new List<DeviceStatus>();
                TxtLocAccess.Text = "Can't read it: " + ex.Message;
            }
            UpdateAttentionBadge();
            ShowDevices();
        }

        private void UpdateAttentionBadge()
        {
            int attention = _devices.Count(d => d.Group == StatusGroup.Attention);
            TxtAttention.Text = attention > 0 ? attention.ToString() : "";
        }

        private void ShowDevices()
        {
            SegAll.Content = $"All {_devices.Count}";
            SegAttention.Content = $"Needs Attention {_devices.Count(d => d.Group == StatusGroup.Attention)}";
            SegReady.Content = $"Ready {_devices.Count(d => d.Group == StatusGroup.Ready)}";
            SegUpgrading.Content = $"Upgrading {_devices.Count(d => d.Status == "InProgress")}";
            SegUpgraded.Content = $"Upgraded {_devices.Count(d => d.Group == StatusGroup.Upgraded)}";
            var search = TxtSearch.Text.Trim();
            var shown = _devices
                .Where(d => SegAll.IsChecked == true || (SegAttention.IsChecked == true && d.Group == StatusGroup.Attention)
                            || (SegReady.IsChecked == true && d.Group == StatusGroup.Ready) || (SegUpgrading.IsChecked == true && d.Status == "InProgress")
                            || (SegUpgraded.IsChecked == true && d.Group == StatusGroup.Upgraded))
                .Where(d => search.Length == 0 || d.Computer.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(d => d.Group).ThenBy(d => d.Computer, StringComparer.OrdinalIgnoreCase)
                .Select(d => new DeviceRow { Status = d, Glyph = Glyph(StatusGlyph(d.Status)), Updated = Ago(d.UpdatedUtc) })
                .ToList();
            LstDevices.ItemsSource = shown;
            TxtNoDevices.Text = _devices.Count == 0
                ? "No device has reported yet. Devices report here when the tool runs from a build that names this location (Build ISO › On Each Device)."
                : shown.Count == 0 ? "No device matches." : "";
            TxtNoDevices.Visibility = Show(shown.Count == 0);
            TxtResultsHint.Text = shown.Count > 0 ? "Select a device to see what happened" : "";
            // Selecting opens the device; nothing selected clears the pane.
            if (shown.Count > 0) LstDevices.SelectedIndex = 0;
            else ShowSelected();
        }

        private static string StatusGlyph(string status)
        {
            switch (status)
            {
                case "Success": return "GlyphPassed";
                case "Ready": return "GlyphReady";
                case "Blocked": case "Partial": return "GlyphWarning";
                case "InProgress": return "GlyphRunning";
                case "WentBack": return "GlyphRolledBack";
                default: return "GlyphProblem";
            }
        }

        private void Filter_Checked(object sender, RoutedEventArgs e)
        {
            if (IsLoaded) ShowDevices();
        }

        private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (IsLoaded) ShowDevices();
        }

        private void BtnResultsRefresh_Click(object sender, RoutedEventArgs e) => LoadResults();

        private void LstDevices_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowSelected();

        /// <summary>The selected device's timeline, facts and logs show beside the list: one click, no page to go back from.</summary>
        private void ShowSelected()
        {
            if (LstDevices.SelectedItem is DeviceRow row) OpenDevice(row.Computer);
            else
            {
                _detailComputer = null;
                PnlDeviceDetail.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>Only a folder directly under the results location, whatever the files say.</summary>
        private string DeviceFolder(string computer)
        {
            if (string.IsNullOrEmpty(computer) || computer.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || computer.Contains("..")) return null;
            var folder = Path.Combine(ResultsRoot, computer);
            return Directory.Exists(folder) ? folder : null;
        }

        private async void ExportDevice(string computer)
        {
            var folder = DeviceFolder(computer);
            if (folder == null) return;
            var zip = PickZip($"{computer}-logs-{DateTime.Now:yyyyMMdd-HHmm}.zip");
            if (zip == null) return;
            try
            {
                // Off the window's thread: the share can be slow.
                await Task.Run(() => LogBundle.ExportFolder(folder, zip, new Logger(Path.Combine(Path.GetTempPath(), "WindowsUpgradeTool-window.log"))));
                ShowInExplorer(zip);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Problem("The logs weren't exported", ex.Message);
            }
        }

        private async void OpenDevice(string computer)
        {
            _detailComputer = computer;
            int gen = ++_detailGen;
            // Off the window's thread: selection follows the arrow keys, and the share can be slow.
            var folder = await Task.Run(() => DeviceFolder(computer));
            if (gen != _detailGen || _detailComputer != computer) return;
            if (folder == null)
            {
                PnlDeviceDetail.Visibility = Visibility.Collapsed;
                return;
            }
            var result = await Task.Run(() => ReadShared<UpgradeResult>(Path.Combine(folder, "result.json")));
            var readiness = await Task.Run(() => ReadShared<ReadinessResult>(Path.Combine(folder, "readiness.json")));
            var progress = await Task.Run(() => ReadShared<UpgradeResult>(Path.Combine(folder, Results.ProgressFile)));
            // Another device was opened meanwhile.
            if (gen != _detailGen || _detailComputer != computer) return;
            var status = FleetResults.Of(computer, result, readiness, progress);
            // While it upgrades, its story is the one it writes as it goes.
            if (status.Status == "InProgress" && progress != null) result = progress;

            ImgDetail.Source = Glyph(StatusGlyph(status.Status));
            TxtDetailComputer.Text = computer;
            TxtDetailTitle.Text = DetailTitle(status.Status);
            TxtDetailSub.Text = string.Join(" · ", new[]
            {
                result?.FinalBuild != null ? $"{computer} is on {result.FinalBuild}" : readiness?.SourceBuild != null ? $"{computer} is on {readiness.SourceBuild}" : null,
                Code(result?.SetupExitCode),
                At(status.UpdatedUtc),
            }.Where(p => !string.IsNullOrEmpty(p)));

            bool failed = status.Status == "Failed" || status.Status == "RolledBack";
            TxtDetailFactsHeader.Text = failed ? "Failure" : "Details";
            var facts = new List<KeyValuePair<string, string>>();
            void Add(string key, string value)
            {
                if (!string.IsNullOrWhiteSpace(value)) facts.Add(new KeyValuePair<string, string>(key, value));
            }
            Add("Status", status.Label);
            Add(failed ? "Error" : "Setup result", result?.SetupExitCode);
            // A blocked device's detail is its stops' titles, written for the command line; the window says them in its own words.
            var stops = readiness != null && status.Status == "Blocked"
                ? (readiness.Checks ?? new List<ReadinessCheck>()).Where(c => c?.Severity == nameof(Severity.Stop)).Select(c => CheckWords.For(c)).ToList()
                : new List<CheckResult>();
            Add(failed ? "What happened" : "Detail", stops.Count > 0 ? string.Join("; ", stops.Select(c => c.Title)) : status.Detail);
            Add("Method", status.Method);
            if (failed) Add("Next step", $"Fix the cause on {computer} (the SetupDiag summary in the logs names it), then remove the lock there and try again.");
            foreach (var stop in stops)
                Add("Problem", stop.Detail.Length > 0 ? $"{stop.Title}. {stop.Detail}" : stop.Title);
            // The fixes the problems name are buttons in the tool on that device, not here.
            if (stops.Count > 0) Add("Next step", $"Open Windows Upgrade Tool on {computer}: its This Device page offers each fix.");
            LstDetailFacts.ItemsSource = facts;

            SecDetailLock.Visibility = Show(UpgradeLock.Locks(result?.Outcome) && status.Status != "Ready" && status.Status != "Blocked");
            TxtDetailLock.Text = $"Locked since {At(Utc(result?.FinishedUtc))}.";
            TxtDetailLockSub.Text = $"To try again, open Windows Upgrade Tool on {computer} and remove the lock there.";

            LstDetailTimeline.ItemsSource = Timeline(result?.Timeline);
            TxtDetailFrom.Text = "From " + folder;
            var logs = await Task.Run(() => LogBundle.Viewable(new[] { folder }));
            if (gen != _detailGen || _detailComputer != computer) return;
            CmbDetailLogs.ItemsSource = logs;
            // SetupDiag's summary names why an upgrade failed: it's the log to read first.
            int summary = logs.FindIndex(l => string.Equals(Path.GetFileName(l.Value), "SetupDiagResults.xml", StringComparison.OrdinalIgnoreCase));
            CmbDetailLogs.SelectedIndex = summary >= 0 ? summary : CmbDetailLogs.Items.Count > 0 ? 0 : -1;
            if (CmbDetailLogs.Items.Count == 0) TxtDetailLog.Text = "This device hasn't copied any logs here.";
            PnlDeviceDetail.Visibility = Visibility.Visible;
            PnlDeviceDetail.ScrollToTop();
        }

        private static string DetailTitle(string status)
        {
            switch (status)
            {
                case "RolledBack": return "The upgrade failed and Windows rolled back";
                case "Failed": return "The upgrade failed";
                case "Success": return "Upgraded";
                case "Partial": return "Upgraded, not finished";
                case "InProgress": return "Upgrading";
                case "WentBack": return "Went back to the previous Windows";
                case "Ready": return "Ready to upgrade";
                case "Blocked": return "Can't upgrade yet";
                default: return "No readable result";
            }
        }

        /// <summary>Files from the share are other devices' output: a bad one is skipped, not trusted.</summary>
        private static T ReadShared<T>(string path) where T : class
        {
            try
            {
                return File.Exists(path) && new FileInfo(path).Length < 1024 * 1024 ? Json.ReadFile<T>(path) : null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException || ex is InvalidCastException)
            {
                return null;
            }
        }

        private async void CmbDetailLogs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!(CmbDetailLogs.SelectedItem is KeyValuePair<string, string> log)) return;
            var text = await Task.Run(() => ReadLog(log.Value));
            if (CmbDetailLogs.SelectedItem is KeyValuePair<string, string> still && still.Value == log.Value) TxtDetailLog.Text = text;
        }

        private void BtnOpenDetailLog_Click(object sender, RoutedEventArgs e)
        {
            if (CmbDetailLogs.SelectedItem is KeyValuePair<string, string> log)
                LogWindow.Open(this, "Logs · " + _detailComputer, (List<KeyValuePair<string, string>>)CmbDetailLogs.ItemsSource, log.Value);
        }

        private void BtnDeviceExport_Click(object sender, RoutedEventArgs e) => ExportDevice(_detailComputer);

    }
}
