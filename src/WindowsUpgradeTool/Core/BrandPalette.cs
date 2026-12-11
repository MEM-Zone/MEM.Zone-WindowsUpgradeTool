using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace WindowsUpgradeTool.Core
{
    /// <summary>
    /// The window's colours from the brand's main colour and, optionally, its dark one: one fixed step of the main colour
    /// for each job, measured against the surface it's drawn on (WCAG 2.2: 4.5:1 for text, 3:1 for lines and controls).
    /// Error, warning and success colours never come from the brand.
    /// </summary>
    public sealed class BrandPalette
    {
        /// <summary>The window's light surfaces: groups, page, sidebar, progress track.</summary>
        public const string White = "#FFFFFF", Page = "#F7F7F9", Sidebar = "#F2F2F5", Track = "#E5E5EA";
        public const string Ink = "#1D1D1F", NeutralSelection = "#EAEAEE";
        /// <summary>The error and Delete red of the theme.</summary>
        public const string Danger = "#C4001A";

        /// <summary>Main buttons, the title bar icon tile.</summary>
        public string Fill { get; private set; }
        public string FillHover { get; private set; }
        public string FillPressed { get; private set; }
        /// <summary>A light fill's edge, so the button shows on white (3:1); a dark fill's own colour.</summary>
        public string Border { get; private set; }
        /// <summary>Text and glyphs on <see cref="Fill"/>.</summary>
        public string OnFill { get; private set; }
        /// <summary>Thin things: progress, switches, focus rings, the selected page's marker; 3:1 on the progress track.</summary>
        public string Strong { get; private set; }
        /// <summary>Links: 4.5:1 on the sidebar, the darkest surface they're on.</summary>
        public string Text { get; private set; }
        public string TextHover { get; private set; }
        /// <summary>The selected row's background.</summary>
        public string Tint { get; private set; }
        /// <summary>Red like errors and Delete: links and selection don't take it, so they can't be mistaken for those.</summary>
        public bool LooksLikeDanger { get; private set; }

        public static BrandPalette From(string main, string dark = null)
        {
            if (!Colors.TryParse(main, out var seed)) throw new ArgumentException("Not a colour: " + main);
            var ink = Colors.TryParse(dark, out var d) && Colors.Contrast(d, Colors.Parse(White)) >= 4.5 ? d : null;
            var lch = Oklch.From(seed);
            var danger = Oklch.From(Colors.Parse(Danger));
            bool looksLikeDanger = lch.C > 0.1 && Oklch.HueDistance(lch.H, danger.H) < 20;
            bool light = lch.L > 0.7;
            var ownInk = Oklch.Fit(0.25, Math.Min(lch.C, 0.05), lch.H);
            var onFill = Colors.Contrast(seed, Colors.Parse(White)) >= 4.5 ? Colors.Parse(White)
                : new[] { ink, ownInk, Colors.Parse(Ink), Colors.Parse("#000000") }.FirstOrDefault(c => c != null && Colors.Contrast(seed, c) >= 4.5)
                  // A middle grey: whichever of white and black reads better; one of them always has 4.5:1.
                  ?? (Colors.Contrast(seed, Colors.Parse(White)) > Colors.Contrast(seed, Colors.Parse("#000000")) ? Colors.Parse(White) : Colors.Parse("#000000"));
            var tint = looksLikeDanger ? NeutralSelection : Colors.Hex(Oklch.Fit(0.955, Math.Min(lch.C, 0.045), lch.H));
            // Links sit on the sidebar and on a selected row: readable on the darker of the two.
            var under = Colors.Luminance(Colors.Parse(tint)) < Colors.Luminance(Colors.Parse(Sidebar)) ? tint : Sidebar;
            var text = looksLikeDanger ? ink ?? Colors.Parse(Ink) : Darken(seed, under, 4.5);
            return new BrandPalette
            {
                Fill = Colors.Hex(seed),
                FillHover = Colors.Hex(Oklch.Fit(lch.L - (light ? 0.05 : 0.04), lch.C, lch.H)),
                FillPressed = Colors.Hex(Oklch.Fit(lch.L - (light ? 0.10 : 0.08), lch.C, lch.H)),
                OnFill = Colors.Hex(onFill),
                Border = Colors.Contrast(seed, Colors.Parse(White)) >= 3 ? Colors.Hex(seed) : Colors.Hex(Darken(seed, White, 3)),
                Strong = looksLikeDanger ? Colors.Hex(ink ?? Colors.Parse(Ink)) : Colors.Hex(Darken(seed, Track, 3)),
                Text = Colors.Hex(text),
                TextHover = Colors.Hex(Darken(text, under, 7)),
                Tint = tint,
                LooksLikeDanger = looksLikeDanger,
            };
        }

        /// <summary>The brushes' names in the theme and their colours.</summary>
        public IDictionary<string, string> Brushes() => new Dictionary<string, string>
        {
            ["Accent"] = Fill, ["AccentHover"] = FillHover, ["AccentPressed"] = FillPressed, ["OnAccent"] = OnFill, ["AccentBorder"] = Border, ["AccentStrong"] = Strong,
            ["AccentText"] = Text, ["AccentTextHover"] = TextHover, ["AccentTint"] = Tint,
        };

        /// <summary>The colour, darker in steps until it has <paramref name="ratio"/> against <paramref name="surface"/>.</summary>
        private static double[] Darken(double[] color, string surface, double ratio)
        {
            var back = Colors.Parse(surface);
            var lch = Oklch.From(color);
            var result = Colors.Parse(Colors.Hex(color));
            while (Colors.Contrast(result, back) < ratio && lch.L > 0.02)
            {
                lch = new Oklch(lch.L - 0.005, lch.C, lch.H);
                // As it will be written, in whole steps of 1/255: the ratio holds for the hex the theme gets.
                result = Colors.Parse(Colors.Hex(Oklch.Fit(lch.L, lch.C, lch.H)));
            }
            return result;
        }
    }

    /// <summary>sRGB colours as 0–1 channels.</summary>
    public static class Colors
    {
        public static bool TryParse(string hex, out double[] rgb)
        {
            rgb = null;
            var h = (hex ?? "").Trim();
            if (h.Length != 7 || h[0] != '#' || !int.TryParse(h.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v)) return false;
            rgb = new[] { (v >> 16 & 255) / 255.0, (v >> 8 & 255) / 255.0, (v & 255) / 255.0 };
            return true;
        }

        public static double[] Parse(string hex) => TryParse(hex, out var rgb) ? rgb : throw new ArgumentException("Not a colour: " + hex);

        public static string Hex(double[] rgb) =>
            "#" + string.Concat(Array.ConvertAll(rgb, c => ((int)Math.Round(Math.Max(0, Math.Min(1, c)) * 255)).ToString("X2", CultureInfo.InvariantCulture)));

        public static double Linear(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);

        public static double Gamma(double c) => c <= 0.0031308 ? 12.92 * c : 1.055 * Math.Pow(c, 1 / 2.4) - 0.055;

        public static double Luminance(double[] rgb) => 0.2126 * Linear(rgb[0]) + 0.7152 * Linear(rgb[1]) + 0.0722 * Linear(rgb[2]);

        /// <summary>WCAG's contrast ratio.</summary>
        public static double Contrast(double[] a, double[] b)
        {
            double la = Luminance(a), lb = Luminance(b);
            return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
        }
    }

    /// <summary>OKLCH: lightness, chroma and hue as people see them, so darker steps of a colour stay the same colour.</summary>
    public struct Oklch
    {
        public Oklch(double l, double c, double h)
        {
            L = l;
            C = c;
            H = h;
        }

        public double L { get; }
        public double C { get; }
        public double H { get; }

        public static Oklch From(double[] rgb)
        {
            double r = Colors.Linear(rgb[0]), g = Colors.Linear(rgb[1]), b = Colors.Linear(rgb[2]);
            double l = Math.Pow(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b, 1.0 / 3);
            double m = Math.Pow(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b, 1.0 / 3);
            double s = Math.Pow(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b, 1.0 / 3);
            double L = 0.2104542553 * l + 0.7936177850 * m - 0.0040720468 * s;
            double A = 1.9779984951 * l - 2.4285922050 * m + 0.4505937099 * s;
            double B = 0.0259040371 * l + 0.7827717662 * m - 0.8086757660 * s;
            var h = Math.Atan2(B, A) * 180 / Math.PI;
            return new Oklch(L, Math.Sqrt(A * A + B * B), h < 0 ? h + 360 : h);
        }

        /// <summary>The colour in sRGB, with less chroma where sRGB has no such colour.</summary>
        public static double[] Fit(double l, double c, double h)
        {
            l = Math.Max(0, Math.Min(1, l));
            for (; c > 0; c -= 0.002)
                if (Linear(l, c, h) is double[] rgb && Array.TrueForAll(rgb, v => v >= -0.0005 && v <= 1.0005)) return Gammas(rgb);
            return Gammas(Linear(l, 0, h));
        }

        public static double HueDistance(double a, double b)
        {
            var d = Math.Abs(a - b) % 360;
            return d > 180 ? 360 - d : d;
        }

        private static double[] Linear(double L, double C, double H)
        {
            double A = C * Math.Cos(H * Math.PI / 180), B = C * Math.Sin(H * Math.PI / 180);
            double l = Math.Pow(L + 0.3963377774 * A + 0.2158037573 * B, 3), m = Math.Pow(L - 0.1055613458 * A - 0.0638541728 * B, 3),
                s = Math.Pow(L - 0.0894841775 * A - 1.2914855480 * B, 3);
            return new[]
            {
                4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s, -1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s,
                -0.0041960863 * l - 0.7034186147 * m + 1.7076147010 * s,
            };
        }

        private static double[] Gammas(double[] linear) => Array.ConvertAll(linear, v => Colors.Gamma(Math.Max(0, Math.Min(1, v))));
    }
}
