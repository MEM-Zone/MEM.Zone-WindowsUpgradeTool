using System;
using System.Collections.Generic;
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
        public const string DefaultTool = "Windows Upgrade Tool", DefaultCompany = "MEM.Zone", DefaultAccent = "#14F0C5", DefaultDark = "#0D211D";
        public const int MaxLogoBytes = 256 * 1024, MaxLogoPixels = 2048;
        /// <summary>The whole file: a logo and an icon in base64, and a few lines.</summary>
        public const int MaxFileBytes = 1024 * 1024;
        /// <summary>The app icon is square, and sharp at the taskbar's sizes from this one down.</summary>
        public const int MinIconPixels = 64;

        [DataMember(Order = 1, EmitDefaultValue = false)] public string Company { get; set; }
        [DataMember(Order = 2, EmitDefaultValue = false)] public string ToolName { get; set; }
        /// <summary>"#RRGGBB", the main colour: the window's other colours come from it (<see cref="BrandPalette"/>).</summary>
        [DataMember(Order = 3, EmitDefaultValue = false)] public string Accent { get; set; }
        [DataMember(Order = 4, EmitDefaultValue = false)] public string Phone { get; set; }
        [DataMember(Order = 5, EmitDefaultValue = false)] public string Email { get; set; }
        [DataMember(Order = 6, EmitDefaultValue = false)] public string Link { get; set; }
        /// <summary>A PNG, base64, so the branding is one file wherever the tool goes.</summary>
        [DataMember(Order = 7, EmitDefaultValue = false)] public string Logo { get; set; }
        /// <summary>Teams or Slack: a link to a chat or channel, or its name in words ("Slack #it-help").</summary>
        [DataMember(Order = 8, EmitDefaultValue = false)] public string Chat { get; set; }
        /// <summary>"#RRGGBB", the brand's own dark colour, for text where the main colour can't be used; derived from the main colour without one.</summary>
        [DataMember(Order = 9, EmitDefaultValue = false)] public string Dark { get; set; }
        /// <summary>A square PNG, base64: the title bar and taskbar icon.</summary>
        [DataMember(Order = 10, EmitDefaultValue = false)] public string Icon { get; set; }

        /// <summary>This process's branding; set once at the start, and again when it's saved in the window.</summary>
        public static Branding Current { get; set; } = new Branding();

        public string Tool => Text(ToolName) ?? DefaultTool;
        public string By => Text(Company) ?? DefaultCompany;
        public string AccentOrDefault => Text(Accent) ?? DefaultAccent;
        public bool IsDefault => new[] { Company, ToolName, Accent, Dark, Phone, Email, Chat, Link, Logo, Icon }.All(v => Text(v) == null);

        /// <summary>The window's colours. MEM.Zone's own dark colour goes with its own main colour only.</summary>
        public BrandPalette Palette() => BrandPalette.From(AccentOrDefault, Text(Dark) ?? (Text(Accent) == null ? DefaultDark : null));

        private static string Text(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        /// <summary>The ways to reach support that are set, all optional, each with its label; what a click opens, or null.</summary>
        public List<Contact> Contacts()
        {
            var contacts = new List<Contact>();
            if (Text(Phone) is string phone) contacts.Add(new Contact("Phone", phone, null));
            if (Text(Email) is string email) contacts.Add(new Contact("Email", email, "mailto:" + email));
            if (Text(Chat) is string chat)
                contacts.Add(IsWebLink(chat) ? new Contact(ChatName(chat), "Open the chat", chat) : new Contact(ChatName(chat), chat, null));
            if (Text(Link) is string link) contacts.Add(new Contact("Web", new Uri(link).Host, link));
            return contacts;
        }

        /// <summary>"Teams", "Slack" or "Chat", from a link or from words: an address in this field is a Teams one.</summary>
        private static string ChatName(string chat)
        {
            if (IsWebLink(chat))
            {
                var host = new Uri(chat).Host.ToLowerInvariant();
                return host == "slack.com" || host.EndsWith(".slack.com", StringComparison.Ordinal) ? "Slack" : host.StartsWith("teams.", StringComparison.Ordinal) ? "Teams" : "Chat";
            }
            return chat.IndexOf("slack", StringComparison.OrdinalIgnoreCase) >= 0 ? "Slack" : chat.Contains("@") || chat.IndexOf("teams", StringComparison.OrdinalIgnoreCase) >= 0 ? "Teams" : "Chat";
        }

        /// <summary>
        /// The end of a restart warning on a device: " Contact: 555 0100." What's easiest while the PC is away: a phone, an
        /// address, a chat's name; a link can't be clicked there.
        /// </summary>
        public string ContactLine()
        {
            var contact = Text(Phone) ?? Text(Email) ?? (Text(Chat) is string chat && !IsWebLink(chat) ? chat : null);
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
            ?? (Text(Dark) is string dark ? DarkProblem(dark) : null)
            ?? (Text(Logo) is string logo ? LogoProblem(logo) : null)
            ?? (Text(Icon) is string icon ? IconProblem(icon) : null);

        /// <summary>One printable line: these go into shutdown.exe's comment and window titles.</summary>
        private static string Line(string what, string value, int max)
        {
            var text = Text(value);
            if (text == null) return null;
            if (text.Length > max) return $"{what} can have {max} characters at most.";
            // A backslash before the closing quote of shutdown.exe's comment would end it early.
            return text.Any(c => char.IsControl(c) || c == '"' || c == '\\') ? $"{what} can't contain quotation marks, backslashes or line breaks." : null;
        }

        private static bool IsWebLink(string link) => Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.Host.Length > 0;

        /// <summary>Light colours are fine (their text is dark); one that can't be told apart from the window isn't.</summary>
        public static string AccentProblem(string accent)
        {
            if (!Colors.TryParse(accent, out var color)) return "Enter the colour as #RRGGBB, such as #0F766E.";
            return Colors.Contrast(color, Colors.Parse(BrandPalette.Page)) < 1.3 ? "That colour is too close to white to show on the window. Choose a stronger one." : null;
        }

        public static string DarkProblem(string dark)
        {
            if (!Colors.TryParse(dark, out var color)) return "Enter the dark colour as #RRGGBB, such as #0D211D.";
            return Colors.Contrast(color, Colors.Parse(BrandPalette.White)) < 4.5 ? "The dark colour is too light for text. Choose a darker one, or leave it empty." : null;
        }

        private static string LogoProblem(string logo) => Decode(logo, "logo") is byte[] bytes ? LogoProblem(bytes) : "The logo can't be read.";

        private static string IconProblem(string icon) => Decode(icon, "icon") is byte[] bytes ? IconProblem(bytes) : "The app icon can't be read.";

        private static byte[] Decode(string base64, string what)
        {
            if (string.IsNullOrWhiteSpace(base64)) return null;
            try
            {
                return Convert.FromBase64String(base64);
            }
            catch (FormatException)
            {
                return null;
            }
        }

        /// <summary>A PNG like the logo, and square: Windows shows it from 16 to 256 pixels.</summary>
        public static string IconProblem(byte[] png)
        {
            if (LogoProblem(png) is string problem) return problem.Replace("The logo", "The app icon");
            long width = Number(png, 16), height = Number(png, 20);
            if (width != height) return "The app icon has to be square.";
            return width < MinIconPixels ? $"The app icon has to be {MinIconPixels} × {MinIconPixels} pixels or larger; 256 × 256 is best." : null;
        }

        /// <summary>Width over height, from the PNG's header; 0 when it isn't one.</summary>
        public static double Aspect(string base64)
        {
            var png = Decode(base64, "logo");
            if (png == null || LogoProblem(png) != null) return 0;
            return (double)Number(png, 16) / Number(png, 20);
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

    }

    /// <summary>One way to reach support: "Email", "it@contoso.example", "mailto:…" (null: nothing to open).</summary>
    public sealed class Contact
    {
        public Contact(string label, string text, string opens)
        {
            Label = label;
            Text = text;
            Opens = opens;
        }

        public string Label { get; }
        public string Text { get; }
        public string Opens { get; }
    }
}
