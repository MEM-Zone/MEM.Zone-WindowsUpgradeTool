using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Net;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Flows;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Gui
{
    /// <summary>Build ISO: the settings, the build as it runs, and the finished deployment folder with the ways to hand it out.</summary>
    internal partial class MainWindow
    {
        private string _sourceIso;
        /// <summary>Build ISO's Windows version: Windows 11 has no ESU and no public image to fall back on. Each keeps its own stock ISO.</summary>
        private bool _buildWin11;
        private string _sourceIsoWin10;
        private string _sourceIsoWin11;
        private string _out;
        private string _msuFolder;
        private string _readyIso;
        private bool _buildRunning;
        /// <summary>The last build's ESU keys file, when its keys cover the year in effect: a repeat build reuses it.</summary>
        private string _reusableEsu;
        /// <summary>The operator chose to type new keys instead of reusing the last build's.</summary>
        private bool _enteringKeys;
        private bool _syncingBuildMode;
        private bool _syncingBuildRelease;

        private void InitBuild()
        {
            // A Year 3 key can't exist before Year 3 starts (October 2027).
            RowEsuYear3.Visibility = Show(Keys.EsuYearFor(DateTime.Today) >= 3);
            _syncingBuildRelease = true;
            CmbBuildRelease.ItemsSource = UpdatePicker.AvailableTargetReleases(DateTime.Today)
                .Where(kv => kv.Key != UpdatePicker.ReleaseIsoOnly).ToList();
            SelectRelease(CmbBuildRelease, _settings.EffectiveBuildRelease);
            _syncingBuildRelease = false;
            _sourceIsoWin10 = Existing(_settings.SourceIso) ?? StockIsoFor(ExeDir, win11: false);
            _sourceIsoWin11 = Existing(_settings.SourceIsoWin11) ?? StockIsoFor(ExeDir, win11: true);
            (_settings.BuildTarget == "Win11" ? SegBuildWin11 : SegBuildWin10).IsChecked = true;
            // Started from a deployment folder (a built ISO beside the tool): that folder is the one to show and build into.
            bool kitHere = IsoFor(ExeDir, win11: false, builtOnly: true) != null || IsoFor(ExeDir, win11: true, builtOnly: true) != null;
            _out = kitHere ? ExeDir : Existing(_settings.Out) ?? ExeDir;
            // Enterprise only unless the operator chose otherwise: the KMS fleet's edition.
            var strip = _settings.StripEditions ?? new List<string> { "Professional" };
            ChkKeepPro.IsChecked = !strip.Contains("Professional");
            ChkKeepEnterprise.IsChecked = !strip.Contains("Enterprise");
            _msuFolder = _settings.UseMsuFolder ? Optional(_settings.MsuFolder) : null;
            ChkMsuOnly.IsChecked = !string.IsNullOrEmpty(_msuFolder) && _settings.MsuFolderOnly;
            ChkDotNet.IsChecked = !_settings.NoDotNet;
            ChkBootImage.IsChecked = _settings.BootImage;
            ChkEsu.IsChecked = _settings.Esu;
            SelectRestarts(_settings.Restarts);
            TxtEsuYear.Text = $"ESU is cumulative: Year 1 and every later year bought. Year {Keys.EsuYearFor(DateTime.Today)} is in effect now.";
            foreach (var box in new[] { ChkKeepPro, ChkKeepEnterprise, ChkDotNet, ChkBootImage, ChkMsuOnly })
            {
                box.Checked += (s, e) => RefreshBuildHero();
                box.Unchecked += (s, e) => RefreshBuildHero();
            }
            Esu_Changed(null, null);
            RefreshBuildSetup();
        }

        private string SelectedBuildMonth()
        {
            var key = CmbBuildRelease != null ? (CmbBuildRelease.SelectedValue as string) : _settings.EffectiveBuildRelease;
            return UpdatePicker.TryParseMonth(key, out _) ? key : null;
        }

        private void CmbBuildRelease_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded || _syncingBuildRelease) return;
            var key = (CmbBuildRelease.SelectedValue as string) ?? UpdatePicker.ReleaseLatest;
            var month = UpdatePicker.TryParseMonth(key, out _) ? key : null;
            if (string.Equals(_settings.BuildUpdateMonth, month, StringComparison.OrdinalIgnoreCase)) return;
            _settings.BuildUpdateMonth = month;
            _settings.Save();
            SyncSettingsBuildRelease();
            RefreshBuildHero();
        }

        private void SyncBuildFromSettings()
        {
            if (TxtSourceIso == null) return;
            _msuFolder = Optional(_settings.MsuFolder);
            ChkMsuOnly.IsChecked = !string.IsNullOrEmpty(_msuFolder) && _settings.MsuFolderOnly;
            ChkDotNet.IsChecked = !_settings.NoDotNet;
            ChkBootImage.IsChecked = _settings.BootImage;
            SelectRestarts(_settings.Restarts);
            _syncingBuildRelease = true;
            SelectRelease(CmbBuildRelease, _settings.EffectiveBuildRelease);
            _syncingBuildRelease = false;
            if (!string.IsNullOrWhiteSpace(_settings.Out)) _out = _settings.Out;
            RefreshBuildSetup();
        }

        private void SaveBuildSettings()
        {
            bool hasFolder = !string.IsNullOrEmpty(_msuFolder);
            _settings.SourceIso = Optional(_sourceIsoWin10);
            _settings.SourceIsoWin11 = Optional(_sourceIsoWin11);
            _settings.BuildTarget = _buildWin11 ? "Win11" : "Win10";
            _settings.Out = Optional(_out);
            _settings.StripEditions = new[] { "Professional", "Enterprise" }.Where(e => !SelectedEditions().Contains(e)).ToList();
            _settings.UseMsuFolder = hasFolder;
            _settings.MsuFolderOnly = hasFolder && ChkMsuOnly.IsChecked == true;
            _settings.MsuFolder = Optional(_msuFolder);
            _settings.NoDotNet = ChkDotNet.IsChecked != true;
            _settings.BootImage = ChkBootImage.IsChecked == true;
            _settings.Esu = ChkEsu.IsChecked == true;
            _settings.Restarts = SelectedRestarts();
        }

        private void PrefillBuild(Options o)
        {
            if (o.Target != null) (o.Target == Target.Win11 ? SegBuildWin11 : SegBuildWin10).IsChecked = true;
            else if (o.FromMicrosoft) SegBuildWin10.IsChecked = true;
            if (o.Iso != null) SetSourceIso(o.Iso);
            _out = o.Out ?? _out;
            if (o.Editions != null)
            {
                ChkKeepPro.IsChecked = o.Editions.Contains("Professional");
                ChkKeepEnterprise.IsChecked = o.Editions.Contains("Enterprise");
            }
            else
            {
                ChkKeepPro.IsChecked = true;
                ChkKeepEnterprise.IsChecked = true;
            }
            _msuFolder = Optional(o.MsuFolder);
            ChkMsuOnly.IsChecked = !string.IsNullOrEmpty(_msuFolder) && o.NoCatalog;
            ChkDotNet.IsChecked = !o.NoDotNet;
            ChkBootImage.IsChecked = o.BootImage;
            ChkEsu.IsChecked = o.Esu;
            if (o.Restarts != null) SelectRestarts(o.Restarts);
            if (!string.IsNullOrEmpty(o.UpdateMonth) && UpdatePicker.TryParseMonth(o.UpdateMonth, out _))
            {
                _syncingBuildRelease = true;
                SelectRelease(CmbBuildRelease, o.UpdateMonth);
                _syncingBuildRelease = false;
            }
            RefreshBuildSetup();
        }

        private void RefreshBuildSetup()
        {
            if (TxtSourceIso == null) return;
            TxtSourceIso.Text = _sourceIso == null ? "None chosen" : NoStockIso() ? "Not found: " + _sourceIso : _sourceIso;
            // The public ISO is a fallback: only offered while there's no stock ISO.
            RowFromMicrosoft.Visibility = Show(!_buildWin11 && NoStockIso());
            bool hasFolder = !string.IsNullOrEmpty(_msuFolder);
            TxtMsuFolder.Text = hasFolder ? _msuFolder : "No folder chosen";
            BtnMsuClear.Visibility = Show(hasFolder);
            ChkMsuOnly.IsEnabled = hasFolder;
            if (!hasFolder && ChkMsuOnly.IsChecked == true) ChkMsuOnly.IsChecked = false;
            if (RowBuildRelease != null) RowBuildRelease.Visibility = Show(!_buildWin11);
            if (CmbBuildRelease != null) CmbBuildRelease.IsEnabled = !(hasFolder && ChkMsuOnly.IsChecked == true);
            TxtOut.Text = _out ?? "None chosen";
            TxtOutSub.Text = OutSpace(out bool lowSpace);
            if (lowSpace) TxtOutSub.SetResourceReference(TextBlock.ForegroundProperty, "WarningText");
            else TxtOutSub.ClearValue(TextBlock.ForegroundProperty);
            UpdateOutPreview();
            SyncResultsPathDisplays();
            var lastBuild = FindLastBuild();
            RowLastBuild.Visibility = Show(lastBuild != null);
            if (lastBuild != null)
                TxtLastBuild.Text = $"Last Windows {(_buildWin11 ? "11" : "10")} build: {Path.GetFileName(lastBuild)} · {Ago(Utc(ReadShared<MediaManifest>(lastBuild + PackageIndex.ManifestSuffix)?.CreatedUtc) ?? File.GetLastWriteTimeUtc(lastBuild))}";
            var mediaFolder = LastMediaFolder();
            RowMediaFolder.Visibility = Show(mediaFolder != null);
            if (mediaFolder != null) TxtMediaFolder.Text = $"The last build kept its media as a folder: {Path.GetFileName(mediaFolder)}";
            RefreshEsuReuse();
            RefreshBuildHero();
            SyncBuildModeHeader();
        }

        private void UpdateOutPreview()
        {
            if (TxtOutPreview == null) return;
            if (string.IsNullOrEmpty(_out))
            {
                TxtOutPreview.Text = "";
                return;
            }
            string language = "en-US";
            try { language = new CultureInfo(Native.GetSystemDefaultUILanguage()).Name; }
            catch (CultureNotFoundException) { }
            string arch = "x64";
            try { arch = SystemProbe.Architecture(); }
            catch (ToolException) { }
            var expected = _buildWin11
                ? $"Win11_26H2_{language}_{arch}_{Targets.Win11Build}.<ubr>.iso"
                : $"Win10_22H2_{language}_{arch}_19045.<ubr>.iso";
            TxtOutPreview.Text = "Output: " + _out.TrimEnd('\\', '/') + "\\" + expected;
        }

        private void BuildMode_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded || _buildRunning || _syncingBuildMode) return;
            if (SegBuildCurrent.IsChecked == true)
            {
                var last = FindLastBuild();
                if (last != null)
                {
                    _readyIso = last;
                    ShowPage(Page.BuildReady);
                }
                else
                {
                    SyncBuildModeHeader();
                }
            }
            else if (_page == Page.BuildReady)
            {
                ShowPage(Page.BuildSetup);
            }
        }

        private void SyncBuildModeHeader()
        {
            if (SegBuildCurrent == null || DotBuildReady == null || SegBuildConfig == null) return;
            var last = FindLastBuild();
            bool hasBuild = last != null || (_readyIso != null && File.Exists(_readyIso) && BuildMatchesTarget(_readyIso, _buildWin11));
            DotBuildReady.Visibility = Show(hasBuild);
            SegBuildCurrent.IsEnabled = hasBuild;
            SegBuildCurrent.ToolTip = hasBuild ? null : $"No built Windows {(_buildWin11 ? "11" : "10")} ISO found in the output folder yet.";
            _syncingBuildMode = true;
            try
            {
                if (_page == Page.BuildReady && SegBuildCurrent.IsChecked != true) SegBuildCurrent.IsChecked = true;
                else if (_page == Page.BuildSetup && SegBuildConfig.IsChecked != true) SegBuildConfig.IsChecked = true;
            }
            finally
            {
                _syncingBuildMode = false;
            }
        }

        /// <summary>The main card: what this build makes, in one line, above the settings that change it.</summary>
        private void RefreshBuildHero()
        {
            if (TxtBuildHeroTitle == null || ChkKeepPro == null) return;
            var editions = SelectedEditions();
            bool esu = !_buildWin11 && ChkEsu.IsChecked == true;
            bool folder = !string.IsNullOrEmpty(_msuFolder);
            bool offline = folder && ChkMsuOnly.IsChecked == true;
            if (CmbBuildRelease != null) CmbBuildRelease.IsEnabled = !offline;
            string pinnedBuild = !_buildWin11 && !offline ? SelectedBuildMonth() : null;
            PillBuildCatalog.Style = StyleOf(offline ? "PillLocal" : "PillOnline");
            TxtBuildCatalog.Text = offline ? "Offline" : "Online";
            TxtBuildCatalog.SetResourceReference(TextBlock.ForegroundProperty, offline ? "Secondary" : "PassedText");
            TxtUpdatesSummary.Text = (offline ? "Only the packages in the chosen folder"
                    : pinnedBuild != null ? "Pinned to " + UpdatePicker.FormatReleaseShort(pinnedBuild) + " Cumulative Update" + (folder ? ", plus the chosen folder's packages" : "")
                    : "The newest cumulative, Setup and Safe OS updates" + (folder ? ", plus the chosen folder's packages" : ""))
                + (ChkDotNet.IsChecked == true ? ", with .NET" : ", without .NET")
                + (ChkBootImage.IsChecked == true ? ", and the boot image" : "");
            // Without a stock ISO the build can only fail: the card asks for one, and its button opens the picker.
            if (NoStockIso())
            {
                TxtBuildHeroTitle.Text = "Choose a stock ISO to build";
                TxtBuildHeroText.Text = (_buildWin11 ? "The Windows 11 26H2 ISO" : "The Windows 10 22H2 business ISO")
                    + ", as Microsoft ships it. The build then updates it with the settings below.";
                BtnBuild.Content = "Choose ISO…";
                return;
            }
            BtnBuild.Content = "Build ISO";
            TxtBuildHeroTitle.Text = _buildWin11 ? "Windows 11 26H2, updated" : "Windows 10 22H2, updated";
            TxtBuildHeroText.Text = string.Join(" · ", new[]
            {
                editions.Count == 0 ? "no edition chosen" : string.Join(" and ", editions.Select(e => e == "Professional" ? "Pro" : e)),
                offline ? "updates from a folder" : pinnedBuild != null ? pinnedBuild + " from Microsoft" : "updates from Microsoft",
                _buildWin11 ? null : esu ? (_reusableEsu != null && !_enteringKeys ? "the last build's ESU keys" : "ESU keys") : "no ESU",
                _out != null ? "saved to " + _out : null,
            }.Where(p => p != null)) + ". About 45 minutes; downloads are kept for the next build.";
        }

        /// <summary>
        /// A repeat build takes the ESU keys from the last build's .esu.dat, read only into this build's options like typed
        /// ones; the window never keeps them. Keys that stop before the year in effect aren't offered.
        /// </summary>
        private void RefreshEsuReuse()
        {
            if (RowEsuReuse == null) return;
            _reusableEsu = null;
            int years = 0;
            if (!_buildWin11 && ChkEsu.IsChecked == true && !string.IsNullOrEmpty(_out))
            {
                try
                {
                    var file = Directory.Exists(_out)
                        ? Directory.GetFiles(_out, "*" + PackageIndex.EsuSuffix).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
                        : null;
                    if (file != null)
                    {
                        var keys = EsuBlob.Unprotect(File.ReadAllText(file)).OrderBy(k => k.Year).Select(k => k.Mak).ToList();
                        years = keys.Count;
                        // Wrong keys (one repeated, or a year that hasn't started) aren't offered again: they're typed instead.
                        if (years >= Keys.EsuYearFor(DateTime.Today) && EsuRefresh.KeysProblem(keys, Keys.EsuYearFor(DateTime.Today)) == null) _reusableEsu = file;
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is FormatException
                                           || ex is CryptographicException || ex is SerializationException || ex is InvalidOperationException)
                {
                    _reusableEsu = null;
                }
            }
            bool reuse = _reusableEsu != null && !_enteringKeys;
            RowEsuReuse.Visibility = Show(reuse);
            PnlEsuKeys.Visibility = Show(ChkEsu.IsChecked == true && !reuse);
            if (reuse)
            {
                TxtEsuReuse.Text = years == 1 ? "Year 1 key from the last build" : $"Year 1 to {years} keys from the last build";
                TxtEsuReuseSub.Text = Path.GetFileName(_reusableEsu) + " · nothing to type";
            }
        }

        private void BtnEnterKeys_Click(object sender, RoutedEventArgs e)
        {
            _enteringKeys = true;
            RefreshEsuReuse();
            RefreshBuildHero();
            PwdEsu1.Focus();
        }

        private bool NoStockIso() => _sourceIso == null || !File.Exists(_sourceIso);

        /// <summary>The same 40 GB patch-iso checks before it starts.</summary>
        private const long BuildFreeBytes = 40 * Thresholds.GiB;

        private string OutSpace(out bool low)
        {
            low = false;
            try
            {
                if (string.IsNullOrEmpty(_out) || Fs.IsNetworkPath(_out)) return "The ISO, its settings, the keys and the tool go here.";
                var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_out)));
                low = drive.AvailableFreeSpace < BuildFreeBytes;
                return $"The ISO, its settings, the keys and the tool go here. {drive.Name.TrimEnd('\\')} has {Text.Gb(drive.AvailableFreeSpace)} free; a build needs 40 GB.";
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is UnauthorizedAccessException || ex is NotSupportedException)
            {
                return "The ISO, its settings, the keys and the tool go here.";
            }
        }

        private string SelectedRestarts() => (CmbRestarts.SelectedItem as ComboBoxItem)?.Tag as string ?? RestartPolicy.WhenSignedOut;

        private void SelectRestarts(string policy) =>
            CmbRestarts.SelectedItem = CmbRestarts.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == policy) ?? CmbRestarts.Items[0];

        private List<string> SelectedEditions()
        {
            var editions = new List<string>();
            if (ChkKeepPro.IsChecked == true) editions.Add("Professional");
            if (ChkKeepEnterprise.IsChecked == true) editions.Add("Enterprise");
            return editions;
        }

        private Page BuildPage() => _buildRunning ? Page.BuildRunning
            : _readyIso != null && File.Exists(_readyIso) ? Page.BuildReady : Page.BuildSetup;

        private static bool BuildMatchesTarget(string mediaPath, bool win11)
        {
            if (string.IsNullOrEmpty(mediaPath)) return false;
            var manifest = ReadShared<MediaManifest>(mediaPath + PackageIndex.ManifestSuffix);
            var target = manifest != null ? Targets.FromStored(manifest.Target) : (IsWin11Name(mediaPath) ? Target.Win11 : Target.Win10);
            return target == (win11 ? Target.Win11 : Target.Win10);
        }

        /// <summary>The newest build in the output folder, by its manifest: an ISO, or the media folder a build kept.</summary>
        private string NewestBuild(bool? forWin11 = null)
        {
            try
            {
                if (string.IsNullOrEmpty(_out) || !Directory.Exists(_out)) return null;
                return Directory.GetFiles(_out, "*" + PackageIndex.ManifestSuffix)
                    .Select(m => new { Manifest = m, Media = m.Substring(0, m.Length - PackageIndex.ManifestSuffix.Length) })
                    .Where(b => File.Exists(b.Media) || Directory.Exists(b.Media))
                    .Where(b => !forWin11.HasValue || BuildMatchesTarget(b.Media, forWin11.Value))
                    .OrderByDescending(b => File.GetLastWriteTimeUtc(b.Manifest))
                    .Select(b => b.Media)
                    .FirstOrDefault();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>The newest ISO build matching the selected Windows version target.</summary>
        private string FindLastBuild()
        {
            var build = NewestBuild(_buildWin11);
            return build != null && File.Exists(build) ? build : null;
        }

        /// <summary>The newest built ISO: prefers the selected target, falling back to any target for post-run navigation.</summary>
        private string LastBuild()
        {
            var build = NewestBuild(_buildWin11) ?? NewestBuild(null);
            return build != null && File.Exists(build) ? build : null;
        }

        private string LastMediaFolder()
        {
            var build = NewestBuild(_buildWin11);
            return build != null && Directory.Exists(build) ? build : null;
        }

        private void BtnWriteIso_Click(object sender, RoutedEventArgs e)
        {
            var folder = LastMediaFolder();
            if (folder == null) return;
            if (!SheetWindow.Ask(this, "Write the ISO from the media folder?",
                    $"{Path.GetFileName(folder)} becomes {Path.GetFileName(BuiltMedia.IsoFor(folder))}, with its settings and keys, as the build " +
                    "would have made it. Nothing is serviced again. The folder is removed once the ISO is verified.",
                    "Write ISO", glyph: Glyph("GlyphInfo")))
                return;
            Start(new Options { Command = Command.WriteIso, Iso = folder });
        }

        private void BtnMsuClear_Click(object sender, RoutedEventArgs e)
        {
            _msuFolder = null;
            ChkMsuOnly.IsChecked = false;
            _settings.MsuFolder = null;
            _settings.UseMsuFolder = false;
            _settings.MsuFolderOnly = false;
            _settings.Save();
            RefreshBuildSetup();
        }

        private void Esu_Changed(object sender, RoutedEventArgs e)
        {
            if (PnlEsuKeys == null) return;
            RefreshEsuReuse();
            RefreshBuildHero();
        }

        private void BtnSourceIso_Click(object sender, RoutedEventArgs e)
        {
            var iso = PickIso(_sourceIso ?? _out, _buildWin11 ? "Stock Windows 11 26H2 ISO" : "Stock Windows 10 22H2 ISO (business editions)");
            if (iso == null) return;
            SetSourceIso(iso);
            RefreshBuildSetup();
        }

        private void BtnMsuFolder_Click(object sender, RoutedEventArgs e)
        {
            var folder = PickFolder(_msuFolder, "Folder with update packages (.msu)");
            if (folder == null) return;
            _msuFolder = folder;
            _settings.MsuFolder = folder;
            _settings.UseMsuFolder = true;
            _settings.Save();
            RefreshBuildSetup();
        }

        private void BtnOut_Click(object sender, RoutedEventArgs e)
        {
            var folder = PickFolder(_out, "Folder for the ISO, its settings, the keys and the tool");
            if (folder == null) return;
            _out = folder;
            RefreshBuildSetup();
        }

        private static string StockIsoFor(string folder, bool win11)
        {
            try
            {
                return !string.IsNullOrEmpty(folder) && Directory.Exists(folder)
                    ? Directory.GetFiles(folder, "*.iso").Where(f => !File.Exists(f + PackageIndex.ManifestSuffix) && IsWin11Name(f) == win11)
                        .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
                    : null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return null;
            }
        }

        private void SetSourceIso(string iso)
        {
            _sourceIso = iso;
            if (_buildWin11) _sourceIsoWin11 = iso;
            else _sourceIsoWin10 = iso;
            RefreshBuildSetup();
        }

        private void BuildTarget_Checked(object sender, RoutedEventArgs e)
        {
            _buildWin11 = SegBuildWin11.IsChecked == true;
            _sourceIso = _buildWin11 ? _sourceIsoWin11 : _sourceIsoWin10;
            SecEsu.Visibility = Show(!_buildWin11);
            SecSupport.Visibility = Show(_buildWin11);
            RefreshBuildSetup();
        }

        private void BtnFromMicrosoft_Click(object sender, RoutedEventArgs e)
        {
            var language = new CultureInfo(Native.GetSystemDefaultUILanguage()).Name;
            var arch = SystemProbe.Architecture();
            if (!SheetWindow.Ask(this, "Download Microsoft's public Windows 10 22H2 ISO?",
                    $"A last resort when no stock ISO is at hand: build 19045.3803 (December 2023), {language} {arch}, about 4 GB. It is verified, then patched like any ISO. " +
                    "For another language, run: WindowsUpgradeTool patch-iso /FromMicrosoft /Language xx-xx /Out <folder>",
                    "Download and Build", glyph: Glyph("GlyphInfo")))
                return;
            RunBuild(fromMicrosoft: true);
        }

        private void BtnBuild_Click(object sender, RoutedEventArgs e)
        {
            if (NoStockIso()) BtnSourceIso_Click(sender, e);
            else RunBuild();
        }

        /// <summary><paramref name="cli"/>: the command line's patch-iso switches, for the build it starts; later builds don't get them.</summary>
        private void RunBuild(bool fromMicrosoft = false, Options cli = null)
        {
            // Windows 11 has no ESU: the switch is hidden, and its keys are never written beside a Windows 11 ISO.
            bool esu = (cli != null ? cli.Target != Target.Win11 : !_buildWin11) && ChkEsu.IsChecked == true;
            bool folder = !string.IsNullOrEmpty(_msuFolder);
            var o = new Options
            {
                Command = Command.PatchIso,
                Iso = fromMicrosoft ? null : _sourceIso,
                FromMicrosoft = fromMicrosoft,
                Out = _out,
                // Both ticked is the default: keep whichever of the two the ISO has.
                Editions = SelectedEditions().Count == 2 ? null : SelectedEditions(),
                MsuFolder = folder ? _msuFolder : null,
                NoCatalog = folder && ChkMsuOnly.IsChecked == true,
                NoDotNet = ChkDotNet.IsChecked != true,
                UpdateMonth = !(cli != null ? cli.Target == Target.Win11 : _buildWin11) && !(folder && ChkMsuOnly.IsChecked == true) ? SelectedBuildMonth() : null,
                BootImage = ChkBootImage.IsChecked == true,
                Esu = esu,
                EsuYear = cli?.EsuYear ?? 0,
                ResultShare = cli?.ResultShare ?? (ResultsKind == KindShare ? ResultsRoot : null),
                Restarts = SelectedRestarts(),
                Target = cli != null ? cli.Target : (_buildWin11 ? Target.Win11 : Target.Win10),
                Language = fromMicrosoft ? cli?.Language : null,
                Arch = fromMicrosoft ? cli?.Arch : null,
            };
            if (!fromMicrosoft && (o.Iso == null || !File.Exists(o.Iso)))
            {
                Problem("Choose the stock ISO", _buildWin11 ? "The Windows 11 26H2 ISO to build from."
                    : "The Windows 10 22H2 business ISO to build from, or download Microsoft's public ISO as a last resort.");
                return;
            }
            if (string.IsNullOrEmpty(o.Out))
            {
                Problem("Choose where to save", "A folder for the ISO, its settings, the keys and the tool.");
                return;
            }
            if (folder && (o.MsuFolder == null || !Directory.Exists(o.MsuFolder)))
            {
                Problem("Choose the update folder", "Choose the folder with the .msu packages, or click Clear on Local Updates Folder.");
                return;
            }
            bool reused = false;
            if (esu && _reusableEsu != null && !_enteringKeys)
            {
                try
                {
                    o.EsuMaks = EsuBlob.Unprotect(File.ReadAllText(_reusableEsu)).OrderBy(k => k.Year).Select(k => k.Mak).ToList();
                    reused = true;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is FormatException
                                           || ex is CryptographicException || ex is SerializationException)
                {
                    Problem("The last build's ESU keys can't be read", ex.Message + " Enter the keys instead.");
                    BtnEnterKeys_Click(null, null);
                    return;
                }
            }
            if (esu && !reused)
            {
                // Trailing empty years are fine; a gap isn't: ESU is cumulative.
                o.EsuMaks = new[] { PwdEsu1.Password, PwdEsu2.Password, PwdEsu3.Password }.Select(k => k.Trim()).ToList();
                while (o.EsuMaks.Count > 0 && o.EsuMaks[o.EsuMaks.Count - 1].Length == 0) o.EsuMaks.RemoveAt(o.EsuMaks.Count - 1);
                var problem = EsuBlob.Problem(o.EsuMaks);
                if (problem != null)
                {
                    Problem("Check the ESU keys", problem);
                    return;
                }
            }
            Start(o);
        }

        private void ShowBuildFacts(Options o)
        {
            LstBuildFacts.ItemsSource = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("Source", o.FromMicrosoft ? "Microsoft's public 22H2 ISO" : Path.GetFileName(o.Iso)),
                new KeyValuePair<string, string>("Save to", o.Out),
                new KeyValuePair<string, string>("Editions", o.Editions == null ? "Pro and Enterprise" : string.Join(" and ", o.Editions.Select(e => e == "Professional" ? "Pro" : e))),
                new KeyValuePair<string, string>("Updates", o.NoCatalog ? "From the folder only"
                    : !string.IsNullOrEmpty(o.UpdateMonth) ? "Pinned to " + UpdatePicker.FormatReleaseShort(o.UpdateMonth) + (o.MsuFolder != null ? ", then the folder" : "")
                    : o.MsuFolder != null ? "Newest from Microsoft, then the folder" : "Newest only, from Microsoft"),
                new KeyValuePair<string, string>("Boot image", o.BootImage ? "Updated, with Setup's setup.exe from it" : "Not updated (only the emergency stick needs it)"),
                new KeyValuePair<string, string>("ESU keys", _buildWin11 ? "Not needed for Windows 11" : o.EsuMaks == null ? "Not included"
                    : string.Join(" and ", o.EsuMaks.Select((k, i) => $"Year {i + 1}")) + (_reusableEsu != null && !_enteringKeys ? ", from the last build" : "")),
                new KeyValuePair<string, string>("Device restarts", ((CmbRestarts.SelectedItem as ComboBoxItem)?.Content as string) ?? ""),
                new KeyValuePair<string, string>("Results", o.ResultShare ?? "Next to the tool"),
            };
        }

        private void RefreshBuildReady()
        {
            _readyIso = _readyIso != null && File.Exists(_readyIso) ? _readyIso : LastBuild();
            if (_readyIso == null)
            {
                if (_page == Page.BuildReady) ShowPage(Page.BuildSetup);
                return;
            }
            var manifest = ReadShared<MediaManifest>(_readyIso + PackageIndex.ManifestSuffix);
            var size = new FileInfo(_readyIso).Length;
            bool esuMedia = manifest != null && Targets.HasEsu(Targets.FromStored(manifest.Target));
            bool win11 = manifest != null ? Targets.FromStored(manifest.Target) == Target.Win11 : IsWin11Name(_readyIso);
            TxtReadySub.Text = string.Join(" · ", new[]
            {
                win11 ? "Windows 11 26H2" : "Windows 10 22H2",
                Text.Gb(size),
                $"built {Ago(Utc(manifest?.CreatedUtc) ?? File.GetLastWriteTimeUtc(_readyIso))}",
            });
            bool bootUpdated = manifest?.BootImageUpdated() == true;
            var facts = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("Windows", manifest == null ? "Unknown: the ISO's settings file is missing"
                    : win11 ? $"Windows 11 26H2, build 26300.{manifest.ImageUbr}" : $"Windows 10 22H2, build 19045.{manifest.ImageUbr}"),
            };
            // Windows 10: what devices install once ESU is activated, against Microsoft's newest, and exactly which keys go with it.
            if (esuMedia)
            {
                facts.Add(new KeyValuePair<string, string>("ESU updates", EsuUpdatesValue(_readyIso)));
                facts.Add(new KeyValuePair<string, string>("ESU keys", EsuKeysValue(_readyIso)));
            }
            facts.Add(new KeyValuePair<string, string>("Boot image", bootUpdated ? "Updated for Secure Boot's boot manager changes" : "Not updated (only the emergency stick needs it)"));
            facts.Add(new KeyValuePair<string, string>("Integrity", manifest?.Sha256 != null ? "Fingerprint recorded: each device checks the ISO before using it" : "No fingerprint recorded"));
            LstImageFacts.ItemsSource = facts;
            var folder = Path.GetDirectoryName(_readyIso);
            TxtKitHeader.Text = "Deployment Folder · " + folder;
            var kit = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("WindowsUpgradeTool.exe", File.Exists(Path.Combine(folder, "WindowsUpgradeTool.exe")) ? "The tool. Devices run it from here." : "Missing: copy the tool here."),
                new KeyValuePair<string, string>(Path.GetFileName(_readyIso), "Windows and the post-install updates"),
                new KeyValuePair<string, string>("…iso" + PackageIndex.ManifestSuffix, "Settings: restarts, results location, the ISO's hash"),
            };
            if (File.Exists(_readyIso + PackageIndex.EsuSuffix))
                kit.Add(new KeyValuePair<string, string>("…iso" + PackageIndex.EsuSuffix, manifest?.EsuYear > 0 ? $"ESU keys, Year 1 to {manifest.EsuYear}, scrambled" : "ESU keys, scrambled"));
            kit.Add(new KeyValuePair<string, string>(@"Results\", "Where devices report back"));
            LstKit.ItemsSource = kit;
            // Status only, in a few words: the details are in This ISO, the action is each row's button.
            RowEsuKeys.Visibility = RowEsuUpdates.Visibility = Show(esuMedia);
            if (esuMedia)
            {
                int yearNow = Keys.EsuYearFor(DateTime.Today);
                // The file, not the manifest: older manifests name no year.
                int? stored = 0;
                try
                {
                    if (File.Exists(_readyIso + PackageIndex.EsuSuffix)) stored = EsuBlob.Years(File.ReadAllText(_readyIso + PackageIndex.EsuSuffix)).DefaultIfEmpty(0).Max();
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException || ex is FormatException)
                {
                    stored = null;
                }
                string keysProblem = null;
                try
                {
                    if (File.Exists(_readyIso + PackageIndex.EsuSuffix))
                        keysProblem = EsuRefresh.KeysProblem(EsuBlob.Unprotect(File.ReadAllText(_readyIso + PackageIndex.EsuSuffix)).OrderBy(k => k.Year).Select(k => k.Mak).ToList(), Math.Max(1, yearNow));
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException || ex is FormatException || ex is CryptographicException)
                {
                    stored = null;
                }
                TxtEsuKeysStatus.Text = stored == null ? "Keys can't be read"
                    : keysProblem != null ? "Keys need fixing: " + keysProblem
                    : stored == 0 ? "No keys"
                    : (stored == 1 ? "Year 1 key" : $"Year 1–{stored} keys")
                      + (stored + 1 == yearNow ? $" · Year {yearNow} key missing" : stored < yearNow ? $" · Year {stored + 1}–{yearNow} keys missing" : "");
                // As Upgrade's checks: passed, needs attention, or can't tell.
                SetGlyph(ImgEsuKeys, stored == null || keysProblem != null ? "GlyphProblem" : stored < Math.Max(1, yearNow) ? "GlyphWarning" : "GlyphPassed");
                // Always there: with every year so far in place, the keys can still be edited.
                BtnAddKeys.Content = keysProblem != null || stored == null ? "Fix Keys…" : stored < Math.Max(1, yearNow) ? "Add Keys…" : "Edit Keys…";
                // _esuCheck is this ISO's: EsuUpdatesValue above starts a new check when the ISO changes.
                TxtEsuUpdatesStatus.Text = _esuCheck == null ? "Checking…"
                    : _esuCheck.UpToDate == true ? "Up to date"
                    : _esuCheck.UpToDate == false ? "Newer from Microsoft"
                    : "Couldn't check with Microsoft";
                SetGlyph(ImgEsuUpdates, _esuCheck?.UpToDate == true ? "GlyphPassed" : _esuCheck?.UpToDate == false ? "GlyphWarning" : "GlyphInfo");
                // Greyed while there's nothing newer to get; enabled while checking or when the check couldn't tell.
                BtnGetUpdates.IsEnabled = _esuCheck?.UpToDate != true;
                BtnGetUpdates.ToolTip = BtnGetUpdates.IsEnabled ? null : "The ISO already has the newest ESU updates.";
            }
            // The boot image matters to the emergency stick only: updated in the build, afterwards, or not at all.
            TxtBootImage.Text = bootUpdated ? "Updated for Secure Boot's boot manager changes" : "Not updated (only the emergency stick needs it)";
            SetGlyph(ImgBootImage, bootUpdated ? "GlyphPassed" : "GlyphInfo");
            BtnUpdateBoot.Visibility = Show(manifest != null);
            BtnUpdateBoot.IsEnabled = !bootUpdated;
            BtnUpdateBoot.ToolTip = bootUpdated ? "The boot image already has the update." : null;

            var share = RememberedShare();
            RowUpdateShare.Visibility = Show(share != null);
            if (share != null) TxtUpdateShare.Text = $@"\\{Environment.MachineName}\{share.Value.Value}";
            BtnDeployShare.Content = share != null ? "Update Share…" : "Create Share…";
            BtnShareOther.Content = share != null ? "Another Share…" : "Create Share…";
        }

        /// <summary>The deployment share this computer made last, while its folder is still there.</summary>
        private KeyValuePair<string, string>? RememberedShare() =>
            !string.IsNullOrEmpty(_settings.DeployShareFolder) && !string.IsNullOrEmpty(_settings.DeployShareName) && Directory.Exists(_settings.DeployShareFolder)
                ? new KeyValuePair<string, string>(_settings.DeployShareFolder, _settings.DeployShareName)
                : (KeyValuePair<string, string>?)null;

        private void BtnDeployShare_Click(object sender, RoutedEventArgs e)
        {
            var share = RememberedShare();
            if (share == null)
            {
                BtnCreateShare_Click(sender, e);
                return;
            }
            // The same share, folder and permissions as when it was made: only the new build is copied in.
            var problem = DeploymentRules.ShareFolderProblem(share.Value.Key, DeployFlow.EmptyOrOurs(share.Value.Key));
            if (problem != null)
            {
                Problem("The share's folder can't be updated", problem);
                return;
            }
            // Devices take whatever build the share holds when the tool starts: replacing it is asked first.
            var unc = $@"\\{Environment.MachineName}\{share.Value.Value}";
            if (!SheetWindow.Ask(this, $"Replace the build on {unc}?", "Devices that start the tool afterwards get this one.", "Update Share", glyph: Glyph("GlyphInfo")))
                return;
            _pendingShare = unc + @"\Results";
            _pendingDeployShare = share;
            Start(new Options { Command = Command.Share, Iso = _readyIso, Out = share.Value.Key, ShareName = share.Value.Value });
        }

        private void BtnNewBuild_Click(object sender, RoutedEventArgs e) => ShowPage(Page.BuildSetup);

        private void BtnLastBuild_Click(object sender, RoutedEventArgs e)
        {
            _readyIso = FindLastBuild();
            ShowPage(Page.BuildReady);
        }

        private void BtnShowBuild_Click(object sender, RoutedEventArgs e)
        {
            if (_readyIso != null) ShowInExplorer(_readyIso);
        }

        private void BtnCreateStick_Click(object sender, RoutedEventArgs e)
        {
            if (_readyIso == null || !File.Exists(_readyIso))
            {
                if (_readyIso != null) RefreshBuildReady();
                Problem("ISO not found", _readyIso ?? "Build an ISO first.");
                return;
            }
            long total, iso;
            try
            {
                total = new[] { Paths.RunningExe, _readyIso, _readyIso + PackageIndex.ManifestSuffix, _readyIso + PackageIndex.EsuSuffix }
                    .Where(File.Exists).Sum(f => new FileInfo(f).Length);
                iso = new FileInfo(_readyIso).Length;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Problem("The ISO can't be read", ex.Message);
                return;
            }
            var drives = DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Removable && d.IsReady).ToList();
            if (drives.Count == 0)
            {
                Problem("Plug in a USB stick", $"It needs {Text.Gb(total)} free, formatted exFAT or NTFS (FAT32 can't hold the ISO).");
                return;
            }
            var list = new StackPanel();
            var choices = new List<RadioButton>();
            foreach (var d in drives)
            {
                var problem = DeploymentRules.UpgradeStickProblem(d.DriveFormat, d.AvailableFreeSpace, iso, total);
                var radio = new RadioButton
                {
                    GroupName = "Stick",
                    Tag = d.Name.Substring(0, 1),
                    Content = new StackPanel
                    {
                        Children =
                        {
                            new TextBlock { Text = $"{d.Name.TrimEnd('\\')} {d.VolumeLabel}" },
                            new TextBlock { Text = $"{Text.Gb(d.AvailableFreeSpace)} free · {d.DriveFormat}" + (problem != null ? " · " + problem : ""), Style = (Style)FindResource("Sub") },
                        },
                    },
                    IsChecked = choices.Count == 0,
                    Margin = new Thickness(0, 2, 0, 2),
                };
                choices.Add(radio);
                list.Children.Add(SheetWindow.Row(radio, choices.Count == 1));
            }
            var body = new StackPanel { Children = { SheetWindow.Group(list), SheetWindow.Note("Check and scan results are saved on the stick. Final upgrade results stay on each device, or go to the share the build names.") } };
            string letter = null;
            if (!SheetWindow.Ask(this, "Copy the deployment folder to a USB stick?",
                    "On each device, run WindowsUpgradeTool.exe from the stick. It mounts the ISO and upgrades in place; nothing boots from the stick, and it can be unplugged once Setup has staged.",
                    "Copy to Stick", body: body, validate: () =>
                    {
                        var chosen = choices.FirstOrDefault(c => c.IsChecked == true);
                        if (chosen == null) return "Choose a stick.";
                        var d = drives[choices.IndexOf(chosen)];
                        letter = (string)chosen.Tag;
                        return DeploymentRules.UpgradeStickProblem(d.DriveFormat, d.AvailableFreeSpace, iso, total);
                    }))
                return;
            Start(new Options { Command = Command.Stick, Iso = _readyIso, Drive = letter });
        }

        private void BtnCreateBoot_Click(object sender, RoutedEventArgs e)
        {
            if (_readyIso == null) return;
            var drives = DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Removable && d.IsReady).ToList();
            if (drives.Count == 0)
            {
                Problem("Plug in a USB stick", $"At least {Text.Gb(DeploymentRules.BootStickMinBytes)}. Everything on it is erased.");
                return;
            }
            var list = new StackPanel();
            var choices = new List<RadioButton>();
            foreach (var d in drives)
            {
                var radio = new RadioButton
                {
                    GroupName = "Boot",
                    Tag = d.Name.Substring(0, 1),
                    Content = new TextBlock { Text = $"{d.Name.TrimEnd('\\')} {d.VolumeLabel} · {Text.Gb(d.TotalSize)} · the whole stick is erased" },
                    IsChecked = choices.Count == 0,
                    Margin = new Thickness(0, 2, 0, 2),
                };
                choices.Add(radio);
                list.Children.Add(SheetWindow.Row(radio, choices.Count == 1));
            }
            bool bootUpdated = ReadShared<MediaManifest>(_readyIso + PackageIndex.ManifestSuffix)?.BootImageUpdated() == true;
            var typed = new TextBox { Style = (Style)FindResource("Field"), Width = 60 };
            var bootEx = new CheckBox
            {
                Content = "For devices with Secure Boot's 2023 certificate (KB5025885): add this PC's 2023-signed boot manager",
                Margin = new Thickness(2, 12, 0, 0),
                ToolTip = "Firmware with the boot manager revocations starts only that boot manager; firmware without the 2023 certificate can't start it.",
            };
            if (!Flows.DeployFlow.BootManager2023Present())
            {
                bootEx.IsEnabled = false;
                bootEx.ToolTip = @"This PC has no 2023-signed boot manager (Windows\Boot\EFI_EX): install the latest Windows updates here first.";
            }
            var confirm = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
            DockPanel.SetDock(typed, Dock.Right);
            confirm.Children.Add(typed);
            confirm.Children.Add(new TextBlock { Text = "Type the stick's drive letter to confirm it may be erased", VerticalAlignment = VerticalAlignment.Center });
            var body = new StackPanel
            {
                Children =
                {
                    SheetWindow.Group(list),
                    new Border { Height = 12 },
                    SheetWindow.Facts(new[]
                    {
                        new KeyValuePair<string, string>("Holds", "Windows only: no tool, keys or settings"),
                        new KeyValuePair<string, string>("Boots", "UEFI and legacy BIOS (FAT32, Windows split in parts)"),
                        new KeyValuePair<string, string>("Boot image", bootUpdated ? "Updated for Secure Boot's boot manager changes"
                            : "Not updated: devices with the 2023 Secure Boot update (KB5025885) may refuse the stick. Update the boot image first, under Maintain This Build."),
                    }),
                    bootEx,
                    confirm,
                },
            };
            string letter = null;
            if (!SheetWindow.Ask(this, "Erase the stick and make a bootable Windows stick?",
                    "For emergencies only: a clean install or recovery when a device can't upgrade in place. Apps, files and settings on that device don't survive a clean install.",
                    "Erase and Create", SheetRole.Destructive, Glyph("GlyphWarning"), body, () =>
                    {
                        var chosen = choices.FirstOrDefault(c => c.IsChecked == true);
                        if (chosen == null) return "Choose a stick.";
                        letter = (string)chosen.Tag;
                        return string.Equals(typed.Text.Trim().TrimEnd(':'), letter, StringComparison.OrdinalIgnoreCase)
                            ? null : $"Type {letter} to confirm that {letter}: may be erased.";
                    }))
                return;
            Start(new Options { Command = Command.BootStick, Iso = _readyIso, Drive = letter, Yes = true, BootEx = bootEx.IsChecked == true });
        }

        private async void BtnUpdateBoot_Click(object sender, RoutedEventArgs e)
        {
            if (_readyIso == null) return;
            if (!SheetWindow.Ask(this, "Update the ISO's boot image?",
                    "Only for the emergency bootable stick on devices with the 2023 Secure Boot update (KB5025885). The cumulative update the ISO already " +
                    "carries goes into its boot image, and Setup's setup.exe is replaced with the boot image's, as Microsoft's media script does. " +
                    "The Windows images aren't touched. About 20–30 minutes. " +
                    "The ISO is written again: update shares and sticks made from it afterwards.",
                    "Update", glyph: Glyph("GlyphInfo")))
                return;
            var iso = _readyIso;
            if (_esuMountTask != null) await _esuMountTask;
            Start(new Options { Command = Command.UpdateBoot, Iso = iso });
        }

        private sealed class EsuCheck
        {
            public string Text { get; set; }
            /// <summary>Null when it couldn't be told.</summary>
            public bool? UpToDate { get; set; }
        }

        /// <summary>The ISO the ESU check is for, and its result once done (null while it runs).</summary>
        private string _esuCheckFor;
        private EsuCheck _esuCheck;
        private Task _esuMountTask;
        /// <summary>The open Update ESU sheet's parts that follow the check: its updates line, the switch and the switch's line.</summary>
        private TextBlock _esuSheetStatus;
        private TextBlock _esuSheetActionSub;
        private CheckBox _esuSheetSwitch;
        private bool _esuSwitchTouched;

        /// <summary>
        /// The ISO's ESU updates against Microsoft's newest, for the window. Checked once per ISO in the background: reading an
        /// older build's ISO and asking the Catalog take seconds.
        /// </summary>
        private string EsuUpdatesValue(string iso)
        {
            if (!string.Equals(_esuCheckFor, iso, StringComparison.OrdinalIgnoreCase))
            {
                _esuCheckFor = iso;
                _esuCheck = null;
                var mountDone = new TaskCompletionSource<bool>();
                _esuMountTask = mountDone.Task;
                Task.Run(() => CheckEsuUpdates(iso, () => mountDone.TrySetResult(true))).ContinueWith(t => Dispatcher.BeginInvoke((Action)(() =>
                {
                    if (!string.Equals(_esuCheckFor, iso, StringComparison.OrdinalIgnoreCase)) return;
                    _esuCheck = t.IsFaulted ? new EsuCheck { Text = "couldn't be checked: " + t.Exception?.GetBaseException().Message } : t.Result;
                    if (_esuSheetStatus != null)
                    {
                        _esuSheetStatus.Text = _esuCheck.Text;
                        _esuSheetActionSub.Text = EsuUpdateActionText();
                        if (!_esuSwitchTouched) _esuSheetSwitch.IsChecked = _esuCheck.UpToDate != true;
                    }
                    if (_page == Page.BuildReady) RefreshBuildReady();
                })));
            }
            return _esuCheck?.Text ?? "Checking with Microsoft…";
        }

        /// <summary>What getting the newest updates would do, for the switch's line.</summary>
        private string EsuUpdateActionText() =>
            _esuCheck == null ? "Checking with Microsoft…"
            : _esuCheck.UpToDate == true ? "The ISO already has the newest; there's nothing to get."
            : _esuCheck.UpToDate == false ? "Newer ones are available. Getting them writes the ISO again (about 10–20 minutes)."
            : "Couldn't check with Microsoft. If newer ones exist, getting them writes the ISO again (about 10–20 minutes).";

        /// <summary>
        /// What the ISO carries for devices to install after ESU activation, and whether Microsoft has newer. An older build's
        /// manifest doesn't say: the ISO is opened once and its manifest records them.
        /// </summary>
        private static EsuCheck CheckEsuUpdates(string iso, Action onMountDone)
        {
            var log = QuietLog();
            var manifestPath = iso + PackageIndex.ManifestSuffix;
            List<PackageEntry> carried;
            string arch;
            try
            {
                try
                {
                    var manifest = Json.ReadFile<MediaManifest>(manifestPath);
                    arch = manifest.Architecture;
                    carried = manifest.EsuUpdates;
                    if (carried == null)
                    {
                        using (var mounted = MediaAccess.Mount(iso, log))
                        {
                            var json = Path.Combine(mounted.Root, Paths.MediaToolFolder, "packages.json");
                            carried = (File.Exists(json) ? Json.ReadFile<PackageIndex>(json) : new PackageIndex()).Packages.Where(EsuRefresh.IsEsuUpdate).ToList();
                        }
                        manifest.EsuUpdates = carried;
                        try
                        {
                            Json.WriteFile(manifestPath, manifest);
                        }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                        {
                            log.Detail($"{manifestPath} not updated with the ISO's ESU updates: {ex.Message}");
                        }
                    }
                }
                finally
                {
                    onMountDone?.Invoke();
                }
            }
            catch (Exception ex) when (ex is ToolException || ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException)
            {
                return new EsuCheck { Text = "couldn't be read from the ISO: " + ex.Message };
            }
            var described = EsuRefresh.Describe(carried);
            try
            {
                var catalog = new CatalogClient(log);
                var status = EsuRefresh.Status(carried, UpdateResolver.NewestLcu(catalog, arch)?.Kb, UpdateResolver.NewestDotNet(catalog, arch)?.Kb);
                return new EsuCheck { Text = $"{described} · {status}", UpToDate = status == "Up to date" };
            }
            catch (WebException ex)
            {
                return new EsuCheck { Text = $"{described} · couldn't reach the Microsoft Update Catalog ({ex.Message})" };
            }
        }

        /// <summary>The ESU keys beside an ISO, one line per year, each by its last group: exactly which keys devices get.</summary>
        private static string EsuKeysValue(string iso)
        {
            var path = iso + PackageIndex.EsuSuffix;
            if (!File.Exists(path)) return "None beside the ISO";
            try
            {
                var keys = EsuBlob.Unprotect(File.ReadAllText(path)).OrderBy(k => k.Year).Select(k => Keys.Normalize(k.Mak)).ToList();
                int yearNow = Math.Max(1, Keys.EsuYearFor(DateTime.Today));
                return string.Join("\n", keys.Select((k, i) =>
                {
                    int same = keys.Take(i).ToList().IndexOf(k);
                    var flag = same >= 0 ? $"   same as Year {same + 1}: replace it" : i + 1 > yearNow ? $"   Year {i + 1} hasn't started: replace the keys" : "";
                    return $"Year {i + 1}   •••••-•••••-•••••-•••••-{k.Substring(24)}{flag}";
                }));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is FormatException
                                       || ex is CryptographicException || ex is SerializationException)
            {
                return "The keys file beside the ISO can't be read (" + ex.Message + ")";
            }
        }

        /// <summary>update-iso from the window: the years after the stored keys, and the newest ESU updates into the ISO.</summary>
        private async void BtnUpdateEsu_Click(object sender, RoutedEventArgs e)
        {
            if (_readyIso == null) return;
            var readyIso = _readyIso;
            var keysPath = readyIso + PackageIndex.EsuSuffix;
            List<string> stored;
            try
            {
                stored = File.Exists(keysPath) ? EsuBlob.Unprotect(File.ReadAllText(keysPath)).OrderBy(k => k.Year).Select(k => k.Mak).ToList() : new List<string>();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is FormatException
                                       || ex is CryptographicException || ex is SerializationException)
            {
                Problem("The ESU keys beside the ISO can't be read", ex.Message + " Build the ISO again with every year's key.");
                return;
            }

            // Only years that have started: a key for a later one can't be right yet.
            int yearNow = Math.Max(1, Keys.EsuYearFor(DateTime.Today));
            var keysProblem = EsuRefresh.KeysProblem(stored, yearNow);
            var boxes = new List<PasswordBox>();
            var rows = new StackPanel();
            var keysNote = SheetWindow.Note("");
            // Adding types the years after the stored ones; replacing types every year again, for a key in the wrong year.
            bool editing = sender == BtnAddKeys && stored.Count >= yearNow;
            var replace = new CheckBox { Style = (Style)FindResource("Switch"), IsChecked = keysProblem != null || editing, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
            System.Windows.Automation.AutomationProperties.SetName(replace, "Replace all keys");
            void KeyBoxes()
            {
                boxes.Clear();
                rows.Children.Clear();
                for (int year = replace.IsChecked == true ? 1 : stored.Count + 1; year <= yearNow; year++)
                {
                    var box = new PasswordBox { Style = (Style)FindResource("KeyField"), Width = 260 };
                    KeyFields.Attach(box);
                    System.Windows.Automation.AutomationProperties.SetName(box, $"Year {year} key");
                    // Replacing starts from the stored keys (each shown by its last group): only a wrong one is retyped.
                    if (replace.IsChecked == true && year <= stored.Count) box.Password = stored[year - 1];
                    boxes.Add(box);
                    rows.Children.Add(SheetWindow.Field($"Year {year} key", box, boxes.Count == 1));
                }
                rows.Visibility = boxes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                keysNote.Text = keysProblem != null ? keysProblem + " Retype the wrong key below."
                    : boxes.Count == 0 ? $"The keys for every year so far (Year 1–{stored.Count}) are beside the ISO."
                    : replace.IsChecked == true ? "Each year shows its stored key's last group. Retype the ones to change; they replace the keys beside the ISO."
                    : $"Year {yearNow} is in effect now. Type only the years after the ones beside the ISO.";
            }
            replace.Click += (s, a) => KeyBoxes();
            KeyBoxes();
            var replaceRow = new DockPanel();
            DockPanel.SetDock(replace, Dock.Right);
            replaceRow.Children.Add(replace);
            replaceRow.Children.Add(new StackPanel { Children = { new TextBlock { Text = "Replace all keys" },
                new TextBlock { Text = "When a key is wrong or in the wrong year.", Style = (Style)FindResource("Sub"), TextWrapping = TextWrapping.Wrap } } });

            // What the image has now.
            _esuSheetStatus = new TextBlock { Text = EsuUpdatesValue(_readyIso), TextWrapping = TextWrapping.Wrap };
            var now = new StackPanel
            {
                Children =
                {
                    SheetWindow.Fact("Keys", new TextBlock { Text = EsuKeysValue(_readyIso), TextWrapping = TextWrapping.Wrap }, true),
                    SheetWindow.Fact("Updates", _esuSheetStatus, false),
                },
            };

            // Getting the newest updates: its own row, its own switch, what it does underneath.
            _esuSwitchTouched = false;
            _esuSheetSwitch = new CheckBox { Style = (Style)FindResource("Switch"), IsChecked = _esuCheck?.UpToDate != true };
            System.Windows.Automation.AutomationProperties.SetName(_esuSheetSwitch, "Get the newest updates");
            _esuSheetSwitch.Click += (s, a) => _esuSwitchTouched = true;
            _esuSheetActionSub = new TextBlock { Text = EsuUpdateActionText(), Style = (Style)FindResource("Sub"), TextWrapping = TextWrapping.Wrap };
            var updateRow = new DockPanel();
            DockPanel.SetDock(_esuSheetSwitch, Dock.Right);
            _esuSheetSwitch.VerticalAlignment = VerticalAlignment.Center;
            _esuSheetSwitch.Margin = new Thickness(12, 0, 0, 0);
            updateRow.Children.Add(_esuSheetSwitch);
            updateRow.Children.Add(new StackPanel { Children = { new TextBlock { Text = "Get the newest updates" }, _esuSheetActionSub } });

            var body = new StackPanel();
            body.Children.Add(SheetWindow.Header("This ISO", first: true));
            body.Children.Add(SheetWindow.Group(now));
            body.Children.Add(SheetWindow.Header("Keys", first: false));
            body.Children.Add(SheetWindow.Group(new StackPanel { Children = { SheetWindow.Row(replaceRow, true), rows } }));
            body.Children.Add(keysNote);
            body.Children.Add(SheetWindow.Header("Updates", first: false));
            body.Children.Add(SheetWindow.Group(SheetWindow.Row(updateRow, true)));
            body.Children.Add(SheetWindow.Note("Afterwards, update shares and sticks made from this ISO. Upgraded devices get the new keys and updates the next time the tool runs on them."));

            List<string> added = null;
            bool go;
            bool getUpdates;
            try
            {
                go = SheetWindow.Ask(this, "Update ESU", "Add ESU keys or get newer ESU updates for this ISO, without building it again.", "Update",
                    glyph: Glyph("GlyphInfo"), body: body, validate: () =>
                    {
                        added = boxes.Select(b => b.Password.Trim()).ToList();
                        while (added.Count > 0 && added[added.Count - 1].Length == 0) added.RemoveAt(added.Count - 1);
                        if (replace.IsChecked == true)
                        {
                            bool unchanged = added.Select(Keys.Normalize).SequenceEqual(stored.Take(yearNow).Select(Keys.Normalize)) && stored.Count <= yearNow;
                            if (unchanged && _esuSheetSwitch.IsChecked != true) return "Nothing changed: retype a key, or turn on Get the newest updates.";
                            if (unchanged) added = new List<string>();
                            return added.Count == 0 ? null : EsuBlob.Problem(added);
                        }
                        if (added.Count == 0) return _esuSheetSwitch.IsChecked == true ? null : "Type a key, or turn on Get the newest updates.";
                        EsuRefresh.AddKeys(stored, added, out var problem);
                        return problem;
                    });
                getUpdates = _esuSheetSwitch.IsChecked == true;
            }
            finally
            {
                _esuSheetStatus = null;
                _esuSheetActionSub = null;
                _esuSheetSwitch = null;
            }
            if (!go) return;
            if (_esuMountTask != null) await _esuMountTask;
            Start(new Options
            {
                Command = Command.UpdateIso,
                Iso = readyIso,
                Esu = added.Count > 0,
                EsuMaks = added.Count > 0 ? added : null,
                ReplaceKeys = replace.IsChecked == true && added.Count > 0,
                Updates = getUpdates,
                UpdateMonth = getUpdates ? SelectedBuildMonth() : null,
            });
        }
    }
}
