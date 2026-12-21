using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Gui
{
    /// <summary>
    /// The help, and Show Me: the window dims, the control a help topic talks about is ringed (the ring pulses), and a
    /// callout beside it says what it does, one stop after the other. It goes to the stop's page when nothing is running,
    /// and says so plainly when the control isn't on screen for this device. It never gets in the way of work: it ends when
    /// a run starts or the restart countdown begins, and clicks don't reach the window while it shows.
    /// </summary>
    internal partial class MainWindow
    {
        private static readonly Brush TourDim = Frozen(Color.FromArgb(0x99, 0x10, 0x10, 0x14));

        private Grid _tourLayer;
        private TourStop[] _tour;
        private int _tourIndex;
        private Action _tourEnded;
        private Page? _tourReturnPage;

        private void InitHelp() =>
            // F1 (Help's own key): the topic for what's on screen.
            CommandBindings.Add(new CommandBinding(ApplicationCommands.Help, (s, e) => OpenHelp(HelpTopicHere())));

        private void BtnHelp_Click(object sender, RoutedEventArgs e) => OpenHelp(HelpTopicHere());

        private void BtnOutcomeHelp_Click(object sender, RoutedEventArgs e) => OpenHelp(FailureTopic());

        /// <summary>What to read after a run that failed, by what ran.</summary>
        private string FailureTopic()
        {
            switch (_runCommand)
            {
                case Command.Esu: return "esu-not-active";
                case Command.PatchIso:
                case Command.UpdateIso:
                case Command.UpdateBoot:
                case Command.WriteIso: return "build";
                case Command.Upgrade:
                case Command.Check:
                case Command.Scan:
                case Command.Repair: return "upgrade-failed";
                case Command.Remote: return Flows.RemoteFlow.Started ? "upgrade-failed" : "remote-connect";
                case Command.Update: return "updates";
                default: return "logs";
            }
        }

        private void OpenHelp(string topic)
        {
            if (_tourLayer != null) return;
            HelpWindow.Open(this, topic);
        }

        /// <summary>What the person is looking at: a running task, a failed one, or the page.</summary>
        private string HelpTopicHere()
        {
            if (RunCard.Visibility == Visibility.Visible)
            {
                if (_busy) return "while-running";
                if (PnlOutcomeLogs.Visibility == Visibility.Visible) return FailureTopic();
            }
            switch (_page)
            {
                case Page.Device: return PnlStatus.Visibility == Visibility.Visible ? "after-upgrade" : "upgrade";
                case Page.Results:
                case Page.DeviceDetail: return "results";
                case Page.ResultsSetup: return "results-location";
                case Page.BuildSetup:
                case Page.BuildRunning: return "build";
                case Page.BuildReady: return "keep-build-current";
                case Page.Esu: return "esu-page";
                case Page.Remote: return "remote";
                case Page.Settings: return "branding";
                case Page.About: return "updates";
                default: return "welcome";
            }
        }

        #region Show Me

        /// <summary>Points at each stop in turn; <paramref name="ended"/> runs once the tour is over, however it ends.</summary>
        internal void StartTour(TourStop[] stops, Action ended)
        {
            EndTour();
            if (stops == null || stops.Length == 0 || !(Content is Grid root))
            {
                ended?.Invoke();
                return;
            }
            _tour = stops;
            _tourIndex = 0;
            _tourEnded = ended;
            _tourReturnPage = _page;
            // A transparent layer over everything: it takes every click and wheel turn, the spotlight's hole included.
            _tourLayer = new Grid { Background = Brushes.Transparent };
            Grid.SetColumnSpan(_tourLayer, Math.Max(1, root.ColumnDefinitions.Count));
            Grid.SetRowSpan(_tourLayer, Math.Max(1, root.RowDefinitions.Count));
            Panel.SetZIndex(_tourLayer, 1000);
            AutomationProperties.SetName(_tourLayer, "Show Me");
            root.Children.Add(_tourLayer);
            PreviewKeyDown += TourKey;
            SizeChanged += TourResized;
            Activate();
            ShowStop();
        }

        private void EndTour()
        {
            if (_tourLayer == null) return;
            if (Content is Grid root) root.Children.Remove(_tourLayer);
            _tourLayer = null;
            PreviewKeyDown -= TourKey;
            SizeChanged -= TourResized;
            // Back where the person was, unless a run has started since.
            if (!_busy && _tourReturnPage is Page back && back != _page) ShowPage(back);
            var ended = _tourEnded;
            _tourEnded = null;
            ended?.Invoke();
        }

        private void TourKey(object sender, KeyEventArgs e)
        {
            switch (e.Key)
            {
                case Key.Escape: EndTour(); break;
                case Key.Right:
                case Key.Enter:
                    if (Keyboard.FocusedElement is Button focused && focused.IsDescendantOf(_tourLayer) && e.Key == Key.Enter) return;
                    NextStop();
                    break;
                case Key.Left: PreviousStop(); break;
                case Key.Tab:
                    // Focus stays in the callout: the window underneath isn't reachable while it shows.
                    if (!(Keyboard.FocusedElement is DependencyObject element) || !IsInTour(element)) e.Handled = true;
                    return;
                default: return;
            }
            e.Handled = true;
        }

        private bool IsInTour(DependencyObject element) => _tourLayer != null && element is Visual visual && visual.IsDescendantOf(_tourLayer);

        private void TourResized(object sender, SizeChangedEventArgs e) => ShowStop();

        private void NextStop()
        {
            if (_tourLayer == null) return;
            if (_tourIndex + 1 >= _tour.Length) EndTour();
            else
            {
                _tourIndex++;
                ShowStop();
            }
        }

        private void PreviousStop()
        {
            if (_tourLayer == null || _tourIndex == 0) return;
            _tourIndex--;
            ShowStop();
        }

        private void ShowStop()
        {
            if (_tourLayer == null) return;
            var stop = _tour[_tourIndex];
            string note = null;
            if (Enum.TryParse(stop.Page, out Page page) && page != _page)
            {
                if (page == Page.BuildReady && BuildPage() != Page.BuildReady) note = "There's no build yet: this part shows once a build is made.";
                else if (_busy) note = "That's on another page. Show Me goes there once what's running has finished.";
                else ShowPage(page);
            }
            if (stop.Target == "NavSettings" || stop.Target == "BtnHelp" || stop.Target == "NavAbout")
                TglSidebarMore.IsChecked = true;
            // Measured once the page has laid out.
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (_tourLayer == null || !ReferenceEquals(_tour[_tourIndex], stop)) return;
                var target = note == null ? FindName(stop.Target) as FrameworkElement : null;
                if (note == null && !OnScreen(target)) note = "That part isn't on screen right now: it shows when it applies to this computer.";
                if (note != null)
                {
                    DrawStop(stop, null, note);
                    return;
                }
                // With room around it: the page's top fades out, and the callout needs space.
                target.BringIntoView(new Rect(-24, -48, target.ActualWidth + 48, target.ActualHeight + 96));
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    if (_tourLayer != null && ReferenceEquals(_tour[_tourIndex], stop)) DrawStop(stop, OnScreen(target) ? target : null, null);
                }));
            }));
        }

        private static bool OnScreen(FrameworkElement element) =>
            element != null && element.IsVisible && element.ActualWidth > 1 && element.ActualHeight > 1;

        private void DrawStop(TourStop stop, FrameworkElement target, string note)
        {
            if (_tourLayer == null || !(Content is Grid root)) return;
            double width = root.ActualWidth, height = root.ActualHeight;
            Rect? hole = null;
            if (target != null && root.IsAncestorOf(target))
            {
                var bounds = target.TransformToAncestor(root).TransformBounds(new Rect(0, 0, target.ActualWidth, target.ActualHeight));
                bounds.Inflate(6, 6);
                bounds.Intersect(new Rect(0, 0, width, height));
                if (!bounds.IsEmpty && bounds.Width > 4 && bounds.Height > 4) hole = bounds;
            }
            if (hole == null && note == null) note = "That part isn't on screen right now: it shows when it applies to this computer.";

            _tourLayer.Children.Clear();
            var all = new RectangleGeometry(new Rect(0, 0, width, height));
            _tourLayer.Children.Add(new Path
            {
                Fill = TourDim, IsHitTestVisible = false,
                Data = hole == null ? all : (Geometry)new CombinedGeometry(GeometryCombineMode.Exclude, all, new RectangleGeometry(hole.Value, 8, 8)),
            });
            var canvas = new Canvas();
            _tourLayer.Children.Add(canvas);
            if (hole != null) Ring(canvas, hole.Value);

            var next = new Button { Style = StyleOf("BtnDefault"), Content = _tourIndex + 1 < _tour.Length ? "Next" : "Done", MinWidth = 84, Height = 30 };
            next.Click += (s, e) => NextStop();
            var back = new Button { Style = StyleOf("Btn"), Content = "Back", MinWidth = 70, Height = 30, Margin = new Thickness(0, 0, 8, 0), IsEnabled = _tourIndex > 0 };
            back.Click += (s, e) => PreviousStop();
            var close = new Button { Style = StyleOf("BtnLink"), Content = "Close", VerticalAlignment = VerticalAlignment.Center };
            close.Click += (s, e) => EndTour();
            var buttons = new DockPanel { Margin = new Thickness(0, 14, 0, 0), LastChildFill = false };
            DockPanel.SetDock(close, Dock.Left);
            var right = new StackPanel { Orientation = Orientation.Horizontal };
            right.Children.Add(back);
            right.Children.Add(next);
            DockPanel.SetDock(right, Dock.Right);
            buttons.Children.Add(close);
            buttons.Children.Add(right);

            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = $"{_tourIndex + 1} of {_tour.Length}", Style = StyleOf("Sub") });
            text.Children.Add(new TextBlock { Text = stop.Text, TextWrapping = TextWrapping.Wrap, FontSize = 14, LineHeight = 20, Margin = new Thickness(0, 4, 0, 0) });
            if (note != null) text.Children.Add(new TextBlock { Text = note, Style = StyleOf("Sub"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) });
            text.Children.Add(buttons);
            var callout = new Border
            {
                Background = Brushes.White, CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 14, 16, 14), Width = 340, Child = text,
                Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 2, Opacity = 0.28 },
            };
            AutomationProperties.SetName(callout, stop.Text);
            KeyboardNavigation.SetTabNavigation(callout, KeyboardNavigationMode.Cycle);
            callout.Measure(new Size(340, double.PositiveInfinity));
            var size = callout.DesiredSize;

            const double gap = 14, edge = 12;
            double left, top;
            Path arrow = null;
            if (hole is Rect spot)
            {
                left = Clamp(spot.Left, edge, width - size.Width - edge);
                if (spot.Bottom + gap + size.Height <= height - edge)
                {
                    top = spot.Bottom + gap;
                    arrow = Arrow(up: true);
                    Canvas.SetTop(arrow, top - 8);
                }
                else if (spot.Top - gap - size.Height >= edge)
                {
                    top = spot.Top - gap - size.Height;
                    arrow = Arrow(up: false);
                    Canvas.SetTop(arrow, top + size.Height);
                }
                else if (spot.Right + gap + size.Width <= width - edge)
                {
                    left = spot.Right + gap;
                    top = Clamp(spot.Top, edge, height - size.Height - edge);
                }
                else if (spot.Left - gap - size.Width >= edge)
                {
                    left = spot.Left - gap - size.Width;
                    top = Clamp(spot.Top, edge, height - size.Height - edge);
                }
                else
                {
                    left = (width - size.Width) / 2;
                    top = height - size.Height - 24;
                }
                if (arrow != null) Canvas.SetLeft(arrow, Clamp(spot.Left + spot.Width / 2, left + 18, left + size.Width - 18) - 9);
            }
            else
            {
                left = (width - size.Width) / 2;
                top = (height - size.Height) / 2;
            }
            Canvas.SetLeft(callout, Math.Max(edge, left));
            Canvas.SetTop(callout, Math.Max(edge, top));
            canvas.Children.Add(callout);
            if (arrow != null) canvas.Children.Add(arrow);
            if (SystemParameters.ClientAreaAnimation)
                callout.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
            next.Focus();
        }

        /// <summary>The ring round the control, and a second one that pulses outward from it, unless Windows shows fewer animations.</summary>
        private void Ring(Canvas canvas, Rect spot)
        {
            var accent = (Brush)FindResource("AccentStrong");
            Border Make(double opacity) => new Border
            {
                Width = spot.Width, Height = spot.Height, BorderBrush = accent, BorderThickness = new Thickness(3), CornerRadius = new CornerRadius(10),
                Opacity = opacity, IsHitTestVisible = false,
            };
            var ring = Make(1);
            Canvas.SetLeft(ring, spot.Left);
            Canvas.SetTop(ring, spot.Top);
            canvas.Children.Add(ring);
            if (!SystemParameters.ClientAreaAnimation) return;
            var wave = Make(0.9);
            var grow = new ScaleTransform(1, 1);
            wave.RenderTransformOrigin = new Point(0.5, 0.5);
            wave.RenderTransform = grow;
            Canvas.SetLeft(wave, spot.Left);
            Canvas.SetTop(wave, spot.Top);
            canvas.Children.Add(wave);
            var pulse = TimeSpan.FromSeconds(1.3);
            double scale = 1 + Math.Min(0.25, 24 / Math.Max(spot.Width, spot.Height));
            grow.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, scale, pulse) { RepeatBehavior = RepeatBehavior.Forever });
            grow.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, scale, pulse) { RepeatBehavior = RepeatBehavior.Forever });
            wave.BeginAnimation(OpacityProperty, new DoubleAnimation(0.9, 0, pulse) { RepeatBehavior = RepeatBehavior.Forever });
        }

        private static Path Arrow(bool up) => new Path
        {
            Data = Geometry.Parse(up ? "M0,8 L9,0 L18,8 Z" : "M0,0 L9,8 L18,0 Z"),
            Fill = Brushes.White, IsHitTestVisible = false,
        };

        private static double Clamp(double value, double min, double max) => max < min ? min : Math.Max(min, Math.Min(max, value));

        private Style StyleOf(string key) => (Style)FindResource(key);

        #endregion
    }
}
