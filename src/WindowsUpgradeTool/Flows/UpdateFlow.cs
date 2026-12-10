using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Flows
{
    /// <summary>update: the newest release of the tool itself, after a yes that names it and points at its code.</summary>
    internal static class UpdateFlow
    {
        /// <summary>The version the last update put in place; the window offers to restart into it.</summary>
        internal static string Installed { get; private set; }

        public const string Warning = "Review the code before you update. This tool runs with administrator rights. The signature and hash confirm that " +
                                      "the file comes from MEM.Zone; they don't tell you whether the changes suit your environment.";

        public static int Run(Options o, Logger log)
        {
            Installed = null;
            if (!SystemProbe.IsAdmin())
            {
                log.Error("Updating the tool needs an elevated prompt.");
                return ExitCode.Blocked;
            }
            var release = o.Release;
            if (release == null)
            {
                log.Step("Check for updates");
                release = Updater.Check(log);
                if (release == null)
                {
                    log.Success($"{Program.Version} is the newest version.");
                    return ExitCode.Ok;
                }
                log.Info($"Version {release.Version}, released {release.PublishedUtc} from commit {release.Commit}. You have {Program.Version}.");
                foreach (var version in Changelog.Between(Changelog.Parse(release.Changes), Program.Version, release.Version))
                {
                    log.Info($"Changes in {version.Version}:");
                    foreach (var group in version.Groups)
                        foreach (var item in group.Items) log.Info("  " + (group.Title.Length > 0 ? group.Title + ": " : "") + item);
                }
                log.Info("SHA-256: " + release.Sha256);
                log.Info("What changed: " + Updates.ReviewUrl(Program.Version, release.Version));
                log.Warn(Warning);
                if (!o.Yes && !Ui.Confirm($"Update to {release.Version}?"))
                {
                    log.Info("Not updated.");
                    return ExitCode.Cancelled;
                }
            }
            log.Step("Download " + release.Version);
            var file = Updater.Download(release, log);
            log.Step("Replace the tool");
            Updater.Install(file, release, log);
            Installed = release.Version;
            log.Success($"Updated to {release.Version}. Restart the tool to use it.");
            return ExitCode.Ok;
        }
    }
}
