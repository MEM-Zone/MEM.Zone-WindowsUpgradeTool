using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Gui
{
    /// <summary>The branding in WPF's terms: the accent's brushes, the logo, and contact links.</summary>
    internal static class BrandingLook
    {
        /// <summary>Over the theme's own brushes, which every style refers to as dynamic resources.</summary>
        public static void Apply(Branding branding)
        {
            foreach (var shade in Branding.Shades(branding.AccentOrDefault)) Application.Current.Resources[shade.Key] = Brush(shade.Value);
        }

        public static Brush Brush(string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }

        /// <summary>Null without a logo, or with one that isn't a readable PNG: the header was checked, the rest of the file may still be damaged.</summary>
        public static ImageSource Logo(string base64)
        {
            if (string.IsNullOrWhiteSpace(base64)) return null;
            try
            {
                var bytes = Convert.FromBase64String(base64);
                if (Branding.LogoProblem(bytes) != null) return null;
                using (var stream = new MemoryStream(bytes))
                {
                    var frame = new PngBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
                    frame.Freeze();
                    return frame;
                }
            }
            catch (Exception ex) when (ex is FormatException || ex is NotSupportedException || ex is IOException || ex is ArgumentException
                                       || ex is System.Runtime.InteropServices.COMException)
            {
                return null;
            }
        }

        /// <summary>"Contact Contoso IT: 555 0100 · it@contoso.example · Teams", the last two as links; empty without a contact.</summary>
        public static void ShowContacts(System.Windows.Controls.TextBlock target, Branding branding)
        {
            target.Inlines.Clear();
            var contacts = branding.Contacts();
            target.Visibility = contacts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (contacts.Count == 0) return;
            target.Inlines.Add($"Contact {branding.By}: ");
            for (int i = 0; i < contacts.Count; i++)
            {
                if (i > 0) target.Inlines.Add(" · ");
                var contact = contacts[i];
                if (contact.Value == null)
                {
                    target.Inlines.Add(contact.Key);
                    continue;
                }
                var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(contact.Key));
                link.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Accent");
                link.Click += (s, e) => MainWindow.OpenWeb(contact.Value);
                target.Inlines.Add(link);
            }
        }
    }
}
