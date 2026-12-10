using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.Serialization;
using System.Text.RegularExpressions;

namespace WindowsUpgradeTool.Core
{
    /// <summary>
    /// branding.json beside the tool: whose tool it looks like to the people who see it. Only looks and contact details;
    /// folders, tasks, services, the detection key and the log keep the tool's own name. Empty fields mean the default.
    /// </summary>
    [DataContract]
    public sealed class Branding
    {
        public const string FileName = "branding.json";
        public const string DefaultTool = "Windows Upgrade Tool", DefaultCompany = "MEM.Zone", DefaultAccent = "#0063D1";
        public const int MaxLogoBytes = 256 * 1024, MaxLogoPixels = 2048;
        /// <summary>The whole file: a logo in base64 and a few lines.</summary>
        public const int MaxFileBytes = 512 * 1024;

        [DataMember(Order = 1, EmitDefaultValue = false)] public string Company { get; set; }
        [DataMember(Order = 2, EmitDefaultValue = false)] public string ToolName { get; set; }
        /// <summary>"#RRGGBB": buttons, links and progress bars.</summary>
        [DataMember(Order = 3, EmitDefaultValue = false)] public string Accent { get; set; }
        [DataMember(Order = 4, EmitDefaultValue = false)] public string Phone { get; set; }
        [DataMember(Order = 5, EmitDefaultValue = false)] public string Email { get; set; }
        [DataMember(Order = 6, EmitDefaultValue = false)] public string Link { get; set; }
        /// <summary>A PNG, base64, so the branding is one file wherever the tool goes.</summary>
        [DataMember(Order = 7, EmitDefaultValue = false)] public string Logo { get; set; }
        /// <summary>Teams or Slack: a link to a chat or channel, or its name in words ("Slack #it-help").</summary>
        [DataMember(Order = 8, EmitDefaultValue = false)] public string Chat { get; set; }

        /// <summary>This process's branding; set once at the start, and again when it's saved in the window.</summary>
        public static Branding Current { get; set; } = new Branding();

        public string Tool => Text(ToolName) ?? DefaultTool;
        public string By => Text(Company) ?? DefaultCompany;
        public string AccentOrDefault => Text(Accent) ?? DefaultAccent;
        public bool IsDefault => new[] { Company, ToolName, Accent, Phone, Email, Chat, Link, Logo }.All(v => Text(v) == null);

        private static string Text(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        /// <summary>The ways to reach support that are set, all optional: what's shown, and what a click opens (null: nothing).</summary>
        public List<KeyValuePair<string, string>> Contacts()
        {
            var contacts = new List<KeyValuePair<string, string>>();
            void Add(string shown, string opens) => contacts.Add(new KeyValuePair<string, string>(shown, opens));
            if (Text(Phone) is string phone) Add(phone, null);
            if (Text(Email) is string email) Add(email, "mailto:" + email);
            if (Text(Chat) is string chat) Add(IsWebLink(chat) ? ChatName(chat) : chat, IsWebLink(chat) ? chat : null);
            if (Text(Link) is string link) Add(new Uri(link).Host, link);
            return contacts;
        }

        private static string ChatName(string link)
        {
            var host = new Uri(link).Host.ToLowerInvariant();
            return host == "slack.com" || host.EndsWith(".slack.com", StringComparison.Ordinal) ? "Slack"
                : host.StartsWith("teams.", StringComparison.Ordinal) ? "Teams" : "Chat";
        }

        /// <summary>
        /// The end of a restart warning on a device: " Contact: 555 0100." The one that's easiest to use while the PC is
        /// away; a chat link can't be clicked there, its name in words can be read.
        /// </summary>
        public string ContactLine()
        {
            var contact = Text(Phone) ?? (Text(Chat) is string chat && !IsWebLink(chat) ? chat : null) ?? Text(Email);
            return contact == null ? "" : $" Contact: {contact}.";
        }

        /// <summary>Who a restart warning comes from.</summary>
        public string Sender => Text(Company) ?? Tool;

        /// <summary>What's wrong with it, in words for the Settings page; null when it can be used.</summary>
        public string Problem() =>
            Line("The company", Company, 40) ?? Line("The tool name", ToolName, 40) ?? Line("The phone number", Phone, 40)
            ?? Line("The email address", Email, 80) ?? Line("Teams or Slack", Chat, 300) ?? Line("The link", Link, 200)
            ?? (Text(Email) is string email && !Regex.IsMatch(email, @"^[^@\s""<>]+@[^@\s""<>]+\.[^@\s""<>]+$") ? "Enter the email address as name@company.com." : null)
            ?? (Text(Chat) is string chat && chat.Contains("://") && !IsWebLink(chat) ? "The Teams or Slack link has to start with https://." : null)
            ?? (Text(Link) is string link && !IsWebLink(link) ? "The link has to start with https://." : null)
            ?? (Text(Accent) is string accent ? AccentProblem(accent) : null)
            ?? (Text(Logo) is string logo ? LogoProblem(logo) : null);

        /// <summary>One printable line: these go into shutdown.exe's comment and window titles.</summary>
        private static string Line(string what, string value, int max)
        {
            var text = Text(value);
            if (text == null) return null;
            if (text.Length > max) return $"{what} can have {max} characters at most.";
            return text.Any(c => char.IsControl(c) || c == '"') ? $"{what} can't contain quotation marks or line breaks." : null;
        }

        private static bool IsWebLink(string link) => Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.Host.Length > 0;

        public static string AccentProblem(string accent)
        {
            if (!TryColor(accent, out var r, out var g, out var b)) return "Enter the colour as #RRGGBB, such as #0F766E.";
            return ContrastWithWhite(r, g, b) < 4.5 ? "That colour is too light: white text on it can't be read. Choose a darker one." : null;
        }

        private static string LogoProblem(string logo)
        {
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(logo);
            }
            catch (FormatException)
            {
                return "The logo can't be read.";
            }
            return LogoProblem(bytes);
        }

