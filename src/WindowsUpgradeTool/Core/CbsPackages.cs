using System;

namespace WindowsUpgradeTool.Core
{
    /// <summary>Component servicing's own record of packages (the CBS Packages key), as DISM /Get-Packages shows it.</summary>
    public static class CbsPackages
    {
        /// <summary>"Package_for_KB5072653~31bf3856ad364e35~amd64~~19041.6574.1.0" is KB5072653's; a "Package_1_for_KB…" part of it too.</summary>
        public static bool IsFor(string name, string kb) =>
            name != null && name.IndexOf("_for_KB" + kb + "~", StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>Installed (112), permanent (128), or superseded (80): a later update holds it.</summary>
        public static bool Installed(int state) => state == 112 || state == 128 || state == 80;
    }
}
