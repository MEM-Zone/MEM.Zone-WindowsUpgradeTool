using System.Windows;

namespace WindowsUpgradeTool.Gui
{
    /// <summary>
    /// Focus rings while the keyboard is in use, as on macOS: a key press shows them, a click hides them. Windows' own
    /// "keyboard cues" setting would otherwise leave a ring on every clicked button. The value is set on the window and
    /// inherited down to the focus ring's adorner, whose template shows the ring only when it's true.
    /// </summary>
    internal static class FocusCues
    {
        public static readonly DependencyProperty KeyboardProperty = DependencyProperty.RegisterAttached(
            "Keyboard", typeof(bool), typeof(FocusCues), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

        public static bool GetKeyboard(DependencyObject element) => (bool)element.GetValue(KeyboardProperty);

        public static void SetKeyboard(DependencyObject element, bool value) => element.SetValue(KeyboardProperty, value);

        public static void Track(Window window)
        {
            window.PreviewKeyDown += (s, e) => { if (!GetKeyboard(window)) SetKeyboard(window, true); };
            window.PreviewMouseDown += (s, e) => { if (GetKeyboard(window)) SetKeyboard(window, false); };
        }
    }
}
