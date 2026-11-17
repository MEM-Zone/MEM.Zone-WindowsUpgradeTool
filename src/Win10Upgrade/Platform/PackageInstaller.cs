using System.IO;

namespace Win10Upgrade.Platform
{
    internal enum PackageResult { Installed, RestartRequired, NotApplicable }

    internal static class PackageInstaller
    {
        private const uint NotApplicable = 0x800F081E; // CBS_E_NOT_APPLICABLE

        public static PackageResult Online(string file, Logger log, bool allowNotApplicable)
        {
            using (new KeepAwake())
                return Map(Proc.Dism($"/Online /Add-Package /PackagePath:\"{file}\" /Quiet /NoRestart", log), file, allowNotApplicable);
        }

        public static PackageResult Offline(string mountDir, string file, Logger log, bool allowNotApplicable) =>
            Map(Proc.Dism($"/Image:\"{mountDir}\" /Add-Package /PackagePath:\"{file}\"", log), file, allowNotApplicable);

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
