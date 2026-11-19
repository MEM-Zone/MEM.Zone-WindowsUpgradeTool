using System.Collections.Generic;
using System.Linq;

namespace WindowsUpgradeTool.Core
{
    /// <summary>A build's media folder, kept when its ISO couldn't be written, and the ISO write-iso makes of it.</summary>
    public static class BuiltMedia
    {
        /// <summary>The ISO's path: the folder's plus .iso, the build number's dot kept (…_19045.6456.iso).</summary>
        public static string IsoFor(string mediaFolder) => mediaFolder.TrimEnd('\\', '/') + ".iso";

        /// <summary>The folder's manifest made the ISO's: its file and hash, without the "media folder instead" warning.</summary>
        public static MediaManifest AsIso(MediaManifest manifest, string isoFile, string sha256)
        {
            manifest.IsoFile = isoFile;
            manifest.Sha256 = sha256;
            manifest.Warnings = (manifest.Warnings ?? new List<string>()).Where(w => !w.Contains("media folder instead")).ToList();
            return manifest;
        }
    }
}
