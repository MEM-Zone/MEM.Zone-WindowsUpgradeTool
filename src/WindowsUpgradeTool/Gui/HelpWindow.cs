using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Gui
{
    /// <summary>
    /// The built-in help: topics by page on the left with a search, the topic on the right in plain language, with numbered
    /// steps, tips, the words explained, Show Me (the window's own controls pointed at, one by one) and drawn examples of
    /// what only shows at certain times. One window, beside the tool, so it can be read while working.
    /// </summary>
    internal sealed class HelpWindow : Window
    {
        private static HelpWindow _open;

        private readonly MainWindow _main;
        private readonly TextBox _search;
        private readonly ListBox _list = new ListBox { BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(6, 0, 6, 8) };
        private readonly StackPanel _body = new StackPanel { Margin = new Thickness(36, 28, 36, 36), MaxWidth = 720, HorizontalAlignment = HorizontalAlignment.Left };
        private readonly ScrollViewer _scroll;
        private HelpTopic _shown;

        /// <summary>Opens the help at <paramref name="topicId"/>, or brings the open one forward and shows that topic.</summary>
        public static void Open(MainWindow owner, string topicId)
        {
            var topic = HelpContent.For(topicId);
            if (_open != null)
            {
                if (!_open.IsVisible) _open.Show();
                if (_open.WindowState == WindowState.Minimized) _open.WindowState = WindowState.Normal;
                _open.Select(topic);
                _open.Activate();
                return;
            }
            _open = new HelpWindow(owner, topic) { Owner = owner, Icon = owner.Icon };
            _open.Closed += (s, e) => _open = null;
            _open.Show();
        }

        private HelpWindow(MainWindow main, HelpTopic first)
        {
            _main = main;
            Title = Branding.Current.Tool + " Help";
            Width = 1040;
            Height = 720;
            MinWidth = 760;
            MinHeight = 460;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = (Brush)FindResource("Content");
            FontFamily = new FontFamily("Segoe UI");
            FontSize = 13;
            UseLayoutRounding = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
            TextOptions.SetTextRenderingMode(this, TextRenderingMode.ClearType);
            TextOptions.SetTextHintingMode(this, TextHintingMode.Fixed);
            RenderOptions.SetClearTypeHint(this, ClearTypeHint.Enabled);
            FocusCues.Track(this);
            SwitchRows.Track(this);

            _search = new TextBox { Style = StyleOf("Field"), Margin = new Thickness(12, 4, 12, 10) };
            AutomationProperties.SetName(_search, "Search the help");
            _search.TextChanged += (s, e) => Fill();
            _list.SelectionChanged += (s, e) =>
            {
                if (_list.SelectedItem is ListBoxItem item && item.Tag is HelpTopic topic && topic != _shown) Render(topic);
            };
            _scroll = new ScrollViewer { Style = StyleOf("PageScroll"), Content = _body };
            // Titles wrap and summaries trim to the list's width, as in the log reader.
            ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
            _list.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            Content = Layout();
            PreviewKeyDown += OnKey;
            Fill();
            Select(first);
        }

        private UIElement Layout()
        {
            var searchLabel = new TextBlock { Text = "Search", Style = StyleOf("Sub"), Margin = new Thickness(14, 16, 12, 4) };
            var left = new DockPanel();
            DockPanel.SetDock(searchLabel, Dock.Top);
            DockPanel.SetDock(_search, Dock.Top);
            var support = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(14, 10, 12, 14) };
            BrandingLook.ShowContacts(support, Branding.Current);
            DockPanel.SetDock(support, Dock.Bottom);
            left.Children.Add(searchLabel);
            left.Children.Add(_search);
            left.Children.Add(support);
            left.Children.Add(_list);
            var sidebar = new Border { Background = (Brush)FindResource("Sidebar"), BorderBrush = (Brush)FindResource("SidebarBorder"), BorderThickness = new Thickness(0, 0, 1, 0), Child = left };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(290) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.Children.Add(sidebar);
            Grid.SetColumn(_scroll, 1);
            grid.Children.Add(_scroll);
            return grid;
        }

        private void OnKey(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                _search.Focus();
                _search.SelectAll();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape && _search.IsKeyboardFocused && _search.Text.Length > 0)
            {
                _search.Clear();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
        }

        #region The topic list

        /// <summary>The topics the search matches, under their sections.</summary>
        private void Fill()
        {
            var topics = HelpContent.Search(_search.Text);
            _list.Items.Clear();
            foreach (var section in HelpContent.Sections)
            {
                var inSection = topics.Where(t => t.Section == section).ToList();
                if (inSection.Count == 0) continue;
                _list.Items.Add(new ListBoxItem
                {
                    Content = new TextBlock { Text = section, Style = StyleOf("SidebarHeader") },
                    IsEnabled = false,
                    Focusable = false,
                });
                foreach (var topic in inSection) _list.Items.Add(TopicItem(topic));
            }
            if (topics.Count == 0)
                _list.Items.Add(new ListBoxItem { Content = new TextBlock { Text = "Nothing found. Try other words.", Style = StyleOf("Sub"), Margin = new Thickness(8) }, IsEnabled = false });
            var current = _list.Items.OfType<ListBoxItem>().FirstOrDefault(i => i.Tag == _shown);
            if (current != null) _list.SelectedItem = current;
        }

        private ListBoxItem TopicItem(HelpTopic topic)
        {
            var panel = new StackPanel { Margin = new Thickness(2, 3, 2, 3) };
            panel.Children.Add(new TextBlock { Text = topic.Title, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(new TextBlock { Text = topic.Summary, Style = StyleOf("Sub"), TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis });
            var item = new ListBoxItem { Content = panel, Tag = topic, Padding = new Thickness(8, 4, 8, 4) };
            AutomationProperties.SetName(item, topic.Title);
            return item;
        }

        private void Select(HelpTopic topic)
        {
            var item = _list.Items.OfType<ListBoxItem>().FirstOrDefault(i => i.Tag == topic);
            if (item == null && _search.Text.Length > 0)
            {
                // A topic the search hides: the search goes, the topic shows.
                _search.Text = "";
                item = _list.Items.OfType<ListBoxItem>().FirstOrDefault(i => i.Tag == topic);
            }
            Render(topic);
            if (item != null)
            {
                _list.SelectedItem = item;
                item.BringIntoView();
            }
        }

        #endregion

        #region A topic

        private void Render(HelpTopic topic)
        {
            _shown = topic;
            _body.Children.Clear();
            _body.Children.Add(new TextBlock { Text = topic.Section.ToUpperInvariant(), Style = StyleOf("Sub"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
            _body.Children.Add(new TextBlock { Text = topic.Title, Style = StyleOf("Title1"), TextWrapping = TextWrapping.Wrap });
            _body.Children.Add(new TextBlock
            {
                Text = topic.Summary, FontSize = 15, Foreground = (Brush)FindResource("Secondary"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 18),
            });
            if (topic.Tour.Length > 0)
            {
                var showMe = new Button { Style = StyleOf("BtnDefault"), Content = "Show Me", Height = 32, MinWidth = 110, HorizontalAlignment = HorizontalAlignment.Left };
                AutomationProperties.SetName(showMe, "Show me in the window: " + topic.Title);
                showMe.Click += (s, e) => ShowMe(topic);
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 20) };
                row.Children.Add(showMe);
                row.Children.Add(new TextBlock
                {
                    Text = "Points at the real buttons in the window, one at a time. Esc stops.", Style = StyleOf("Sub"),
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0),
                });
                _body.Children.Add(row);
            }
            foreach (var block in topic.Blocks) _body.Children.Add(Block(block));
            var related = topic.Related.Select(HelpContent.For).Where(t => t != topic).Distinct().ToList();
            if (related.Count > 0)
            {
                _body.Children.Add(new TextBlock { Text = "See Also", Style = StyleOf("SectionHeader"), Margin = new Thickness(0, 18, 0, 6) });
                foreach (var other in related)
                {
                    var link = new Button { Style = StyleOf("BtnLink"), Content = other.Title, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 2, 0, 2) };
                    link.Click += (s, e) => Select(other);
                    _body.Children.Add(link);
                }
            }
            _scroll.ScrollToTop();
        }

        private void ShowMe(HelpTopic topic)
        {
            // The help stands in front of what Show Me points at: it steps aside until the tour ends.
            Hide();
            _main.StartTour(topic.Tour, () =>
            {
                Show();
                Activate();
            });
        }

        private UIElement Block(HelpBlock block)
        {
            switch (block.Kind)
            {
                case HelpKind.Steps: return Steps(block.Items);
                case HelpKind.Tip: return Callout("GlyphInfo", "Information", "Info", block.Text);
                case HelpKind.Caution: return Callout("GlyphWarning", "Warning", "WarningTint", block.Text);
                case HelpKind.Example: return ExampleBox(block);
                case HelpKind.Terms: return Terms(block.Items);
                default: return Paragraph(block.Text);
            }
        }

        private TextBlock Paragraph(string text, double bottom = 12)
        {
            var paragraph = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 14, LineHeight = 21, Margin = new Thickness(0, 0, 0, bottom) };
            AddInlines(paragraph.Inlines, text);
            return paragraph;
        }

        /// <summary>"[Upgrade Now…]" is the window's button: in bold, without the brackets.</summary>
        private static void AddInlines(InlineCollection inlines, string text)
        {
            int at = 0;
            foreach (Match label in Regex.Matches(text ?? "", @"\[([^\]]+)\]"))
            {
                if (label.Index > at) inlines.Add(new Run(text.Substring(at, label.Index - at)));
                inlines.Add(new Bold(new Run(label.Groups[1].Value)));
                at = label.Index + label.Length;
            }
            if (at < (text ?? "").Length) inlines.Add(new Run(text.Substring(at)));
        }

        private UIElement Steps(string[] items)
        {
            var list = new StackPanel { Margin = new Thickness(0, 2, 0, 14) };
            for (int i = 0; i < items.Length; i++)
            {
                var number = new Border
                {
                    Width = 22, Height = 22, CornerRadius = new CornerRadius(11), Background = (Brush)FindResource("AccentText"), Margin = new Thickness(0, 0, 12, 0),
                    VerticalAlignment = VerticalAlignment.Top,
                    Child = new TextBlock { Text = (i + 1).ToString(), Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
                };
                var row = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
                DockPanel.SetDock(number, Dock.Left);
                row.Children.Add(number);
                row.Children.Add(Paragraph(items[i], 0));
                list.Children.Add(row);
            }
            return list;
        }

        private UIElement Callout(string glyph, string glyphName, string tint, string text)
        {
            var icon = new Image { Source = MainWindow.Glyph(glyph), Width = 18, Height = 18, Margin = new Thickness(0, 1, 12, 0), VerticalAlignment = VerticalAlignment.Top };
            AutomationProperties.SetName(icon, glyphName);
            var row = new DockPanel();
            DockPanel.SetDock(icon, Dock.Left);
            row.Children.Add(icon);
            row.Children.Add(Paragraph(text, 0));
            return new Border { Background = (Brush)FindResource(tint), CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 4, 0, 16), Child = row };
        }

        private UIElement Terms(string[] items)
        {
            var grid = new Grid { Margin = new Thickness(0, 4, 0, 12) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(210) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            for (int i = 0; i < items.Length; i++)
            {
                var parts = items[i].Split(new[] { '|' }, 2);
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var term = new TextBlock { Text = parts[0], FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 16, 8), FontSize = 14 };
                var meaning = Paragraph(parts.Length > 1 ? parts[1] : "", 0);
                meaning.Margin = new Thickness(0, 8, 0, 8);
                Grid.SetRow(term, i);
                Grid.SetRow(meaning, i);
                Grid.SetColumn(meaning, 1);
                grid.Children.Add(term);
                grid.Children.Add(meaning);
                if (i > 0)
                {
                    var line = new Border { BorderBrush = (Brush)FindResource("Separator"), BorderThickness = new Thickness(0, 1, 0, 0) };
                    Grid.SetRow(line, i);
                    Grid.SetColumnSpan(line, 2);
                    grid.Children.Add(line);
                }
            }
            return grid;
        }

        #endregion

        #region Examples: what only shows at certain times, drawn with the window's own styles

        private UIElement ExampleBox(HelpBlock block)
        {
            var sample = Example(block.Example);
            // A picture of the window, not the window: nothing in it can be clicked or focused. The command list stays a text
            // box people can scroll and copy from.
            if (block.Example != "commandline")
            {
                sample.IsHitTestVisible = false;
                KeyboardNavigation.SetTabNavigation(sample, KeyboardNavigationMode.None);
            }
            var pill = new Border
            {
                Background = (Brush)FindResource("Info"), CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 1, 8, 1), HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 10),
                Child = new TextBlock { Text = "EXAMPLE", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("Secondary") },
            };
            var panel = new StackPanel();
            panel.Children.Add(pill);
            panel.Children.Add(sample);
            if (!string.IsNullOrEmpty(block.Text)) panel.Children.Add(new TextBlock { Text = block.Text, Style = StyleOf("Sub"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) });
            var box = new Border
            {
                Background = (Brush)FindResource("Sidebar"), CornerRadius = new CornerRadius(10), Padding = new Thickness(16), Margin = new Thickness(0, 4, 0, 18), Child = panel,
            };
            AutomationProperties.SetName(box, "Example: " + block.Text);
            return box;
        }

        private FrameworkElement Example(string key)
        {
            switch (key)
            {
                case "symbols": return SymbolsExample();
                case "progress": return ProgressExample();
                case "confirm": return ConfirmExample();
                case "failed": return FailedExample();
                case "commandline": return CommandLineExample();
                default: return new TextBlock { Text = key };
            }
        }

        private FrameworkElement SymbolsExample()
        {
            var rows = new[]
            {
                new[] { "GlyphPassed", "Passed, done, up to date" },
                new[] { "GlyphWarning", "Worth a look; it doesn't stop anything" },
                new[] { "GlyphProblem", "A problem to fix first, or something that failed" },
                new[] { "GlyphAction", "Something for you to do, such as fixing a problem or restarting" },
                new[] { "GlyphInfo", "Good to know" },
                new[] { "GlyphRunning", "Working on it" },
                new[] { "GlyphWaiting", "Not run yet" },
                new[] { "GlyphReady", "Ready to upgrade" },
                new[] { "GlyphRolledBack", "Went back to the previous Windows" },
                new[] { "GlyphLock", "Locked: no other upgrade until the lock is removed" },
            };
            var list = new StackPanel { Background = Brushes.White };
            foreach (var row in rows)
            {
                var icon = new Image { Source = MainWindow.Glyph(row[0]), Width = 20, Height = 20, Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center };
                if (row[0] == "GlyphRunning") Spin(icon);
                var line = new DockPanel { Margin = new Thickness(14, 9, 14, 9) };
                DockPanel.SetDock(icon, Dock.Left);
                line.Children.Add(icon);
                line.Children.Add(new TextBlock { Text = row[1], VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
                list.Children.Add(new Border { BorderBrush = (Brush)FindResource("Separator"), BorderThickness = new Thickness(0, list.Children.Count == 0 ? 0 : 1, 0, 0), Child = line });
            }
            return Card(list, 0);
        }

        private FrameworkElement ProgressExample()
        {
            var circle = new Image { Source = MainWindow.Glyph("GlyphRunning"), Width = 28, Height = 28, Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Top };
            Spin(circle);
            var cancel = new Button { Style = StyleOf("Btn"), Content = "Cancel", VerticalAlignment = VerticalAlignment.Top };
            var titles = new StackPanel();
            titles.Children.Add(new TextBlock { Text = "Install the updates (4/5)", Style = StyleOf("Title2") });
            titles.Children.Add(new TextBlock { Text = "Step 4 of 5 · Installing 2026-11 Cumulative Update (KB5136493) · part 1 of 2", Style = StyleOf("Sub"), TextTrimming = TextTrimming.CharacterEllipsis });
            var head = new DockPanel();
            DockPanel.SetDock(circle, Dock.Left);
            DockPanel.SetDock(cancel, Dock.Right);
            head.Children.Add(circle);
            head.Children.Add(cancel);
            head.Children.Add(titles);
            var bar = new ProgressBar { Style = StyleOf("Bar"), Value = 27, Margin = new Thickness(0, 12, 0, 0) };
            var foot = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            var log = new Button { Style = StyleOf("BtnLink"), Content = "Open Log" };
            DockPanel.SetDock(log, Dock.Right);
            foot.Children.Add(log);
            foot.Children.Add(new TextBlock { Text = "12 minutes so far · Windows is working · last activity 4 s ago", Style = StyleOf("Sub"), VerticalAlignment = VerticalAlignment.Center });
            var card = new StackPanel();
            card.Children.Add(head);
            card.Children.Add(bar);
            card.Children.Add(foot);

            var steps = new StackPanel { Margin = new Thickness(0, 10, 0, 0), Background = Brushes.White };
            foreach (var step in new[] { new[] { "GlyphPassed", "Get the keys and updates", "0:31" }, new[] { "GlyphPassed", "Prepare the device", "0:42" },
                         new[] { "GlyphRunning", "Install the updates", "12:03" }, new[] { "GlyphWaiting", "Activate ESU", "" } })
            {
                var icon = new Image { Source = MainWindow.Glyph(step[0]), Width = 16, Height = 16, Margin = new Thickness(0, 0, 12, 0) };
                if (step[0] == "GlyphRunning") Spin(icon);
                var row = new DockPanel { Margin = new Thickness(14, 8, 14, 8) };
                var took = new TextBlock { Text = step[2], Style = StyleOf("Sub") };
                DockPanel.SetDock(icon, Dock.Left);
                DockPanel.SetDock(took, Dock.Right);
                row.Children.Add(icon);
                row.Children.Add(took);
                row.Children.Add(new TextBlock { Text = step[1], FontWeight = step[0] == "GlyphRunning" ? FontWeights.SemiBold : FontWeights.Normal });
                steps.Children.Add(new Border { BorderBrush = (Brush)FindResource("Separator"), BorderThickness = new Thickness(0, steps.Children.Count == 0 ? 0 : 1, 0, 0), Child = row });
            }
            var both = new StackPanel();
            both.Children.Add(Card(card, 16));
            both.Children.Add(Card(steps, 0));
            return both;
        }

        private FrameworkElement ConfirmExample()
        {
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = "Upgrade PC-0127 to Windows 10 22H2?", Style = StyleOf("Title2") });
            panel.Children.Add(new TextBlock
            {
                Text = "Nothing changes until you choose Upgrade. Updates and activation follow automatically.", Style = StyleOf("Sub"), TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 12),
            });
            panel.Children.Add(SheetWindow.Facts(new[]
            {
                new KeyValuePair<string, string>("Upgrade", "Windows 10 Enterprise 19044.3803 → Windows 10 Enterprise 22H2"),
                new KeyValuePair<string, string>("Takes about", "An hour or more for Setup, then 2–3 restarts"),
                new KeyValuePair<string, string>("Apps and files", "Stay"),
                new KeyValuePair<string, string>("Security updates", "Year 1–2 keys, activated after the upgrade"),
            }));
            var warn = new Image { Source = MainWindow.Glyph("GlyphWarning"), Width = 16, Height = 16, Margin = new Thickness(0, 1, 10, 0), VerticalAlignment = VerticalAlignment.Top };
            var backup = new DockPanel { Margin = new Thickness(4, 12, 0, 0) };
            DockPanel.SetDock(warn, Dock.Left);
            backup.Children.Add(warn);
            backup.Children.Add(new TextBlock { Text = Flows.UpgradeFlow.BackupReminder, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(backup);
            panel.Children.Add(new ToggleButton { Style = StyleOf("Disclosure"), Content = "Technical Details" });
            panel.Children.Add(new CheckBox { Content = "Restart automatically when Setup is ready", IsChecked = true, Margin = new Thickness(2, 10, 0, 0) });
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
            buttons.Children.Add(new Button { Style = StyleOf("Btn"), Content = "Cancel", MinWidth = 80 });
            buttons.Children.Add(new Button { Style = StyleOf("BtnDefault"), Content = "Upgrade", MinWidth = 80, Margin = new Thickness(10, 0, 0, 0) });
            panel.Children.Add(buttons);
            var sheet = Card(panel, 20);
            sheet.Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 2, Opacity = 0.18 };
            sheet.MaxWidth = 560;
            sheet.HorizontalAlignment = HorizontalAlignment.Left;
            return sheet;
        }

        private FrameworkElement FailedExample()
        {
            var icon = new Image { Source = MainWindow.Glyph("GlyphProblem"), Width = 28, Height = 28, Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Top };
            var done = new Button { Style = StyleOf("Btn"), Content = "Done", VerticalAlignment = VerticalAlignment.Top };
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = "The upgrade didn't finish", Style = StyleOf("Title2") });
            text.Children.Add(new TextBlock
            {
                Text = "Setup stopped with 0x80070522: a required privilege is not held by the client. Windows went back to how it was.", Style = StyleOf("Sub"),
                TextWrapping = TextWrapping.Wrap,
            });
            var logs = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
            logs.Children.Add(new Button { Style = StyleOf("Btn"), Content = "Open Log" });
            logs.Children.Add(new Button { Style = StyleOf("Btn"), Content = "Export Logs…", Margin = new Thickness(10, 0, 0, 0) });
            text.Children.Add(logs);
            var head = new DockPanel();
            DockPanel.SetDock(icon, Dock.Left);
            DockPanel.SetDock(done, Dock.Right);
            head.Children.Add(icon);
            head.Children.Add(done);
            head.Children.Add(text);
            return Card(head, 16);
        }

        private FrameworkElement CommandLineExample() =>
            new TextBox
            {
                Style = StyleOf("LogBox"), Text = CommandLine.Usage, Height = 360, IsReadOnly = true,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            };

        private Border Card(UIElement child, double padding) =>
            new Border
            {
                Background = Brushes.White, BorderBrush = (Brush)FindResource("GroupBorder"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10),
                Padding = new Thickness(padding), Child = child, ClipToBounds = true,
            };

        /// <summary>The working circle turns, as it does in the window; not when Windows is set to show fewer animations.</summary>
        private static void Spin(Image image)
        {
            if (!SystemParameters.ClientAreaAnimation) return;
            var turn = new RotateTransform();
            image.RenderTransformOrigin = new Point(0.5, 0.5);
            image.RenderTransform = turn;
            turn.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.2)) { RepeatBehavior = RepeatBehavior.Forever });
        }

        #endregion

        private Style StyleOf(string key) => (Style)FindResource(key);
    }
}