        /// <summary>A PNG of a sane size, judged from its header before anything decodes it.</summary>
        public static string LogoProblem(byte[] png)
        {
            if (png.Length > MaxLogoBytes) return $"The logo can be {MaxLogoBytes / 1024} KB at most.";
            var signature = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
            if (png.Length < 33 || !png.Take(8).SequenceEqual(signature) || png[12] != 'I' || png[13] != 'H' || png[14] != 'D' || png[15] != 'R')
                return "The logo has to be a PNG file.";
            long width = Number(png, 16), height = Number(png, 20);
            return width < 1 || height < 1 || width > MaxLogoPixels || height > MaxLogoPixels ? $"The logo can be {MaxLogoPixels} × {MaxLogoPixels} pixels at most." : null;
        }

        private static long Number(byte[] bytes, int at) => ((long)bytes[at] << 24) | ((long)bytes[at + 1] << 16) | ((long)bytes[at + 2] << 8) | bytes[at + 3];

        public static bool TryColor(string hex, out byte r, out byte g, out byte b)
        {
            r = g = b = 0;
            if (hex == null || !Regex.IsMatch(hex.Trim(), "^#[0-9A-Fa-f]{6}$")) return false;
            var value = int.Parse(hex.Trim().Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            r = (byte)(value >> 16);
            g = (byte)(value >> 8);
            b = (byte)value;
            return true;
        }

        /// <summary>WCAG's contrast ratio of white text on the colour.</summary>
        public static double ContrastWithWhite(byte r, byte g, byte b)
        {
            double Linear(byte channel)
            {
                var c = channel / 255.0;
                return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            }
            return 1.05 / (0.2126 * Linear(r) + 0.7152 * Linear(g) + 0.0722 * Linear(b) + 0.05);
        }

        /// <summary>The accent's shades, by the theme's names: hover and pressed darker, the tint nearly white.</summary>
        public static IDictionary<string, string> Shades(string accent)
        {
            if (!TryColor(accent, out var r, out var g, out var b)) throw new ArgumentException("Not a colour: " + accent);
            string Mix(double keep, int with) =>
                $"#{Channel(r, keep, with):X2}{Channel(g, keep, with):X2}{Channel(b, keep, with):X2}";
            return new Dictionary<string, string>
            {
                ["Accent"] = Mix(1, 0), ["AccentHover"] = Mix(0.89, 0), ["AccentPressed"] = Mix(0.8, 0), ["AccentTint"] = Mix(0.07, 255),
            };
        }

        private static int Channel(byte value, double keep, int with) => (int)Math.Round(value * keep + with * (1 - keep));
    }
}
