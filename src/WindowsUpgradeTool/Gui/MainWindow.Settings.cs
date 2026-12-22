using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Flows;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Gui
{
    /// <summary>Settings (General, Updates & Upgrades, Remote, Branding) and About (always MEM.Zone's; the tool's own update).</summary>
    internal partial class MainWindow
    {
        private static readonly string[][] Swatches =
        {
            // No red or green: here they mean errors and success.
            new[] { "MEM.Zone turquoise", Branding.DefaultAccent }, new[] { "Blue", "#0063D1" }, new[] { "Teal", "#0F766E" }, new[] { "Purple", "#6D3FC4" },
        };

        private string _brandLogo, _brandIcon;
        private bool _fillingBrand;
        private bool _fillingSettings;
        private UpdateManifest _release;
        private string _updateGlyph = "GlyphInfo", _updateTitle = "Not checked yet", _updateDetail;
        private bool _updateChecking, _updateUnavailable;

        private void InitSettings()
        {
            foreach (var swatch in Swatches)
            {
                var button = new Button { Style = StyleOf("Btn"), Width = 26, Height = 26, MinWidth = 0, Padding = new Thickness(0), Margin = new Thickness(6, 0, 0, 0),
                    Content = new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(9), Background = BrandingLook.Brush(swatch[1]) } };
                AutomationProperties.SetName(button, swatch[0]);
                button.Click += (s, e) => TxtBrandAccent.Text = swatch[1];
                PnlSwatches.Children.Add(button);
            }
            TxtAboutVersion.Text = $"by MEM.Zone · version {Program.Version}";
            TxtSetUpdateVer.Text = "v" + Program.Version;
            _fillingSettings = true;
            var releases = UpdatePicker.AvailableTargetReleases(DateTime.Today);
            CmbSetEsuRelease.ItemsSource = releases;
            CmbSetBuildRelease.ItemsSource = releases.Where(kv => kv.Key != UpdatePicker.ReleaseIsoOnly).ToList();
            SelectRelease(CmbSetEsuRelease, _settings.EffectiveEsuRelease);
            SelectRelease(CmbSetBuildRelease, _settings.EffectiveBuildRelease);
            SelectSettingsPane(_settings.SettingsPane);
            _fillingSettings = false;
            ShowChanges();
            ApplyBranding();
            var refusal = Updater.Refusal();
            if (refusal != null)
            {
                _updateUnavailable = true;
                ShowUpdate("GlyphInfo", "Updates aren't available here", refusal);
            }
            else
            {
                ShowUpdate("GlyphInfo", "Not checked yet", $"Installed version: {Program.Version}");
            }
        }

        private void SelectSettingsPane(string pane)
        {
            switch (pane)
            {
                case "UpdatesUpgrades": SegSetUpdates.IsChecked = true; break;
                case "Remote": SegSetRemote.IsChecked = true; break;
                case "Branding": SegSetBranding.IsChecked = true; break;
                default: SegSetGeneral.IsChecked = true; break;
            }
            ApplySettingsPaneVisibility();
        }

        private void SettingsPane_Checked(object sender, RoutedEventArgs e)
        {
            if (PnlSettingsGeneral == null) return;
            ApplySettingsPaneVisibility();
            if (_fillingSettings || !IsLoaded) return;
            _settings.SettingsPane = SegSetUpdates.IsChecked == true ? "UpdatesUpgrades"
                : SegSetRemote.IsChecked == true ? "Remote"
                : SegSetBranding.IsChecked == true ? "Branding"
                : "General";
            _settings.Save();
        }

        private void ApplySettingsPaneVisibility()
        {
            if (PnlSettingsGeneral == null) return;
            PnlSettingsGeneral.Visibility = Show(SegSetGeneral.IsChecked == true);
            PnlSettingsUpdates.Visibility = Show(SegSetUpdates.IsChecked == true);
            PnlSettingsRemote.Visibility = Show(SegSetRemote.IsChecked == true);
            PnlSettingsBranding.Visibility = Show(SegSetBranding.IsChecked == true);
        }

        #region Branding

        private void ApplyBranding()
        {
            var branding = Branding.Current;
            BrandingLook.Apply(branding);
            Title = branding.Tool;
            Icon = BrandingLook.Icon(branding);
            ShowBrand(branding, ImgBrand, TxtBrand, MemZoneMark);
            RenderHero();
        }

        /// <summary>A wide logo alone (its name is in it), a square one with the company's name, the name alone, or MEM.Zone's wordmark.</summary>
        private static void ShowBrand(Branding branding, Image image, TextBlock name, UIElement memZone)
        {
            var logo = BrandingLook.Logo(branding.Logo);
            image.Source = logo;
            image.Visibility = Show(logo != null);
            bool company = !string.IsNullOrWhiteSpace(branding.Company);
            if (name != null)
            {
                name.Text = branding.By;
                name.Visibility = Show(company && (logo == null || Branding.Aspect(branding.Logo) < 2));
                name.Margin = new Thickness(logo == null ? 0 : 10, 0, 0, 0);
            }
            memZone.Visibility = Show(logo == null && !company);
        }

        private void PrepareSettings()
        {
            _fillingSettings = true;
            // General
            ChkAutoUpdate.IsChecked = !_settings.NoUpdateCheck;
            ChkLogReminder.IsChecked = !_settings.NoLogReminder;
            SyncUpdateUi();
            SyncResultsPathDisplays();

            // Updates & Upgrades
            SelectRelease(CmbSetEsuRelease, _settings.EffectiveEsuRelease);
            ChkSetEsuDotNet.IsChecked = !_settings.EsuNoDotNet;
            UpdateSetEsuSourceText();
            (_settings.Target == "Win11" ? SegSetTargetWin11 : SegSetTargetWin10).IsChecked = true;
            ChkSetAutoRestart.IsChecked = !_settings.NoRestartWhenReady;
            ChkSetCatalog.IsChecked = !_settings.MsuFolderOnly;
            SelectRelease(CmbSetBuildRelease, _settings.EffectiveBuildRelease);
            ChkSetBuildDotNet.IsChecked = !_settings.NoDotNet;
            TxtSetMsuFolder.Text = !string.IsNullOrEmpty(_settings.MsuFolder) && _settings.UseMsuFolder ? _settings.MsuFolder : "None (online catalog only)";
            BtnSetMsuClear.Visibility = Show(!string.IsNullOrEmpty(_settings.MsuFolder) && _settings.UseMsuFolder);
            ChkSetBootImage.IsChecked = _settings.BootImage;
            SelectComboTag(CmbSetRestarts, _settings.Restarts, RestartPolicy.WhenSignedOut);
            TxtSetOutFolder.Text = !string.IsNullOrEmpty(_settings.Out) ? _settings.Out : ExeDir;

            // Remote
            ChkSetRemotePilot.IsChecked = !_settings.NoRemotePilot;
            UpdatePilotStepperUi();
            ChkSetAutoCheckCsv.IsChecked = !_settings.NoRemoteAutoCheckCsv;
            SelectComboTag(CmbSetListRows, _settings.RemoteListRows, "Auto");
            (string.Equals(_settings.RemoteDefaultAuth, "Alternate", StringComparison.OrdinalIgnoreCase) ? SegSetAuthAlt : SegSetAuthCurrent).IsChecked = true;
            ChkSetClearBadPwd.IsChecked = !_settings.NoRemoteClearBadPassword;

            SelectSettingsPane(_settings.SettingsPane);
            _fillingSettings = false;

            // Branding
            _fillingBrand = true;
            var b = Branding.Current;
            TxtBrandCompany.Text = b.Company ?? "";
            TxtBrandTool.Text = b.ToolName ?? "";
            TxtBrandAccent.Text = b.AccentOrDefault;
            TxtBrandDark.Text = b.Dark ?? "";
            TxtBrandPhone.Text = b.Phone ?? "";
            TxtBrandEmail.Text = b.Email ?? "";
            TxtBrandChat.Text = b.Chat ?? "";
            TxtBrandLink.Text = b.Link ?? "";
            _brandLogo = b.Logo;
            _brandIcon = b.Icon;
            _fillingBrand = false;
            PreviewBranding();
            if (Program.BrandingProblem != null) ShowBrandProblem($"{Branding.FileName} next to the tool isn't used: {Program.BrandingProblem}");
        }

        private void SyncSettingsUpdatesFromEsu()
        {
            if (CmbSetEsuRelease == null) return;
            _fillingSettings = true;
            SelectRelease(CmbSetEsuRelease, _settings.EffectiveEsuRelease);
            UpdateSetEsuSourceText();
            _fillingSettings = false;
        }

        private void SyncSettingsBuildRelease()
        {
            if (CmbSetBuildRelease == null) return;
            _fillingSettings = true;
            SelectRelease(CmbSetBuildRelease, _settings.EffectiveBuildRelease);
            _fillingSettings = false;
        }

        private void UpdateSetEsuSourceText()
        {
            TxtSetEsuSource.Text = !string.IsNullOrEmpty(_settings.EsuSource) ? _settings.EsuSource : "Auto-detect beside WindowsUpgradeTool.exe";
            BtnSetEsuSourceReset.Visibility = Show(!string.IsNullOrEmpty(_settings.EsuSource));
        }

        private static void SelectComboTag(ComboBox combo, string tag, string fallback)
        {
            var desired = string.IsNullOrEmpty(tag) ? fallback : tag;
            combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => string.Equals(i.Tag as string, desired, StringComparison.OrdinalIgnoreCase))
                                 ?? combo.Items[0];
        }

        private void UpdatePilotStepperUi()
        {
            int count = _settings.EffectivePilotCount;
            TxtSetPilotCount.Text = count.ToString();
            BtnPilotDec.IsEnabled = count > 1;
            BtnPilotInc.IsEnabled = count < 50;
        }

        private void ChkLogReminder_Click(object sender, RoutedEventArgs e)
        {
            if (_fillingSettings) return;
            _settings.NoLogReminder = ChkLogReminder.IsChecked != true;
            _settings.Save();
        }

        private void CmbSetEsuRelease_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_fillingSettings || !IsLoaded) return;
            var key = (CmbSetEsuRelease.SelectedValue as string) ?? UpdatePicker.ReleaseLatest;
            bool buildOnly = key == UpdatePicker.ReleaseIsoOnly;
            string month = !buildOnly && UpdatePicker.TryParseMonth(key, out _) ? key : null;
            if (_settings.EsuBuildOnly == buildOnly && string.Equals(_settings.EsuUpdateMonth, month, StringComparison.OrdinalIgnoreCase)) return;
            _settings.EsuBuildOnly = buildOnly;
            _settings.EsuUpdateMonth = month;
            _settings.Save();
            _syncingEsuMode = true;
            SelectRelease(CmbEsuRelease, _settings.EffectiveEsuRelease);
            _syncingEsuMode = false;
            if (_page == Page.Remote && _remoteForUpdates) PrepareRemote();
            else RefreshEsuPage();
        }

        private void CmbSetBuildRelease_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_fillingSettings || !IsLoaded) return;
            var key = (CmbSetBuildRelease.SelectedValue as string) ?? UpdatePicker.ReleaseLatest;
            var month = UpdatePicker.TryParseMonth(key, out _) ? key : null;
            if (string.Equals(_settings.BuildUpdateMonth, month, StringComparison.OrdinalIgnoreCase)) return;
            _settings.BuildUpdateMonth = month;
            _settings.Save();
            SyncBuildFromSettings();
        }

        private void SettingsUpdates_Changed(object sender, RoutedEventArgs e)
        {
            if (_fillingSettings || !IsLoaded) return;
            if (sender == SegSetTargetWin10 || sender == SegSetTargetWin11)
            {
                string target = SegSetTargetWin11.IsChecked == true ? "Win11" : "Win10";
                if (_settings.Target == target) return;
                _settings.Target = target;
                _settings.Save();
                if (!_busy) (target == "Win11" ? SegWin11 : SegWin10).IsChecked = true;
            }
        }

        private void SettingsUpdates_Clicked(object sender, RoutedEventArgs e)
        {
            if (_fillingSettings) return;
            if (sender == ChkSetEsuDotNet)
            {
                _settings.EsuNoDotNet = ChkSetEsuDotNet.IsChecked != true;
                _settings.Save();
                RefreshEsuPage();
            }
            else if (sender == ChkSetAutoRestart)
            {
                _settings.NoRestartWhenReady = ChkSetAutoRestart.IsChecked != true;
                _restartWhenReady = !_settings.NoRestartWhenReady;
                _settings.Save();
            }
            else if (sender == ChkSetCatalog)
            {
                _settings.MsuFolderOnly = ChkSetCatalog.IsChecked != true;
                _settings.Save();
                SyncBuildFromSettings();
            }
            else if (sender == ChkSetBuildDotNet)
            {
                _settings.NoDotNet = ChkSetBuildDotNet.IsChecked != true;
                _settings.Save();
                SyncBuildFromSettings();
            }
            else if (sender == ChkSetBootImage)
            {
                _settings.BootImage = ChkSetBootImage.IsChecked == true;
                _settings.Save();
                SyncBuildFromSettings();
            }
        }

        private void BtnSetEsuSourceChoose_Click(object sender, RoutedEventArgs e)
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
            UpdateSetEsuSourceText();
            RefreshEsuPage();
        }

        private void BtnSetEsuSourceReset_Click(object sender, RoutedEventArgs e)
        {
            _esuSource = null;
            _settings.EsuSource = null;
            _settings.Save();
            UpdateSetEsuSourceText();
            RefreshEsuPage();
        }

        private void BtnSetMsuFolder_Click(object sender, RoutedEventArgs e)
        {
            var folder = PickFolder(_settings.MsuFolder, "Folder with update packages (.msu)");
            if (folder == null) return;
            _settings.MsuFolder = folder;
            _settings.UseMsuFolder = true;
            _settings.Save();
            TxtSetMsuFolder.Text = folder;
            BtnSetMsuClear.Visibility = Visibility.Visible;
            SyncBuildFromSettings();
        }

        private void BtnSetMsuClear_Click(object sender, RoutedEventArgs e)
        {
            _settings.MsuFolder = null;
            _settings.UseMsuFolder = false;
            _settings.Save();
            TxtSetMsuFolder.Text = "None (online catalog only)";
            BtnSetMsuClear.Visibility = Visibility.Collapsed;
            SyncBuildFromSettings();
        }

        private void CmbSetRestarts_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_fillingSettings || !IsLoaded) return;
            _settings.Restarts = (CmbSetRestarts.SelectedItem as ComboBoxItem)?.Tag as string ?? RestartPolicy.WhenSignedOut;
            _settings.Save();
            SyncBuildFromSettings();
        }

        private void BtnSetOutFolder_Click(object sender, RoutedEventArgs e)
        {
            var folder = PickFolder(_settings.Out, "Default deployment kit output folder");
            if (folder == null) return;
            _settings.Out = folder;
            _settings.Save();
            TxtSetOutFolder.Text = folder;
            SyncBuildFromSettings();
        }

        private void SettingsRemote_Clicked(object sender, RoutedEventArgs e)
        {
            if (_fillingSettings) return;
            if (sender == ChkSetRemotePilot) _settings.NoRemotePilot = ChkSetRemotePilot.IsChecked != true;
            else if (sender == ChkSetAutoCheckCsv) _settings.NoRemoteAutoCheckCsv = ChkSetAutoCheckCsv.IsChecked != true;
            else if (sender == ChkSetClearBadPwd) _settings.NoRemoteClearBadPassword = ChkSetClearBadPwd.IsChecked != true;
            _settings.Save();
            SyncRemoteSettingsDefaults();
        }

        private void BtnPilotDec_Click(object sender, RoutedEventArgs e) => AdjustPilotCount(-1);

        private void BtnPilotInc_Click(object sender, RoutedEventArgs e) => AdjustPilotCount(1);

        private void AdjustPilotCount(int delta)
        {
            int next = Math.Max(1, Math.Min(50, _settings.EffectivePilotCount + delta));
            _settings.RemotePilotCount = next;
            _settings.Save();
            UpdatePilotStepperUi();
            SyncRemoteSettingsDefaults();
        }

        private void CmbSetListRows_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_fillingSettings || !IsLoaded) return;
            _settings.RemoteListRows = (CmbSetListRows.SelectedItem as ComboBoxItem)?.Tag as string ?? "Auto";
            _settings.Save();
            SyncRemoteSettingsDefaults();
        }

        private void SettingsRemoteAuth_Checked(object sender, RoutedEventArgs e)
        {
            if (_fillingSettings || !IsLoaded) return;
            _settings.RemoteDefaultAuth = SegSetAuthAlt.IsChecked == true ? "Alternate" : "Current";
            _settings.Save();
            SyncRemoteSettingsDefaults();
        }

        private Branding TypedBranding() => new Branding
        {
            Company = Optional(TxtBrandCompany.Text), ToolName = Optional(TxtBrandTool.Text), Phone = Optional(TxtBrandPhone.Text), Email = Optional(TxtBrandEmail.Text),
            Chat = Optional(TxtBrandChat.Text), Link = Optional(TxtBrandLink.Text), Logo = _brandLogo, Icon = _brandIcon, Dark = Optional(TxtBrandDark.Text),
            Accent = string.Equals(TxtBrandAccent.Text.Trim(), Branding.DefaultAccent, StringComparison.OrdinalIgnoreCase) ? null : Optional(TxtBrandAccent.Text),
        };

        private void Brand_Changed(object sender, TextChangedEventArgs e)
        {
            if (!_fillingBrand && IsLoaded) PreviewBranding();
        }

        private void PreviewBranding()
        {
            var typed = TypedBranding();
            var problem = typed.Problem();
            ShowBrandProblem(problem);
            BtnBrandSave.IsEnabled = problem == null;
            BtnBrandRemove.IsEnabled = !Branding.Current.IsDefault;
            var logo = BrandingLook.Logo(_brandLogo);
            ImgBrandLogo.Source = logo;
            ImgBrandLogo.Visibility = BtnBrandNoLogo.Visibility = Show(logo != null);
            TxtBrandLogo.Visibility = Show(logo == null);
            var icon = BrandingLook.Logo(_brandIcon);
            ImgBrandIcon.Source = icon;
            ImgBrandIcon.Visibility = BtnBrandNoIcon.Visibility = Show(icon != null);
            BtnBrandExport.IsEnabled = !typed.IsDefault && problem == null;
            TxtPreviewTool.Text = typed.Tool;
            // With a problem the last usable preview stays: half a colour or address can't be shown.
            if (problem != null) return;
            ImgPreviewLogo.Source = BrandingLook.Icon(typed) ?? (ImageSource)FindResource("MemZoneIcon");
            ShowBrand(typed, ImgPreviewBrand, TxtPreviewBrand, PreviewMark);
            var palette = typed.Palette();
            PreviewBar.Background = BrandingLook.Brush(palette.Strong);
            PreviewButton.Background = BrandingLook.Brush(palette.Fill);
            PreviewButton.BorderBrush = BrandingLook.Brush(palette.Border);
            PreviewButtonText.Foreground = BrandingLook.Brush(palette.OnFill);
            PreviewLink.Foreground = BrandingLook.Brush(palette.Text);
            PreviewLink.TextDecorations = palette.LooksLikeDanger ? TextDecorations.Underline : null;
            PreviewSelected.Background = BrandingLook.Brush(palette.Tint);
            TxtPreviewRestart.Text = RestartWords.Comment("restarting in 2 minutes to continue the Windows upgrade", typed);
            BrandingLook.ShowContacts(TxtPreviewSupport, typed);
            if (typed.Contacts().Count == 0)
            {
                TxtPreviewSupport.Text = "No support contact";
                TxtPreviewSupport.Visibility = Visibility.Visible;
            }
        }

        private void ShowBrandProblem(string problem)
        {
            TxtBrandProblem.Text = problem ?? "";
            TxtBrandProblem.Visibility = Show(problem != null);
        }

        private void BtnBrandLogo_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Select a logo", Filter = "PNG image (*.png)|*.png", CheckFileExists = true, InitialDirectory = ExeDir };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                if (new FileInfo(dialog.FileName).Length > Branding.MaxLogoBytes)
                {
                    Problem("This logo can't be used", $"The logo can be {Branding.MaxLogoBytes / 1024} KB at most.");
                    return;
                }
                var bytes = File.ReadAllBytes(dialog.FileName);
                var problem = Branding.LogoProblem(bytes);
                var logo = Convert.ToBase64String(bytes);
                if (problem == null && BrandingLook.Logo(logo) == null) problem = "The PNG file is damaged.";
                if (problem != null)
                {
                    Problem("This logo can't be used", problem);
                    return;
                }
                _brandLogo = logo;
                PreviewBranding();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Problem("This logo can't be used", ex.Message);
            }
        }

        private void BtnBrandNoLogo_Click(object sender, RoutedEventArgs e)
        {
            _brandLogo = null;
            PreviewBranding();
        }

        private void BtnBrandIcon_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Select an app icon", Filter = "PNG image (*.png)|*.png", CheckFileExists = true, InitialDirectory = ExeDir };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                if (new FileInfo(dialog.FileName).Length > Branding.MaxLogoBytes)
                {
                    Problem("This icon can't be used", $"The app icon can be {Branding.MaxLogoBytes / 1024} KB at most.");
                    return;
                }
                var bytes = File.ReadAllBytes(dialog.FileName);
                var icon = Convert.ToBase64String(bytes);
                var problem = Branding.IconProblem(bytes) ?? (BrandingLook.Logo(icon) == null ? "The PNG file is damaged." : null);
                if (problem != null)
                {
                    Problem("This icon can't be used", problem);
                    return;
                }
                _brandIcon = icon;
                PreviewBranding();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Problem("This icon can't be used", ex.Message);
            }
        }

        private void BtnBrandNoIcon_Click(object sender, RoutedEventArgs e)
        {
            _brandIcon = null;
            PreviewBranding();
        }

        /// <summary>The branding as one file, logo and icon inside, for another copy of the tool to import.</summary>
        private void BtnBrandExport_Click(object sender, RoutedEventArgs e)
        {
            var branding = TypedBranding();
            var dialog = new Microsoft.Win32.SaveFileDialog { Title = "Export the branding", Filter = "Branding (*.json)|*.json", FileName = Branding.FileName, InitialDirectory = ExeDir };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                Json.WriteFileAtomic(dialog.FileName, branding);
                TxtBrandSaved.Text = "Exported to " + dialog.FileName;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Problem("The branding wasn't exported", ex.Message);
            }
        }

        /// <summary>Fills the fields from an exported file; nothing changes until Save.</summary>
        private void BtnBrandImport_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Import branding", Filter = "Branding (*.json)|*.json", CheckFileExists = true, InitialDirectory = ExeDir };
            if (dialog.ShowDialog(this) != true) return;
            if (BrandingFile.Read(dialog.FileName, out var branding) is string problem)
            {
                Problem("This branding can't be imported", problem);
                return;
            }
            _fillingBrand = true;
            TxtBrandCompany.Text = branding.Company ?? "";
            TxtBrandTool.Text = branding.ToolName ?? "";
            TxtBrandAccent.Text = branding.AccentOrDefault;
            TxtBrandDark.Text = branding.Dark ?? "";
            TxtBrandPhone.Text = branding.Phone ?? "";
            TxtBrandEmail.Text = branding.Email ?? "";
            TxtBrandChat.Text = branding.Chat ?? "";
            TxtBrandLink.Text = branding.Link ?? "";
            _brandLogo = branding.Logo;
            _brandIcon = branding.Icon;
            _fillingBrand = false;
            PreviewBranding();
            TxtBrandSaved.Text = "Imported. Check it, then Save.";
        }

        private void BtnBrandSave_Click(object sender, RoutedEventArgs e) => SaveBranding(TypedBranding());

        private void BtnBrandRemove_Click(object sender, RoutedEventArgs e)
        {
            if (SheetWindow.Ask(this, "Restore the default look?", "", "Restore", SheetRole.Destructive, Glyph("GlyphWarning")))
                SaveBranding(new Branding());
        }

        private void SaveBranding(Branding branding)
        {
            try
            {
                BrandingFile.Save(branding);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Problem("The branding wasn't saved", ex.Message);
                return;
            }
            ApplyBranding();
            PrepareSettings();
            TxtBrandSaved.Text = branding.IsDefault ? "Branding removed." : "Saved. Update existing shares and USB sticks to apply it there.";
        }

        #endregion

        #region Updates

        private void ChkAutoUpdate_Click(object sender, RoutedEventArgs e)
        {
            _settings.NoUpdateCheck = ChkAutoUpdate.IsChecked != true;
            _settings.Save();
        }

        private void ShowUpdate(string glyph, string title, string detail)
        {
            _updateGlyph = glyph;
            _updateTitle = title;
            _updateDetail = detail ?? "";
            SyncUpdateUi();
        }

        private void SyncUpdateUi()
        {
            SetGlyph(ImgUpdate, _updateGlyph);
            TxtUpdate.Text = _updateTitle;
            TxtUpdateSub.Text = _updateDetail ?? "";
            TxtSetUpdateVer.Text = "v" + Program.Version;
            TxtSetUpdateStatus.Text = string.IsNullOrEmpty(_updateDetail) ? _updateTitle : $"{_updateTitle} · {_updateDetail}";

            bool installed = UpdateFlow.Installed != null;
            bool available = !installed && _release != null;
            bool showCheck = !installed && !_updateUnavailable;

            BtnUpdateCheck.Visibility = BtnSetUpdateCheck.Visibility = Show(showCheck);
            BtnUpdateCheck.IsEnabled = BtnSetUpdateCheck.IsEnabled = !_updateChecking && !_busy;
            BtnUpdate.Visibility = BtnSetUpdateInstall.Visibility = PillUpdate.Visibility = Show(available);
            BtnUpdate.IsEnabled = BtnSetUpdateInstall.IsEnabled = !_busy;
            BtnUpdateRestart.Visibility = BtnSetUpdateRestart.Visibility = Show(installed);
            BtnUpdateRestart.IsEnabled = BtnSetUpdateRestart.IsEnabled = !_busy;

            NavAbout.ToolTip = available ? $"About — version {_release.Version} available" : "About";
            AutomationProperties.SetName(NavAbout, available ? "About, update available" : "About");
        }

        /// <param name="asked">False at startup: no network, or no answer, isn't worth a warning then.</param>
        private async void CheckForUpdate(bool asked)
        {
            if (Updater.Refusal() != null || UpdateFlow.Installed != null) return;
            _updateChecking = true;
            if (asked) ShowUpdate("GlyphInfo", "Checking for updates…", "");
            else SyncUpdateUi();
            try
            {
                _release = await Task.Run(() => Updater.Check(QuietLog()));
                if (_release != null) ShowUpdate("GlyphAction", $"Version {_release.Version} is available", $"Installed version: {Program.Version}");
                else ShowUpdate("GlyphPassed", "The tool is up to date", $"Version {Program.Version} · checked just now");
            }
            catch (Exception ex) when (ex is ToolException || ex is IOException || ex is UnauthorizedAccessException || ex is OperationCanceledException)
            {
                ShowUpdate(asked ? "GlyphWarning" : "GlyphInfo", "Couldn't check for updates", ex.Message);
            }
            finally
            {
                _updateChecking = false;
                SyncUpdateUi();
            }
        }

        private void BtnUpdateCheck_Click(object sender, RoutedEventArgs e) => CheckForUpdate(asked: true);

        /// <summary>The release, and before the button the advice to read its code: the checks say who made it, not whether to want it.</summary>
        private void BtnUpdate_Click(object sender, RoutedEventArgs e)
        {
            if (_release == null || _busy) return;
            var release = _release;
            var body = new StackPanel();
            var changes = Changelog.Between(Changelog.Parse(release.Changes), Program.Version, release.Version);
            if (changes.Count > 0)
                body.Children.Add(new Border
                {
                    Style = StyleOf("Group"), Padding = new Thickness(16, 12, 16, 14),
                    Child = new ScrollViewer { MaxHeight = 260, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = Changes(changes, headings: true) },
                });
            var review = new Button { Style = StyleOf("BtnLink"), Content = $"View changes since {Program.Version}", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
            review.Click += (s, a) => OpenWeb(Updates.ReviewUrl(Program.Version, release.Version));
            body.Children.Add(new Border
            {
                Background = (Brush)FindResource("WarningTint"), CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 12, 0, 0),
                Child = new StackPanel { Children = { new TextBlock { Text = UpdateFlow.Warning, TextWrapping = TextWrapping.Wrap }, review } },
            });
            var details = SheetWindow.Facts(new[]
            {
                new KeyValuePair<string, string>("Release signature", "Valid, MEM.Zone release key"),
                new KeyValuePair<string, string>("SHA-256", release.Sha256),
                new KeyValuePair<string, string>("Windows signature", release.Signer ?? "Not signed"),
                new KeyValuePair<string, string>("Commit", release.Commit ?? ""),
                new KeyValuePair<string, string>("Released", At(Utc(release.PublishedUtc)) ?? ""),
            });
            details.Visibility = Visibility.Collapsed;
            details.Margin = new Thickness(0, 8, 0, 0);
            var more = new Button { Style = StyleOf("BtnLink"), Content = "Show Details", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(4, 12, 0, 0) };
            more.Click += (s, a) =>
            {
                bool show = details.Visibility != Visibility.Visible;
                details.Visibility = Show(show);
                more.Content = show ? "Hide Details" : "Show Details";
            };
            body.Children.Add(more);
            body.Children.Add(details);
            if (!SheetWindow.Ask(this, $"Update to version {release.Version}?", "The download is verified before the tool is replaced.", "Update", body: body, cancel: "Not Now")) return;
            Start(new Options { Command = Command.Update, Release = release });
        }

        /// <summary>Versions with their changes, under Added, Changed and Fixed.</summary>
        private StackPanel Changes(IEnumerable<ChangelogVersion> versions, bool headings)
        {
            var panel = new StackPanel();
            foreach (var version in versions)
            {
                if (headings)
                    panel.Children.Add(new TextBlock
                    {
                        Text = version.Version + (version.Date.Length > 0 ? " · " + version.Date : ""), FontWeight = FontWeights.SemiBold,
                        Margin = new Thickness(0, panel.Children.Count == 0 ? 0 : 16, 0, 0),
                    });
                foreach (var group in version.Groups.Where(g => g.Items.Count > 0))
                {
                    if (group.Title.Length > 0) panel.Children.Add(new TextBlock { Text = group.Title, Style = StyleOf("Sub"), Margin = new Thickness(0, panel.Children.Count == 0 ? 0 : 8, 0, 0) });
                    foreach (var item in group.Items)
                    {
                        var row = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
                        if (group.Title.Length > 0) row.Children.Add(new TextBlock { Text = "•", Margin = new Thickness(0, 0, 8, 0) });
                        row.Children.Add(new TextBlock { Text = item, TextWrapping = TextWrapping.Wrap });
                        panel.Children.Add(row);
                    }
                }
            }
            return panel;
        }

        private void ShowChanges()
        {
            var versions = Changelog.Own();
            bool all = TglChanges.IsChecked == true;
            TxtChangesHeader.Text = all ? "All Changes" : "What's New in " + Program.Version;
            TglChanges.Content = all ? "Show Latest" : "Show All";
            TglChanges.Visibility = Show(versions.Count > 1);
            BoxChanges.Child = Changes(all ? versions : versions.Take(1), headings: all);
        }

        private void TglChanges_Changed(object sender, RoutedEventArgs e) => ShowChanges();

        private void AfterUpdate()
        {
            if (UpdateFlow.Installed == null) return;
            _release = null;
            ShowUpdate("GlyphPassed", $"Updated to version {UpdateFlow.Installed}", "Restart the tool to use it.");
        }

        private void BtnUpdateRestart_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || !MayStopBatch("Stop and Restart")) return;
            _batch?.Dispose();
            _batch = null;
            Process.Start(new ProcessStartInfo(Paths.RunningExe.EndsWith(".old", StringComparison.OrdinalIgnoreCase)
                ? Paths.RunningExe.Substring(0, Paths.RunningExe.Length - 4) : Paths.RunningExe) { UseShellExecute = false });
            Close();
        }

        #endregion

        private void BtnWeb_Click(object sender, RoutedEventArgs e) => OpenWeb((string)((FrameworkElement)sender).Tag);

        /// <summary>Through Explorer, so the browser runs as the signed-in user and not with this process's administrator rights.</summary>
        internal static void OpenWeb(string address)
        {
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeMailto) return;
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + uri.AbsoluteUri + "\"") { UseShellExecute = false });
        }
    }
}
