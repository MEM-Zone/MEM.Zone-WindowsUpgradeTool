using System.Windows;
using System.Windows.Controls;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Gui
{
    internal partial class MainWindow
    {
        private string _remoteComputer;
        /// <summary>The running command only follows a remote run: closing the window doesn't stop anything.</summary>
        private bool _runWatching;
        /// <summary>Stop was chosen while following this device's remote run: it isn't shown again until the window reopens.</summary>
        private bool _watchHereStopped;

        /// <summary>Follows a remote run on the selected device again, from its start: after this window was closed, say.</summary>
        private void BtnDeviceWatch_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrEmpty(_detailComputer)) WatchRemote(_detailComputer);
        }

        /// <summary>The same for a device not on the list yet: one that hasn't reported to the results location.</summary>
        private void BtnRemoteWatch_Click(object sender, RoutedEventArgs e)
        {
            var computer = new TextBox { Width = 260, Text = _remoteComputer ?? "" };
            var body = SheetWindow.Group(SheetWindow.Field("Computer", computer, true));
            if (!SheetWindow.Ask(this, "Show a remote run", "Its progress from the start, and on through its restarts.", "Show", body: body,
                    validate: () => RemoteRun.Computer(computer.Text) == null ? "Enter the device's name." : null))
                return;
            _remoteComputer = RemoteRun.Computer(computer.Text);
            WatchRemote(_remoteComputer);
        }

        private void WatchRemote(string computer) => Start(new Options
        {
            Command = Command.Remote, WatchRemote = true, Computer = computer,
            ResultShare = ResultsConfigured && RemoteRun.IsShare(ResultsRoot) ? ResultsRoot : null,
        });

        /// <summary>This device is being upgraded from another computer: its window shows the run as the launcher's does.</summary>
        private void WatchLocalRun()
        {
            if (_busy || _watchHereStopped || !Platform.RemoteHost.LocalRunActive()) return;
            if (System.IO.File.Exists(System.IO.Path.Combine(Platform.Paths.WorkDir, RemoteRun.Folder, RemoteRun.ExitFile))) return;
            Start(new Options { Command = Command.Remote, WatchRemote = true });
        }

        /// <summary>"ADMIN01", from the remote run's from.txt; null when unknown.</summary>
        private static string RemoteRunFrom()
        {
            try
            {
                var from = System.IO.File.ReadAllText(System.IO.Path.Combine(Platform.Paths.WorkDir, RemoteRun.Folder, RemoteRun.FromFile)).Trim();
                return from.Length > 0 ? from : null;
            }
            catch (System.Exception ex) when (ex is System.IO.IOException || ex is System.UnauthorizedAccessException)
            {
                return null;
            }
        }
        private string _remoteAccount;

        /// <summary>
        /// An upgrade on another device (RemoteRun): the device and the few choices an unattended run takes, then it runs from
        /// here with its progress on the card, like any other run.
        /// </summary>
        private void BtnRemote_Click(object sender, RoutedEventArgs e)
        {
            string MediaFor(bool win11) => (win11 ? _mediaWin11 : _mediaWin10) ?? "";
            var computer = new TextBox { Width = 260, Text = _remoteComputer ?? "" };
            var target = new ComboBox { Width = 260, ItemsSource = new[] { "Windows 10 22H2", "Windows 11 26H2" }, SelectedIndex = _win11 ? 1 : 0 };
            var media = new TextBox { Width = 260, Text = MediaFor(_win11) };
            target.SelectionChanged += (s, a) => media.Text = MediaFor(target.SelectedIndex == 1);
            var key = new PasswordBox { Width = 260 };
            var account = new TextBox { Width = 260, Text = _remoteAccount ?? "" };
            var password = new PasswordBox { Width = 260 };
            var skip = new CheckBox { Content = "Skip checks" };
            var ignore = new CheckBox { Content = "Ignore failed checks (free space, battery, pending restart)" };
            var noRestart = new CheckBox { Content = "Don't restart the device" };

            var fields = new StackPanel();
            fields.Children.Add(SheetWindow.Field("Computer", computer, true));
            fields.Children.Add(SheetWindow.Field("Windows", target, false));
            fields.Children.Add(SheetWindow.Field("ISO", media, false));
            fields.Children.Add(SheetWindow.Field("Pro key (Home only)", key, false));
            var signIn = new StackPanel();
            signIn.Children.Add(SheetWindow.Field("Connect as", account, true));
            signIn.Children.Add(SheetWindow.Field("Password", password, false));
            var choices = new StackPanel();
            choices.Children.Add(SheetWindow.Row(skip, true));
            choices.Children.Add(SheetWindow.Row(ignore, false));
            choices.Children.Add(SheetWindow.Row(noRestart, false));
            var body = new StackPanel();
            body.Children.Add(SheetWindow.Group(fields));
            body.Children.Add(new Border { Height = 12 });
            body.Children.Add(SheetWindow.Group(signIn));
            body.Children.Add(SheetWindow.Note("Leave Connect as empty to use your own account. Otherwise DOMAIN\\user; only the connection to the device uses it."));
            body.Children.Add(new Border { Height = 12 });
            body.Children.Add(SheetWindow.Group(choices));
            body.Children.Add(SheetWindow.Note("The device has to be in the domain with file sharing on, and you an administrator on it. " +
                                               "Nobody is asked anything there; its logs are copied here when it's done. " +
                                               "An ISO on this computer is copied to the device first (once); one on a share is read there." +
                                               (ResultsConfigured && RemoteRun.IsShare(ResultsRoot) ? $" Results go to {ResultsRoot}." : "")));

            Options run = null;
            string Validate()
            {
                run = new Options
                {
                    Command = Command.Upgrade,
                    Computer = computer.Text.Trim(),
                    Iso = media.Text.Trim(),
                    Target = target.SelectedIndex == 1 ? Target.Win11 : Target.Win10,
                    ProKey = key.Password.Trim().Length > 0 ? key.Password.Trim() : null,
                    SkipChecks = skip.IsChecked == true,
                    IgnoreFailedChecks = ignore.IsChecked == true,
                    NoRestart = noRestart.IsChecked == true,
                    // The results share All Devices reads: the device reports there, whatever the ISO says.
                    ResultShare = ResultsConfigured && RemoteRun.IsShare(ResultsRoot) ? ResultsRoot : null,
                    RemoteUser = account.Text.Trim().Length > 0 ? account.Text.Trim() : null,
                    RemotePassword = account.Text.Trim().Length > 0 ? password.Password : null,
                    // Not /Yes: the device runs unattended anyway (DeviceArgs), and here the operator is asked about its restart.
                };
                if (run.RemoteUser != null && run.RemotePassword.Length == 0) return "Enter the password for " + run.RemoteUser + ".";
                if (run.Computer.Length == 0) return "Enter the device's name.";
                if (run.Iso.Length == 0) return "Choose the ISO on This Device first, or enter its path.";
                return CommandLine.Validate(run);
            }
            if (!SheetWindow.Ask(this, "Upgrade another device", null, "Start", body: body, validate: Validate)) return;
            _remoteComputer = run.Computer;
            _remoteAccount = run.RemoteUser;
            Start(run);
        }
    }
}
