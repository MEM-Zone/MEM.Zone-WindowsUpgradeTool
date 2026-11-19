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
        /// <summary>Set while the share sheet's command runs: the location to use when it succeeds.</summary>
        private string _pendingShare;

        private bool ResultsConfigured => !string.IsNullOrEmpty(_settings.ResultsFolder);

        private string ResultsRoot => _settings.ResultsFolder;

        private void InitResults()
        {
            TxtResultsToolLabel.Text = $"Results folder next to the tool ({Path.Combine(ExeDir, "Results")})";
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
            switch (_settings.ResultsKind)
            {
                case KindShare: RbResultsShare.IsChecked = true; TxtSharePath.Text = _settings.ResultsFolder ?? ""; break;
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
            TxtShareTest.Text = "Testing…";
            var access = await Task.Run(() => ResultsAccess.Test(path));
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
                    Problem("Plug in the USB drive", "No USB drive is ready. Plug it in, then choose it here.");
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
            TxtLocAccess.Text = "Testing…";
            var root = ResultsRoot;
            var access = await Task.Run(() => ResultsAccess.Test(root));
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
                    validate: () => DeploymentRules.ShareNameProblem(name.Text.Trim())
                                    ?? DeploymentRules.ShareFolderProblem(folder.Text.Trim(), Path.IsPathRooted(folder.Text.Trim()) && DeployFlow.EmptyOrOurs(folder.Text.Trim()))))
                return;
            _pendingShare = $@"\\{Environment.MachineName}\{name.Text.Trim()}\Results";
            Start(new Options { Command = Command.Share, Iso = iso, Out = folder.Text.Trim(), ShareName = name.Text.Trim() });
        }

        private void AfterShareCreated()
        {
            if (_pendingShare == null) return;
            UseLocation(KindShare, _pendingShare);
            _pendingShare = null;
        }

        private async void LoadResults()
        {
            if (!ResultsConfigured) return;
            var root = ResultsRoot;
            TxtLocKind.Text = "Results location · " + (_settings.ResultsKind == KindShare ? "network share" : _settings.ResultsKind == KindUsb ? "USB drive" : "next to the tool");
            TxtLocPath.Text = root;
            TxtLocAccess.Text = "Reading…";
            try
            {
                bool exists = await Task.Run(() => Directory.Exists(root));
                _devices = exists ? await Task.Run(() => Results.Read(root)) : new List<DeviceStatus>();
                TxtLocAccess.Text = exists ? $"{_devices.Count} result(s) · read just now" : "No results yet: devices create the folder when they first report.";
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException
                                       || ex is NotSupportedException || ex is System.Security.SecurityException)
            {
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
            SegUpgraded.Content = $"Upgraded {_devices.Count(d => d.Group == StatusGroup.Upgraded)}";
            var search = TxtSearch.Text.Trim();
            var shown = _devices
                .Where(d => SegAll.IsChecked == true || (SegAttention.IsChecked == true && d.Group == StatusGroup.Attention)
                            || (SegReady.IsChecked == true && d.Group == StatusGroup.Ready) || (SegUpgraded.IsChecked == true && d.Group == StatusGroup.Upgraded))
                .Where(d => search.Length == 0 || d.Computer.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(d => d.Group).ThenBy(d => d.Computer, StringComparer.OrdinalIgnoreCase)
                .Select(d => new DeviceRow { Status = d, Glyph = Glyph(StatusGlyph(d.Status)), Updated = Ago(d.UpdatedUtc) })
                .ToList();
            LstDevices.ItemsSource = shown;
            TxtNoDevices.Text = _devices.Count == 0 ? "No device has reported yet." : shown.Count == 0 ? "No device matches." : "";
            TxtNoDevices.Visibility = Show(shown.Count == 0);
            TxtResultsHint.Text = "Double-click a device for its timeline and logs";
            if (shown.Count > 0) LstDevices.SelectedIndex = 0;
            ShowSelected();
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

        private void ShowSelected()
        {
            var row = LstDevices.SelectedItem as DeviceRow;
            PnlSelected.Visibility = Show(row != null);
            if (row == null) return;
            var d = row.Status;
            ImgSelected.Source = row.Glyph;
            TxtSelTitle.Text = $"{d.Computer}: {d.Label.ToLowerInvariant()}";
            TxtSelDetail.Text = d.Detail;
            TxtSelSub.Text = string.Join(" · ", new[] { d.Build, d.Method, Ago(d.UpdatedUtc) }.Where(p => !string.IsNullOrEmpty(p)));
        }

        private void LstDevices_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (LstDevices.SelectedItem is DeviceRow row) OpenDevice(row.Computer);
        }

        private void LstDevices_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && LstDevices.SelectedItem is DeviceRow row) OpenDevice(row.Computer);
        }

        private void BtnOpenDevice_Click(object sender, RoutedEventArgs e)
        {
            if (LstDevices.SelectedItem is DeviceRow row) OpenDevice(row.Computer);
        }

        private void BtnSelectedExport_Click(object sender, RoutedEventArgs e)
        {
            if (LstDevices.SelectedItem is DeviceRow row) ExportDevice(row.Computer);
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
            var folder = DeviceFolder(computer);
            if (folder == null) return;
            _detailComputer = computer;
            var result = await Task.Run(() => ReadShared<UpgradeResult>(Path.Combine(folder, "result.json")));
            var readiness = await Task.Run(() => ReadShared<ReadinessResult>(Path.Combine(folder, "readiness.json")));
            // Another device was opened meanwhile.
            if (_detailComputer != computer) return;
            var status = FleetResults.Of(computer, result, readiness);

            ImgDetail.Source = Glyph(StatusGlyph(status.Status));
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
            Add(failed ? "What happened" : "Detail", status.Detail);
            Add("Method", status.Method);
            if (failed) Add("Next step", $"Fix the cause on {computer} (the SetupDiag summary in the logs names it), then remove the lock there and try again.");
            if (readiness != null && status.Status == "Blocked")
                foreach (var stop in (readiness.Checks ?? new List<ReadinessCheck>()).Where(c => c?.Severity == nameof(Severity.Stop)))
                    Add("Problem", $"{stop.Title}. {stop.Detail}");
            LstDetailFacts.ItemsSource = facts;

            SecDetailLock.Visibility = Show(UpgradeLock.Locks(result?.Outcome) && status.Status != "Ready" && status.Status != "Blocked");
            TxtDetailLock.Text = $"Locked since {At(Utc(result?.FinishedUtc))}.";
            TxtDetailLockSub.Text = $"To try again, open Windows Upgrade Tool on {computer} and remove the lock there.";

            LstDetailTimeline.ItemsSource = Timeline(result?.Timeline);
            TxtDetailFrom.Text = "From " + folder;
            FillLogs(CmbDetailLogs, new[] { folder });
            if (CmbDetailLogs.Items.Count == 0) TxtDetailLog.Text = "This device hasn't copied any logs here.";
            ShowPage(Page.DeviceDetail);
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

        private void CmbDetailLogs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CmbDetailLogs.SelectedItem is KeyValuePair<string, string> log) TxtDetailLog.Text = ReadLog(log.Value);
        }

        private void BtnOpenDetailLog_Click(object sender, RoutedEventArgs e)
        {
            if (CmbDetailLogs.SelectedItem is KeyValuePair<string, string> log) Open(log.Value);
        }

        private void BtnDeviceExport_Click(object sender, RoutedEventArgs e) => ExportDevice(_detailComputer);

        private void BtnBack_Click(object sender, RoutedEventArgs e) => ShowPage(Page.Results);
    }
}
