using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace WindowsUpgradeTool.Gui
{
    /// <summary>
    /// A switch's whole row toggles it, as on macOS: a click on the row or its label, not only on the small switch. Clicks
    /// on the row's other controls (buttons, fields, links) stay theirs.
    /// </summary>
    internal static class SwitchRows
    {
        /// <summary>Once the window has loaded, so a sheet's body built in code is there too.</summary>
        public static void Track(Window window)
        {
            RoutedEventHandler loaded = null;
            loaded = (s, e) =>
            {
                window.Loaded -= loaded;
                Attach(window);
            };
            window.Loaded += loaded;
        }

        private static void Attach(Window window)
        {
            if (!(window.TryFindResource("Switch") is Style switchStyle) || !(window.TryFindResource("Row") is Style rowStyle)) return;
            // A row with two switches can't tell which one a click means: it's left alone.
            var rows = new Dictionary<Border, CheckBox>();
            foreach (var box in Switches(window, switchStyle))
            {
                var row = RowOf(box, rowStyle);
                if (row == null) continue;
                rows[row] = rows.ContainsKey(row) ? null : box;
            }
            // A click is a press and a release on the same row; a press anywhere else starts over.
            Border pressed = null;
            window.PreviewMouseLeftButtonDown += (s, e) => pressed = null;
            foreach (var pair in rows)
            {
                if (pair.Value == null) continue;
                Border row = pair.Key;
                CheckBox box = pair.Value;
                // Without a background, a click between the label and the switch falls through to the group behind.
                if (row.Background == null) row.Background = Brushes.Transparent;
                row.MouseLeftButtonDown += (s, e) =>
                {
                    if (OnRowItself(e.OriginalSource as DependencyObject, row)) pressed = row;
                };
                row.MouseLeftButtonUp += (s, e) =>
                {
                    bool click = pressed == row && OnRowItself(e.OriginalSource as DependencyObject, row);
                    pressed = null;
                    if (!click || !box.IsEnabled || !box.IsVisible) return;
                    box.IsChecked = box.IsChecked != true;
                    // As a click on the switch: some listen to Click, not to Checked.
                    box.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, box));
                    e.Handled = true;
                };
            }
        }

        /// <summary>
        /// The logical tree: pages hidden at load (a collapsed ScrollViewer) have no visual tree yet.
        /// </summary>
        private static IEnumerable<CheckBox> Switches(DependencyObject parent, Style switchStyle)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(parent))
            {
                if (!(child is DependencyObject node)) continue;
                if (node is CheckBox box && Is(box.Style, switchStyle)) yield return box;
                foreach (var nested in Switches(node, switchStyle)) yield return nested;
            }
        }

        private static Border RowOf(DependencyObject element, Style rowStyle)
        {
            for (var node = LogicalTreeHelper.GetParent(element); node != null; node = LogicalTreeHelper.GetParent(node))
                if (node is Border border && Is(border.Style, rowStyle)) return border;
            return null;
        }

        /// <summary>The style or one based on it, as FirstRow is on Row.</summary>
        private static bool Is(Style style, Style key)
        {
            for (; style != null; style = style.BasedOn)
                if (style == key) return true;
            return false;
        }

        /// <summary>The click landed on the row, its label or its spacing, not on a control inside it.</summary>
        private static bool OnRowItself(DependencyObject source, Border row)
        {
            for (var node = source; node != null; node = Up(node))
            {
                if (node == row) return true;
                if (node is Control || node is Hyperlink) return false;
            }
            return false;
        }

        private static DependencyObject Up(DependencyObject node) =>
            node is Visual || node is Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
    }
}
