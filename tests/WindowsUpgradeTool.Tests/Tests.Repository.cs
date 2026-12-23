using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Tests
{
    // The repository read as text: what the compiler can't check.
    public static partial class Tests
    {
        /// <summary>
        /// Every style, brush and glyph the window names exists, and Theme.xaml defines each before using it. The compiler
        /// checks names and handlers; a missing resource only fails when the window opens on Windows.
        /// </summary>
        public static void WindowResourcesResolve()
        {
            var gui = Path.Combine(RepositoryRoot(), "src", "WindowsUpgradeTool", "Gui");
            var theme = File.ReadAllText(Path.Combine(gui, "Theme.xaml"));
            var themeKeys = new HashSet<string>(Regex.Matches(theme, "x:Key=\"([^\"]+)\"").Cast<Match>().Select(m => m.Groups[1].Value));
            var missing = new List<string>();
            foreach (Match use in Regex.Matches(theme, @"\{StaticResource ([^}\s]+)\}"))
            {
                int defined = theme.IndexOf($"x:Key=\"{use.Groups[1].Value}\"", StringComparison.Ordinal);
                if (defined < 0 || defined > use.Index) missing.Add("Theme.xaml uses " + use.Groups[1].Value + " before defining it");
            }
            foreach (Match use in Regex.Matches(theme, @"\{DynamicResource ([^}\s]+)\}"))
                if (!themeKeys.Contains(use.Groups[1].Value)) missing.Add("Theme.xaml uses " + use.Groups[1].Value + ", which it doesn't define");
            // The branding swaps these brushes while the window is open: a static reference would keep the old colour.
            foreach (var file in Directory.GetFiles(gui, "*.xaml"))
                foreach (Match use in Regex.Matches(File.ReadAllText(file), @"\{StaticResource (Accent\w*)\}"))
                    missing.Add($"{Path.GetFileName(file)} refers to {use.Groups[1].Value} as a static resource");
            foreach (var file in Directory.GetFiles(gui, "*.xaml").Where(f => Path.GetFileName(f) != "Theme.xaml"))
            {
                var xaml = File.ReadAllText(file);
                foreach (Match use in Regex.Matches(xaml, @"\{(?:Static|Dynamic)Resource ([^}\s]+)\}"))
                {
                    var key = use.Groups[1].Value;
                    if (themeKeys.Contains(key)) continue;
                    int defined = xaml.IndexOf($"x:Key=\"{key}\"", StringComparison.Ordinal);
                    if (defined < 0 || defined > use.Index) missing.Add($"{Path.GetFileName(file)} uses {key}, defined nowhere before it");
                }
            }
            // Glyph names written as plain strings (lists of samples, lookups by name) count too.
            foreach (var file in Directory.GetFiles(gui, "*.cs"))
                foreach (Match glyph in Regex.Matches(File.ReadAllText(file), @"""(Glyph[A-Z]\w+)"""))
                    if (!themeKeys.Contains(glyph.Groups[1].Value)) missing.Add($"{Path.GetFileName(file)} names {glyph.Groups[1].Value}, which Theme.xaml doesn't define");
            foreach (var file in Directory.GetFiles(gui, "*.cs"))
                foreach (Match use in Regex.Matches(File.ReadAllText(file), @"(?:\bGlyph\(|\bSetGlyph\([^,()]+,\s*|FindResource\(|\bStyleOf\()""([^""]+)"""))
                    if (!themeKeys.Contains(use.Groups[1].Value)) missing.Add($"{Path.GetFileName(file)} names {use.Groups[1].Value}, which Theme.xaml doesn't define");
            Assert.True(missing.Count == 0, string.Join("; ", missing.Distinct()));
        }

        /// <summary>
        /// No product key in the code or the tests, and no ESU key file (*.esu.dat) beside them: real keys stay beside the
        /// ISOs a build makes. Public keys and made-up ones are allowed by name.
        /// </summary>
        public static void NoProductKeysInTheRepository()
        {
            var allowed = new HashSet<string>
            {
                Keys.ProGvlk, Keys.EnterpriseGvlk,                                      // Microsoft's public KMS client keys
                HomeKey, "BCDEF-GHIJK-LMNOP-QRSTV-WXYZ2", "QQQQQ-WWWWW-EEEEE-RRRRR-TTTTT", // made up for the tests
            };
            var root = RepositoryRoot();
            var found = new List<string>();
            foreach (var file in RepositoryFiles(root))
            {
                var name = Path.GetFileName(file);
                var relative = file.Substring(root.Length + 1);
                if (name.EndsWith(".esu.dat", StringComparison.OrdinalIgnoreCase) || name.Equals("esu.dat", StringComparison.OrdinalIgnoreCase))
                {
                    found.Add(relative + " is an ESU key file");
                    continue;
                }
                if (!TextExtensions.Contains(Path.GetExtension(file))) continue;
                foreach (Match key in Regex.Matches(File.ReadAllText(file), @"\b[A-Z0-9]{5}(?:-[A-Z0-9]{5}){4}\b"))
                    if (!allowed.Contains(key.Value) && !key.Value.Contains("XXXXX"))
                        found.Add($"{relative} holds a key-shaped {key.Value.Substring(0, 5)}-…; if it's public or made up, allow it in Tests.Repository.cs");
            }
            Assert.True(found.Count == 0, string.Join("; ", found));
        }

        /// <summary>Show Me points at controls that exist, on pages that exist: a renamed button fails here, not in front of a user.</summary>
        public static void HelpToursPointAtRealControls()
        {
            var gui = Path.Combine(RepositoryRoot(), "src", "WindowsUpgradeTool", "Gui");
            var names = new HashSet<string>(Regex.Matches(File.ReadAllText(Path.Combine(gui, "MainWindow.xaml")), "x:Name=\"([^\"]+)\"").Cast<Match>().Select(m => m.Groups[1].Value));
            var pageEnum = Regex.Match(File.ReadAllText(Path.Combine(gui, "MainWindow.xaml.cs")), @"enum Page \{([^}]*)\}").Groups[1].Value;
            var pages = new HashSet<string>(pageEnum.Split(',').Select(p => p.Trim()).Where(p => p.Length > 0));
            var wrong = new List<string>();
            foreach (var topic in HelpContent.Topics)
                foreach (var stop in topic.Tour)
                {
                    if (!names.Contains(stop.Target)) wrong.Add($"{topic.Id}: no control named {stop.Target}");
                    if (!pages.Contains(stop.Page)) wrong.Add($"{topic.Id}: no page {stop.Page}");
                    if (string.IsNullOrWhiteSpace(stop.Text)) wrong.Add($"{topic.Id}: a stop at {stop.Target} says nothing");
                }
            Assert.True(pages.Count > 3, "the Page enum was read");
            Assert.True(wrong.Count == 0, string.Join("; ", wrong));
        }

        /// <summary>Every button or label the help quotes ("[Upgrade Now…]") is one the window really shows.</summary>
        public static void HelpQuotesTheWindowsOwnLabels()
        {
            var gui = Path.Combine(RepositoryRoot(), "src", "WindowsUpgradeTool", "Gui");
            // The window's own markup and code, and Core's words it shows (the checks' fix buttons are named there).
            var core = Path.Combine(RepositoryRoot(), "src", "WindowsUpgradeTool", "Core");
            var window = string.Join("\n", Directory.GetFiles(gui, "*.xaml").Concat(Directory.GetFiles(gui, "*.cs"))
                .Concat(Directory.GetFiles(core, "*.cs").Where(f => Path.GetFileName(f) != "HelpContent.cs")).Select(File.ReadAllText));
            var missing = new List<string>();
            foreach (var topic in HelpContent.Topics)
                foreach (var text in topic.Blocks.SelectMany(b => new[] { b.Text }.Concat(b.Items)).Where(s => s != null))
                    foreach (Match label in Regex.Matches(text, @"\[([^\]]+)\]"))
                        // Exactly the label: as written ("Check"), or with a count after it ("Needs Attention {count}").
                        if (!window.Contains("\"" + label.Groups[1].Value + "\"") && !window.Contains("\"" + label.Groups[1].Value + " {"))
                            missing.Add($"{topic.Id}: [{label.Groups[1].Value}]");
            Assert.True(missing.Count == 0, "quoted but not in the window: " + string.Join("; ", missing.Distinct()));
        }

        /// <summary>Every topic says something, links only to topics that exist, sits in a section, and its examples are drawn.</summary>
        public static void HelpTopicsAreComplete()
        {
            var ids = HelpContent.Topics.Select(t => t.Id).ToList();
            Assert.True(ids.Count == ids.Distinct().Count(), "topic ids are unique");
            var helpWindow = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "WindowsUpgradeTool", "Gui", "HelpWindow.cs"));
            var wrong = new List<string>();
            foreach (var topic in HelpContent.Topics)
            {
                if (string.IsNullOrWhiteSpace(topic.Title) || string.IsNullOrWhiteSpace(topic.Summary) || topic.Blocks.Length == 0) wrong.Add(topic.Id + ": empty");
                if (!HelpContent.Sections.Contains(topic.Section)) wrong.Add(topic.Id + ": unknown section " + topic.Section);
                foreach (var related in topic.Related.Where(r => !ids.Contains(r))) wrong.Add($"{topic.Id}: links to missing {related}");
                foreach (var example in topic.Blocks.Where(b => b.Kind == HelpKind.Example))
                {
                    if (!HelpContent.ExampleKeys.Contains(example.Example)) wrong.Add($"{topic.Id}: unknown example {example.Example}");
                    if (!helpWindow.Contains($"case \"{example.Example}\":")) wrong.Add($"{topic.Id}: the help window doesn't draw {example.Example}");
                }
                foreach (var term in topic.Blocks.Where(b => b.Kind == HelpKind.Terms).SelectMany(b => b.Items).Where(i => !i.Contains("|"))) wrong.Add($"{topic.Id}: term without meaning: {term}");
            }
            foreach (var section in HelpContent.Sections.Where(s => HelpContent.Topics.All(t => t.Section != s))) wrong.Add("empty section " + section);
            Assert.True(wrong.Count == 0, string.Join("; ", wrong));
            Assert.Equal("upgrade", HelpContent.Search("upgrade now")[0].Id, "a search finds by title first");
            Assert.True(HelpContent.Search("tpm").Any(t => t.Id == "windows11-prepare"), "a search finds by text");
        }

        /// <summary>WMI queries whose instances invoke a method must select the full instance (key property included), and never abort Setup.</summary>
        public static void WmiMethodQueriesCarryInstancePath()
        {
            var winSetup = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "WindowsUpgradeTool", "Platform", "WinSetup.cs"));
            var match = Regex.Match(winSetup, @"private static string SetupHostAccount\(\)(?<body>[\s\S]*?)^\s{8}\}", RegexOptions.Multiline);
            Assert.True(match.Success, "SetupHostAccount() found in WinSetup.cs");
            var body = match.Groups["body"].Value;
            Assert.True(body.Contains("SELECT * FROM Win32_Process WHERE Name = 'SetupHost.exe'"), "SetupHostAccount selects full Win32_Process instance for GetOwner");
            Assert.True(!body.Contains("SELECT ProcessId FROM Win32_Process"), "SetupHostAccount does not project ProcessId without the WMI key");
            Assert.True(body.Contains("InvalidOperationException"), "SetupHostAccount catches InvalidOperationException so WMI state errors never abort Setup");
        }

        /// <summary>
        /// Event handlers inside a Style Setter's value (such as a ContextMenu MenuItem Click) trigger a
        /// PresentationBuildTasks BAML compiler bug on net46 that corrupts connectionId mappings and crashes at runtime.
        /// </summary>
        public static void NoEventHandlersInStyleSetters()
        {
            var events = new HashSet<string>(StringComparer.Ordinal)
            {
                "Click", "Checked", "Unchecked", "SelectionChanged", "TextChanged", "KeyDown", "PreviewKeyDown",
                "MouseLeftButtonUp", "PreviewMouseLeftButtonDown", "MouseDoubleClick", "Loaded", "Opened", "Closed",
            };
            var gui = Path.Combine(RepositoryRoot(), "src", "WindowsUpgradeTool", "Gui");
            var found = new List<string>();
            foreach (var file in Directory.GetFiles(gui, "*.xaml"))
            {
                var doc = XDocument.Load(file);
                var name = Path.GetFileName(file);
                foreach (var setter in doc.Descendants().Where(e => e.Name.LocalName == "Setter"))
                {
                    var property = setter.Attribute("Property")?.Value ?? "(unknown)";
                    foreach (var desc in setter.Descendants())
                        foreach (var attr in desc.Attributes().Where(a => events.Contains(a.Name.LocalName)))
                            found.Add($"{name}: Setter Property=\"{property}\" contains <{desc.Name.LocalName} {attr.Name.LocalName}=\"{attr.Value}\"/>");
                }
            }
            Assert.True(found.Count == 0,
                "PresentationBuildTasks BAML connectionId corruption bug: move event handlers out of Style Setter values (e.g. attach ContextMenu directly in DataTemplate). Found: "
                + string.Join("; ", found));
        }

        /// <summary>
        /// WPF's DisplayMemberPath sets ItemsControl.ItemTemplateSelector rather than SelectionBoxItemTemplate.
        /// A custom ComboBox ControlTemplate must bind ContentTemplateSelector to ItemTemplateSelector so
        /// KeyValuePair items don't fall back to ToString() ("[key, value]") in the closed selection box.
        /// </summary>
        public static void ComboBoxTemplateBindsItemTemplateSelector()
        {
            var gui = Path.Combine(RepositoryRoot(), "src", "WindowsUpgradeTool", "Gui");
            int templates = 0;
            var problems = new List<string>();
            foreach (var file in Directory.GetFiles(gui, "*.xaml"))
            {
                var doc = XDocument.Load(file);
                var name = Path.GetFileName(file);
                foreach (var tpl in doc.Descendants().Where(e => e.Name.LocalName == "ControlTemplate"))
                {
                    var target = tpl.Attribute("TargetType")?.Value;
                    if (target != "ComboBox" && target != "{x:Type ComboBox}") continue;
                    templates++;
                    foreach (var presenter in tpl.Descendants().Where(e => e.Name.LocalName == "ContentPresenter"))
                    {
                        var content = presenter.Attribute("Content")?.Value ?? "";
                        if (!content.Contains("SelectionBoxItem")) continue;
                        var contentTemplate = presenter.Attribute("ContentTemplate")?.Value ?? "";
                        var selector = presenter.Attribute("ContentTemplateSelector")?.Value ?? "";
                        if (!contentTemplate.Contains("SelectionBoxItemTemplate"))
                            problems.Add($"{name}: SelectionBoxItem ContentPresenter missing ContentTemplate=\"{{TemplateBinding SelectionBoxItemTemplate}}\"");
                        if (!selector.Contains("ItemTemplateSelector"))
                            problems.Add($"{name}: SelectionBoxItem ContentPresenter missing ContentTemplateSelector=\"{{TemplateBinding ItemTemplateSelector}}\"");
                    }
                }
                foreach (var combo in doc.Descendants().Where(e => e.Name.LocalName == "ComboBox"))
                {
                    var display = combo.Attribute("DisplayMemberPath")?.Value;
                    if (string.IsNullOrEmpty(display)) continue;
                    var textPath = combo.Attribute("TextSearch.TextPath")?.Value;
                    if (!string.Equals(textPath, display, StringComparison.Ordinal))
                        problems.Add($"{name}: ComboBox '{combo.Attribute(XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml"))?.Value}' has DisplayMemberPath=\"{display}\" without matching TextSearch.TextPath=\"{display}\"");
                }
            }
            Assert.True(templates > 0, "At least one ComboBox ControlTemplate found in Gui/*.xaml");
            Assert.True(problems.Count == 0, "ComboBox ControlTemplate/TextSearch binding issue: " + string.Join("; ", problems));
        }

        /// <summary>
        /// OpacityMask on ScrollContentPresenter forces offscreen alpha compositing and silently disables ClearType across
        /// every scrollable page.
        /// </summary>
        public static void PageScrollKeepsClearType()
        {
            var themePath = Path.Combine(RepositoryRoot(), "src", "WindowsUpgradeTool", "Gui", "Theme.xaml");
            var doc = XDocument.Load(themePath);
            var pageScroll = doc.Descendants().FirstOrDefault(e =>
                e.Name.LocalName == "Style" && e.Attributes().Any(a => a.Name.LocalName == "Key" && a.Value == "PageScroll"));
            Assert.True(pageScroll != null, "PageScroll style found in Theme.xaml");
            var hasOpacityMask = pageScroll.Descendants().Any(e => e.Name.LocalName.EndsWith(".OpacityMask", StringComparison.Ordinal));
            Assert.True(!hasOpacityMask, "PageScroll must not apply OpacityMask to ScrollContentPresenter (it disables ClearType)");
        }

        private static readonly HashSet<string> TextExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".cs", ".xaml", ".csproj", ".props", ".targets", ".json", ".md", ".txt", ".ps1", ".psm1", ".cmd", ".bat", ".xml", ".yml", ".yaml", ".html", ".manifest",
        };

        /// <summary>The folder with WindowsUpgradeTool.sln, above wherever the tests run from.</summary>
        private static string RepositoryRoot()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "WindowsUpgradeTool.sln"))) return dir.FullName;
            throw new Exception("WindowsUpgradeTool.sln not found above " + AppContext.BaseDirectory);
        }

        /// <summary>The repository's own files: not build output, git's folder or the worktrees agents make.</summary>
        private static IEnumerable<string> RepositoryFiles(string root)
        {
            var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bin", "obj", ".git", ".vs", ".claude" };
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                var dir = pending.Pop();
                foreach (var file in Directory.GetFiles(dir)) yield return file;
                foreach (var sub in Directory.GetDirectories(dir).Where(d => !skip.Contains(Path.GetFileName(d)))) pending.Push(sub);
            }
        }
    }
}
