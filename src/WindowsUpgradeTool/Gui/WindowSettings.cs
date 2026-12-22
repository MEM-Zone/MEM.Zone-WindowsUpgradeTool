using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Gui
{
    /// <summary>The window's choices, remembered per user in %LocalAppData%\WindowsUpgradeTool\settings.json. Keys are never saved.</summary>
    [DataContract]
    internal sealed class WindowSettings
    {
        private static readonly string File =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WindowsUpgradeTool", "settings.json");

        [DataMember(Order = 1)] public string Page { get; set; }
        [DataMember(Order = 2)] public string Media { get; set; }
        [DataMember(Order = 4)] public string SourceIso { get; set; }
        [DataMember(Order = 5)] public string Out { get; set; }
        /// <summary>Editions patch-iso strips; empty keeps Pro and Enterprise.</summary>
        [DataMember(Order = 6)] public List<string> StripEditions { get; set; }
        [DataMember(Order = 7)] public bool UseMsuFolder { get; set; }
        [DataMember(Order = 8)] public bool MsuFolderOnly { get; set; }
        [DataMember(Order = 9)] public string MsuFolder { get; set; }
        [DataMember(Order = 10)] public bool NoDotNet { get; set; }
        [DataMember(Order = 11)] public bool Esu { get; set; }
        [DataMember(Order = 13)] public string Restarts { get; set; }
        /// <summary>Where Results reads and builds point devices: a share, or a folder such as a stick's. Empty: this computer's own.</summary>
        [DataMember(Order = 14)] public string ResultsFolder { get; set; }
        [DataMember(Order = 15)] public string ResultsKind { get; set; }
        /// <summary>Upgrade's target, "Win10" (the default) or "Win11", and the media chosen for each.</summary>
        [DataMember(Order = 16)] public string Target { get; set; }
        [DataMember(Order = 17)] public string MediaWin11 { get; set; }
        /// <summary>Build ISO's Windows version and the stock ISO chosen for each.</summary>
        [DataMember(Order = 18)] public string BuildTarget { get; set; }
        [DataMember(Order = 19)] public string SourceIsoWin11 { get; set; }
        /// <summary>The deployment share this computer last created, so a new build can update it in one click.</summary>
        [DataMember(Order = 21)] public string DeployShareFolder { get; set; }
        [DataMember(Order = 22)] public string DeployShareName { get; set; }
        /// <summary>Build ISO's "Update the boot image" switch.</summary>
        [DataMember(Order = 23)] public bool BootImage { get; set; }
        /// <summary>Settings' "Look for updates when the tool opens", the other way round: settings from before it have it on.</summary>
        [DataMember(Order = 24)] public bool NoUpdateCheck { get; set; }
        /// <summary>"Don't Remind Me" that a device's logs have no second copy.</summary>
        [DataMember(Order = 25)] public bool NoLogReminder { get; set; }
        /// <summary>ESU and Updates' "Download newer updates from Microsoft", the other way round: only the build's are used.</summary>
        [DataMember(Order = 26)] public bool EsuBuildOnly { get; set; }
        /// <summary>Custom Windows 10 build ISO chosen for the Updates page; null auto-detects.</summary>
        [DataMember(Order = 27)] public string EsuSource { get; set; }
        /// <summary>Whether to skip .NET Framework ESU updates on the Updates page.</summary>
        [DataMember(Order = 28)] public bool EsuNoDotNet { get; set; }
        /// <summary>Settings' "Restart automatically when Setup is ready (local)", inverted so absent defaults to on.</summary>
        [DataMember(Order = 29)] public bool NoRestartWhenReady { get; set; }
        /// <summary>Settings' "Start multi-device runs with a pilot wave", inverted so absent defaults to on.</summary>
        [DataMember(Order = 30)] public bool NoRemotePilot { get; set; }
        /// <summary>Default pilot wave device count (1-50; 0/out-of-range means 3 via <see cref="EffectivePilotCount"/>).</summary>
        [DataMember(Order = 31)] public int RemotePilotCount { get; set; }
        /// <summary>Settings' "Check connectivity automatically after importing a CSV", inverted so absent defaults to on.</summary>
        [DataMember(Order = 32)] public bool NoRemoteAutoCheckCsv { get; set; }
        /// <summary>Default target list rows on Another Device: "Auto", "5", "10", "15", or "20".</summary>
        [DataMember(Order = 33)] public string RemoteListRows { get; set; }
        /// <summary>Default connection method on Another Device: "Current" or "Alternate".</summary>
        [DataMember(Order = 34)] public string RemoteDefaultAuth { get; set; }
        /// <summary>Settings' "Clear cached password immediately on access denied", inverted so absent defaults to on.</summary>
        [DataMember(Order = 35)] public bool NoRemoteClearBadPassword { get; set; }
        /// <summary>Last viewed Settings pane: "General", "UpdatesUpgrades", "Remote", or "Branding".</summary>
        [DataMember(Order = 36)] public string SettingsPane { get; set; }
        /// <summary>Updates target month ("YYYY-MM") when not Latest and not <see cref="EsuBuildOnly"/>; empty/null means Latest.</summary>
        [DataMember(Order = 37)] public string EsuUpdateMonth { get; set; }
        /// <summary>Build ISO target month ("YYYY-MM") for Windows 10 22H2 builds; empty/null means Latest.</summary>
        [DataMember(Order = 38)] public string BuildUpdateMonth { get; set; }
        /// <summary>Unified target release ("YYYY-MM") for Updates, Upgrade, and Build ISO; empty/null means Latest.</summary>
        [DataMember(Order = 39)] public string UpdateMonth { get; set; }
        /// <summary>Whether Upgrade downloads newer updates online after upgrading (defaults to false).</summary>
        [DataMember(Order = 40)] public bool UpgradeOnlineUpdates { get; set; }

        public int EffectivePilotCount => RemotePilotCount >= 1 && RemotePilotCount <= 50 ? RemotePilotCount : 3;

        public string EffectiveTargetRelease =>
            UpdatePicker.TryParseMonth(UpdateMonth, out _) ? UpdateMonth
            : UpdatePicker.TryParseMonth(EsuUpdateMonth, out _) ? EsuUpdateMonth
            : UpdatePicker.TryParseMonth(BuildUpdateMonth, out _) ? BuildUpdateMonth
            : UpdatePicker.ReleaseLatest;

        public void SetTargetRelease(string month)
        {
            var clean = UpdatePicker.TryParseMonth(month, out _) ? month : null;
            UpdateMonth = EsuUpdateMonth = BuildUpdateMonth = clean;
        }

        public string EffectiveEsuRelease => EffectiveTargetRelease;

        public string EffectiveBuildRelease => EffectiveTargetRelease;

        public static WindowSettings Load()
        {
            try
            {
                return System.IO.File.Exists(File) ? Json.ReadFile<WindowSettings>(File) : new WindowSettings();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException)
            {
                // Remembered choices are a convenience: a damaged file starts from the defaults.
                return new WindowSettings();
            }
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(File));
                Json.WriteFile(File, this);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // Not remembering is better than failing a run over it.
            }
        }
    }
}
