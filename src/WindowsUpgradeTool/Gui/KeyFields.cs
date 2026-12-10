using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Gui
{
    /// <summary>
    /// Product key fields (style KeyField) show a whole key as •••••-•••••-•••••-•••••-ABCDE while they aren't being typed
    /// in: the last group tells keys apart, the rest stays hidden. Not for passwords.
    /// </summary>
    internal static class KeyFields
    {
        public static void Attach(PasswordBox box)
        {
            box.PasswordChanged += (s, e) => Refresh(box);
            // After the focus has moved, so IsKeyboardFocused is already the new value.
            box.IsKeyboardFocusedChanged += (s, e) => Refresh(box);
            Refresh(box);
        }

        private static void Refresh(PasswordBox box)
        {
            var key = Keys.Normalize(box.Password);
            bool masked = !box.IsKeyboardFocused && Keys.IsWellFormed(key);
            box.Tag = masked ? "•••••-•••••-•••••-•••••-" + key.Substring(24) : null;
            // The dots stay underneath the shown key: they go while it's shown.
            if (masked) box.Foreground = Brushes.Transparent;
            else box.ClearValue(Control.ForegroundProperty);
        }
    }
}
