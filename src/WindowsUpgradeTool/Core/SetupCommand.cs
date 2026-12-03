using System.Text;

namespace WindowsUpgradeTool.Core
{
    public sealed class SetupParameters
    {
        public int ImageIndex { get; set; }
        public string ProductKey { get; set; }
        public bool IgnoreWarnings { get; set; }
        public string WorkDir { get; set; }
        public string TempDrive { get; set; }
        /// <summary>Folder with a third-party disk encryption driver (.inf) Setup must load in every phase.</summary>
        public string ReflectDrivers { get; set; }
        /// <summary>
        /// Windows 11 Setup returns 0xC190010E under /Quiet unless the license terms are accepted on the command line;
        /// choosing the Windows 11 target accepts them for the device (volume licensing or Microsoft's license terms).
        /// </summary>
        public bool AcceptEula { get; set; }
    }

    /// <summary>The two Setup command lines approved in the schema. Switches are parsed by the 22H2 and 26H2 setup.exe.</summary>
    public static class SetupCommand
    {
        /// <summary>
        /// One argument quoted by the Windows rules (CommandLineToArgvW): backslashes are literal except before a quote, so only
        /// those, and the ones before the closing quote, are doubled; a quote becomes \".
        /// </summary>
        public static string Argument(string value)
        {
            var sb = new System.Text.StringBuilder("\"");
            int backslashes = 0;
            foreach (var c in value ?? "")
            {
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }
                if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1).Append('"');
                }
                else
                {
                    sb.Append('\\', backslashes).Append(c);
                }
                backslashes = 0;
            }
            return sb.Append('\\', backslashes * 2).Append('"').ToString();
        }

        public static string Upgrade(SetupParameters p)
        {
            var key = Keys.Normalize(p.ProductKey);
            var sb = new StringBuilder("/Auto Upgrade /Quiet /NoReboot /DynamicUpdate Disable");
            if (p.AcceptEula) sb.Append(" /EULA accept");
            sb.Append(" /ImageIndex ").Append(p.ImageIndex);
            if (key.Length > 0) sb.Append(" /PKey ").Append(key);
            if (p.IgnoreWarnings) sb.Append(" /Compat IgnoreWarning");
            sb.Append(" /BitLocker AlwaysSuspend /ShowOOBE None /Telemetry Disable");
            sb.Append(" /PostOOBE ").Append(Quote(Join(p.WorkDir, "PostOOBE")));
            sb.Append(" /PostRollback ").Append(Quote(Join(p.WorkDir, "Rollback")));
            sb.Append(" /PostRollbackContext System");
            sb.Append(" /CopyLogs ").Append(Quote(Join(p.WorkDir, @"Logs\Setup")));
            if (!string.IsNullOrEmpty(p.TempDrive)) sb.Append(" /TempDrive ").Append(p.TempDrive.TrimEnd(':', '\\').ToUpperInvariant());
            if (!string.IsNullOrEmpty(p.ReflectDrivers)) sb.Append(" /ReflectDrivers ").Append(Quote(p.ReflectDrivers));
            return sb.ToString();
        }

        public static string ScanOnly(SetupParameters p)
        {
            var key = Keys.Normalize(p.ProductKey);
            var sb = new StringBuilder("/Auto Upgrade /Quiet /Compat ScanOnly /NoReboot /DynamicUpdate Disable");
            if (p.AcceptEula) sb.Append(" /EULA accept");
            sb.Append(" /ImageIndex ").Append(p.ImageIndex);
            if (key.Length > 0) sb.Append(" /PKey ").Append(key);
            // The scan asks what the upgrade would hit, so it runs with the upgrade's own options (Microsoft pairs ScanOnly
            // with IgnoreWarning in its examples).
            if (p.IgnoreWarnings) sb.Append(" /Compat IgnoreWarning");
            sb.Append(" /Telemetry Disable");
            sb.Append(" /CopyLogs ").Append(Quote(Join(p.WorkDir, @"Logs\Setup")));
            if (!string.IsNullOrEmpty(p.TempDrive)) sb.Append(" /TempDrive ").Append(p.TempDrive.TrimEnd(':', '\\').ToUpperInvariant());
            if (!string.IsNullOrEmpty(p.ReflectDrivers)) sb.Append(" /ReflectDrivers ").Append(Quote(p.ReflectDrivers));
            return sb.ToString();
        }

        public static string Mask(string arguments, string productKey)
        {
            var key = Keys.Normalize(productKey);
            return key.Length == 0 ? arguments : arguments.Replace(key, Keys.Mask(key));
        }

        private static string Join(string dir, string child) => (dir ?? "").TrimEnd('\\') + "\\" + child;

        private static readonly char[] CmdMetaChars = " \t&|^()<>;,=!\"".ToCharArray();

        /// <summary>A trailing backslash before the closing quote would escape it (CommandLineToArgvW), so folders lose it.</summary>
        private static string Quote(string path)
        {
            path = (path ?? "").Length > 3 ? path.TrimEnd('\\') : (path ?? "");
            return path.IndexOfAny(CmdMetaChars) >= 0 || path.IndexOf('%') >= 0 ? "\"" + path.Replace("\"", "\\\"") + "\"" : path;
        }
    }
}
