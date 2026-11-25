using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Flows;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Gui
{
    /// <summary>
    /// ESU and Updates: ESU and the newest updates for a device already on Windows 10 22H2, with no upgrade (the esu command).
    /// The page says, per year, whether ESU is active, how up to date Windows is, and where the keys and updates come from.
    /// </summary>
    internal partial class MainWindow
    {
        /// <summary>A build the operator chose for the keys and updates; null uses the Windows 10 build beside the tool, if any.</summary>
        private string _esuSource;
        private bool _esuEligible;

        private sealed class EsuPageFacts
        {
            public List<KeyValuePair<string, string>> Facts { get; set; }
            public string Summary { get; set; }
            public bool Eligible { get; set; }
        }

        private void RefreshEsuPage()
        {
            var source = EsuSource();
            TxtEsuSource.Text = source != null ? "Build: " + Path.GetFileName(source) : "Microsoft Update Catalog";
            TxtEsuSourceSub.Text = source == null
                ? "No Windows 10 build beside the tool: you type the keys when you install, and the updates are downloaded from Microsoft."
                : File.Exists(source + PackageIndex.EsuSuffix) ? "Its ESU keys and updates are used."
                : "Its updates are used; you type the keys when you install.";
            LstEsuFacts.ItemsSource = new List<KeyValuePair<string, string>> { new KeyValuePair<string, string>("ESU", "Checking this device…") };
            // Until the device is read, the button doesn't yet know whether it installs or sends to This Device.
            BtnEsuInstall.IsEnabled = false;
            Task.Run(() => ReadEsuFacts()).ContinueWith(t => Dispatcher.BeginInvoke((Action)(() =>
            {
                var result = t.IsFaulted
                    ? new EsuPageFacts { Summary = "This device's ESU state couldn't be read: " + t.Exception?.GetBaseException().Message, Facts = new List<KeyValuePair<string, string>>() }
                    : t.Result;
                LstEsuFacts.ItemsSource = result.Facts;
                TxtEsuSub.Text = result.Summary;
                _esuEligible = result.Eligible;
                BtnEsuInstall.Content = result.Eligible ? "Install ESU and Updates…" : "Go to This Device";
                BtnEsuInstall.IsEnabled = !_busy;
            })));
        }

        /// <summary>Reads what ESU and Windows Update would report, off the window's thread: licensing and the Catalog take seconds.</summary>
        private static EsuPageFacts ReadEsuFacts()
        {
            SystemProbe.ReadVersion(out var edition, out _, out var build, out var ubr);
            var facts = new List<KeyValuePair<string, string>> { new KeyValuePair<string, string>("Windows", $"Windows 10 {edition}, build {build}.{ubr}") };
            if (build != Thresholds.TargetBuild)
                return new EsuPageFacts { Facts = facts, Summary = $"ESU is for Windows 10 22H2. This device runs build {build}: upgrade it on This Device first." };
            var family = Routing.Classify(edition);
            if (family != Family.Pro && family != Family.Enterprise)
                return new EsuPageFacts { Facts = facts, Summary = $"This tool installs ESU on Windows 10 Pro and Enterprise; this device runs {edition}." };

            int yearNow = Math.Max(1, Keys.EsuYearFor(DateTime.Today));
            var missing = new List<int>();
            for (int year = 1; year <= 3; year++)
            {
                bool active = Licensing.IsLicensed(Keys.EsuActivationId(year));
                if (!active && year <= yearNow) missing.Add(year);
                facts.Add(new KeyValuePair<string, string>($"ESU Year {year}",
                    active ? "Active" : year <= yearNow ? "Not active" : $"Not needed yet (starts {YearStart(year):d MMMM yyyy})"));
            }
            bool prep = Licensing.HotfixInstalled(Thresholds.EsuPrepKb);
            facts.Add(new KeyValuePair<string, string>("ESU preparation", prep ? "Installed" : "Missing: installed with ESU"));

            string updates;
            bool upToDate = false;
            try
            {
                var log = new Logger(Path.Combine(Path.GetTempPath(), "WindowsUpgradeTool-window.log"));
                var newest = UpdateResolver.NewestLcu(new CatalogClient(log), SystemProbe.Architecture());
                upToDate = newest == null || Licensing.HotfixInstalled(newest.Kb);
                updates = newest == null ? "Up to date" : upToDate ? $"Up to date (KB{newest.Kb})" : $"KB{newest.Kb} from Microsoft isn't installed";
            }
            catch (WebException ex)
            {
                updates = "Couldn't check with Microsoft (" + ex.Message + ")";
            }
            facts.Add(new KeyValuePair<string, string>("Updates", updates));

            var summary = missing.Count > 0
                ? $"ESU {(missing.Count == 1 ? $"Year {missing[0]} isn't" : $"Years {string.Join(" and ", missing)} aren't")} active: this device gets no security updates until {(missing.Count == 1 ? "it is" : "they are")}."
                : upToDate ? "ESU is active and Windows is up to date." : "ESU is active; newer updates are ready to install.";
            return new EsuPageFacts { Facts = facts, Summary = summary, Eligible = true };
        }

        /// <summary>The day an ESU year starts: Year 1 on 14 October 2025, each next one a year on (Keys.EsuYearFor).</summary>
        private static DateTime YearStart(int year) => year == 1 ? new DateTime(2025, 10, 14) : year == 2 ? new DateTime(2026, 10, 14) : new DateTime(2027, 10, 13);

        private string EsuSource()
        {
            if (_esuSource != null && File.Exists(_esuSource)) return _esuSource;
            return EsuFlow.KitIso();
        }

        private void BtnEsuSource_Click(object sender, RoutedEventArgs e)
        {
            var iso = PickIso(EsuSource() ?? ExeDir, "Windows 10 build (an ISO made with Build ISO)");
            if (iso == null) return;
            var manifest = ReadShared<MediaManifest>(iso + PackageIndex.ManifestSuffix);
            if (manifest == null || Targets.FromStored(manifest.Target) != Target.Win10)
            {
                Problem("Choose a Windows 10 build", Path.GetFileName(iso) + " isn't a Windows 10 ISO made with Build ISO: its settings file is missing or it's for Windows 11.");
                return;
            }
            _esuSource = iso;
            RefreshEsuPage();
        }

        /// <summary>The keys come from the build when it has them; otherwise they're typed here, the years up to the one in effect.</summary>
        private void BtnEsuInstall_Click(object sender, RoutedEventArgs e)
        {
            if (!_esuEligible)
            {
                NavDevice.IsChecked = true;
                return;
            }
            var source = EsuSource();
            List<string> maks = null;
            if (source == null || !File.Exists(source + PackageIndex.EsuSuffix))
            {
                int yearNow = Math.Max(1, Keys.EsuYearFor(DateTime.Today));
                var boxes = new List<PasswordBox>();
                var rows = new StackPanel();
                for (int year = 1; year <= yearNow; year++)
                {
                    var box = new PasswordBox { Style = (Style)FindResource("KeyField"), Width = 260 };
                    KeyFields.Attach(box);
                    System.Windows.Automation.AutomationProperties.SetName(box, $"Year {year} key");
                    boxes.Add(box);
                    rows.Children.Add(SheetWindow.Field($"Year {year} key", box, boxes.Count == 1));
                }
                var body = new StackPanel { Children = { SheetWindow.Group(rows), SheetWindow.Note("Your organization's ESU keys (MAK), from the volume licensing portal. Each year needs the years before it.") } };
                if (!SheetWindow.Ask(this, "Type the ESU keys", "The keys are installed and activated on this device, Year 1 first.", "Continue",
                        glyph: Glyph("GlyphInfo"), body: body, validate: () =>
                        {
                            maks = boxes.Select(b => Keys.Normalize(b.Password)).ToList();
                            return EsuBlob.Problem(maks);
                        }))
                    return;
            }
            Start(new Options { Command = Command.Esu, Iso = source, EsuMaks = maks });
        }
    }
}
