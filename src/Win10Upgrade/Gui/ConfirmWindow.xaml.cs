using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace Win10Upgrade.Gui
{
    internal partial class ConfirmWindow : Window
    {
        private ConfirmWindow(string question, string details, string action)
        {
            InitializeComponent();
            TxtQuestion.Text = question;
            BtnGo.Content = action;
            // "Label: value" lines, as UpgradeFlow writes them.
            LstFacts.ItemsSource = details.Split('\n')
                .Select(l => l.TrimEnd('\r'))
                .Where(l => l.Length > 0)
                .Select(l => l.IndexOf(':') > 0
                    ? new KeyValuePair<string, string>(l.Substring(0, l.IndexOf(':')), l.Substring(l.IndexOf(':') + 1).Trim())
                    : new KeyValuePair<string, string>("", l))
                .ToList();
        }

        public static bool Ask(Window owner, string question, string details, string action) =>
            new ConfirmWindow(question, details, action) { Owner = owner, Icon = owner.Icon }.ShowDialog() == true;

        private void BtnGo_Click(object sender, RoutedEventArgs e) => DialogResult = true;

        private void BtnCancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
    }
}
