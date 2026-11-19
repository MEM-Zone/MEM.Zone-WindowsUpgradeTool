using System.IO;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    internal enum PackageResult { Installed, RestartRequired, NotApplicable }

    internal static class PackageInstaller
    {
        private const uint NotApplicable = 0x800F081E; // CBS_E_NOT_APPLICABLE

        private const uint AlreadyInstalled = 0x00240006;   // WU_S_ALREADY_INSTALLED
        private const uint WuNotApplicable = 0x80240017;    // WU_E_NOT_APPLICABLE

        /// <summary>
        /// Microsoft: DISM adds .msu packages to a running Windows only from Windows 11 21H2 on; before that, only offline. So
        /// on Windows 10 an .msu goes through wusa.exe, the standalone update installer, and a .cab through DISM.
        /// </summary>
        public static PackageResult Online(string file, Logger log, bool allowNotApplicable)
        {
            using (new KeepAwake())
            {
                if (!file.EndsWith(".msu", System.StringComparison.OrdinalIgnoreCase) || SystemProbe.CurrentBuild(out _) >= 22000)
                    return Map(Proc.Dism($"/Online /Add-Package /PackagePath:\"{file}\" /Quiet /NoRestart", log), file, allowNotApplicable);
                // Servicing the running Windows isn't stopped halfway: a cancel waits for it.
                ProcResult r;
                using (Cancellation.Defer("the update being installed on this Windows"))
                    r = Proc.Run(Path.Combine(Paths.System32, "wusa.exe"), $"\"{file}\" /quiet /norestart", log, killable: false);
                switch (r.Code)
                {
                    case 0: return PackageResult.Installed;
                    case 3010: return PackageResult.RestartRequired;
                    case AlreadyInstalled: return PackageResult.Installed;
                    case WuNotApplicable when allowNotApplicable: return PackageResult.NotApplicable;
                }
                throw new ToolException($"wusa couldn't install {Path.GetFileName(file)} ({r.Hex}); see the Setup event log.");
            }
        }

        /// <summary>
        /// When a combined cumulative update's servicing stack went in and the rest didn't, the update is added once more in a
        /// new DISM run, as DISM asks. Microsoft's media script adds the update to the main OS twice the same way: the first
        /// add may fail, the second must succeed. The build then checks the image reached the update's level.
        /// </summary>
        public static PackageResult Offline(string mountDir, string file, Logger log, bool allowNotApplicable)
        {
            var arguments = $"/Image:\"{mountDir}\" /Add-Package /PackagePath:\"{file}\"";
            var r = Proc.Dism(arguments, log);
            if (r.ExitCode != 0 && DismProgress.ServicingStackPending(r.Code, r.Output))
            {
                log.Info($"  DISM updated the image's servicing stack first ({r.Hex}); adding {Path.GetFileName(file)} again, as DISM asks");
                r = Proc.Dism(arguments, log);
            }
            return Map(r, file, allowNotApplicable);
        }

        private static PackageResult Map(ProcResult r, string file, bool allowNotApplicable)
        {
            switch (r.Code)
            {
                case 0: return PackageResult.Installed;
                case 3010: return PackageResult.RestartRequired;
                case NotApplicable when allowNotApplicable: return PackageResult.NotApplicable;
            }
            throw new ToolException($"DISM couldn't add {Path.GetFileName(file)} ({r.Hex}): {r.Tail()}");
        }
    }
}
