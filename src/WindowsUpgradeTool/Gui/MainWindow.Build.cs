using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Security.Cryptography;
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

        private void InitBuild()
        {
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
            ChkMsuFolder.IsChecked = _settings.UseMsuFolder;
            ChkMsuOnly.IsChecked = _settings.MsuFolderOnly;
            _msuFolder = _settings.MsuFolder;
            ChkDotNet.IsChecked = !_settings.NoDotNet;
            ChkBootImage.IsChecked = _settings.BootImage;
            ChkEsu.IsChecked = _settings.Esu;
            SelectRestarts(_settings.Restarts);
            TxtEsuYear.Text = $"ESU is cumulative: Year 1 and every later year bought. Year {Keys.EsuYearFor(DateTime.Today)} is in effect now.";
            foreach (var box in new[] { ChkKeepPro, ChkKeepEnterprise, ChkDotNet, ChkBootImage, ChkMsuFolder, ChkMsuOnly })
            {
                box.Checked += (s, e) => RefreshBuildHero();
                box.Unchecked += (s, e) => RefreshBuildHero();
            }
            MsuFolder_Changed(null, null);
            Esu_Changed(null, null);
            // A choice away from the defaults shows: Advanced opens when a folder, no .NET or the boot image was chosen.
            TglAdvanced.IsChecked = ChkMsuFolder.IsChecked == true || ChkDotNet.IsChecked != true || ChkBootImage.IsChecked == true;
            RefreshBuildSetup();
        }

        private void SaveBuildSettings()
        {
            _settings.SourceIso = Optional(_sourceIsoWin10);
            _settings.SourceIsoWin11 = Optional(_sourceIsoWin11);
            _settings.BuildTarget = _buildWin11 ? "Win11" : "Win10";
            _settings.Out = Optional(_out);
            _settings.StripEditions = new[] { "Professional", "Enterprise" }.Where(e => !SelectedEditions().Contains(e)).ToList();
            _settings.UseMsuFolder = ChkMsuFolder.IsChecked == true;
            _settings.MsuFolderOnly = ChkMsuOnly.IsChecked == true;
            _settings.MsuFolder = Optional(_msuFolder);
            _settings.NoDotNet = ChkDotNet.IsChecked != true;
            _settings.BootImage = ChkBootImage.IsChecked == true;
            _settings.Esu = ChkEsu.IsChecked == true;
            _settings.Restarts = SelectedRestarts();
        }

        private void PrefillBuild(Options o)
        {
            if (o.Target != null) (o.Target == Target.Win11 ? SegBuildWin11 : SegBuildWin10).IsChecked = true;
            if (o.Iso != null) SetSourceIso(o.Iso);
            _out = o.Out ?? _out;
            if (o.Editions != null)
            {
                ChkKeepPro.IsChecked = o.Editions.Contains("Professional");
                ChkKeepEnterprise.IsChecked = o.Editions.Contains("Enterprise");
            }
            if (o.MsuFolder != null)
            {
                ChkMsuFolder.IsChecked = true;
                _msuFolder = o.MsuFolder;
            }
            ChkMsuOnly.IsChecked = o.NoCatalog;
            ChkDotNet.IsChecked = !o.NoDotNet;
            ChkBootImage.IsChecked = o.BootImage;
            ChkEsu.IsChecked = o.Esu;
            if (o.Restarts != null) SelectRestarts(o.Restarts);
            RefreshBuildSetup();
        }

        private void RefreshBuildSetup()
        {
            if (TxtSourceIso == null) return;
            TxtSourceIso.Text = _sourceIso ?? "None chosen";
            // The public image is a fallback: only offered while there's no stock ISO.
            RowFromMicrosoft.Visibility = Show(!_buildWin11 && (_sourceIso == null || !File.Exists(_sourceIso)));
            TxtMsuFolder.Text = _msuFolder ?? "No folder chosen";
            TxtOut.Text = _out ?? "None chosen";
            TxtOutSub.Text = OutSpace();
            TxtBuildResults.Text = !ResultsConfigured ? "Next to the tool · set in All Devices"
                : _settings.ResultsKind == KindShare ? ResultsRoot + " · set in All Devices" : "Next to the tool on each device · set in All Devices";
            BtnLastBuild.Visibility = Show(_page == Page.BuildSetup && LastBuild() != null);
            var mediaFolder = LastMediaFolder();
            RowMediaFolder.Visibility = Show(mediaFolder != null);
            if (mediaFolder != null) TxtMediaFolder.Text = $"The last build kept its media as a folder: {Path.GetFileName(mediaFolder)}";
            RefreshEsuReuse();
            RefreshBuildHero();
        }

        /// <summary>The main card: what this build makes, in one line, above the settings that change it.</summary>
        private void RefreshBuildHero()
        {
            if (TxtBuildHeroTitle == null || ChkKeepPro == null) return;
            var editions = SelectedEditions();
            bool esu = !_buildWin11 && ChkEsu.IsChecked == true;
            bool folder = ChkMsuFolder.IsChecked == true;
            TxtUpdatesSummary.Text = (folder && ChkMsuOnly.IsChecked == true ? "Only the packages in the chosen folder"
                    : "The newest cumulative, Setup and Safe OS updates" + (folder ? ", plus the chosen folder's packages" : ""))
                + (ChkDotNet.IsChecked == true ? ", with .NET" : ", without .NET")
                + (ChkBootImage.IsChecked == true ? ", and the boot image" : "");
            TxtBuildHeroTitle.Text = _buildWin11 ? "Windows 11 26H2, updated" : "Windows 10 22H2, updated";
            TxtBuildHeroText.Text = string.Join(" · ", new[]
            {
                editions.Count == 0 ? "no edition chosen" : string.Join(" and ", editions.Select(e => e == "Professional" ? "Pro" : e)),
                folder && ChkMsuOnly.IsChecked == true ? "updates from a folder" : "updates from Microsoft",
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
                        years = EsuBlob.Unprotect(File.ReadAllText(file)).Max(k => k.Year);
                        if (years >= Keys.EsuYearFor(DateTime.Today)) _reusableEsu = file;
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

        private void TglAdvanced_Changed(object sender, RoutedEventArgs e)
        {
            bool open = TglAdvanced.IsChecked == true;
            PnlAdvanced.Visibility = Show(open);
            TglAdvanced.Content = open ? "Hide" : "Advanced";
        }

        private string OutSpace()
        {
            try
            {
                if (string.IsNullOrEmpty(_out) || Fs.IsNetworkPath(_out)) return "The ISO, its settings, the keys and the tool go here.";
                var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_out)));
                return $"The ISO, its settings, the keys and the tool go here. {drive.Name.TrimEnd('\\')} has {Text.Gb(drive.AvailableFreeSpace)} free; a build needs 40 GB.";
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is UnauthorizedAccessException)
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

        /// <summary>The newest build in the output folder, by its manifest: an ISO, or the media folder a build kept.</summary>
        private string NewestBuild()
        {
            try
            {
                if (string.IsNullOrEmpty(_out) || !Directory.Exists(_out)) return null;
                return Directory.GetFiles(_out, "*" + PackageIndex.ManifestSuffix)
                    .Select(m => new { Manifest = m, Media = m.Substring(0, m.Length - PackageIndex.ManifestSuffix.Length) })
                    .Where(b => File.Exists(b.Media) || Directory.Exists(b.Media))
                    .OrderByDescending(b => File.GetLastWriteTimeUtc(b.Manifest))
                    .Select(b => b.Media)
                    .FirstOrDefault();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>The newest build when it's an ISO: an older ISO isn't offered when the newest build is a folder.</summary>
        private string LastBuild()
        {
            var build = NewestBuild();
            return build != null && File.Exists(build) ? build : null;
        }

        private string LastMediaFolder()
        {
            var build = NewestBuild();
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

        private void MsuFolder_Changed(object sender, RoutedEventArgs e)
        {
            if (PnlMsuFolder != null) PnlMsuFolder.Visibility = Show(ChkMsuFolder.IsChecked == true);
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
            if (!SheetWindow.Ask(this, "Download Microsoft's public Windows 10 22H2 image?",
                    $"A last resort when no stock ISO is at hand: build 19045.3803 (December 2023), {language} {arch}, about 4 GB. It is verified, then patched like any ISO. " +
                    "For another language, run: WindowsUpgradeTool patch-iso /FromMicrosoft /Language xx-xx /Out <folder>",
                    "Download and Build", glyph: Glyph("GlyphInfo")))
                return;
            RunBuild(fromMicrosoft: true);
        }

        private void BtnBuild_Click(object sender, RoutedEventArgs e) => RunBuild();

        /// <summary><paramref name="cli"/>: the command line's patch-iso switches, for the build it starts; later builds don't get them.</summary>
        private void RunBuild(bool fromMicrosoft = false, Options cli = null)
        {
            // Windows 11 has no ESU: the switch is hidden, and its keys are never written beside a Windows 11 ISO.
            bool esu = !_buildWin11 && ChkEsu.IsChecked == true;
            bool folder = ChkMsuFolder.IsChecked == true;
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
                BootImage = ChkBootImage.IsChecked == true,
                Esu = esu,
                ResultShare = cli?.ResultShare ?? (_settings.ResultsKind == KindShare ? ResultsRoot : null),
                Restarts = SelectedRestarts(),
                Target = _buildWin11 ? Target.Win11 : Target.Win10,
                Language = fromMicrosoft ? cli?.Language : null,
                Arch = fromMicrosoft ? cli?.Arch : null,
            };
            if (!fromMicrosoft && (o.Iso == null || !File.Exists(o.Iso)))
            {
                Problem("Choose the stock ISO", _buildWin11 ? "The Windows 11 26H2 ISO to build from."
                    : "The Windows 10 22H2 business ISO to build from, or download Microsoft's public image as a last resort.");
                return;
            }
            if (string.IsNullOrEmpty(o.Out))
            {
                Problem("Choose where to save", "A folder for the ISO, its settings, the keys and the tool.");
                return;
            }
            if (folder && (o.MsuFolder == null || !Directory.Exists(o.MsuFolder)))
            {
                Problem("Choose the update folder", "Choose the folder with the .msu packages, or turn off \"Add packages from a folder\".");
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
                new KeyValuePair<string, string>("Source", o.FromMicrosoft ? "Microsoft's public 22H2 image" : Path.GetFileName(o.Iso)),
                new KeyValuePair<string, string>("Save to", o.Out),
                new KeyValuePair<string, string>("Editions", o.Editions == null ? "Pro and Enterprise" : string.Join(" and ", o.Editions.Select(e => e == "Professional" ? "Pro" : e))),
                new KeyValuePair<string, string>("Updates", o.NoCatalog ? "From the folder only" : o.MsuFolder != null ? "Newest from Microsoft, then the folder" : "Newest only, from Microsoft"),
                new KeyValuePair<string, string>("Boot image", o.BootImage ? "Updated, with Setup's setup.exe from it" : "Not updated; the bootable stick needs it"),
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
            TxtReadySub.Text = string.Join(" · ", new[]
            {
                manifest != null ? (IsWin11Name(_readyIso) ? $"Windows 11 26H2 26300.{manifest.ImageUbr}" : $"Windows 10 22H2 19045.{manifest.ImageUbr}") : null,
                Text.Gb(size),
                $"built {Ago(Utc(manifest?.CreatedUtc) ?? File.GetLastWriteTimeUtc(_readyIso))}",
                manifest?.Sha256 != null ? "hash recorded" : null,
            }.Where(p => p != null));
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
            // The bootable stick's boot image: updated in the build, afterwards, or not at all.
            bool bootUpdated = manifest?.BootImageUpdated() == true;
            TxtBootImage.Text = bootUpdated ? "Boot image updated for Secure Boot's changes." : "Boot image not updated for Secure Boot's changes.";
            BtnUpdateBoot.Visibility = Show(manifest != null && !bootUpdated);
            // ESU: Windows 10 builds only; keys go beside the ISO, newer ESU updates into it, without building again.
            PnlEsuUpdate.Visibility = Show(manifest != null && Targets.HasEsu(Targets.FromStored(manifest.Target)));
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
            TxtEsuRow.Text = (stored == null ? "The ESU keys beside the ISO can't be read."
                    : stored == 0 ? "No ESU keys beside the ISO." : stored == 1 ? "Year 1 key beside the ISO." : $"Year 1 to {stored} keys beside the ISO.")
                + (stored != null && stored < yearNow ? $" Year {yearNow} is in effect: add its key." : "")
                + " Add keys or the newest ESU updates without building again.";

            var share = RememberedShare();
            BtnDeployShare.Content = share != null ? "Update Share" : "Create Share…";
            BtnShareOther.Visibility = Show(share != null);
            BtnShareOther.Content = "Another Share…";
            TxtShareRow.Text = share != null
                ? $@"Update Share copies this build to \\{Environment.MachineName}\{share.Value.Value}, the share devices already use. Another Share… makes a new one."
                : "Creates a share devices can reach, with the right permissions, and copies this folder to it.";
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
            // The same share, folder and permissions as when it was made: no questions, only the new build copied in.
            var problem = DeploymentRules.ShareFolderProblem(share.Value.Key, DeployFlow.EmptyOrOurs(share.Value.Key));
            if (problem != null)
            {
                Problem("The share's folder can't be updated", problem);
                return;
            }
            _pendingShare = $@"\\{Environment.MachineName}\{share.Value.Value}\Results";
            _pendingDeployShare = share;
            Start(new Options { Command = Command.Share, Iso = _readyIso, Out = share.Value.Key, ShareName = share.Value.Value });
        }

        private void BtnNewBuild_Click(object sender, RoutedEventArgs e) => ShowPage(Page.BuildSetup);

        private void BtnLastBuild_Click(object sender, RoutedEventArgs e)
        {
            _readyIso = LastBuild();
            ShowPage(Page.BuildReady);
        }

        private void BtnShowBuild_Click(object sender, RoutedEventArgs e)
        {
            if (_readyIso != null) ShowInExplorer(_readyIso);
        }

        private void BtnCreateStick_Click(object sender, RoutedEventArgs e)
        {
            if (_readyIso == null) return;
            long total = new[] { Paths.RunningExe, _readyIso, _readyIso + PackageIndex.ManifestSuffix, _readyIso + PackageIndex.EsuSuffix }
                .Where(File.Exists).Sum(f => new FileInfo(f).Length);
            long iso = new FileInfo(_readyIso).Length;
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
                        new KeyValuePair<string, string>("Boots", "UEFI and legacy BIOS (FAT32, the image split in parts)"),
                        new KeyValuePair<string, string>("Boot image", bootUpdated ? "Updated for Secure Boot's boot manager changes"
                            : "Not updated: devices with Secure Boot's boot manager changes (KB5025885) may refuse the stick. Update Boot Image first."),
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

        private void BtnUpdateBoot_Click(object sender, RoutedEventArgs e)
        {
            if (_readyIso == null) return;
            if (!SheetWindow.Ask(this, "Update the ISO's boot image?",
                    "For the bootable stick on devices with Secure Boot's boot manager changes (KB5025885). The cumulative update the ISO already " +
                    "carries goes into its boot image, and Setup's setup.exe is replaced with the boot image's, as Microsoft's media script does. " +
                    "The Windows images aren't touched. About 20–30 minutes. " +
                    "The ISO is written again: update shares and sticks made from it afterwards.",
                    "Update", glyph: Glyph("GlyphInfo")))
                return;
            Start(new Options { Command = Command.UpdateBoot, Iso = _readyIso });
        }

        /// <summary>update-iso from the window: the years after the stored keys, and the newest ESU updates into the ISO.</summary>
        private void BtnUpdateEsu_Click(object sender, RoutedEventArgs e)
        {
            if (_readyIso == null) return;
            var keysPath = _readyIso + PackageIndex.EsuSuffix;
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

            var boxes = new List<PasswordBox>();
            var rows = new StackPanel();
            for (int year = stored.Count + 1; year <= 3; year++)
            {
                var box = new PasswordBox { Style = (Style)FindResource("KeyField"), Width = 260 };
                KeyFields.Attach(box);
                System.Windows.Automation.AutomationProperties.SetName(box, $"Year {year} MAK");
                var row = new DockPanel();
                DockPanel.SetDock(box, Dock.Right);
                row.Children.Add(box);
                row.Children.Add(new TextBlock { Text = $"Year {year} MAK", VerticalAlignment = VerticalAlignment.Center });
                boxes.Add(box);
                rows.Children.Add(SheetWindow.Row(row, boxes.Count == 1));
            }
            var updates = new CheckBox
            {
                Content = "Swap in the newest ESU cumulative and .NET updates from Microsoft. The ISO is written again.",
                IsChecked = true,
                Margin = new Thickness(2, 12, 0, 0),
            };
            var body = new StackPanel();
            if (boxes.Count > 0) body.Children.Add(SheetWindow.Group(rows));
            body.Children.Add(updates);

            List<string> added = null;
            string message = (stored.Count == 0 ? "No keys are beside the ISO yet." : $"The ISO has the keys for Year 1{(stored.Count > 1 ? $" to {stored.Count}" : "")}; type only the years after them.")
                + " Keys sit beside the ISO, so adding one takes seconds. The updates never go into the image: devices install them once ESU is activated, so no image is serviced."
                + " Update shares and sticks made from the ISO afterwards; upgraded devices take the new ones when the tool runs on them again.";
            if (!SheetWindow.Ask(this, "Update the ESU keys and updates?", message, "Update", glyph: Glyph("GlyphInfo"), body: body, validate: () =>
                    {
                        added = boxes.Select(b => b.Password.Trim()).ToList();
                        while (added.Count > 0 && added[added.Count - 1].Length == 0) added.RemoveAt(added.Count - 1);
                        if (added.Count == 0) return updates.IsChecked == true ? null : "Type a key, or choose the updates.";
                        EsuRefresh.AddKeys(stored, added, out var problem);
                        return problem;
                    }))
                return;
            Start(new Options
            {
                Command = Command.UpdateIso,
                Iso = _readyIso,
                Esu = added.Count > 0,
                EsuMaks = added.Count > 0 ? added : null,
                Updates = updates.IsChecked == true,
            });
        }
    }
}
