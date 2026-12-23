using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml;
using System.Xml.Linq;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Gui
{
    /// <summary>
    /// The tool's log reader: its own log, Setup's setupact.log and setuperr.log and SetupDiag's result, as rows a person can
    /// read. Problems are marked and counted, the first error is a click away, error codes are explained in words, a search
    /// narrows the rows, and a log that's still being written is followed. Notepad stays one click away for the raw file.
    /// </summary>
    internal sealed class LogWindow : Window
    {
        /// <summary>A big Setup log is read from its end: what matters for a failure is there.</summary>
        private const long MaxRead = 16L * 1024 * 1024;

        /// <summary>A row as the list binds it.</summary>
        public sealed class Row
        {
            public LogEntry Entry { get; set; }
            public string Time { get; set; }
            public Brush Dot { get; set; }
            public string Level { get; set; }
            public Brush Tint { get; set; }
            public string Source { get; set; }
            public string Text { get; set; }
        }

        private static readonly Brush ErrorDot = Frozen("#C4001A"), WarningDot = Frozen("#C77700"), StepDot = Frozen("#0063D1"),
            InfoDot = Frozen("#AEAEB2"), DetailDot = Frozen("#D1D1D6"), ErrorTint = Frozen("#FDEFF1"), WarningTint = Frozen("#FFF6E8");

        private readonly ComboBox _pick = new ComboBox { Width = 260, Height = 26, VerticalContentAlignment = VerticalAlignment.Center, DisplayMemberPath = "Key" };
        private readonly RadioButton _all, _problems;
        private readonly CheckBox _details;
        private readonly TextBox _search;
        private readonly TextBlock _summary = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        private readonly Button _firstError;
        private readonly TextBlock _note;
        private readonly ListView _list = new ListView { BorderThickness = new Thickness(0), SelectionMode = SelectionMode.Extended, Background = Brushes.Transparent };
        private readonly GridView _gridView = new GridView { AllowsColumnReorder = false };
        private readonly GridViewColumn _colTime;
        private readonly GridViewColumn _colLevel;
        private readonly GridViewColumn _colSource;
        private readonly GridViewColumn _colMessage;
        private bool _fittingColumns;
        private bool _userResizedMessage;
        private readonly TextBox _detail = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0), Background = Brushes.Transparent, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        private readonly TextBlock _where;
        private readonly TextBlock _meaning;
        private readonly DispatcherTimer _follow = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };

        private List<LogEntry> _entries = new List<LogEntry>();
        private string _path;
        private long _length = -1;
        private DateTime _written;
        private bool _loading;
        private int _loadVersion;

        public static void Open(Window owner, string title, IList<KeyValuePair<string, string>> logs, string select)
        {
            var existing = logs.Where(l => File.Exists(l.Value)).ToList();
            if (existing.Count == 0)
            {
                SheetWindow.Ask(owner, "No logs yet", "Nothing has been logged here yet. Logs appear once a check, an upgrade or a build has run.", "OK",
                    glyph: (ImageSource)Application.Current.FindResource("GlyphInfo"), cancel: null);
                return;
            }
            // Show activates the reader once. An owned WPF window would stay above the main window.
            new LogWindow(title, existing, select) { Icon = owner.Icon }.Show();
        }

        private LogWindow(string title, List<KeyValuePair<string, string>> logs, string select)
        {
            Title = title;
            Width = 1080;
            Height = 720;
            MinWidth = 720;
            MinHeight = 420;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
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

            _all = new RadioButton { Style = StyleOf("Segment"), GroupName = "LogShow", Content = "All", IsChecked = true };
            _problems = new RadioButton { Style = StyleOf("Segment"), GroupName = "LogShow", Content = "Problems" };
            _details = new CheckBox { Style = StyleOf("Switch"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
            AutomationName(_details, "Show technical details");
            _search = new TextBox { Style = StyleOf("Field"), Width = 220, VerticalContentAlignment = VerticalAlignment.Center };
            AutomationName(_search, "Search the log");
            _firstError = new Button { Style = StyleOf("BtnLink"), Content = "Go to the first error", Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            _note = new TextBlock { Style = StyleOf("Sub"), Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
            _where = new TextBlock { Style = StyleOf("Sub"), Margin = new Thickness(0, 0, 0, 6) };
            _meaning = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };

            _colTime = new GridViewColumn
            {
                Header = "Time",
                Width = 76,
                CellTemplate = CellTemplate("<TextBlock Text='{Binding Time}' Foreground='#6E6E73' FontFamily='{DynamicResource MonoFont}' TextTrimming='CharacterEllipsis' VerticalAlignment='Center' Margin='4,0'/>"),
            };
            _colLevel = new GridViewColumn
            {
                Header = "Level",
                Width = 72,
                CellTemplate = CellTemplate("<StackPanel Orientation='Horizontal' VerticalAlignment='Center' Margin='4,0'><Ellipse Width='8' Height='8' Fill='{Binding Dot}' VerticalAlignment='Center'/><TextBlock Text='{Binding Level}' Foreground='#6E6E73' Margin='6,0,0,0' TextTrimming='CharacterEllipsis' VerticalAlignment='Center'/></StackPanel>"),
            };
            _colSource = new GridViewColumn
            {
                Header = "Source",
                Width = 110,
                CellTemplate = CellTemplate("<TextBlock Text='{Binding Source}' Foreground='#6E6E73' TextTrimming='CharacterEllipsis' VerticalAlignment='Center' Margin='4,0'/>"),
            };
            _colMessage = new GridViewColumn
            {
                Header = "Message",
                Width = 720,
                CellTemplate = CellTemplate("<TextBlock Text='{Binding Text}' TextTrimming='CharacterEllipsis' VerticalAlignment='Center' Margin='4,0'/>"),
            };
            _gridView.Columns.Add(_colTime);
            _gridView.Columns.Add(_colLevel);
            _gridView.Columns.Add(_colMessage);
            _gridView.ColumnHeaderContainerStyle = HeaderStyle();
            _list.View = _gridView;
            _list.ItemContainerStyle = RowItemStyle();
            VirtualizingPanel.SetIsVirtualizing(_list, true);
            VirtualizingPanel.SetVirtualizationMode(_list, VirtualizationMode.Recycling);
            ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Auto);
            _list.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            ((INotifyPropertyChanged)_colMessage).PropertyChanged += (s, e) =>
            {
                if (!_fittingColumns && e.PropertyName == nameof(GridViewColumn.Width))
                    _userResizedMessage = true;
            };
            _list.Loaded += (s, e) => FitMessageColumn();
            _list.SizeChanged += (s, e) => FitMessageColumn();

            Content = Layout();

            TextSearch.SetTextPath(_pick, "Key");
            _pick.ItemsSource = logs;
            _pick.SelectedIndex = Math.Max(0, logs.FindIndex(l => string.Equals(l.Value, select, StringComparison.OrdinalIgnoreCase)));
            _pick.SelectionChanged += (s, e) =>
            {
                _userResizedMessage = false;
                Load(scrollToEnd: true);
            };
            _all.Checked += (s, e) => Filter();
            _problems.Checked += (s, e) => Filter();
            _details.Click += (s, e) => Filter();
            _search.TextChanged += (s, e) => Filter();
            _firstError.Click += (s, e) => GoToFirstError();
            _list.SelectionChanged += (s, e) => ShowSelected();
            _follow.Tick += (s, e) => FollowFile();
            Loaded += (s, e) => Load(scrollToEnd: true);
            Closed += (s, e) => _follow.Stop();
            PreviewKeyDown += OnKey;
            _follow.Start();
        }

        private UIElement Layout()
        {
            var copy = MakeButton("Copy", (s, e) => Copy());
            var explorer = MakeButton("Show in Folder", (s, e) => ShowInFolder());
            var notepad = MakeButton("Open in Notepad", (s, e) => OpenRaw());
            var header = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            foreach (var b in new[] { copy, explorer, notepad }) actions.Children.Add(b);
            DockPanel.SetDock(actions, Dock.Right);
            header.Children.Add(actions);
            header.Children.Add(new TextBlock { Text = "Log", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            header.Children.Add(_pick);

            var show = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            show.Children.Add(new Border { Background = (Brush)FindResource("Pill"), CornerRadius = new CornerRadius(7), Padding = new Thickness(2), Child = Pair(_all, _problems) });
            show.Children.Add(new TextBlock { Text = "Technical details", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(18, 0, 0, 0) });
            show.Children.Add(_details);
            var search = new StackPanel { Orientation = Orientation.Horizontal };
            search.Children.Add(new TextBlock { Text = "Find", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            search.Children.Add(_search);
            var filters = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            DockPanel.SetDock(search, Dock.Right);
            filters.Children.Add(search);
            filters.Children.Add(show);

            var summary = new DockPanel();
            DockPanel.SetDock(_firstError, Dock.Right);
            summary.Children.Add(_firstError);
            summary.Children.Add(_summary);
            var summaryBox = new Border { Style = StyleOf("Group"), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 0, 0, 10),
                Child = new StackPanel { Children = { summary, _note } } };

            var listBox = new Border { Style = StyleOf("Group"), Padding = new Thickness(0), ClipToBounds = true, Child = _list };
            var splitter = new GridSplitter
            {
                Height = 8,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center,
                ResizeDirection = GridResizeDirection.Rows,
                Background = Brushes.Transparent,
                Cursor = Cursors.SizeNS,
            };
            var detailBox = new Border { Style = StyleOf("Group"), Padding = new Thickness(14, 10, 14, 10),
                Child = new DockPanel { Children = { Docked(_where, Dock.Top), Docked(_meaning, Dock.Bottom), _detail } } };

            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 140 });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(170), MinHeight = 90 });
            grid.Children.Add(listBox);
            Grid.SetRow(splitter, 1);
            grid.Children.Add(splitter);
            Grid.SetRow(detailBox, 2);
            grid.Children.Add(detailBox);

            var root = new DockPanel { Margin = new Thickness(20, 16, 20, 16) };
            foreach (var top in new UIElement[] { header, filters, summaryBox }) root.Children.Add(Docked(top, Dock.Top));
            root.Children.Add(grid);
            return root;
        }

        /// <summary>Reads the chosen log (its end when it's big) off the window's thread, then shows it.</summary>
        private async void Load(bool scrollToEnd)
        {
            if (!(_pick.SelectedItem is KeyValuePair<string, string> log)) return;
            int version = ++_loadVersion;
            _loading = true;
            var path = log.Value;
            _summary.Text = "Reading…";
            try
            {
                var read = await Task.Run(() => Read(path));
                if (version != _loadVersion || !(_pick.SelectedItem is KeyValuePair<string, string> still) || still.Value != path) return;
                _path = path;
                _entries = read.Entries;
                _length = read.Length;
                _written = read.Written;
                _note.Text = read.Note ?? "";
                _note.Visibility = read.Note == null ? Visibility.Collapsed : Visibility.Visible;
                UpdateSourceColumn();
                Filter();
                FitMessageColumn();
                if (scrollToEnd && _list.Items.Count > 0) _list.ScrollIntoView(_list.Items[_list.Items.Count - 1]);
            }
            finally
            {
                if (version == _loadVersion) _loading = false;
            }
        }

        private sealed class ReadResult
        {
            public List<LogEntry> Entries { get; set; }
            public long Length { get; set; }
            public DateTime Written { get; set; }
            public string Note { get; set; }
        }

        private static ReadResult Read(string path)
        {
            var info = new FileInfo(path);
            try
            {
                if (path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                    return new ReadResult { Entries = XmlEntries(path), Length = info.Length, Written = info.LastWriteTimeUtc };
                string note = null;
                var lines = new List<string>();
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (stream.Length > MaxRead)
                    {
                        stream.Seek(-MaxRead, SeekOrigin.End);
                        note = $"Showing the last {MaxRead / 1024 / 1024} MB of {stream.Length / 1024 / 1024} MB: where a failure is. Open in Notepad for all of it.";
                    }
                    using (var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                    {
                        if (note != null) reader.ReadLine();
                        string line;
                        while ((line = reader.ReadLine()) != null) lines.Add(line);
                    }
                }
                return new ReadResult { Entries = LogLines.Parse(lines), Length = info.Length, Written = info.LastWriteTimeUtc, Note = note };
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is XmlException)
            {
                return new ReadResult
                {
                    Entries = new List<LogEntry> { new LogEntry { Level = LogLevel.Error, Message = $"This log can't be read: {ex.Message}" } },
                    Length = -1,
                };
            }
        }

        /// <summary>SetupDiag's result as rows: what failed, where, and the log line that shows it.</summary>
        private static List<LogEntry> XmlEntries(string path)
        {
            var doc = XDocument.Load(path);
            var problems = new[] { "ProfileName", "FailureData", "FailureDetails", "LogErrorLine", "Remediation" };
            return doc.Descendants().Where(e => !e.HasElements && !string.IsNullOrWhiteSpace(e.Value))
                .Select(e => new LogEntry
                {
                    Level = problems.Contains(e.Name.LocalName) ? LogLevel.Error : LogLevel.Info,
                    Source = e.Name.LocalName,
                    Message = e.Value.Trim(),
                }).ToList();
        }

        /// <summary>A log still being written (a run in progress) is checked off the UI thread and tailed incrementally when it only grew.</summary>
        private async void FollowFile()
        {
            if (_path == null || _loading || !IsVisible) return;
            var path = _path;
            var knownLength = _length;
            var knownWritten = _written;
            var isXml = path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase);
            int version = _loadVersion;
            _loading = true;
            try
            {
                var stat = await Task.Run(() =>
                {
                    try
                    {
                        var info = new FileInfo(path);
                        return info.Exists ? new { info.Length, info.LastWriteTimeUtc } : null;
                    }
                    catch (IOException)
                    {
                        return null;
                    }
                });
                if (version != _loadVersion || _path != path || !IsVisible) return;
                if (stat == null || (stat.Length == knownLength && stat.LastWriteTimeUtc == knownWritten)) return;
                if (isXml || knownLength < 0 || stat.Length < knownLength || !string.IsNullOrEmpty(_note.Text))
                {
                    _loading = false;
                    Load(scrollToEnd: AtEnd());
                    return;
                }
                int baseLine = _entries.Count;
                var tail = await Task.Run(() => ReadTail(path, knownLength, baseLine));
                if (version != _loadVersion || _path != path || !IsVisible) return;
                if (tail == null)
                {
                    _loading = false;
                    Load(scrollToEnd: AtEnd());
                    return;
                }
                bool atEnd = AtEnd();
                if (tail.Entries.Count > 0) _entries.AddRange(tail.Entries);
                _length = tail.Length;
                _written = tail.Written;
                UpdateSourceColumn();
                Filter();
                FitMessageColumn();
                if (atEnd && _list.Items.Count > 0) _list.ScrollIntoView(_list.Items[_list.Items.Count - 1]);
            }
            finally
            {
                if (version == _loadVersion) _loading = false;
            }
        }

        private static ReadResult ReadTail(string path, long fromOffset, int existingCount)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length < fromOffset) return null;
                var lines = new List<string>();
                long newLength = info.Length;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    stream.Seek(fromOffset, SeekOrigin.Begin);
                    using (var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false))
                    {
                        string line;
                        while ((line = reader.ReadLine()) != null) lines.Add(line);
                    }
                    newLength = stream.Position;
                }
                var parsed = LogLines.Parse(lines);
                for (int i = 0; i < parsed.Count; i++) parsed[i].Line += existingCount;
                return new ReadResult { Entries = parsed, Length = newLength, Written = info.LastWriteTimeUtc };
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return null;
            }
        }

        private bool AtEnd()
        {
            var viewer = FindScrollViewer(_list);
            return viewer == null || viewer.VerticalOffset >= viewer.ScrollableHeight - 1;
        }

        private void Filter()
        {
            if (_entries == null) return;
            bool problemsOnly = _problems.IsChecked == true, details = _details.IsChecked == true;
            var find = _search.Text.Trim();
            var shown = _entries.Where(e =>
                    (!problemsOnly || e.Level >= LogLevel.Warning)
                    && (details || problemsOnly || e.Level != LogLevel.Detail)
                    && (find.Length == 0 || e.Message.IndexOf(find, StringComparison.OrdinalIgnoreCase) >= 0 || e.Source.IndexOf(find, StringComparison.OrdinalIgnoreCase) >= 0))
                .Select(ToRow).ToList();
            _list.ItemsSource = shown;

            int errors = _entries.Count(e => e.Level == LogLevel.Error), warnings = _entries.Count(e => e.Level == LogLevel.Warning);
            var result = _entries.LastOrDefault(e => e.Message.StartsWith("Result: ", StringComparison.Ordinal));
            var parts = new List<string>();
            if (result != null) parts.Add(result.Message);
            parts.Add(errors == 0 && warnings == 0 ? "No problems in this log"
                : $"{Count(errors, "error")} · {Count(warnings, "warning")}" + (_entries.FirstOrDefault(e => e.Level == LogLevel.Error)?.Time is DateTime first ? $" · first error at {first:HH:mm:ss}" : ""));
            if (find.Length > 0) parts.Add($"{Count(shown.Count, "line")} with \"{find}\"");
            _summary.Text = string.Join("   ·   ", parts);
            _summary.Foreground = errors > 0 ? (Brush)FindResource("Destructive") : (Brush)FindResource("Label");
            _firstError.Visibility = errors > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_list.SelectedItem == null) ShowSelected();
        }

        private static string Count(int n, string what) => n == 1 ? $"1 {what}" : $"{n} {what}s";

        private Row ToRow(LogEntry e) => new Row
        {
            Entry = e,
            Time = e.Time?.ToString("HH:mm:ss") ?? "",
            Dot = e.Level == LogLevel.Error ? ErrorDot : e.Level == LogLevel.Warning ? WarningDot : e.Level == LogLevel.Step ? StepDot : e.Level == LogLevel.Detail ? DetailDot : InfoDot,
            Level = e.Level == LogLevel.Error ? "Error" : e.Level == LogLevel.Warning ? "Warn" : e.Level == LogLevel.Step ? "Step" : e.Level == LogLevel.Detail ? "Detail" : "Info",
            Tint = e.Level == LogLevel.Error ? ErrorTint : e.Level == LogLevel.Warning ? WarningTint : Brushes.Transparent,
            Source = e.Source,
            Text = e.Message.Split('\n')[0].TrimEnd('\r'),
        };

        private void UpdateSourceColumn()
        {
            bool hasSource = _entries != null && _entries.Any(e => !string.IsNullOrEmpty(e.Source));
            bool shown = _gridView.Columns.Contains(_colSource);
            if (hasSource && !shown)
            {
                if (double.IsNaN(_colSource.Width) || _colSource.Width <= 0) _colSource.Width = 110;
                int msgIndex = _gridView.Columns.IndexOf(_colMessage);
                _gridView.Columns.Insert(msgIndex >= 0 ? msgIndex : _gridView.Columns.Count, _colSource);
            }
            else if (!hasSource && shown)
            {
                _gridView.Columns.Remove(_colSource);
            }
        }

        private void FitMessageColumn()
        {
            if (_userResizedMessage || _list.ActualWidth <= 0) return;
            double otherWidth = _gridView.Columns
                .Where(c => !ReferenceEquals(c, _colMessage))
                .Sum(c => double.IsNaN(c.Width) ? c.ActualWidth : c.Width);
            double target = Math.Max(220, Math.Floor(_list.ActualWidth - otherWidth - 26));
            if (double.IsNaN(_colMessage.Width) || Math.Abs(_colMessage.Width - target) >= 1)
            {
                _fittingColumns = true;
                try { _colMessage.Width = target; }
                finally { _fittingColumns = false; }
            }
        }

        private void GoToFirstError()
        {
            // Problems may be hidden by the search: the first error is shown with everything else again.
            if (_search.Text.Length > 0) _search.Text = "";
            var row = (_list.ItemsSource as List<Row>)?.FirstOrDefault(r => r.Entry.Level == LogLevel.Error);
            if (row == null) return;
            _list.SelectedItem = row;
            _list.ScrollIntoView(row);
            _list.Focus();
        }

        /// <summary>The selected row in full, where it is in the file, and what its error codes mean.</summary>
        private void ShowSelected()
        {
            if (!(_list.SelectedItem is Row row))
            {
                _where.Text = "";
                _detail.Text = "Select a line to read it in full.";
                _meaning.Text = "";
                return;
            }
            var e = row.Entry;
            _where.Text = string.Join(" · ", new[]
            {
                e.Line > 0 ? $"Line {e.Line}" : null,
                e.Time?.ToString("yyyy-MM-dd HH:mm:ss"),
                e.Level.ToString(),
                e.Source.Length > 0 ? e.Source : null,
            }.Where(p => p != null));
            _detail.Text = e.Message;
            var meanings = LogLines.Codes(e.Message).Select(c => Explain(c, e.Message)).Where(m => m != null).ToList();
            _meaning.Text = meanings.Count == 0 ? "" : "What it means:  " + string.Join("   ·   ", meanings);
        }

        /// <summary>
        /// An error code in words: Setup's own codes as the tool names them, Windows' from Windows itself. A small number on a
        /// line that isn't about Setup is some program's own exit code (chkdsk's 7 isn't Setup's 7): it isn't explained.
        /// </summary>
        private static string Explain(uint code, string line)
        {
            bool setupLine = line.IndexOf("Setup", StringComparison.OrdinalIgnoreCase) >= 0;
            if (code < 0x10000 && !setupLine) return null;
            var setup = SetupExitCodes.Describe(unchecked((int)code), false);
            if ((setupLine || (code & 0xFFFF0000) == 0xC1900000) && setup.Title != "Setup failed" && !setup.Success) return $"0x{code:X8}: {setup.Title}";
            int win32 = (code & 0xFFFF0000) == 0x80070000 ? (int)(code & 0xFFFF) : unchecked((int)code);
            var text = new Win32Exception(win32).Message;
            return text.StartsWith("Unknown error", StringComparison.OrdinalIgnoreCase) ? null : $"0x{code:X8}: {text.TrimEnd('.', ' ', '\r', '\n')}";
        }

        private void Copy()
        {
            var rows = _list.SelectedItems.Cast<Row>().OrderBy(r => r.Entry.Line).ToList();
            if (rows.Count == 0) rows = (_list.ItemsSource as List<Row>) ?? new List<Row>();
            var text = string.Join(Environment.NewLine, rows.Select(r =>
                $"{r.Entry.Time:yyyy-MM-dd HH:mm:ss} [{r.Entry.Level}]{(r.Entry.Source.Length > 0 ? " " + r.Entry.Source : "")} {r.Entry.Message}"));
            if (text.Length == 0) return;
            try
            {
                Clipboard.SetText(text);
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                // Clipboard temporarily held by another process.
            }
        }

        private void ShowInFolder()
        {
            if (_path == null || !File.Exists(_path)) return;
            try { Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + _path + "\"") { UseShellExecute = false }); }
            catch (Exception ex) when (ex is Win32Exception || ex is IOException || ex is InvalidOperationException) { }
        }

        private void OpenRaw()
        {
            if (_path == null || !File.Exists(_path)) return;
            try { Process.Start(new ProcessStartInfo("notepad.exe", "\"" + _path + "\"") { UseShellExecute = false }); }
            catch (Exception ex) when (ex is Win32Exception || ex is IOException || ex is InvalidOperationException) { }
        }

        private void OnKey(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                _search.Focus();
                _search.SelectAll();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                if (_search.Text.Length > 0) _search.Text = "";
                else Close();
                e.Handled = true;
            }
            else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && _list.IsKeyboardFocusWithin)
            {
                Copy();
                e.Handled = true;
            }
        }

        private static DataTemplate CellTemplate(string innerXaml) => (DataTemplate)XamlReader.Parse(
            "<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'>" + innerXaml + "</DataTemplate>");

        private static Style HeaderStyle() => (Style)XamlReader.Parse(@"
<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='GridViewColumnHeader'>
  <Setter Property='HorizontalContentAlignment' Value='Left'/>
  <Setter Property='VerticalContentAlignment' Value='Center'/>
  <Setter Property='FontSize' Value='11'/>
  <Setter Property='FontWeight' Value='SemiBold'/>
  <Setter Property='Foreground' Value='#6E6E73'/>
  <Setter Property='Padding' Value='8,6'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='GridViewColumnHeader'>
        <Grid SnapsToDevicePixels='True'>
          <Border x:Name='Bg' Background='#F5F5F7' BorderBrush='#E5E5EA' BorderThickness='0,0,1,1'>
            <ContentPresenter Margin='{TemplateBinding Padding}'
                              HorizontalAlignment='{TemplateBinding HorizontalContentAlignment}'
                              VerticalAlignment='{TemplateBinding VerticalContentAlignment}'
                              RecognizesAccessKey='True'/>
          </Border>
          <Thumb x:Name='PART_HeaderGripper' Width='8' HorizontalAlignment='Right' Margin='0,0,-4,0' Cursor='SizeWE'>
            <Thumb.Template>
              <ControlTemplate TargetType='Thumb'>
                <Border Background='Transparent'/>
              </ControlTemplate>
            </Thumb.Template>
          </Thumb>
        </Grid>
        <ControlTemplate.Triggers>
          <Trigger Property='IsMouseOver' Value='True'>
            <Setter TargetName='Bg' Property='Background' Value='#ECECF0'/>
          </Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>");

        private static Style RowItemStyle() => (Style)XamlReader.Parse(@"
<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='ListViewItem'>
  <Setter Property='HorizontalContentAlignment' Value='Stretch'/>
  <Setter Property='VerticalContentAlignment' Value='Center'/>
  <Setter Property='Padding' Value='0,3'/>
  <Setter Property='Margin' Value='0'/>
  <Setter Property='BorderThickness' Value='0'/>
  <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
  <Setter Property='Background' Value='{Binding Tint}'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='ListViewItem'>
        <Border x:Name='RowBg' Background='{TemplateBinding Background}' Padding='{TemplateBinding Padding}' SnapsToDevicePixels='True'>
          <GridViewRowPresenter VerticalAlignment='Center'/>
        </Border>
        <ControlTemplate.Triggers>
          <Trigger Property='IsMouseOver' Value='True'>
            <Setter TargetName='RowBg' Property='Background' Value='#F5F5F7'/>
          </Trigger>
          <Trigger Property='IsSelected' Value='True'>
            <Setter TargetName='RowBg' Property='Background' Value='#EAF2FF'/>
          </Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>");

        private Button MakeButton(string text, RoutedEventHandler click)
        {
            var b = new Button { Style = StyleOf("Btn"), Content = text, Margin = new Thickness(8, 0, 0, 0) };
            b.Click += click;
            return b;
        }

        private static StackPanel Pair(UIElement a, UIElement b)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(a);
            panel.Children.Add(b);
            return panel;
        }

        private static UIElement Docked(UIElement element, Dock dock)
        {
            DockPanel.SetDock(element, dock);
            return element;
        }

        private static void AutomationName(DependencyObject element, string name) =>
            System.Windows.Automation.AutomationProperties.SetName(element, name);

        private Style StyleOf(string key) => (Style)FindResource(key);

        private static Brush Frozen(string color)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
            brush.Freeze();
            return brush;
        }

        private static ScrollViewer FindScrollViewer(DependencyObject parent)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is ScrollViewer viewer) return viewer;
                var found = FindScrollViewer(child);
                if (found != null) return found;
            }
            return null;
        }
    }
}
