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

        private sealed class EsuFinding
        {
            public Severity Severity { get; set; }
            public string Title { get; set; }
            public string Detail { get; set; }
        }

        private sealed class EsuPageFacts
        {
            public List<EsuFinding> Checks { get; set; } = new List<EsuFinding>();
            public string Headline { get; set; }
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
            SetGlyph(ImgEsuSummary, "GlyphRunning");
            TxtEsuSummary.Text = "Checking this device…";
            TxtEsuSummarySub.Text = "ESU's licences and Microsoft's newest updates take a few seconds to read.";
            LstEsuIssues.ItemsSource = null;
            RowEsuPassed.Visibility = Visibility.Collapsed;
            LstEsuPassed.Visibility = Visibility.Collapsed;
            TglEsuPassed.IsChecked = false;
            BtnEsuCheck.IsEnabled = false;
            // Until the device is read, the button doesn't yet know whether it installs or sends to This Device.
            BtnEsuInstall.IsEnabled = false;
            Task.Run(() => ReadEsuFacts()).ContinueWith(t => Dispatcher.BeginInvoke((Action)(() =>
            {
                var result = t.IsFaulted
                    ? new EsuPageFacts
                    {
                        Headline = "This device's ESU state couldn't be read",
                        Checks = { new EsuFinding { Severity = Severity.Warn, Title = "Couldn't read ESU", Detail = t.Exception?.GetBaseException().Message } },
                    }
                    : t.Result;
                ShowEsuChecks(result);
                _esuEligible = result.Eligible;
                BtnEsuInstall.Content = result.Eligible ? "Install ESU and Updates…" : "Go to This Device";
                BtnEsuInstall.IsEnabled = !_busy;
                BtnEsuCheck.IsEnabled = true;
            })));
        }

        private void ShowEsuChecks(EsuPageFacts result)
        {
            IssueRow Row(EsuFinding c) => new IssueRow
            {
                Glyph = Glyph(c.Severity == Severity.Stop ? "GlyphProblem" : c.Severity == Severity.Warn ? "GlyphWarning" : c.Severity == Severity.Info ? "GlyphInfo" : "GlyphPassed"),
                GlyphName = c.Severity == Severity.Stop ? "Problem" : c.Severity == Severity.Warn ? "Warning" : c.Severity == Severity.Info ? "Information" : "Passed",
                Title = c.Title,
                Detail = c.Detail,
            };
            var checks = result.Checks;
            LstEsuIssues.ItemsSource = checks.Where(c => c.Severity == Severity.Stop).Concat(checks.Where(c => c.Severity == Severity.Warn)).Select(Row).ToList();
            var passed = checks.Where(c => c.Severity == Severity.Pass || c.Severity == Severity.Info).ToList();
            LstEsuPassed.ItemsSource = passed.Select(Row).ToList();
            TxtEsuPassed.Text = $"{passed.Count} check{(passed.Count == 1 ? "" : "s")} passed";
            RowEsuPassed.Visibility = Show(passed.Count > 0);
            int stops = checks.Count(c => c.Severity == Severity.Stop);
            int warns = checks.Count(c => c.Severity == Severity.Warn);
            SetGlyph(ImgEsuSummary, stops > 0 ? "GlyphAction" : warns > 0 ? "GlyphWarning" : "GlyphPassed");
            TxtEsuSummary.Text = result.Headline;
            TxtEsuSummarySub.Text = string.Join(" · ", new[]
            {
                stops > 0 ? $"{stops} problem{(stops == 1 ? "" : "s")}" : null,
                warns > 0 ? $"{warns} warning{(warns == 1 ? "" : "s")}" : null,
                $"{passed.Count} check{(passed.Count == 1 ? "" : "s")} passed",
                "checked just now",
            }.Where(p => p != null));
        }

        private void BtnEsuCheck_Click(object sender, RoutedEventArgs e) => RefreshEsuPage();

        private void TglEsuPassed_Changed(object sender, RoutedEventArgs e)
        {
            bool open = TglEsuPassed.IsChecked == true;
            LstEsuPassed.Visibility = Show(open);
            TglEsuPassed.Content = open ? "Hide" : "Show";
        }

        /// <summary>Reads what ESU and Windows Update would report, off the window's thread: licensing and the Catalog take seconds.</summary>
        private static EsuPageFacts ReadEsuFacts()
        {
            SystemProbe.ReadVersion(out var edition, out _, out var build, out var ubr);
            // What needs attention goes to this device's log, with what IT needs to act on it.
            var log = new Logger(Program.LogFile(new Options { Command = Command.Esu }), echo: false);
            var page = new EsuPageFacts();
            void Add(Severity severity, string title, string detail = null) =>
                page.Checks.Add(new EsuFinding { Severity = severity, Title = title, Detail = detail });

            if (build != Thresholds.TargetBuild)
            {
                Add(Severity.Stop, $"This device runs Windows 10 build {build}", "ESU is for Windows 10 22H2: upgrade it on This Device first.");
                page.Headline = "Upgrade to Windows 10 22H2 first";
                return Logged(page, log);
            }
            var family = Routing.Classify(edition);
            if (family != Family.Pro && family != Family.Enterprise)
            {
                Add(Severity.Stop, $"This device runs Windows 10 {edition}", "This tool installs ESU on Windows 10 Pro and Enterprise.");
                page.Headline = "ESU can't be installed on this edition";
                return Logged(page, log);
            }
            Add(Severity.Pass, $"Windows 10 {edition} 22H2", $"Build {build}.{ubr}");
            if (ubr < Thresholds.EsuReadyUbr)
                Add(Severity.Warn, "Windows needs the October 2025 update or later",
                    $"Build {build}.{ubr}; ESU needs {build}.{Thresholds.EsuReadyUbr} (KB5066791) or later. Install ESU and Updates installs it.");
            var windows = Licensing.WindowsStatus();
            if (windows == 1) Add(Severity.Pass, "Windows is activated");
            else Add(Severity.Warn, "Windows itself isn't activated", windows == null ? "No Windows key is installed." : $"Its licence is {EsuStatus.LicenceWords(windows)}.");

            int yearNow = Math.Max(1, Keys.EsuYearFor(DateTime.Today));
            var active = Enumerable.Range(1, 3).ToDictionary(y => y, y => Licensing.IsLicensed(Keys.EsuActivationId(y)));
            var missing = active.Where(a => !a.Value && a.Key <= yearNow).Select(a => a.Key).ToList();
            List<EndpointResult> endpoints = null;
            var reasons = missing.Count > 0 ? EsuDiagnosis.WhyNotActive(missing, log, out endpoints) : new Dictionary<int, string>();
            for (int year = 1; year <= 3; year++)
            {
                if (active[year]) Add(Severity.Pass, $"ESU Year {year} is active");
                else if (year <= yearNow) Add(Severity.Warn, $"ESU Year {year} isn't active", reasons[year]);
                else Add(Severity.Info, $"ESU Year {year} starts {YearStart(year):d MMMM yyyy}", "Nothing to do until then.");
            }
            if (endpoints != null)
            {
                var unreachable = endpoints.Where(e => !e.Ok).ToList();
                if (unreachable.Count == 0) Add(Severity.Pass, "Microsoft's activation addresses are reachable", $"All {endpoints.Count}, with trusted certificates");
                else Add(Severity.Warn, $"{unreachable.Count} of {endpoints.Count} activation addresses can't be reached",
                    string.Join("; ", unreachable.Select(e => $"{e.Host}: {e.Status}")) + ". Allow them through the firewall or proxy.");
            }
            if (Licensing.HotfixInstalled(Thresholds.EsuPrepKb)) Add(Severity.Pass, $"ESU preparation update installed (KB{Thresholds.EsuPrepKb})");
            else Add(Severity.Warn, $"ESU preparation update missing (KB{Thresholds.EsuPrepKb})", "Install ESU and Updates installs it first.");

            bool upToDate = false;
            try
            {
                var newest = UpdateResolver.NewestLcu(new CatalogClient(log), SystemProbe.Architecture());
                upToDate = newest == null || Licensing.HotfixInstalled(newest.Kb);
                if (upToDate) Add(Severity.Pass, "Windows is up to date", newest == null ? null : $"KB{newest.Kb} is installed");
                else Add(Severity.Warn, $"KB{newest.Kb} from Microsoft isn't installed", "Install ESU and Updates installs it.");
            }
            catch (WebException ex)
            {
                Add(Severity.Info, "Couldn't check for newer updates with Microsoft", ex.Message);
            }

            page.Eligible = true;
            page.Headline = missing.Count > 0
                ? $"ESU {(missing.Count == 1 ? $"Year {missing[0]} isn't" : $"Years {string.Join(" and ", missing)} aren't")} active"
                : upToDate ? "ESU is active and Windows is up to date" : "ESU is active; newer updates are ready to install";
            return Logged(page, log);
        }

        /// <summary>The page's outcome in the log, and each issue the diagnosis hasn't logged already.</summary>
        private static EsuPageFacts Logged(EsuPageFacts page, Logger log)
        {
            log.Info("ESU check: " + page.Headline);
            foreach (var issue in page.Checks.Where(c => (c.Severity == Severity.Warn || c.Severity == Severity.Stop) && !c.Title.StartsWith("ESU Year", StringComparison.Ordinal)))
                log.Warn($"ESU check: {issue.Title}" + (string.IsNullOrEmpty(issue.Detail) ? "" : ": " + issue.Detail));
            return page;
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
