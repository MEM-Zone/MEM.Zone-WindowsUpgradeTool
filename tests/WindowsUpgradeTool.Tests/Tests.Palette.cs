using System;
using System.Linq;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Tests
{
    public static partial class Tests
    {
        private static double Ratio(string a, string b) => Colors.Contrast(Colors.Parse(a), Colors.Parse(b));

        public static void PaletteKeepsEveryRoleReadable()
        {
            foreach (var main in new[] { "#14F0C5", "#EB1700", "#0063D1", "#0F766E", "#7C3AED", "#C2410C", "#FFD400", "#000000", "#E0115F", "#808080" })
            {
                var p = BrandPalette.From(main);
                Assert.True(Ratio(p.OnFill, p.Fill) >= 4.5, $"{main}: button text {p.OnFill} on {p.Fill}");
                Assert.True(Ratio(p.Text, BrandPalette.Sidebar) >= 4.5, $"{main}: links {p.Text} on the sidebar");
                Assert.True(Ratio(p.Strong, BrandPalette.Track) >= 3, $"{main}: progress {p.Strong} on the track");
                Assert.True(Ratio(p.Strong, p.Tint) >= 3, $"{main}: the selected page's marker {p.Strong} on {p.Tint}");
                Assert.True(Ratio(p.Text, p.Tint) >= 4.5, $"{main}: links on the selected row");
                Assert.True(p.Brushes().Values.All(v => Colors.TryParse(v, out _)), main + ": all colours");
            }
        }

        public static void TheWindowUsesTheBrandsRolesNotItsRawColour()
        {
            var dir = new System.IO.DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !System.IO.Directory.Exists(System.IO.Path.Combine(dir.FullName, "src", "WindowsUpgradeTool", "Gui"))) dir = dir.Parent;
            var gui = System.IO.Path.Combine(dir.FullName, "src", "WindowsUpgradeTool", "Gui");
            foreach (var file in System.IO.Directory.GetFiles(gui).Where(f => f.EndsWith(".xaml") || f.EndsWith(".cs")))
                foreach (var line in System.IO.File.ReadAllLines(file))
                {
                    var at = System.IO.Path.GetFileName(file) + ": " + line.Trim();
                    // The main colour as is only fills: as text or a line it can be as light as MEM.Zone's turquoise.
                    if (line.Contains("{DynamicResource Accent}") || line.Contains("FindResource(\"Accent\")"))
                        Assert.True(line.Contains("Background"), "the raw main colour only as a background: " + at);
                    Assert.True(!line.Contains("#E3EDFA") && !line.Contains("#990063D1"), "an old fixed blue: " + at);
                }
        }

        public static void WindowsIsUpToDateByItsBuild()
        {
            Assert.True(EsuStatus.UpToDate(7850, 7850, false), "the same build, the update listed under another number");
            Assert.True(EsuStatus.UpToDate(7851, 7850, false), "a newer build contains it");
            Assert.True(!EsuStatus.UpToDate(6456, 7850, false), "older: it's missing");
            Assert.True(EsuStatus.UpToDate(6456, 0, true) && !EsuStatus.UpToDate(9999, 0, false), "without the build, its number decides");
        }

        public static void EsuYearsReadPlainly()
        {
            Assert.Equal("Year 2", EsuStatus.Years(new[] { 2 }), "one year");
            Assert.Equal("Years 1 and 2", EsuStatus.Years(new[] { 1, 2 }), "two years");
        }

        public static void ServicingKnowsThePreparationUpdate()
        {
            Assert.True(CbsPackages.IsFor("Package_for_KB5072653~31bf3856ad364e35~amd64~~19041.6574.1.0", "5072653"), "its package");
            Assert.True(CbsPackages.IsFor("Package_1_for_KB5072653~31bf3856ad364e35~amd64~~19041.6574.1.0", "5072653"), "a part of it");
            Assert.True(!CbsPackages.IsFor("Package_for_KB50726530~31bf3856ad364e35~amd64~~1.0", "5072653"), "another KB that starts the same");
            Assert.True(CbsPackages.Installed(112) && CbsPackages.Installed(80) && !CbsPackages.Installed(96) && !CbsPackages.Installed(0), "installed or replaced, not pending");
        }

        public static void PaletteFitsTheTwoBrands()
        {
            var memZone = BrandPalette.From("#14F0C5", "#0D211D");
            Assert.True(memZone.Fill == "#14F0C5" && memZone.OnFill == "#0D211D", "turquoise with dark turquoise text: " + memZone.OnFill);
            Assert.True(!memZone.LooksLikeDanger && memZone.Text != memZone.Fill, "links a darker turquoise: " + memZone.Text);

            var jnj = BrandPalette.From("#EB1700", "#312C2A");
            Assert.True(jnj.LooksLikeDanger, "Scarlet is next to the error red");
            Assert.True(jnj.OnFill == "#FFFFFF" && jnj.Fill == "#EB1700", "white on Scarlet");
            Assert.True(jnj.Text == "#312C2A" && jnj.Tint == BrandPalette.NeutralSelection, "links in Dune, a neutral selection");
            Assert.Equal("#1D1D1F", BrandPalette.From("#EB1700").Text, "without a dark colour, ink");
            Assert.Equal("#1D1D1F", BrandPalette.From("#EB1700", "#BBBBBB").Text, "a dark colour too light for text isn't used");
            Assert.True(BrandPalette.From("#E0115F").LooksLikeDanger == false || Oklch.HueDistance(Oklch.From(Colors.Parse("#E0115F")).H, 26) < 20,
                "hue distance wraps round 0");
            Assert.True(Oklch.HueDistance(355, 5) == 10, "350 and 10 degrees are close");
        }
    }
}
