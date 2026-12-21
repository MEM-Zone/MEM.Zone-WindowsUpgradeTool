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
    /// <summary>Settings (branding, with a preview; the update check) and About (always MEM.Zone's; the tool's own update).</summary>
    internal partial class MainWindow
    {
        private static readonly string[][] Swatches =
        {
            // No red or green: here they mean errors and success.
            new[] { "MEM.Zone turquoise", Branding.DefaultAccent }, new[] { "Blue", "#0063D1" }, new[] { "Teal", "#0F766E" }, new[] { "Purple", "#6D3FC4" },
        };

        private string _brandLogo, _brandIcon;
        private bool _fillingBrand;
        private UpdateManifest _release;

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
            ChkAutoUpdate.IsChecked = !_settings.NoUpdateCheck;
            ShowChanges();
            ApplyBranding();
            ShowUpdate("GlyphInfo", "Not checked yet", $"Installed version: {Program.Version}");
            var refusal = Updater.Refusal();
            if (refusal != null)
            {
                ShowUpdate("GlyphInfo", "Updates aren't available here", refusal);
                BtnUpdateCheck.Visibility = Visibility.Collapsed;
            }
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
            ShowBrand(typed, ImgPreviewBrand, null, PreviewMark);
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
            SetGlyph(ImgUpdate, glyph);
            TxtUpdate.Text = title;
            TxtUpdateSub.Text = detail ?? "";
        }

        /// <param name="asked">False at startup: no network, or no answer, isn't worth a warning then.</param>
        private async void CheckForUpdate(bool asked)
        {
            if (Updater.Refusal() != null || UpdateFlow.Installed != null) return;
            BtnUpdateCheck.IsEnabled = false;
            if (asked) ShowUpdate("GlyphInfo", "Checking for updates…", "");
            try
            {
                _release = await Task.Run(() => Updater.Check(QuietLog()));
                BtnUpdate.Visibility = PillUpdate.Visibility = Show(_release != null);
                NavAbout.ToolTip = _release != null ? $"About — version {_release.Version} available" : "About";
                AutomationProperties.SetName(NavAbout, _release != null ? "About, update available" : "About");
                if (_release != null) ShowUpdate("GlyphAction", $"Version {_release.Version} is available", $"Installed version: {Program.Version}");
                else ShowUpdate("GlyphPassed", "The tool is up to date", $"Version {Program.Version} · checked just now");
            }
            catch (Exception ex) when (ex is ToolException || ex is IOException || ex is UnauthorizedAccessException || ex is OperationCanceledException)
            {
                ShowUpdate(asked ? "GlyphWarning" : "GlyphInfo", "Couldn't check for updates", ex.Message);
            }
            finally
            {
                BtnUpdateCheck.IsEnabled = true;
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
            BtnUpdate.Visibility = PillUpdate.Visibility = BtnUpdateCheck.Visibility = Visibility.Collapsed;
            NavAbout.ToolTip = "About";
            AutomationProperties.SetName(NavAbout, "About");
            BtnUpdateRestart.Visibility = Visibility.Visible;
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
