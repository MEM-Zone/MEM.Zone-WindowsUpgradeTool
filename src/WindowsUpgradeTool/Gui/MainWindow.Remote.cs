using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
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

        public event PropertyChangedEventHandler PropertyChanged;

        /// <summary>In place: a list that's replaced every second would lose the click on its buttons.</summary>
        public void Take(RemoteRunRow other)
        {
            if (Doing == other.Doing && Glyph == other.Glyph && Action == other.Action) return;
            Doing = other.Doing;
            Glyph = other.Glyph;
            Action = other.Action;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }
    }

    /// <summary>Upgrade, Another Device: a remote run (RemoteFlow) with the target and media of This Device, and the ones in progress.</summary>
    internal partial class MainWindow
    {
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

        /// <summary>Several devices at once, beside whatever else the window does; null before the first, or once cleared.</summary>
        private BatchRun _batch;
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
            RefreshRemote();
        }

        private void Where_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) return;
            ShowPage(SegThere.IsChecked == true ? Page.Remote : Page.Device);
        }

        private enum RemoteAction { Upgrade, Follow, Restart }

        private void ClearRemoteRestart()
        {
            _remoteRestartComputer = _remoteRestartAccount = null;
            _remoteRestartForRepairs = _remoteRestartResumes = false;
        }

        private RemoteAction RemoteActionFor(List<string> computers)
        {
            if (computers.Count != 1) return RemoteAction.Upgrade;
            var pc = computers[0];
            if (_remoteRestartComputer != null && Same(pc, _remoteRestartComputer)) return RemoteAction.Restart;
            if (Pending.Read().Find(pc) != null
                || _devices.Any(d => Same(d.Computer, pc.Split('.')[0]) && (d.Status == "InProgress" || d.Status == StatusText.NoContact))
                || _batch?.Read(b => b.Devices.Any(d => Same(d.Computer, pc) && d.State == BatchState.Upgrading)) == true)
                return RemoteAction.Follow;
            return RemoteAction.Upgrade;
        }

        /// <summary>What an upgrade started now would use, in words.</summary>
        private void RefreshRemote()
        {
            if (TxtRemoteOptions == null) return;
            var computers = RemoteRun.Computers(TxtRemoteName.Text);
            bool multi = computers.Count > 1 || TxtRemoteName.Text.IndexOfAny(new[] { '\r', '\n', ',', ';' }) >= 0;
            TxtRemoteName.MinHeight = multi ? 88 : 30;
            int batches = RemoteRun.BatchCount(computers.Count);
            bool multiBatch = computers.Count > Batch.MaxDevices;
            TxtRemoteCount.Text = computers.Count <= 1 ? ""
                : !multiBatch ? $"{computers.Count} devices"
                : $"{computers.Count} devices · {batches} batches of {Batch.MaxDevices}";
            BoxRemoteBatchWarn.Visibility = Show(multiBatch);
            if (multiBatch)
                TxtRemoteBatchWarn.Text = $"{computers.Count} devices entered (limit is {Batch.MaxDevices} per batch). The rest will proceed automatically in {batches} batches of up to {Batch.MaxDevices}.";
            var action = RemoteActionFor(computers);
            if (action == RemoteAction.Restart)
            {
                BtnRemote.Content = "Restart Now";
                System.Windows.Automation.AutomationProperties.SetName(BtnRemote, "Restart this device now");
                TxtRemoteTitle.Text = $"{computers[0]} needs a restart";
                TxtRemoteSubtitle.Text = _remoteRestartForRepairs && !_remoteRestartResumes
                    ? "Its repairs need a restart before the upgrade can run again."
                    : "Signed-in users get 2 minutes to save their work. The upgrade continues automatically after the restart.";
                BtnRemote.IsEnabled = !_busy;
            }
            else if (action == RemoteAction.Follow)
            {
                BtnRemote.Content = "Follow Upgrade";
                System.Windows.Automation.AutomationProperties.SetName(BtnRemote, "Follow this device's upgrade");
                TxtRemoteTitle.Text = $"Follow {computers[0]}'s upgrade";
                TxtRemoteSubtitle.Text = "An upgrade is already running on this device. Follow its progress here.";
                BtnRemote.IsEnabled = !_busy;
            }
            else
            {
                BtnRemote.Content = "Upgrade Now…";
                System.Windows.Automation.AutomationProperties.SetName(BtnRemote, "Upgrade another device from here");
                TxtRemoteTitle.Text = computers.Count > 1 ? $"Upgrade {computers.Count} devices to Windows {TargetName}" : $"Upgrade another device to Windows {TargetName}";
                TxtRemoteSubtitle.Text = computers.Count > 1
                    ? "The upgrade runs unattended. You can follow its progress here."
                    : "Connects to upgrade the device, or follows an upgrade already running there.";
                BtnRemote.IsEnabled = !_busy && computers.Count > 0;
            }
            ChkRemoteTest.Visibility = Show(computers.Count > Batch.TestDevices);
            TxtRemoteMedia.Text = _media ?? "None selected";
            var share = RemoteShare();
            TxtRemoteLogs.Text = share != null ? $"Reported to {share}"
                : ResultsKind == KindFolder ? $"Collected in {ResultsRoot} when the device has finished" : "Collected on this computer when the device has finished";
            bool other = TxtRemoteUser.Text.Trim().Length > 0;
            RowRemotePassword.Visibility = Show(other);
            TxtRemoteOptions.Text = string.Join(" · ", new[]
            {
                other ? "Connect as " + TxtRemoteUser.Text.Trim() : "Your account",
                ChkRemoteSkip.IsChecked == true ? "checks skipped" : ChkRemoteIgnore.IsChecked == true ? "some failed checks ignored" : "all checks",
                ChkRemoteNoRestart.IsChecked == true ? "no restart" : computers.Count > 1 ? "restart when no user is signed in" : "restart when ready",
            });
        }

        /// <summary>The share the device reports to itself: the one Results reads, else the one its build names; null when its results are collected here.</summary>
        private string RemoteShare()
        {
            if (ResultsKind == KindShare) return ResultsRoot;
            if (!string.IsNullOrEmpty(_settings.ResultsFolder) || _media == null) return null;
            if (_namedShareFor != _media)
            {
                _namedShareFor = _media;
                var named = ReadShared<MediaManifest>(MediaAccess.Beside(_media, PackageIndex.ManifestSuffix))?.ResultShare;
                _namedShare = RemoteRun.IsShare(named) && !RemoteRun.IsOtherOperatorShare(named, Environment.MachineName, Paths.RunningExe) ? named : null;
            }
            return _namedShare;
        }

        /// <summary>The share the chosen media's build names, read once per media: it may be on a slow share itself.</summary>
        private string _namedShare, _namedShareFor;

        private void TxtRemoteName_TextChanged(object sender, TextChangedEventArgs e) => RefreshRemote();

        private void RemoteOptions_Changed(object sender, TextChangedEventArgs e) => RefreshRemote();

        private void RemoteOptions_Clicked(object sender, RoutedEventArgs e) => RefreshRemote();

        private void TglRemoteOptions_Changed(object sender, RoutedEventArgs e)
        {
            bool open = TglRemoteOptions.IsChecked == true;
            PnlRemoteOptions.Visibility = Show(open);
            TglRemoteOptions.Content = open ? "Hide" : "Edit";
        }

        private void BtnRemote_Click(object sender, RoutedEventArgs e)
        {
            var computers = RemoteRun.Computers(TxtRemoteName.Text);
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
            var user = Optional(TxtRemoteUser.Text);
            var share = RemoteShare();
            var run = new Options
            {
                Command = Command.Upgrade,
                Computer = string.Join(",", computers),
                AllAtOnce = computers.Count > 1 && !(computers.Count > Batch.TestDevices && ChkRemoteTest.IsChecked == true),
                Iso = _media,
                Target = _win11 ? Target.Win11 : Target.Win10,
                ProKey = Optional(PwdRemoteKey.Password),
                SkipChecks = ChkRemoteSkip.IsChecked == true,
                IgnoreFailedChecks = ChkRemoteIgnore.IsChecked == true,
                NoRestart = ChkRemoteNoRestart.IsChecked == true,
                ResultShare = share ?? ResultsRoot,
                // A build beside the tool may name a share other than the one this device's build names.
                ResultsCopyTo = share != null && ResultsKind != KindShare ? ResultsRoot : null,
                RemoteUser = user,
                RemotePassword = user != null ? PwdRemote.Password : null,
                // Not /Yes: the device runs unattended anyway (DeviceArgs), and here the operator is asked about its restart.
            };
            var problem = _media == null ? "Select the installation media first."
                : user != null && PwdRemote.Password.Length == 0 ? $"Enter the password for {user} under Options." : CommandLine.Validate(run);
            if (problem != null)
            {
                Problem("The upgrade can't start yet", problem);
                return;
            }
            bool several = computers.Count > 1;
            int batches = RemoteRun.BatchCount(computers.Count);
            if (several && _batch?.Read(b => !b.Ended) == true)
            {
                Problem("Devices are still being upgraded", "Wait until the upgrades below have started, or stop them first.");
                return;
            }
            if (!SheetWindow.Ask(this, several ? $"Upgrade {computers.Count} devices to Windows {TargetName}?" : $"Upgrade {computers[0]} to Windows {TargetName}?",
                    "Apps, files and settings are kept. " + RestartWords.UpgradeTakes, "Upgrade",
                    body: SheetWindow.Facts(new[]
                    {
                        new KeyValuePair<string, string>("Devices", !several ? null : string.Join(", ", computers.Take(10)) + (computers.Count > 10 ? $" and {computers.Count - 10} more" : "")),
                        new KeyValuePair<string, string>("Batches", computers.Count <= Batch.MaxDevices ? null
                            : $"{batches} batches of up to {Batch.MaxDevices} ({computers.Count} devices total); each batch starts automatically after the previous one"),
                        new KeyValuePair<string, string>("Order", !several ? null : run.AllAtOnce
                            ? $"All, up to {(RemoteRun.IsShare(_media) ? Batch.CopiesFromShare : Batch.CopiesFromHere)} copying at a time"
                            : $"{Batch.TestDevices} devices first, the others when these are ready. After {Batch.MaxFailures} failures, no more are started."),
                        new KeyValuePair<string, string>("Installation media", _media),
                        new KeyValuePair<string, string>("Options", TxtRemoteOptions.Text),
                        new KeyValuePair<string, string>("Results and logs", TxtRemoteLogs.Text),
                    }.Where(f => f.Value != null))))
                return;
            if (user != null) _passwords[user] = PwdRemote.Password;
            if (several) StartBatch(run);
            else Start(run);
        }

        private void StartBatch(Options run)
        {
            _batch?.Dispose();
            Fs.EnsureSecureDir(Paths.WorkDir);
            _batch = new BatchRun(run, new Logger(Path.Combine(Paths.WorkDir, RemoteRun.Folder, "batch.log"), echo: false));
            _batchSettled = false;
            TxtRemoteName.Clear();
            _batchTimer.Start();
            BatchTick();
        }

        /// <summary>The devices' progress while any of them is worked on here. Once they've restarted, the list is kept current by Results.</summary>
        private void BatchTick()
        {
            if (_batch == null) return;
            ShowRemoteRuns();
            bool settled = _batch.Read(b => b.Settled);
            if (settled && !_batchSettled) LoadResults();
            _batchSettled = settled;
            if (_batch.Read(b => b.Ended)) _batchTimer.Stop();
        }

        private void ShowBatch()
        {
            BoxBatch.Visibility = Show(_batch != null);
            if (_batch == null) return;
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
            _batch == null || _batch.Read(b => b.Ended) || SheetWindow.Ask(this, "Stop the upgrades that haven't started?",
                "Devices that are waiting, offline or copying the ISO aren't upgraded. Upgrades already running on a device continue there, and their results are collected later.",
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
                default: return "GlyphRunning";
            }
        }

        /// <summary>Remote upgrades not finished yet: started from this computer, or reported as in progress by any other.</summary>
        private void ShowRemoteRuns()
        {
            var pending = Pending.Read();
            var rows = _devices.Where(d => (d.Status == "InProgress" || d.Status == StatusText.NoContact) && d.Started == StartedFrom.Label(StartedFrom.Remote))
                .Select(d => new RemoteRunRow
                {
                    Computer = d.Computer, Glyph = Glyph(StatusGlyph(d.Status)),
                    Doing = d.Status == StatusText.NoContact ? NoContact(pending.Devices.FirstOrDefault(p => Same(p.Name ?? p.Computer.Split('.')[0], d.Computer))) : d.Detail,
                }).ToList();
            foreach (var device in pending.Devices.Where(d => !rows.Any(r => Same(r.Computer, d.Name ?? d.Computer.Split('.')[0]))))
            {
                // Upgraded, and only its activation or an update is tried again: it isn't stuck when it's off.
                var upgraded = _devices.FirstOrDefault(d => d.Status == "Partial" && Same(d.Computer, device.Name ?? device.Computer.Split('.')[0]));
                bool lost = upgraded == null && pending.Overdue(device.Computer, DateTime.UtcNow);
                rows.Add(new RemoteRunRow
                {
                    Computer = device.Computer, Glyph = Glyph(upgraded != null || lost ? "GlyphWarning" : "GlyphRunning"),
                    Doing = upgraded != null ? "Upgraded. " + upgraded.Detail
                        : lost ? NoContact(device)
                        : device.Account == null || _passwords.ContainsKey(device.Account) ? "Started " + Ago(Utc(device.StartedUtc))
                        : $"Started {Ago(Utc(device.StartedUtc))} as {device.Account}. Follow it to collect its results.",
                });
            }
            // A batch's own rows say more than its devices' last reports, until their upgrade only waits for the restart.
            var batch = _batch?.Read(b => b.Devices.Where(d => d.State != BatchState.Ready && d.State != BatchState.Done
                                                           // Gone on after its restart, and collected since.
                                                           && !(d.Resumes && pending.Find(d.Computer) == null)).Select(d => new RemoteRunRow
            {
                Computer = d.Computer, Doing = d.Words, Glyph = Glyph(BatchGlyph(d.State)),
                Action = d.State == BatchState.Upgrading ? RemoteRunRow.FollowAction
                    : d.State == BatchState.Failed || d.State == BatchState.Blocked || d.State == BatchState.NeedsRestart ? RemoteRunRow.LogAction : null,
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

        private void BtnRemoteRow_Click(object sender, RoutedEventArgs e)
        {
            if (!((sender as FrameworkElement)?.Tag is RemoteRunRow row)) return;
            if (row.Action == RemoteRunRow.FollowAction) Follow(row.Computer);
            else
            {
                var log = Path.Combine(Paths.WorkDir, RemoteRun.Folder, row.Computer, "launcher.log");
                LogWindow.Open(this, "Logs · " + row.Computer, new[] { new KeyValuePair<string, string>("Remote upgrade", log) }, log);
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
            if (!SheetWindow.Ask(this, "Follow a remote upgrade", "Shows the progress from the beginning, including after restarts.", "Follow",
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
                ? "Signed-in users get 2 minutes to save their work. Run the upgrade again after the restart."
                : forRepairs
                    ? "Signed-in users get 2 minutes to save their work. Its repairs and the upgrade continue automatically after the restart."
                    : "Signed-in users get 2 minutes to save their work. The upgrade continues automatically after the restart.";
            if (!SheetWindow.Ask(this, $"Restart {computer} now?", message, "Restart", glyph: Glyph("GlyphWarning"), cancel: "Not Now"))
                return;
            var typed = Optional(TxtRemoteUser.Text);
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

        private bool TryGetRemoteCredentials(string computer, ref string account, string reason, out string password)
        {
            password = null;
            if (account == null) return true;
            var typed = Optional(TxtRemoteUser.Text);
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
            var currentUser = string.IsNullOrEmpty(Environment.UserDomainName)
                ? Environment.UserName
                : Environment.UserDomainName + "\\" + Environment.UserName;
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
            var pwdBox = new PasswordBox { Width = 260 };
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
            var typed = Optional(TxtRemoteUser.Text);
            var account = typed ?? Pending.Read().Find(computer)?.Account;
            var reason = Same(account, typed)
                ? $"Enter the password for {account}, switch to another account, or use your Windows credentials."
                : $"The last connection used {account}. Enter its password, switch to another account, or use your Windows credentials.";
            if (!TryGetRemoteCredentials(computer, ref account, reason, out var password))
                return;
            if (string.IsNullOrWhiteSpace(TxtRemoteName.Text)) TxtRemoteName.Text = computer;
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
