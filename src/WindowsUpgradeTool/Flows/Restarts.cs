using System;
using System.Collections.Generic;
using System.IO;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Flows
{
    /// <summary>Restarts nobody confirms: the ISO's policy decides, and signed-in users are told what's happening.</summary>
    internal static class Restarts
    {
        private static readonly TimeSpan NoticeEvery = TimeSpan.FromHours(4);

        /// <summary>Restarts now when the policy allows; otherwise tells signed-in users, at most every four hours.</summary>
        /// <returns>True when a restart was scheduled.</returns>
        /// <param name="quietSeconds">How long until the restart when no user is signed in.</param>
        public static bool Unattended(FinishState state, string reason, Logger log, int quietSeconds = 15)
        {
            var title = Targets.Windows(Targets.FromStored(state.Target)) + " upgrade";
            var policy = state.NoRestart ? RestartPolicy.Never : state.UnattendedRestart;
            var users = Native.SignedInSessions();
            bool unknown = users == null;
            if (unknown)
            {
                log.Warn("Couldn't tell whether anyone is signed in; treating the device as in use.");
                users = new List<int>();
            }
            if (RestartPolicy.AllowsNow(policy, unknown || users.Count > 0))
            {
                if (users.Count > 0) Native.Notify(users, title, $"This PC restarts in 2 minutes to {reason}. Save your work now.{RestartWords.HowLong(reason)}");
                Tasks.Restart(log, users.Count > 0 ? 120 : quietSeconds, reason);
                return true;
            }

            log.Info(policy == RestartPolicy.Never
                ? $"Waiting for a restart to {reason}; this device isn't restarted by the tool."
                : $"Someone is signed in: the device restarts to {reason} when no user is signed in (checked hourly), or at the next restart.");
            var last = FinishPlanner.ParseUtc(state.LastNoticeUtc);
            if (users.Count > 0 && (last == null || DateTime.UtcNow - last.Value >= NoticeEvery))
            {
                Native.Notify(users, title, $"Please restart this PC when you can, to {reason}." +
                    (policy == RestartPolicy.Never ? "" : " If you sign out instead, it restarts automatically.") + RestartWords.HowLong(reason));
                state.LastNoticeUtc = Json.UtcNow();
                if (File.Exists(Paths.State)) Json.WriteFileAtomic(Paths.State, state);
            }
            return false;
        }
    }
}
