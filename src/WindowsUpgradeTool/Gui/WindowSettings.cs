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
        [DataMember(Order = 3)] public bool IgnoreWarnings { get; set; }
        [DataMember(Order = 4)] public string SourceIso { get; set; }
        [DataMember(Order = 5)] public string Out { get; set; }
        /// <summary>Editions patch-iso strips; empty keeps Pro and Enterprise.</summary>
        [DataMember(Order = 6)] public List<string> StripEditions { get; set; }
        [DataMember(Order = 7)] public bool UseMsuFolder { get; set; }
        [DataMember(Order = 8)] public bool MsuFolderOnly { get; set; }
        [DataMember(Order = 9)] public string MsuFolder { get; set; }
        [DataMember(Order = 10)] public bool NoDotNet { get; set; }
        [DataMember(Order = 11)] public bool Esu { get; set; }
        [DataMember(Order = 12)] public string ResultShare { get; set; }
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
