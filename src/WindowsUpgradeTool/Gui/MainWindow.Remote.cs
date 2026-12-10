using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Gui
{
    internal sealed class RemoteRunRow
    {
        public string Computer { get; set; }
        public string Doing { get; set; }
        public ImageSource Glyph { get; set; }
    }

    /// <summary>Upgrade, Another Device: a remote run (RemoteFlow) with the target and media of This Device, and the ones in progress.</summary>
    internal partial class MainWindow
    {
        /// <summary>The running command only follows a remote run: closing the window doesn't stop anything.</summary>
        private bool _runWatching;
        /// <summary>The running command works on another device: its progress is on Another Device.</summary>
        private bool _runElsewhere;
        /// <summary>Stop was chosen while following this device's remote run: it isn't shown again until the window reopens.</summary>
        private bool _watchHereStopped;

        private void InitRemote()
        {
            LstRemoteSteps.ItemsSource = _steps;
            KeyFields.Attach(PwdRemoteKey);
            RefreshRemote();
        }

        private void Where_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) return;
            ShowPage(SegThere.IsChecked == true ? Page.Remote : Page.Device);
        }

        /// <summary>What an upgrade started now would use, in words.</summary>
        private void RefreshRemote()
        {
            if (TxtRemoteOptions == null) return;
            TxtRemoteTitle.Text = $"Upgrade another device to Windows {TargetName}";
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
                ChkRemoteNoRestart.IsChecked == true ? "no restart" : "restart when ready",
            });
            BtnRemote.IsEnabled = !_busy && TxtRemoteName.Text.Trim().Length > 0;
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
                _namedShare = RemoteRun.IsShare(named) ? named : null;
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
            var user = Optional(TxtRemoteUser.Text);
            var share = RemoteShare();
            var run = new Options
            {
                Command = Command.Upgrade,
                Computer = TxtRemoteName.Text.Trim(),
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
            if (!SheetWindow.Ask(this, $"Upgrade {RemoteRun.Computer(run.Computer)} to Windows {TargetName}?",
                    "Apps, files and settings are kept. " + RestartWords.UpgradeTakes, "Upgrade",
                    body: SheetWindow.Facts(new[]
                    {
                        new KeyValuePair<string, string>("Installation media", _media),
                        new KeyValuePair<string, string>("Options", TxtRemoteOptions.Text),
                        new KeyValuePair<string, string>("Results and logs", TxtRemoteLogs.Text),
                    })))
                return;
            Start(run);
        }

        /// <summary>Remote upgrades not finished yet: started from this computer, or reported as in progress by any other.</summary>
        private void ShowRemoteRuns()
        {
            var rows = _devices.Where(d => d.Status == "InProgress" && d.Started == StartedFrom.Label(StartedFrom.Remote))
                .Select(d => new RemoteRunRow { Computer = d.Computer, Doing = d.Detail, Glyph = Glyph("GlyphRunning") }).ToList();
            foreach (var device in Pending.Read().Devices.Where(d => !rows.Any(r => string.Equals(r.Computer, d.Computer.Split('.')[0], StringComparison.OrdinalIgnoreCase))))
                rows.Add(new RemoteRunRow
                {
                    Computer = device.Computer, Glyph = Glyph("GlyphRunning"),
                    Doing = device.Account == null ? "Started " + Ago(Utc(device.StartedUtc)) : $"Started {Ago(Utc(device.StartedUtc))} as {device.Account}. Follow it to collect its results.",
                });
            LstRemoteRuns.ItemsSource = rows;
            TxtNoRemoteRuns.Visibility = Show(rows.Count == 0);
        }

        private void BtnFollow_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is string computer) Follow(computer);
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

        /// <summary>Shows a device's run from its start, with the account it was started with: its password isn't kept, so it's asked for.</summary>
        private void Follow(string computer)
        {
            if (_busy) return;
            var typed = Optional(TxtRemoteUser.Text);
            var account = Pending.Read().Find(computer)?.Account ?? typed;
            var password = account != null && account == typed ? PwdRemote.Password : "";
            if (account != null && password.Length == 0)
            {
                var box = new PasswordBox { Width = 260 };
                if (!SheetWindow.Ask(this, $"Connect to {computer}", $"The upgrade was started as {account}.", "Connect",
                        body: SheetWindow.Group(SheetWindow.Field("Password", box, true)), validate: () => box.Password.Length == 0 ? "Enter the password." : null))
                    return;
                password = box.Password;
            }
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
