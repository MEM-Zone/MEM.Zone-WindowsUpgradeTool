using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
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
            foreach (var file in Directory.GetFiles(gui, "*.cs"))
                foreach (Match use in Regex.Matches(File.ReadAllText(file), @"(?:\bGlyph\(|\bSetGlyph\([^,()]+,\s*|FindResource\()""([^""]+)"""))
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
