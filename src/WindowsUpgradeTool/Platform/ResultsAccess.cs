using System;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>What "Test Access" can prove from the operator's session: reachable, writable by this account, and whether the
    /// folder's permissions let devices write. Share permissions aren't readable from here, so the text says folder permissions.</summary>
    internal sealed class ResultsAccess
    {
        public bool Reachable { get; private set; }
        public bool YouCanWrite { get; private set; }
        public bool DevicesCanWrite { get; private set; }
        public int Results { get; private set; }
        public string Problem { get; private set; }

        public string Summary =>
            !Reachable ? "Not reachable: " + Problem
            : string.Join(" · ", new[]
            {
                "Reachable",
                YouCanWrite ? "you can write here" : "you can't write here",
                DevicesCanWrite ? "folder permissions let devices write" : "devices may not be able to write: give Authenticated Users or Domain Computers Modify",
                $"{Results} result(s)",
            });

        public static ResultsAccess Test(string root)
        {
            var access = new ResultsAccess();
            try
            {
                if (!Directory.Exists(root))
                {
                    access.Problem = "the folder doesn't exist yet";
                    return access;
                }
                access.Reachable = true;
                access.Results = Directory.GetDirectories(root)
                    .Count(d => File.Exists(Path.Combine(d, "result.json")) || File.Exists(Path.Combine(d, "readiness.json")));
                var probe = Path.Combine(root, ".win10upgrade-probe-" + Guid.NewGuid().ToString("N"));
                File.WriteAllText(probe, "");
                File.Delete(probe);
                access.YouCanWrite = true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                access.Problem = ex.Message;
            }
            access.DevicesCanWrite = DeviceWriteAllowed(root);
            return access;
        }

        /// <summary>An allow rule with write rights for a group computer accounts belong to.</summary>
        private static bool DeviceWriteAllowed(string root)
        {
            try
            {
                var rules = Directory.GetAccessControl(root).GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>();
                return rules.Any(r => r.AccessControlType == AccessControlType.Allow
                                      && (r.FileSystemRights & (FileSystemRights.CreateDirectories | FileSystemRights.WriteData)) != 0
                                      && DeviceGroup((SecurityIdentifier)r.IdentityReference));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
            {
                return false;
            }
        }

        private static bool DeviceGroup(SecurityIdentifier sid) =>
            sid.IsWellKnown(WellKnownSidType.AuthenticatedUserSid) || sid.IsWellKnown(WellKnownSidType.WorldSid)
            || sid.IsWellKnown(WellKnownSidType.BuiltinUsersSid)
            || (sid.Value.StartsWith("S-1-5-21-", StringComparison.Ordinal) && sid.Value.EndsWith("-515", StringComparison.Ordinal));
    }
}
