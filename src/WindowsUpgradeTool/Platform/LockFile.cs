using System.IO;
using System.Runtime.Serialization;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>upgrade.lock in the work folder; see <see cref="UpgradeLock"/>.</summary>
    internal static class LockFile
    {
        public static UpgradeLock Read()
        {
            if (!File.Exists(Paths.Lock)) return null;
            try
            {
                return Json.ReadFile<UpgradeLock>(Paths.Lock);
            }
            catch (SerializationException)
            {
                // Damaged is still locked: only an operator decides.
                return new UpgradeLock { LockedUtc = File.GetLastWriteTimeUtc(Paths.Lock).ToString("u"), Outcome = "Failed", Detail = "The lock file is unreadable." };
            }
        }

        /// <summary>The first failure is the one to fix: an existing lock is kept.</summary>
        public static void Write(UpgradeResult result, Logger log)
        {
            if (!UpgradeLock.Locks(result.Outcome) || File.Exists(Paths.Lock)) return;
            Json.WriteFile(Paths.Lock, new UpgradeLock { LockedUtc = Json.UtcNow(), Outcome = result.Outcome, Detail = result.Detail });
            log.Warn("Upgrade locked on this device: fix the cause, then remove the lock (Status in the window, or 'WindowsUpgradeTool unlock').");
        }

        public static bool Remove(Logger log)
        {
            if (!File.Exists(Paths.Lock))
            {
                log.Info("The upgrade isn't locked.");
                return false;
            }
            File.Delete(Paths.Lock);
            Flows.UpgradeFlow.ClearPreflightCache();
            log.Success("Lock removed: the upgrade can run again.");
            return true;
        }
    }
}
