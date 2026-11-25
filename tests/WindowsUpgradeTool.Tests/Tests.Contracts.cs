using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Xml.Linq;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Tests
{
    // Contracts and task XML
    public static partial class Tests
    {
        public static void ManifestRoundTrip()
        {
            var manifest = new MediaManifest { IsoFile = "a.iso", Sha256 = "ab", ImageUbr = 7000, UpdatesApplied = { "KB5066791", "KB5072653" }, EsuKeyIncluded = true };
            var back = Json.Deserialize<MediaManifest>(Json.Serialize(manifest));
            Assert.Equal("a.iso", back.IsoFile, "iso");
            Assert.Equal(2, back.UpdatesApplied.Count, "updates");
            Assert.True(back.EsuKeyIncluded, "esu flag");
        }
    }
}
