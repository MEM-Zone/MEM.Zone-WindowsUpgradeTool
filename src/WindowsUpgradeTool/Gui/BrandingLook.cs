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
            var palette = branding.Palette();
            foreach (var role in palette.Brushes()) Application.Current.Resources[role.Key] = Brush(role.Value);
            Application.Current.Resources["LinkDecorations"] = palette.LooksLikeDanger ? TextDecorations.Underline : new TextDecorationCollection();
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

        /// <summary>
        /// "Contact Contoso IT", then a labelled line for each way: "Email  it@contoso.example". An address never breaks at
        /// its hyphens; links open on a click. Collapsed without a contact.
        /// </summary>
        public static void ShowContacts(System.Windows.Controls.TextBlock target, Branding branding)
        {
            target.Inlines.Clear();
            var contacts = branding.Contacts();
            target.Visibility = contacts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (contacts.Count == 0) return;
            target.Inlines.Add(new System.Windows.Documents.Run($"Contact {branding.By}") { FontWeight = FontWeights.SemiBold });
            foreach (var contact in contacts)
            {
                target.Inlines.Add(new System.Windows.Documents.LineBreak());
                target.Inlines.Add(new System.Windows.Documents.Run(contact.Label + "  ") { Foreground = (Brush)Application.Current.FindResource("Secondary") });
                var text = contact.Text.Replace('-', '\u2011');
                if (contact.Opens == null)
                {
                    target.Inlines.Add(text);
                    continue;
                }
                var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(text));
                link.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "AccentText");
                link.Click += (s, e) => MainWindow.OpenWeb(contact.Opens);
                target.Inlines.Add(link);
            }
        }

        /// <summary>
        /// The window's icon: the brand's app icon; else its logo when that's about square; else a tile in the brand's
        /// colour; MEM.Zone's own without branding.
        /// </summary>
        public static ImageSource Icon(Branding branding)
        {
            if (Logo(branding.Icon) is ImageSource icon) return icon;
            var aspect = Branding.Aspect(branding.Logo);
            if (aspect > 0.8 && aspect < 1.25 && Logo(branding.Logo) is ImageSource logo) return logo;
            if (branding.IsDefault || string.IsNullOrWhiteSpace(branding.Accent))
                return System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/WindowsUpgradeTool;component/Assets/MEM.Zone.ico"));
            return Tile(branding.Palette());
        }

        /// <summary>The upgrade arrow on a rounded square of the main colour, drawn at 256 pixels.</summary>
        private static ImageSource Tile(BrandPalette palette)
        {
            const int size = 256;
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRoundedRectangle(Brush(palette.Fill), null, new Rect(0, 0, size, size), 56, 56);
                var pen = new Pen(Brush(palette.OnFill), 26) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
                dc.DrawLine(pen, new Point(128, 196), new Point(128, 72));
                dc.DrawLine(pen, new Point(76, 124), new Point(128, 72));
                dc.DrawLine(pen, new Point(180, 124), new Point(128, 72));
            }
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            bitmap.Freeze();
            return bitmap;
        }
    }
}
