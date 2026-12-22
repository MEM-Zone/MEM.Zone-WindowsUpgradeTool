using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Flows;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Gui
{
    internal sealed class EsuLicenseItem
    {
        public ImageSource Glyph { get; set; }
        public string Title { get; set; }
        public string Status { get; set; }
        public Brush StatusBrush { get; set; }
    }

    /// <summary>
    /// ESU and Updates: ESU and the newest updates for a device already on Windows 10 22H2, with no upgrade (the esu command).
    /// The page says, per year, whether ESU is active, how up to date Windows is, and where the keys and updates come from.
    /// </summary>
    internal partial class MainWindow
    {
        /// <summary>A build the operator chose for the keys and updates; null uses the Windows 10 build beside the tool, if any.</summary>
        private string _esuSource;
        private bool _esuEligible;
        private bool _syncingEsuMode;

        [DataContract]
        private sealed class EsuFinding
        {
            [DataMember(Order = 1)] public Severity Severity { get; set; }
            [DataMember(Order = 2)] public string Title { get; set; }
            [DataMember(Order = 3)] public string Detail { get; set; }
        }

        /// <summary>The page's last check, kept in esu-check.json with what it was made on, so it's shown again until it no longer holds.</summary>
        [DataContract]
        private sealed class EsuPageFacts
        {
            [DataMember(Order = 1)] public List<EsuFinding> Checks { get; set; } = new List<EsuFinding>();
            [DataMember(Order = 2)] public string Headline { get; set; }
            [DataMember(Order = 3)] public bool Eligible { get; set; }
            [DataMember(Order = 4)] public DateTime CheckedUtc { get; set; }
            [DataMember(Order = 5)] public string ToolVersion { get; set; }
            /// <summary>"19045.7807": a different build or update level means the check no longer holds.</summary>
            [DataMember(Order = 6)] public string Windows { get; set; }
            /// <summary>The years in effect that aren't active; null when the device can't have ESU.</summary>
            [DataMember(Order = 7)] public List<int> MissingYears { get; set; }
            /// <summary>Null when Microsoft's newest update couldn't be checked.</summary>
            [DataMember(Order = 8)] public bool? UpToDate { get; set; }
            /// <summary>"KB5143583 brings 19045.7943; this device is on 19045.7850."</summary>
            [DataMember(Order = 9)] public string UpdateNote { get; set; }
            /// <summary>The build the updates were compared with; null for Microsoft's newest.</summary>
            [DataMember(Order = 10)] public string Build { get; set; }
            [DataMember(Order = 11)] public int TargetUbr { get; set; }
            [DataMember(Order = 12)] public string TargetMonth { get; set; }
            [DataMember(Order = 13)] public List<int> ActiveYears { get; set; } = new List<int>();
            [DataMember(Order = 14)] public bool DotNetChecked { get; set; }
            [DataMember(Order = 15)] public bool DotNetMissing { get; set; }
            [DataMember(Order = 16)] public string DotNetKb { get; set; }
            [IgnoreDataMember] public bool Incomplete { get; set; }
        }

        private EsuPageFacts _esuFacts;
        private int _esuGen;

        private static string EsuCheckFile => Path.Combine(Paths.WorkDir, "esu-check.json");

        private void InitEsu()
        {
            _esuSource = Existing(_settings.EsuSource);
            _syncingEsuMode = true;
            CmbEsuRelease.ItemsSource = UpdatePicker.AvailableTargetReleases(DateTime.Today);
            SelectRelease(CmbEsuRelease, _settings.EffectiveEsuRelease);
            _syncingEsuMode = false;
            LoadEsuDeviceStrip();
        }

        private static void SelectRelease(ComboBox combo, string key)
        {
            if (combo == null) return;
            combo.SelectedValue = key ?? UpdatePicker.ReleaseLatest;
            if (combo.SelectedIndex < 0 && combo.Items.Count > 0) combo.SelectedIndex = 0;
        }

        private string EsuPinnedMonth() =>
            !_settings.EsuBuildOnly && UpdatePicker.TryParseMonth(_settings.EsuUpdateMonth, out _) ? _settings.EsuUpdateMonth : null;

        private void LoadEsuDeviceStrip()
        {
            try
            {
                SystemProbe.ReadVersion(out var edition, out var installationType, out var build, out var ubr, out var release);
                var arch = SystemProbe.Architecture();
                bool isWin11 = build >= Targets.Win11DeviceFirstBuild;
                var windows = string.Equals(installationType, "Client", StringComparison.OrdinalIgnoreCase)
                    ? Targets.Windows(isWin11 ? Target.Win11 : Target.Win10) : "Windows";
                var version = string.IsNullOrWhiteSpace(release) ? "" : " " + release;
                TxtEsuDeviceName.Text = Environment.MachineName;
                TxtEsuDeviceOs.Text = $"{windows} {EditionName(edition)}{version} (OS build {build}.{ubr}) · {arch}";
                TxtEsuFree.Text = " · " + Text.Gb(new DriveInfo(Paths.SystemDriveRoot).AvailableFreeSpace) + " free on C:";
                TxtEsuBadge.Text = isWin11 ? "Windows 11" : build == Thresholds.TargetBuild ? "Windows 10 22H2" : $"Build {build}";
                PillEsuBadge.Visibility = Visibility.Visible;
            }
            catch (Exception ex) when (ex is ToolException || ex is IOException)
            {
                TxtEsuDeviceName.Text = Environment.MachineName;
                TxtEsuDeviceOs.Text = ex.Message;
                TxtEsuFree.Text = "";
                PillEsuBadge.Visibility = Visibility.Collapsed;
            }
        }

        private void CmbEsuRelease_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded || _syncingEsuMode) return;
            var key = (CmbEsuRelease.SelectedValue as string) ?? UpdatePicker.ReleaseLatest;
            bool buildOnly = key == UpdatePicker.ReleaseIsoOnly;
            string month = !buildOnly && UpdatePicker.TryParseMonth(key, out _) ? key : null;
            if (_settings.EsuBuildOnly == buildOnly && string.Equals(_settings.EsuUpdateMonth, month, StringComparison.OrdinalIgnoreCase)) return;
            _settings.EsuBuildOnly = buildOnly;
            _settings.EsuUpdateMonth = month;
            _settings.Save();
            SyncSettingsUpdatesFromEsu();
            if (_page == Page.Remote && _remoteForUpdates) PrepareRemote();
            else RefreshEsuPage();
        }

        /// <summary>What the kept check has to match: ISO mode includes the build and manifest time; online mode distinguishes Latest from each pinned month.</summary>
        private string EsuBuildStamp(string source)
        {
            if (!_settings.EsuBuildOnly) return EsuPinnedMonth() ?? "LATEST";
            if (source == null) return "ISO|";
            var manifest = source + PackageIndex.ManifestSuffix;
            var ticks = File.Exists(manifest) ? File.GetLastWriteTimeUtc(manifest).Ticks : 0;
            return $"ISO|{source}|{ticks}";
        }

        /// <param name="force">Check Again: run the checks even when the kept ones still hold.</param>
        private void RefreshEsuPage(bool force = false)
        {
            LoadEsuDeviceStrip();
            SyncResultsPathDisplays();
            var source = EsuSource();
            bool buildOnly = _settings.EsuBuildOnly;
            string pinnedMonth = EsuPinnedMonth();
            bool noDotNet = _settings.EsuNoDotNet;
            _syncingEsuMode = true;
            SelectRelease(CmbEsuRelease, _settings.EffectiveEsuRelease);
            _syncingEsuMode = false;
            PillEsuOnline.Style = (Style)FindResource(buildOnly ? "PillLocal" : "PillOnline");
            TxtEsuOnline.Text = buildOnly ? "Offline · ISO Only" : pinnedMonth != null ? "Online · " + pinnedMonth : "Online · Latest";
            TxtEsuOnline.SetResourceReference(TextBlock.ForegroundProperty, buildOnly ? "Label" : "PassedText");
            var stamp = EsuBuildStamp(source);
            bool hasCustomSource = !string.IsNullOrEmpty(_settings.EsuSource) || _esuSource != null;
            BtnEsuSourceClear.Visibility = Show(hasCustomSource);
            bool hasKeysFile = source != null && File.Exists(source + PackageIndex.EsuSuffix);
            TxtEsuSource.Text = source != null ? Path.GetFileName(source)
                : buildOnly ? "No Build ISO selected (required for ISO-only mode)"
                : "Optional — using Microsoft Update directly (will prompt for missing ESU keys)";
            TxtEsuSourceSub.Text = buildOnly
                ? source == null ? "Choose a Windows 10 build ISO, or switch Target release to Latest."
                    : hasKeysFile ? "Has .esu.dat keys · uses this build's updates only." : "No keys file · uses this build's updates; prompts for missing ESU keys."
                : source == null
                ? pinnedMonth != null
                    ? $"Downloads {UpdatePicker.FormatReleaseShort(pinnedMonth)} from Microsoft; prompts for missing ESU keys."
                    : "Downloads the latest updates from Microsoft; prompts for missing ESU keys."
                : hasKeysFile
                ? pinnedMonth != null
                    ? $"Has .esu.dat keys · downloads {UpdatePicker.FormatReleaseShort(pinnedMonth)} from Microsoft."
                    : "Has .esu.dat keys · downloads newer updates from Microsoft."
                : pinnedMonth != null
                ? $"No keys file · downloads {UpdatePicker.FormatReleaseShort(pinnedMonth)} from Microsoft; prompts for missing ESU keys."
                : "No keys file · downloads newer updates from Microsoft; prompts for missing ESU keys.";
            var kept = force ? null : _esuFacts ?? ReadEsuCheck();
            if (kept != null && kept.Build == stamp && (buildOnly || kept.DotNetChecked == !noDotNet) && EsuCheckHolds(kept))
            {
                ShowEsuResult(kept);
                return;
            }
            int gen = ++_esuGen;
            ShowEsuHero(null);
            SetGlyph(ImgEsuSummary, "GlyphRunning");
            TxtEsuSummary.Text = "Checking this device…";
            TxtEsuSummarySub.Text = buildOnly ? "ESU licenses take a few seconds to read."
                : pinnedMonth != null ? $"ESU licenses and {pinnedMonth} updates take a few seconds to read."
                : "ESU licenses and Microsoft's latest updates take a few seconds to read.";
            SecEsuActionRequired.Visibility = Visibility.Visible;
            TxtEsuActionHeader.Text = "Action Required";
            LstEsuIssues.ItemsSource = null;
            LstEsuLicenses.ItemsSource = null;
            TxtEsuLicensesEmpty.Text = "Checking ESU licenses…";
            TxtEsuLicensesEmpty.Visibility = Visibility.Visible;
            RowEsuPassed.Visibility = Visibility.Collapsed;
            LstEsuPassed.Visibility = Visibility.Collapsed;
            TglEsuPassed.IsChecked = false;
            BtnEsuCheck.IsEnabled = false;
            BtnEsuCheckPassed.IsEnabled = false;
            // Until the device is read, the button doesn't yet know whether it installs or sends to Upgrade.
            BtnEsuInstall.IsEnabled = false;
            Task.Run(() => ReadEsuFacts(buildOnly, source, stamp, noDotNet, pinnedMonth)).ContinueWith(t => Dispatcher.BeginInvoke((Action)(() =>
            {
                if (gen != _esuGen) return;
                var result = t.IsFaulted
                    ? new EsuPageFacts
                    {
                        Headline = "This device's ESU state couldn't be read",
                        Checks = { new EsuFinding { Severity = Severity.Warn, Title = "Couldn't read ESU", Detail = t.Exception?.GetBaseException().Message } },
                    }
                    : t.Result;
                if (!t.IsFaulted && !result.Incomplete) KeepEsuCheck(result);
                ShowEsuResult(result);
            })));
        }

        private void ShowEsuResult(EsuPageFacts result)
        {
            _esuFacts = result;
            ShowEsuChecks(result);
            _esuEligible = result.Eligible;
            ShowEsuHero(result);
            BtnEsuInstall.IsEnabled = !_busy;
            BtnEsuCheck.IsEnabled = !_busy;
            BtnEsuCheckPassed.IsEnabled = !_busy;
            BtnEsuSourceClear.IsEnabled = !_busy;
        }

        /// <summary>The main card names the next step: ESU to install, the target update, or up to date.</summary>
        private void ShowEsuHero(EsuPageFacts r)
        {
            bool buildOnly = _settings.EsuBuildOnly;
            string pinnedMonth = EsuPinnedMonth();
            bool known = r?.MissingYears != null;
            bool active = known && r.MissingYears.Count == 0;
            bool done = active && r.UpToDate == true;
            bool newerThanPinned = pinnedMonth != null && done && (r.UpdateNote ?? "").StartsWith("Windows is already newer than ", StringComparison.Ordinal);
            string monthText = r != null ? FormatUpdateMonth(r.TargetMonth) : "";
            string monthSuffix = string.IsNullOrEmpty(monthText) ? "" : " · " + monthText;
            string targetTitle = pinnedMonth != null
                ? (r != null && r.TargetUbr > 0
                    ? $"Update to {Thresholds.TargetBuild}.{r.TargetUbr} · {UpdatePicker.FormatReleaseShort(pinnedMonth)}"
                    : $"Update to {UpdatePicker.FormatReleaseShort(pinnedMonth)}")
                : buildOnly
                    ? (r != null && r.TargetUbr > 0 ? $"Update to {Thresholds.TargetBuild}.{r.TargetUbr}{monthSuffix} (ISO Only)" : "Update from Selected ISO (Offline)")
                    : (r != null && r.TargetUbr > 0 ? $"Update to {Thresholds.TargetBuild}.{r.TargetUbr}{monthSuffix} (Latest)" : "Update to Latest from Microsoft");

            var checks = r?.Checks ?? new List<EsuFinding>();
            TxtEsuTitle.Text = r != null && !r.Eligible && checks.Count > 0 ? "Windows 10 ESU Not Applicable"
                : done ? (newerThanPinned ? $"Newer than {pinnedMonth}" : "Up to date")
                : targetTitle;
            TxtEsuSub.Text = !known ? "Paid security updates for Windows 10 22H2, bought year by year."
                : !active ? $"Activates {EsuStatus.Years(r.MissingYears)} and installs {(buildOnly ? "the selected build's updates" : pinnedMonth != null ? UpdatePicker.FormatReleaseShort(pinnedMonth) : "Microsoft's latest updates")}."
                : done ? (newerThanPinned ? "ESU is active. " + r.UpdateNote : $"ESU is active and Windows has {(buildOnly ? "the selected build's updates" : pinnedMonth != null ? UpdatePicker.FormatReleaseShort(pinnedMonth) : "Microsoft's latest updates")}.")
                : r.UpToDate == false ? "ESU is active. " + r.UpdateNote
                : r.UpdateNote ?? (buildOnly ? "Ready to install updates from the selected build." : "Microsoft's latest updates couldn't be checked. Update installs what's needed.");
            BtnEsuInstall.Content = r != null && !r.Eligible && checks.Count > 0 ? "Go to Upgrade"
                : buildOnly ? "Update from ISO…"
                : pinnedMonth != null ? $"Update to {pinnedMonth}…"
                : "Update to Latest…";
            BtnEsuInstall.Visibility = Show(!done);
        }

        private static string FormatUpdateMonth(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            if (DateTime.TryParseExact(raw.Trim(), "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                return dt.ToString("MMMM yyyy", CultureInfo.InvariantCulture);
            return raw.Trim();
        }

        private static bool EsuCheckHolds(EsuPageFacts kept)
        {
            int build = SystemProbe.CurrentBuild(out var ubr);
            return CheckCache.EsuHolds(kept.CheckedUtc, kept.ToolVersion, kept.Windows, DateTime.UtcNow, Native.LastBootUtc(), Program.Version, $"{build}.{ubr}");
        }

        private static EsuPageFacts ReadEsuCheck()
        {
            try
            {
                return File.Exists(EsuCheckFile) ? Json.ReadFile<EsuPageFacts>(EsuCheckFile) : null;
            }
            // A file this version can't read, or a type the serializer won't take: checked again instead.
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException || ex is InvalidDataContractException)
            {
                return null;
            }
        }

        /// <summary>Kept for the next visit and the next start; without the work folder (not elevated), for this session only.</summary>
        private static void KeepEsuCheck(EsuPageFacts facts)
        {
            try
            {
                Json.WriteFileAtomic(EsuCheckFile, facts);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataContractException || ex is SerializationException)
            {
            }
        }

        /// <summary>After an action that changes ESU or the updates: the next visit checks again.</summary>
        private void ForgetEsuCheck()
        {
            _esuGen++;
            _esuFacts = null;
            Fs.DeleteFileIfExists(EsuCheckFile);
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
            var checks = result.Checks ?? new List<EsuFinding>();
            var issues = checks.Where(c => c.Severity == Severity.Stop).Concat(checks.Where(c => c.Severity == Severity.Warn)).Select(Row).ToList();
            LstEsuIssues.ItemsSource = issues;
            var passed = checks.Where(c => c.Severity == Severity.Pass || c.Severity == Severity.Info).ToList();
            LstEsuPassed.ItemsSource = passed.Select(Row).ToList();
            TxtEsuPassedHeader.Text = $"Passed Checks ({passed.Count})";
            TxtEsuPassed.Text = "Servicing and ESU checks passed";
            RowEsuPassed.Visibility = Show(passed.Count > 0);
            int stops = checks.Count(c => c.Severity == Severity.Stop);
            int warns = checks.Count(c => c.Severity == Severity.Warn);
            TxtEsuActionHeader.Text = issues.Count > 0 ? $"Action Required ({issues.Count})" : "Action Required";
            SecEsuActionRequired.Visibility = Show(issues.Count > 0 || result.Incomplete || !result.Eligible);
            SetGlyph(ImgEsuSummary, stops > 0 ? "GlyphAction" : warns > 0 ? "GlyphWarning" : "GlyphPassed");
            TxtEsuSummary.Text = result.Headline;
            TxtEsuSummarySub.Text = string.Join(" · ", new[]
            {
                stops > 0 ? $"{stops} problem{(stops == 1 ? "" : "s")}" : null,
                warns > 0 ? $"{warns} warning{(warns == 1 ? "" : "s")}" : null,
                $"{passed.Count} check{(passed.Count == 1 ? "" : "s")} passed",
                "checked " + Ago(result.CheckedUtc),
            }.Where(p => p != null));

            int yearNow = Math.Max(1, Keys.EsuYearFor(DateTime.Today));
            var activeSet = new HashSet<int>(result.ActiveYears ?? new List<int>());
            var licRows = new List<EsuLicenseItem>();
            if (result.Eligible)
            {
                for (int y = 1; y <= yearNow; y++)
                {
                    var start = YearStart(y);
                    bool isActive = activeSet.Contains(y);
                    licRows.Add(new EsuLicenseItem
                    {
                        Glyph = Glyph(isActive ? "GlyphPassed" : "GlyphWarning"),
                        Title = $"Year {y} ({start.Year}–{start.Year + 1})",
                        Status = isActive ? "Activated" : "Ready to activate",
                        StatusBrush = (Brush)FindResource(isActive ? "PassedText" : "WarningText"),
                    });
                }
            }
            LstEsuLicenses.ItemsSource = licRows;
            TxtEsuLicensesEmpty.Visibility = Show(licRows.Count == 0);
            if (licRows.Count == 0)
                TxtEsuLicensesEmpty.Text = !result.Eligible && result.MissingYears == null && checks.Any(c => c.Severity == Severity.Stop)
                    ? "ESU licenses do not apply to this device."
                    : "No ESU licenses detected yet.";
        }

        private void BtnEsuCheck_Click(object sender, RoutedEventArgs e) => RefreshEsuPage(force: true);

        private void TglEsuPassed_Changed(object sender, RoutedEventArgs e)
        {
            bool open = TglEsuPassed.IsChecked == true;
            LstEsuPassed.Visibility = Show(open);
            TglEsuPassed.Content = open ? "Hide" : "Show";
        }

        /// <summary>Reads what ESU and Windows Update would report, off the window's thread: licensing and the Catalog take seconds.</summary>
        /// <param name="buildOnly">Downloading is off: Windows is compared with the updates in <paramref name="source"/>, not with Microsoft's newest.</param>
        private static EsuPageFacts ReadEsuFacts(bool buildOnly, string source, string stamp, bool noDotNet, string pinnedMonth)
        {
            SystemProbe.ReadVersion(out var edition, out _, out var build, out var ubr);
            // What needs attention goes to this device's log, with what IT needs to act on it.
            var log = new Logger(Program.LogFile(new Options { Command = Command.Esu }), echo: false);
            var page = new EsuPageFacts { CheckedUtc = DateTime.UtcNow, ToolVersion = Program.Version, Windows = $"{build}.{ubr}", Build = stamp, DotNetChecked = !buildOnly && !noDotNet };
            void Add(Severity severity, string title, string detail = null) =>
                page.Checks.Add(new EsuFinding { Severity = severity, Title = title, Detail = detail });

            if (build >= Targets.Win11DeviceFirstBuild)
            {
                Add(Severity.Stop, $"This device runs Windows 11 (build {build}) — Windows 10 ESU updates do not apply.",
                    "Windows 11 receives security updates through Windows Update or WSUS.");
                page.Headline = "Windows 11 — ESU does not apply";
                return Logged(page, log);
            }
            if (build != Thresholds.TargetBuild)
            {
                Add(Severity.Stop, $"This device runs Windows 10 build {build}", "ESU is for Windows 10 22H2: upgrade it on the Upgrade page first.");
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
            var active = Enumerable.Range(1, 3).ToDictionary(y => y, y => Licensing.IsEsuYearActive(y));
            page.ActiveYears = active.Where(a => a.Value).Select(a => a.Key).ToList();
            var missing = active.Where(a => !a.Value && a.Key <= yearNow).Select(a => a.Key).ToList();
            page.MissingYears = missing;
            string install = missing.Count == 0
                ? (buildOnly ? "Update from ISO" : pinnedMonth != null ? $"Update to {pinnedMonth}" : "Update to Latest")
                : "Update";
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
            // Activation needs it: an active ESU year shows it did its job, whatever Windows lists.
            if (Licensing.HotfixInstalled(Thresholds.EsuPrepKb) || active.Values.Any(on => on)) Add(Severity.Pass, $"ESU preparation update installed (KB{Thresholds.EsuPrepKb})");
            else Add(Severity.Warn, $"ESU preparation update missing (KB{Thresholds.EsuPrepKb})", $"{install} installs it first.");

            bool upToDate = false;
            if (buildOnly) CompareWithBuild(page, source, build, ubr, install, Add);
            else try
            {
                var catalog = new CatalogClient(log);
                bool checkDotNet = !noDotNet;
                var target = EsuFlow.CheckCatalog(catalog, SystemProbe.Architecture(), build, checkDotNet, pinnedMonth);
                page.TargetUbr = target.Ubr;
                page.TargetMonth = target.Month;
                page.DotNetChecked = checkDotNet;
                page.DotNetKb = target.DotNetKb;
                page.DotNetMissing = target.DotNetMissing;
                if (pinnedMonth != null && target.Kb == null)
                {
                    page.UpToDate = null;
                    page.UpdateNote = $"No cumulative update found in Microsoft Update Catalog for {pinnedMonth}.";
                    Add(Severity.Warn, page.UpdateNote, "Pick an earlier month or Latest.");
                }
                else if (pinnedMonth != null && target.Ubr > 0 && ubr > target.Ubr)
                {
                    upToDate = !target.DotNetMissing;
                    page.UpToDate = upToDate;
                    page.UpdateNote = $"Windows is already newer than {pinnedMonth} ({build}.{ubr} > {build}.{target.Ubr}).";
                    Add(Severity.Pass, page.UpdateNote, $"Pinned update KB{target.Kb} brings {build}.{target.Ubr}; cumulative update skipped.");
                }
                else
                {
                    // The build decides: a newer cumulative update, or one Windows lists under another number, contains this one.
                    bool lcuUpToDate = target.Kb == null || EsuStatus.UpToDate(ubr, target.Ubr, Licensing.HotfixInstalled(target.Kb));
                    upToDate = lcuUpToDate && !target.DotNetMissing;
                    page.UpToDate = upToDate;
                    if (lcuUpToDate)
                        Add(Severity.Pass, "Windows cumulative update is up to date", target.Kb == null ? null
                            : target.Ubr > 0
                                ? (pinnedMonth != null
                                    ? $"Build {build}.{ubr}; {pinnedMonth} is KB{target.Kb}, {build}.{target.Ubr}"
                                    : $"Build {build}.{ubr}; Microsoft's newest is KB{target.Kb}, {build}.{target.Ubr}")
                                : $"KB{target.Kb} is installed");
                    else
                    {
                        page.UpdateNote = target.Ubr > 0 ? $"KB{target.Kb} brings {build}.{target.Ubr}; this device is on {build}.{ubr}." : $"KB{target.Kb} isn't installed.";
                        Add(Severity.Warn,
                            pinnedMonth != null ? $"KB{target.Kb} ({pinnedMonth}) isn't installed" : $"KB{target.Kb} from Microsoft isn't installed",
                            (target.Ubr > 0 ? $"It brings {build}.{target.Ubr}; this device is on {build}.{ubr}. " : "") + $"{install} installs it.");
                    }
                }
                if (checkDotNet && !string.IsNullOrEmpty(target.DotNetKb))
                {
                    if (target.DotNetMissing)
                    {
                        var dotNetNote = $".NET Framework update KB{target.DotNetKb} isn't installed.";
                        page.UpdateNote = string.IsNullOrEmpty(page.UpdateNote) ? dotNetNote : page.UpdateNote + " " + dotNetNote;
                        Add(Severity.Warn, $".NET Framework update KB{target.DotNetKb} isn't installed", $"{install} installs it.");
                    }
                    else
                    {
                        Add(Severity.Pass, $".NET Framework update KB{target.DotNetKb} is installed");
                    }
                }
            }
            catch (WebException ex)
            {
                page.Incomplete = true;
                Add(Severity.Info, "Couldn't check for newer updates with Microsoft", ex.Message);
            }

            page.Eligible = true;
            page.Headline = missing.Count > 0 ? $"ESU {EsuStatus.Years(missing)} {(missing.Count == 1 ? "isn't" : "aren't")} active"
                : page.UpToDate == true
                    ? buildOnly ? "ESU is active and Windows has the build's updates"
                    : pinnedMonth != null && (page.UpdateNote ?? "").StartsWith("Windows is already newer than ", StringComparison.Ordinal)
                        ? $"ESU is active; Windows is newer than {pinnedMonth}"
                    : pinnedMonth != null ? $"ESU is active and Windows has {pinnedMonth}"
                    : "ESU is active and Windows is up to date"
                : page.UpToDate == false ? (pinnedMonth != null ? $"ESU is active; {pinnedMonth} updates are ready to install" : "ESU is active; newer updates are ready to install")
                : "ESU is active";
            return Logged(page, log);
        }

        private static void CompareWithBuild(EsuPageFacts page, string source, int build, int ubr, string install, Action<Severity, string, string> add)
        {
            var newest = source == null ? null : EsuStatus.NewestIn(ReadShared<MediaManifest>(source + PackageIndex.ManifestSuffix));
            if (newest != null)
            {
                page.TargetUbr = newest.Ubr;
                var m = Regex.Match(newest.Title ?? "", @"^(\d{4}-\d{2})");
                if (m.Success) page.TargetMonth = m.Groups[1].Value;
            }
            if (source == null)
            {
                page.UpdateNote = "There's no build to take updates from, and downloading them is off.";
                add(Severity.Warn, "No updates to install", "Choose a Windows 10 build ISO, or switch to Latest from Microsoft.");
            }
            else if (newest == null || newest.Ubr == 0)
            {
                page.UpdateNote = $"The build doesn't say which updates it has. {install} installs what's missing.";
                add(Severity.Info, "Couldn't compare with the build's updates", "The build doesn't list them.");
            }
            else if (EsuStatus.UpToDate(ubr, newest.Ubr, Licensing.HotfixInstalled(newest.Kb)))
            {
                page.UpToDate = true;
                add(Severity.Pass, "Windows has the build's updates", $"Build {build}.{ubr}; the build's newest is KB{newest.Kb}, {build}.{newest.Ubr}. Microsoft may have newer ones.");
            }
            else
            {
                page.UpToDate = false;
                page.UpdateNote = $"The build's KB{newest.Kb} brings {build}.{newest.Ubr}; this device is on {build}.{ubr}.";
                add(Severity.Warn, $"KB{newest.Kb} from the build isn't installed", page.UpdateNote + $" {install} installs it.");
            }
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
            var saved = Existing(_settings.EsuSource);
            if (saved != null && File.Exists(saved)) return saved;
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
            _settings.EsuSource = iso;
            _settings.Save();
            SyncSettingsUpdatesFromEsu();
            RefreshEsuPage();
        }

        private void BtnEsuSourceClear_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            _esuSource = null;
            _settings.EsuSource = null;
            _settings.Save();
            SyncSettingsUpdatesFromEsu();
            RefreshEsuPage();
        }

        /// <summary>The keys come from the build when it has them; otherwise only missing active years are prompted here.</summary>
        private void BtnEsuInstall_Click(object sender, RoutedEventArgs e)
        {
            if (!_esuEligible)
            {
                NavDevice.IsChecked = true;
                return;
            }
            var source = EsuSource();
            if (source == null && _settings.EsuBuildOnly)
            {
                Problem("Choose a Windows 10 build", "ISO updates only (offline) mode is enabled, so the updates have to come from a build ISO.");
                return;
            }
            List<string> maks = null;
            int yearNow = Math.Max(1, Keys.EsuYearFor(DateTime.Today));
            var activeYears = Licensing.ActiveEsuYears(yearNow);
            var missingYears = Enumerable.Range(1, yearNow).Where(y => !activeYears.Contains(y)).ToList();
            if (missingYears.Count > 0 && (source == null || !File.Exists(source + PackageIndex.EsuSuffix)))
            {
                var boxes = new List<PasswordBox>();
                var rows = new StackPanel();
                foreach (var year in missingYears)
                {
                    var box = new PasswordBox { Style = (Style)FindResource("KeyField"), Width = 260 };
                    KeyFields.Attach(box);
                    System.Windows.Automation.AutomationProperties.SetName(box, $"Year {year} key");
                    boxes.Add(box);
                    rows.Children.Add(SheetWindow.Field($"Year {year} key", box, boxes.Count == 1));
                }
                var body = new StackPanel { Children = { SheetWindow.Group(rows), SheetWindow.Note("Your organization's ESU keys (MAK), from the volume licensing portal. Only missing years are requested.") } };
                if (!SheetWindow.Ask(this, "Type the ESU keys", "The keys are installed and activated on this device.", "Continue",
                        glyph: Glyph("GlyphInfo"), body: body, validate: () =>
                        {
                            maks = boxes.Select(b => Keys.Normalize(b.Password)).ToList();
                            return EsuFlow.ValidateTypedKeys(maks, yearNow, activeYears);
                        }))
                    return;
            }
            Start(new Options
            {
                Command = Command.Esu,
                Iso = source,
                EsuMaks = maks,
                NoCatalog = _settings.EsuBuildOnly,
                NoDotNet = _settings.EsuNoDotNet,
                UpdateMonth = EsuPinnedMonth(),
            });
        }
    }
}
