using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace WindowsUpgradeTool.Gui
{
    internal enum SheetRole { Default, Destructive }

    internal partial class SheetWindow : Window
    {
        private readonly Func<string> _validate;

        private SheetWindow(string title, string message, string action, SheetRole role, ImageSource glyph, UIElement body, Func<string> validate, string cancel)
        {
            InitializeComponent();
            FocusCues.Track(this);
            SwitchRows.Track(this);
            // Sized to its content, but never past the screen: a longer body scrolls and the buttons stay in reach.
            MaxHeight = SystemParameters.WorkArea.Height - 2 * ScreenMargin;
            Loaded += (s, e) => KeepOnScreen();
            _validate = validate;
            Title = title;
            TxtTitle.Text = title;
            TxtMessage.Text = message ?? "";
            TxtMessage.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
            ImgGlyph.Source = glyph;
            ImgGlyph.Visibility = glyph == null ? Visibility.Collapsed : Visibility.Visible;
            Body.Content = body;
            BodyScroll.Visibility = body == null ? Visibility.Collapsed : Visibility.Visible;

            var go = new Button { Content = action, Style = StyleOf(role == SheetRole.Destructive ? "BtnDestructive" : "BtnDefault"), IsDefault = role == SheetRole.Default };
            go.Click += (s, e) => Accept();
            if (cancel == null)
            {
                go.IsCancel = true;
                Buttons.Children.Add(go);
                Loaded += (s, e) => go.Focus();
                return;
            }
            var no = new Button { Content = cancel, Style = StyleOf(role == SheetRole.Destructive ? "BtnDefault" : "Btn"), IsCancel = true, IsDefault = role == SheetRole.Destructive };
            no.Click += (s, e) => DialogResult = false;
            // macOS order: Cancel left of the action; a destructive action sits left of the default Cancel.
            var order = role == SheetRole.Destructive ? new[] { go, no } : new[] { no, go };
            Buttons.Children.Add(order[0]);
            order[1].Margin = new Thickness(10, 0, 0, 0);
            Buttons.Children.Add(order[1]);
            Loaded += (s, e) => (role == SheetRole.Destructive ? no : go).Focus();
        }

        /// <summary>True when the operator chose the action. Without <paramref name="cancel"/> it's a message with one button.</summary>
        public static bool Ask(Window owner, string title, string message, string action, SheetRole role = SheetRole.Default,
            ImageSource glyph = null, UIElement body = null, Func<string> validate = null, string cancel = "Cancel") =>
            new SheetWindow(title, message, action, role, glyph, body, validate, cancel) { Owner = owner }.ShowDialog() == true;

        private const double ScreenMargin = 16;

        /// <summary>
        /// Centred on a window that sits low, a tall sheet would hang off the screen. Only on the screen the work area
        /// describes (the main one): a sheet on another screen stays where it is.
        /// </summary>
        private void KeepOnScreen()
        {
            var area = SystemParameters.WorkArea;
            if (!area.Contains(new Point(Left + ActualWidth / 2, Top + ActualHeight / 2))) return;
            Top = Math.Max(area.Top + ScreenMargin, Math.Min(Top, area.Bottom - ScreenMargin - ActualHeight));
        }

        private void Title_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton == MouseButtonState.Pressed) DragMove();
        }

        private void Accept()
        {
            var problem = _validate?.Invoke();
            if (problem != null)
            {
                TxtError.Text = problem;
                TxtError.Visibility = Visibility.Visible;
                return;
            }
            DialogResult = true;
        }

        private static Style StyleOf(string key) => (Style)Application.Current.FindResource(key);

        /// <summary>A grouped list of "label: value" facts.</summary>
        public static Border Facts(IEnumerable<KeyValuePair<string, string>> facts)
        {
            var rows = new StackPanel();
            foreach (var fact in facts)
            {
                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
                grid.ColumnDefinitions.Add(new ColumnDefinition());
                grid.Children.Add(new TextBlock { Text = fact.Key, Style = (Style)Application.Current.FindResource("Key"), VerticalAlignment = VerticalAlignment.Top });
                var value = new TextBlock { Text = fact.Value, TextWrapping = TextWrapping.Wrap };
                Grid.SetColumn(value, 1);
                grid.Children.Add(value);
                rows.Children.Add(Row(grid, rows.Children.Count == 0));
            }
            return Group(rows);
        }

        /// <summary>One "label: value" row whose value can change while the sheet is open.</summary>
        public static Border Fact(string label, FrameworkElement value, bool first)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.Children.Add(new TextBlock { Text = label, Style = StyleOf("Key"), VerticalAlignment = VerticalAlignment.Top });
            Grid.SetColumn(value, 1);
            grid.Children.Add(value);
            return Row(grid, first);
        }

        /// <summary>A section's title in a sheet.</summary>
        public static TextBlock Header(string text, bool first) =>
            new TextBlock { Text = text, Style = StyleOf("SectionHeader"), Margin = new Thickness(4, first ? 0 : 18, 0, 6) };

        public static Border Group(UIElement content) =>
            new Border { Style = (Style)Application.Current.FindResource("Group"), Child = content };

        public static Border Row(UIElement content, bool first) =>
            new Border { Style = (Style)Application.Current.FindResource(first ? "FirstRow" : "Row"), MinHeight = 34, Padding = new Thickness(14, 6, 14, 6), Child = content };

        /// <summary>A row with a label on the left and a control on the right.</summary>
        public static Border Field(string label, FrameworkElement control, bool first)
        {
            var dock = new DockPanel();
            DockPanel.SetDock(control, Dock.Right);
            control.VerticalAlignment = VerticalAlignment.Center;
            dock.Children.Add(control);
            dock.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
            return Row(dock, first);
        }

        public static TextBlock Note(string text) =>
            new TextBlock { Text = text, Style = (Style)Application.Current.FindResource("Sub"), Margin = new Thickness(4, 10, 0, 0) };
    }
}
