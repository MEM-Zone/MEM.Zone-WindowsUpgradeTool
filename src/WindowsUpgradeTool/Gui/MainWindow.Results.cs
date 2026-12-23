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
        public string Label => StatusText.Label(Status.Status, Status.Lane);
        public ImageSource Glyph { get; set; }
        public string Build => Status.Build;
        public string Method => Status.Method;
        public string Updated { get; set; }
        public string Summary => string.Join(" · ", new[] { Label, Build }.Where(p => !string.IsNullOrEmpty(p)));
        /// <summary>What a screen reader says for a row it hasn't drawn yet, instead of the type's name.</summary>
        public override string ToString() => Computer;
    }

    /// <summary>
    /// Results: every computer's result and logs, however it was upgraded, in one place (this computer, a share or a folder
    /// such as a stick's). Sticks' results and those of devices upgraded from here are brought together there by themselves.
    /// Everything read from there was written by devices: paths stay under the location, reads are capped.
    /// </summary>
    internal partial class MainWindow
    {
        /// <summary>"Usb" and "Tool" in settings from before 3.40.0 are folders too.</summary>
        public const string KindHere = "Here", KindShare = "Share", KindFolder = "Folder";
        private List<DeviceStatus> _devices = new List<DeviceStatus>();
        private string _detailComputer = "";
        private string _detailLane;
        private int _resultsGen, _detailGen, _shareTestGen;
        /// <summary>True when the configured share is unreachable and Results is showing the local copy instead.</summary>
        private bool _resultsFallback;
        /// <summary>Set while the share sheet's command runs: the location to use when it succeeds.</summary>
        private string _pendingShare;

        /// <summary>The location chosen here, else the one the build beside the tool sends its devices' results to, else this computer.</summary>
        private string ResultsRoot => !string.IsNullOrEmpty(_settings.ResultsFolder) ? _settings.ResultsFolder
            : KitResultShare.Length > 0 ? KitResultShare : Results.DefaultFolder;

        private string ResultsKind => ResultsFromKit ? KindShare : string.IsNullOrEmpty(_settings.ResultsFolder) || _settings.ResultsKind == KindHere ? KindHere
            : _settings.ResultsKind == KindShare ? KindShare : KindFolder;

        /// <summary>Nothing was chosen here: Results reads where the build beside the tool sends results, without remembering it.</summary>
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
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ToolException)
            {
                return new List<MediaManifest>();
            }
        }

        private string KitResultShare => KitBuilds.Select(m => m.ResultShare)
            .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)
                                 && !RemoteRun.IsOtherOperatorShare(s, Environment.MachineName, Paths.RunningExe)
                                 && !RemoteFlow.IsDeadLocalShare(s)) ?? "";

        /// <summary>"Win10" or "Win11" when exactly one build sits beside the tool: the device is most likely meant for it.</summary>
        private string KitTarget => KitBuilds.Count == 1 ? Targets.FromStored(KitBuilds[0].Target).ToString() : null;

        private void InitResults()
        {
            PreviewKeyDown += (s, e) =>
            {
                if (e.Key != Key.F5 || _page != Page.Results && _page != Page.Remote || !BtnResultsRefresh.IsEnabled) return;
                LoadResults();
                e.Handled = true;
            };
            TxtSharePath.TextChanged += (s, e) => TxtShareTest.Text = "Not tested yet.";
            SyncResultsPathDisplays();
            UpdateAttentionBadge();
        }

        private string ResultsDisplayPath() => ResultsRoot;

        private IReadOnlyList<DeviceStatus> LatestResultsSnapshot() => (_devices ?? new List<DeviceStatus>()).ToList();

        private void SyncResultsPathDisplays()
        {
            var kind = ResultsKind;
            var path = ResultsDisplayPath();
            var modText = kind == KindShare ? "Remote" : kind == KindFolder ? "Folder" : "Local";
            var pillStyle = kind == KindShare ? "PillOnline" : kind == KindFolder ? "PillPilot" : "PillLocal";
            var fgKey = kind == KindShare ? "PassedText" : kind == KindFolder ? "Label" : "Secondary";

            void Apply(Border pill, TextBlock mod, TextBox box)
            {
                if (box != null) box.Text = path;
                if (pill != null) pill.Style = StyleOf(pillStyle);
                if (mod != null)
                {
                    mod.Text = modText;
                    mod.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
                }
            }

            Apply(PillLocMod, TxtLocMod, TxtLocPath);
            Apply(PillDeviceResultsMod, TxtDeviceResultsMod, TxtDeviceResultsPath);
            Apply(PillEsuResultsMod, TxtEsuResultsMod, TxtEsuResultsPath);
            Apply(PillRemoteLogsMod, TxtRemoteLogsMod, TxtRemoteLogs);
            Apply(PillBuildResultsMod, TxtBuildResultsMod, TxtBuildResults);
            Apply(PillMaintResultsMod, TxtMaintResultsMod, TxtMaintResultsPath);
            Apply(PillSetResultsMod, TxtSetResultsMod, TxtSetResultsPath);
        }

        private void PrepareResultsSetup()
        {
            var kind = ResultsKind;
            TxtSharePath.Text = kind == KindShare ? ResultsRoot : "";
            TxtFolderPath.Text = kind == KindFolder ? ResultsRoot : StickFolders().FirstOrDefault() ?? "";
            (kind == KindShare ? RbResultsShare : kind == KindFolder ? RbResultsFolder : RbResultsHere).IsChecked = true;
            ResultsKind_Checked(null, null);
        }

        private void ResultsKind_Checked(object sender, RoutedEventArgs e)
        {
            if (RowFolderPath == null) return;
            RowSharePath.Visibility = Show(RbResultsShare.IsChecked == true);
            RowFolderPath.Visibility = Show(RbResultsFolder.IsChecked == true);
        }

        private void BtnFolderPath_Click(object sender, RoutedEventArgs e)
        {
            var folder = PickFolder(TxtFolderPath.Text, "Folder for every computer's results and logs");
            if (folder != null) TxtFolderPath.Text = folder;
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
            if (RbResultsHere.IsChecked == true)
            {
                UseLocation(KindHere, Results.DefaultFolder);
                return;
            }
            bool share = RbResultsShare.IsChecked == true;
            var folder = (share ? TxtSharePath : TxtFolderPath).Text.Trim();
            if (share && !RemoteRun.IsShare(folder))
            {
                Problem("Enter a share path", @"Devices reach it by its network path, for example \\server\share\Results.");
                return;
            }
            if (!share && (folder.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || !Path.IsPathRooted(folder)))
            {
                Problem("Choose a folder", @"Enter its full path, for example E:\Results.");
                return;
            }
            UseLocation(share ? KindShare : KindFolder, folder);
        }

        /// <summary>The computers listed so far come along: changing the place mustn't lose what's known about them.</summary>
        private async void UseLocation(string kind, string folder)
        {
            var from = ResultsRoot;
            BtnUseLocation.IsEnabled = false;
            string note = null;
            try
            {
                if (!string.Equals(from.TrimEnd('\\'), folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    int moved = await Task.Run(() => Directory.Exists(from) ? Results.Move(from, folder, QuietLog()) : 0);
                    if (moved > 0) note = $"{Computers(moved)} copied from {from}. The originals were kept.";
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ToolException)
            {
                // The old location stays in use: a new one that can't be written would show an empty list.
                Problem("This location can't be used", ex.Message);
                return;
            }
            finally
            {
                BtnUseLocation.IsEnabled = true;
            }
            _settings.ResultsKind = kind;
            _settings.ResultsFolder = folder;
            _settings.Save();
            SyncResultsPathDisplays();
            if (note != null) Note(note);
            if (_page == Page.ResultsSetup) ShowPage(Page.Results);
            else if (_page == Page.Results) LoadResults();
            RefreshBuildSetup();
        }

        private static string Computers(int count) => count == 1 ? "1 computer" : count + " computers";

        private void Note(string text)
        {
            TxtResultsNote.Text = BoxResultsNote.Visibility == Visibility.Visible && !TxtResultsNote.Text.Contains(text) ? TxtResultsNote.Text + Environment.NewLine + text : text;
            BoxResultsNote.Visibility = Visibility.Visible;
        }

        private void BtnResultsNote_Click(object sender, RoutedEventArgs e) => BoxResultsNote.Visibility = Visibility.Collapsed;

        /// <summary>Upgrade sticks plugged in: the tool in their root, and a Results folder beside it.</summary>
        private static List<string> StickFolders() =>
            DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Removable && d.IsReady && File.Exists(Path.Combine(d.Name, "WindowsUpgradeTool.exe")))
                .Select(d => Path.Combine(d.Name, "Results")).Where(Directory.Exists).ToList();

        /// <summary>
        /// Into the one list: sticks' results, those kept beside the tool or on this computer before another place was chosen,
        /// and devices upgraded from here that have finished since. Nothing is moved or deleted; the newer report wins.
        /// Returns what to tell the operator.
        /// </summary>
        private static List<string> BringTogether(string root, ICollection<string> busy, System.Collections.Concurrent.ConcurrentDictionary<string, string> passwords, Logger log)
        {
            var notes = new List<string>();
            var sticks = StickFolders();
            foreach (var source in sticks.Concat(new[] { Path.Combine(ExeDir, "Results"), Results.DefaultFolder }).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (string.Equals(source, root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) || !Directory.Exists(source)) continue;
                bool stick = sticks.Contains(source);
                try
                {
                    int added = Results.Merge(source, root, log);
                    if (added > 0 && stick) notes.Add($"Imported {Computers(added)} from the USB stick {Path.GetPathRoot(source).TrimEnd('\\')}");
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ToolException)
                {
                    log.Warn($"{source} wasn't added to {root}: {ex.Message}");
                    if (stick) notes.Add($"Results on the USB stick {Path.GetPathRoot(source).TrimEnd('\\')} couldn't be imported: {ex.Message}");
                }
            }
            var fetched = RemoteFlow.FetchPending(root, busy, passwords, log);
            if (fetched.Count > 0) notes.Add($"Collected results and logs from {string.Join(", ", fetched)}.");
            return notes;
        }

        private async void BtnAddResults_Click(object sender, RoutedEventArgs e)
        {
            var picked = PickFolder(StickFolders().FirstOrDefault(), "Another computer's or a stick's Results folder");
            if (picked == null) return;
            var root = ResultsRoot;
            try
            {
                var inside = Path.Combine(picked, "Results");
                int added = await Task.Run(() => Results.Merge(Directory.Exists(inside) ? inside : picked, root, QuietLog()));
                Note(added > 0 ? $"Imported {Computers(added)} from {picked}." : $"No new results in {picked}.");
                LoadResults();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ToolException)
            {
                Problem("The results weren't imported", ex.Message);
            }
        }

        private void BtnDeleteDevice_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is string computer) DeleteDevice(computer);
        }

        /// <summary>The row's Delete… can't be reached with Tab inside the list.</summary>
        private void LstDevices_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Delete || !(LstDevices.SelectedItem is DeviceRow row)) return;
            DeleteDevice(row.Computer);
            e.Handled = true;
        }

        private async void DeleteDevice(string computer)
        {
            if (DeviceFolder(computer) == null) return;
            bool fallback = _resultsFallback;
            var root = fallback ? Results.DefaultFolder : ResultsRoot;
            if (!SheetWindow.Ask(this, $"Delete {computer}'s results and logs?",
                    $"They're deleted from {root}{(fallback ? " (the local copy on this computer)" : ResultsKind == KindShare ? ", for everyone who uses it" : "")}. This can't be undone. " +
                    $"{computer} keeps its own logs, and appears again if it reports a new result.",
                    "Delete", SheetRole.Destructive, Glyph("GlyphWarning")))
                return;
            try
            {
                await Task.Run(() => Results.Delete(root, computer));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ToolException)
            {
                Problem("Not everything was deleted", ex.Message);
            }
            LoadResults();
        }

        /// <summary>"WindowsUpgradeTool$" when Results reads a share of this very computer, made with Create Share…; else null.</summary>
        private string OwnShare()
        {
            var own = $@"\\{Environment.MachineName}\";
            return ResultsKind == KindShare && ResultsRoot.StartsWith(own, StringComparison.OrdinalIgnoreCase) ? ResultsRoot.Substring(own.Length).Split('\\')[0] : null;
        }

        /// <summary>What stops and what stays is said before a share goes; deleting the results is a choice of its own.</summary>
        private async void BtnRemoveShare_Click(object sender, RoutedEventArgs e)
        {
            var share = OwnShare();
            if (share == null) return;
            var upgrading = _devices.Where(d => d.Status == "InProgress").Select(d => d.Computer).ToList();
            var wipe = new CheckBox { Content = "Also delete the results and logs in it. This can't be undone." };
            var body = new StackPanel();
            body.Children.Add(SheetWindow.Facts(new[]
            {
                new KeyValuePair<string, string>("Effect", "Devices can no longer run the tool from this share or report to it."),
                new KeyValuePair<string, string>("In progress", upgrading.Count == 0 ? "No device"
                    : $"{string.Join(", ", upgrading)}: the upgrade continues, but its result won't be reported. Wait until it has finished."),
                new KeyValuePair<string, string>("Kept", "The folder with the tool and the ISO. Existing results are copied to this computer and stay in the list."),
            }));
            body.Children.Add(new Border { Height = 12 });
            body.Children.Add(SheetWindow.Group(SheetWindow.Row(wipe, true)));
            if (!SheetWindow.Ask(this, $"Stop sharing {share}?", null, "Remove Share", SheetRole.Destructive, Glyph("GlyphWarning"), body, cancel: "Cancel")) return;
            bool delete = wipe.IsChecked == true;
            var root = ResultsRoot;
            try
            {
                if (!delete) await Task.Run(() => Directory.Exists(root) ? Results.Merge(root, Results.DefaultFolder, QuietLog()) : 0);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ToolException)
            {
                Problem("The share wasn't removed", "Its results couldn't be copied to this computer: " + ex.Message);
                return;
            }
            _removedShare = share;
            Start(new Options { Command = Command.Unshare, ShareName = share, DeleteResults = delete, Yes = true });
        }

        /// <summary>Set while unshare runs: Results goes back to this computer's own list once the share is gone.</summary>
        private string _removedShare;

        private void AfterUnshare(int exitCode)
        {
            if (_removedShare != null && exitCode == Core.ExitCode.Ok)
            {
                _settings.ResultsKind = KindHere;
                _settings.ResultsFolder = Results.DefaultFolder;
                if (string.Equals(_settings.DeployShareName, _removedShare, StringComparison.OrdinalIgnoreCase)) _settings.DeployShareName = _settings.DeployShareFolder = null;
                _settings.Save();
                SyncResultsPathDisplays();
            }
            _removedShare = null;
        }

        /// <summary>The tool's log without the window: for what it does in the background.</summary>
        private static Logger QuietLog()
        {
            try
            {
                Fs.EnsureSecureDir(Paths.WorkDir);
                return new Logger(Path.Combine(Paths.Logs, "WindowsUpgradeTool.log"), echo: false);
            }
            catch (ToolException)
            {
                // The work folder belongs to another account: every run says so when it starts; nothing is written there.
                return new Logger(Path.Combine(Path.GetTempPath(), "WindowsUpgradeTool-window.log"), echo: false);
            }
        }

        private void BtnChangeLocation_Click(object sender, RoutedEventArgs e) => ShowPage(Page.ResultsSetup);

        /// <summary>A share on this computer for results only, or the whole deployment folder when a build is ready.</summary>
        private void BtnCreateShare_Click(object sender, RoutedEventArgs e)
        {
            var folder = new TextBox { Style = (Style)FindResource("Field"), Width = 300, Text = DeployFlow.DefaultShareFolder };
            var name = new TextBox { Style = (Style)FindResource("Field"), Width = 300, Text = DeployFlow.DefaultShareName };
            var unc = new TextBlock { FontFamily = TryFindResource("MonoFont") as FontFamily ?? new FontFamily("Consolas") };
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
                ? "Copies the deployment folder. Anyone who can read the share can recover the ESU keys with this tool. Results reads from the new share."
                : "Results reads from the new share; builds made afterwards point devices at it. Remove Share… on Results stops sharing it."));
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
            int gen = ++_resultsGen;
            _resultsRead = DateTime.UtcNow;
            var root = ResultsRoot;
            var kind = ResultsKind;
            SyncResultsPathDisplays();
            BtnRemoveShare.Visibility = Show(OwnShare() != null);
            BtnAddResults.IsEnabled = !ResultsFromKit;
            TxtLocAccess.Text = "Refreshing…";
            BtnResultsRefresh.IsEnabled = BtnRemoteRefresh.IsEnabled = false;
            bool unchanged = false;
            try
            {
                bool exists = await Task.Run(() => Directory.Exists(root));
                if (gen != _resultsGen) return;
                // A missing Results folder is normal before the first report; a share that can't be reached isn't.
                var parent = Path.GetDirectoryName(root.TrimEnd('\\'));
                var where = string.IsNullOrEmpty(parent) ? root : parent;
                bool reachable = exists || kind == KindHere || (!string.IsNullOrEmpty(parent) && await Task.Run(() => Directory.Exists(parent)));
                if (gen != _resultsGen) return;
                if (reachable)
                {
                    bool wasFallback = _resultsFallback;
                    _resultsFallback = false;
                    // The build's share is only read: nothing was chosen here that other results may be added to.
                    // A batch's processes collect from their own devices while they follow them.
                    var busy = _batch?.Read(b => b.Devices.Where(d => d.Active).Select(d => d.Computer).ToList()) ?? new List<string>();
                    if (!ResultsFromKit && !_busy)
                        foreach (var note in await Task.Run(() => BringTogether(root, busy, _passwords, QuietLog()))) Note(note);
                    if (gen != _resultsGen) return;
                    exists = exists || await Task.Run(() => Directory.Exists(root));
                    if (gen != _resultsGen) return;
                    var devices = exists ? await Task.Run(() => Results.Read(root)) : new List<DeviceStatus>();
                    if (gen != _resultsGen) return;
                    unchanged = !wasFallback && LstDevices.ItemsSource != null && devices.Select(Shown).SequenceEqual(_devices.Select(Shown));
                    _devices = devices;
                    TxtLocAccess.Text = Computers(_devices.Count)
                                        + (OwnShare() != null && _devices.Count > 0 && _devices.All(d => d.Status != "InProgress")
                                            ? " · no upgrades in progress, so you can remove the share if it's no longer needed" : "");
                }
                else if (kind == KindShare)
                {
                    var local = Results.DefaultFolder;
                    bool localExists = await Task.Run(() => Directory.Exists(local));
                    if (gen != _resultsGen) return;
                    var devices = localExists ? await Task.Run(() => Results.Read(local)) : new List<DeviceStatus>();
                    if (gen != _resultsGen) return;
                    bool wasFallback = _resultsFallback;
                    _resultsFallback = localExists && devices.Count > 0;
                    unchanged = wasFallback == _resultsFallback && LstDevices.ItemsSource != null && devices.Select(Shown).SequenceEqual(_devices.Select(Shown));
                    _devices = devices;
                    TxtLocAccess.Text = _resultsFallback
                        ? $"Can't reach {where}; showing the local copy on this computer ({Computers(_devices.Count)}). Check the share and Refresh."
                        : $"Can't reach {where}: check the network, the share's name and its permissions, then Refresh.";
                }
                else
                {
                    _resultsFallback = false;
                    var devices = new List<DeviceStatus>();
                    unchanged = LstDevices.ItemsSource != null && devices.Select(Shown).SequenceEqual(_devices.Select(Shown));
                    _devices = devices;
                    TxtLocAccess.Text = $"Can't reach {where}: check the network, the share's name and its permissions, then Refresh.";
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException
                                       || ex is NotSupportedException || ex is System.Security.SecurityException)
            {
                if (gen != _resultsGen) return;
                _resultsFallback = false;
                _devices = new List<DeviceStatus>();
                TxtLocAccess.Text = "Can't read it: " + ex.Message;
            }
            BtnResultsRefresh.IsEnabled = BtnRemoteRefresh.IsEnabled = true;
            UpdateAttentionBadge();
            // Read again in the background: without news, the device someone is reading stays as it is.
            if (!unchanged) ShowDevices();
            ShowRemoteRuns();
            RefreshRemote();
        }

        private static string Shown(DeviceStatus d) => $"{d.Computer}|{d.Status}|{d.Detail}|{d.Build}|{d.UpdatedUtc:o}";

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
            SegUpgrading.Content = $"In Progress {_devices.Count(d => d.Status == "InProgress")}";
            SegUpgraded.Content = $"Completed {_devices.Count(d => d.Group == StatusGroup.Upgraded)}";
            var search = TxtSearch.Text.Trim();
            var shown = _devices
                .Where(d => SegAll.IsChecked == true || (SegAttention.IsChecked == true && d.Group == StatusGroup.Attention)
                            || (SegReady.IsChecked == true && d.Group == StatusGroup.Ready) || (SegUpgrading.IsChecked == true && d.Status == "InProgress")
                            || (SegUpgraded.IsChecked == true && d.Group == StatusGroup.Upgraded))
                .Where(d => search.Length == 0 || d.Computer.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(d => d.Group).ThenBy(d => d.Computer, StringComparer.OrdinalIgnoreCase)
                .Select(d => new DeviceRow { Status = d, Glyph = Glyph(StatusGlyph(d.Status)), Updated = Short(d.UpdatedUtc) })
                .ToList();
            var selected = (LstDevices.SelectedItem as DeviceRow)?.Computer;
            LstDevices.ItemsSource = shown;
            TxtNoDevices.Text = _devices.Count == 0
                ? "No results yet. Every device you upgrade is listed here, whether remotely, from a share or from a USB stick."
                : shown.Count == 0 ? "No device matches." : "";
            TxtNoDevices.Visibility = Show(shown.Count == 0);
            bool hasRetry = shown.Any(r => r.Status.Group == StatusGroup.Attention);
            bool showRetry = hasRetry && (SegAll.IsChecked == true || SegAttention.IsChecked == true);
            BtnUpgradeReady.Visibility = Show(showRetry);
            BtnUpgradeReady.Content = "Try Failed Again…";
            TxtResultsHint.Text = shown.Count > 0 && !showRetry ? "Select a device to see what happened" : "";
            // Selecting opens the device; nothing selected clears the pane.
            if (shown.Count > 0) LstDevices.SelectedIndex = Math.Max(0, shown.FindIndex(d => d.Computer == selected));
            else ShowSelected();
        }

        /// <summary>The failed/attention devices listed, loaded into Another Device.</summary>
        private void BtnUpgradeReady_Click(object sender, RoutedEventArgs e)
        {
            if (!(LstDevices.ItemsSource is IEnumerable<DeviceRow> current)) return;
            var rows = current.Where(r => r.Status.Group == StatusGroup.Attention).ToList();
            if (rows.Count == 0) return;
            bool allUpdate = rows.All(r => StatusText.IsUpdateLane(r.Status.Lane));
            LoadRemoteTargets(rows.Select(r => r.Computer), allUpdate);
            OpenRemote(allUpdate);
        }

        private static string StatusGlyph(string status)
        {
            switch (status)
            {
                case "Success": return "GlyphPassed";
                case "Ready": return "GlyphReady";
                case "Blocked": case "Partial": return "GlyphWarning";
                case "InProgress": return "GlyphRunning";
                case StatusText.NoContact: return "GlyphWarning";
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

        /// <summary>Only a folder directly under the results location (or the local fallback), whatever the files say.</summary>
        private string DeviceFolder(string computer)
        {
            if (string.IsNullOrEmpty(computer) || computer.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || computer.Contains("..")) return null;
            var folder = Path.Combine(_resultsFallback ? Results.DefaultFolder : ResultsRoot, computer);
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
                await Task.Run(() => LogBundle.ExportFolder(folder, zip, QuietLog()));
                ShowInExplorer(zip);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ToolException)
            {
                Problem("The logs weren't exported", ex.Message);
            }
        }

        private void BtnDeviceRetry_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(_detailComputer)) return;
            bool forUpdates = StatusText.IsUpdateLane(_detailLane);
            LoadRemoteTargets(new[] { _detailComputer }, forUpdates);
            OpenRemote(forUpdates);
        }

        private async void OpenDevice(string computer)
        {
            _detailComputer = computer;
            int gen = ++_detailGen;
            // Off the window's thread: selection follows the arrow keys, and the share can be slow.
            var snap = await Task.Run(() =>
            {
                var folder = DeviceFolder(computer);
                if (folder == null) return null;
                var result = ReadShared<UpgradeResult>(Path.Combine(folder, "result.json"));
                var readiness = ReadShared<ReadinessResult>(Path.Combine(folder, "readiness.json"));
                var progress = ReadShared<UpgradeResult>(Path.Combine(folder, Results.ProgressFile));
                var overdue = Pending.Read().Overdue(computer, DateTime.UtcNow);
                var logs = LogBundle.Viewable(new[] { folder });
                return new { Folder = folder, Result = result, Readiness = readiness, Progress = progress, Overdue = overdue, Logs = logs };
            });
            if (gen != _detailGen || _detailComputer != computer) return;
            if (snap == null)
            {
                PnlDeviceDetail.Visibility = Visibility.Collapsed;
                return;
            }
            var folder = snap.Folder;
            var result = snap.Result;
            var readiness = snap.Readiness;
            var progress = snap.Progress;
            var status = FleetResults.Of(computer, result, readiness, progress, snap.Overdue);
            _detailLane = status.Lane;
            // While it runs, its story is the one it writes as it goes.
            bool upgrading = status.Status == "InProgress" || status.Status == StatusText.NoContact;
            if (progress != null && status.UpdatedUtc == Utc(progress.FinishedUtc)) result = progress;

            BtnDeviceWatch.Visibility = Show(upgrading);
            BtnDeviceRetry.Visibility = Show(!upgrading);
            if (!upgrading)
            {
                bool retry = status.Status == "Failed" || status.Status == "Partial" || status.Status == "Blocked"
                    || status.Status == "RolledBack" || status.Status == "WentBack";
                bool success = status.Status == "Success";
                BtnDeviceRetry.Content = retry ? "Retry"
                    : StatusText.IsUpdateLane(status.Lane) ? "Update Remotely…" : "Upgrade Remotely…";
                BtnDeviceRetry.Style = StyleOf(success ? "Btn" : "BtnDefault");
            }
            ImgDetail.Source = Glyph(StatusGlyph(status.Status));
            TxtDetailComputer.Text = computer;
            TxtDetailTitle.Text = StatusText.DetailTitle(status.Status, status.Lane);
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
            Add("Status", StatusText.Label(status.Status, status.Lane));
            Add("Action", StatusText.ActionName(status.Lane));
            Add(StatusText.FromLabel(status.Lane), result?.SourceBuild);
            Add(failed ? "Error" : "Setup result", result?.SetupExitCode);
            // A blocked device's detail is its stops' titles, written for the command line; the window says them in its own words.
            var stops = readiness != null && status.Status == "Blocked"
                ? (readiness.Checks ?? new List<ReadinessCheck>()).Where(c => c?.Severity == nameof(Severity.Stop)).Select(c => CheckWords.For(c)).ToList()
                : new List<CheckResult>();
            Add(failed ? "What happened" : "Detail", stops.Count > 0 ? string.Join("; ", stops.Select(c => c.Title)) : status.Detail);
            Add("Method", status.Method);
            Add("Started", status.Started);
            if (failed) Add("Next step", $"Fix the cause on {computer} (the SetupDiag summary in the logs names it), then remove the lock there and try again.");
            if (status.Status == StatusText.NoContact)
                Add("Next step", $"Check {computer}: it may be stuck, turned off or waiting for input. If it shows a Windows that works, choose Follow to see how far it is.");
            bool checkedLast = status.Status == "Blocked" || status.Status == "Ready";
            foreach (var block in (checkedLast ? readiness?.Blocks : result?.Blocks) ?? new List<string>()) Add("Upgrade block", block);
            // Not stops, so the list of problems below hasn't got them: the version's own problems on this device.
            foreach (var warning in ((checkedLast ? readiness?.Checks : null) ?? new List<ReadinessCheck>())
                         .Where(c => c?.Severity == nameof(Severity.Warn) && (c.Id == "safeguard" || c.Id == "release")).Select(CheckWords.For))
                Add(warning.Id == "safeguard" ? "Upgrade block" : "Warning", $"{warning.Title}. {warning.Detail}");
            foreach (var stop in stops)
                Add("Problem", stop.Detail.Length > 0 ? $"{stop.Title}. {stop.Detail}" : stop.Title);
            // The fixes the problems name are buttons in the tool on that device, not here.
            if (stops.Count > 0) Add("Next step", $"Open {Branding.Current.Tool} on {computer}: its Upgrade page offers each fix.");
            LstDetailFacts.ItemsSource = facts;

            SecDetailLock.Visibility = Show(UpgradeLock.Locks(result?.Outcome) && status.Status != "Ready" && status.Status != "Blocked");
            TxtDetailLock.Text = $"Locked since {At(Utc(result?.FinishedUtc))}.";
            TxtDetailLockSub.Text = $"To try again, open {Branding.Current.Tool} on {computer} and remove the lock there.";

            LstDetailTimeline.ItemsSource = Timeline(result?.Timeline);
            TxtDetailFrom.Text = "From " + folder;
            var logs = snap.Logs;
            CmbDetailLogs.ItemsSource = logs;
            // SetupDiag's summary names why an upgrade failed: it's the log to read first.
            int summary = logs.FindIndex(l => string.Equals(Path.GetFileName(l.Value), "SetupDiagResults.xml", StringComparison.OrdinalIgnoreCase));
            CmbDetailLogs.SelectedIndex = summary >= 0 ? summary : CmbDetailLogs.Items.Count > 0 ? 0 : -1;
            if (CmbDetailLogs.Items.Count == 0) TxtDetailLog.Text = "This device hasn't copied any logs here.";
            PnlDeviceDetail.Visibility = Visibility.Visible;
            FitLogBoxes();
            _ = Dispatcher.BeginInvoke((Action)FitLogBoxes, System.Windows.Threading.DispatcherPriority.Loaded);
            PnlDeviceDetail.ScrollToTop();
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
