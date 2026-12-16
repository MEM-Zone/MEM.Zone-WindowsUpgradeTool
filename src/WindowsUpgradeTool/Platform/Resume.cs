using System;
using System.IO;
using System.Runtime.Serialization;
using System.Security.Principal;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>
    /// Goes on with a run after the restart its repairs needed: resume.json says which run, and a task starts it. At the
    /// device that's when an administrator signs in, in the window; for a run started from another computer, at startup as
    /// SYSTEM. A deployment (ConfigMgr, Intune) gets 3010 and runs the tool again itself.
    /// </summary>
    internal static class Resume
    {
        /// <summary>The interrupted run this process goes on with; null in any other run.</summary>
        public static ResumePlan Current { get; private set; }

        private static bool AtDesk => RestartPolicy.OperatorRun(WindowsIdentity.GetCurrent().IsSystem, Environment.UserInteractive);

        private static bool Remote => Environment.GetEnvironmentVariable(RemoteEvents.Variable) == "1" || Current?.Unattended == true;

        /// <summary>Whether a run can go on by itself after a restart.</summary>
        public static bool Possible(Options o) => AtDesk || (Remote && string.IsNullOrEmpty(o.ProKey));

        /// <summary>Saves the run and registers the task. False, with the reason in the log, when it has to be started again by hand.</summary>
        public static bool Save(Options o, string reason, string resultRoot, string restartPolicy, Logger log)
        {
            if (!Possible(o))
            {
                if (Remote) log.Warn("The run can't go on by itself after the restart: the Pro key isn't kept.");
                return false;
            }
            if (Current?.Restarts >= ResumePlan.MaxRestarts)
            {
                log.Warn($"The run needed {Current.Restarts} restarts already; it doesn't go on by itself after another one.");
                return false;
            }
            var plan = ResumePlan.From(o, reason, !AtDesk, DateTime.UtcNow, Native.LastBootUtc());
            plan.ResultShare = resultRoot;
            plan.UnattendedRestart = restartPolicy;
            plan.StartedFrom = Results.HowStarted();
            plan.Restarts = (Current?.Restarts ?? 0) + 1;
            StickResults.Record(plan);
            try
            {
                Fs.EnsureSecureDir(Paths.WorkDir);
                // The task runs elevated: only from the work folder, where nobody else can replace the file.
                if (!Fs.SamePath(Paths.RunningExe, Paths.ExeCopy)) File.Copy(Paths.RunningExe, Paths.ExeCopy, true);
                BrandingFile.CopyTo(Paths.WorkDir);
                Json.WriteFileAtomic(Paths.Resume, plan);
                Tasks.RegisterResume(plan.Unattended, log);
                return true;
            }
            catch (Exception ex) when (ex is ToolException || ex is IOException || ex is UnauthorizedAccessException)
            {
                log.Warn("The run can't go on by itself after the restart: " + ex.Message);
                Fs.DeleteFileIfExists(Paths.Resume);
                return false;
            }
        }

        /// <summary>
        /// What the task starts. The options of the interrupted run; null when there's nothing to go on with, or its restart
        /// hasn't happened yet: then an unattended device restarts if its policy allows.
        /// </summary>
        public static Options Take(Logger log)
        {
            if (!SystemProbe.IsAdmin()) return null;
            var plan = Read(log);
            if (plan == null || plan.ContinuedUtc != null)
            {
                // A run cut off by a power loss isn't repeated: it may be what took the device down.
                if (plan == null || !plan.Underway(DateTime.UtcNow)) Clear(log);
                return null;
            }
            if (plan.Expired(DateTime.UtcNow))
            {
                log.Warn($"The {plan.Command.ToLowerInvariant()} a restart interrupted on {plan.SavedUtc} isn't continued: it's older than {ResumePlan.MaxAge.TotalDays:0} days.");
                Clear(log);
                return null;
            }
            if (plan.SameBoot(Native.LastBootUtc()))
            {
                if (plan.Unattended) RestartIfAllowed(plan, log);
                return null;
            }
            Tasks.Unregister(Paths.ResumeTaskName, log);
            if (plan.Unattended)
            {
                plan.ContinuedUtc = Json.UtcNow();
                Json.WriteFileAtomic(Paths.Resume, plan);
            }
            else Fs.DeleteFileIfExists(Paths.Resume);
            Current = plan;
            log.Info($"Going on with the {plan.Command.ToLowerInvariant()} after the restart: {plan.Reason}.");
            return plan.ToOptions();
        }

        private static void RestartIfAllowed(ResumePlan plan, Logger log)
        {
            var policy = plan.NoRestart ? RestartPolicy.Never : plan.UnattendedRestart;
            // Unknown counts as someone signed in.
            bool signedIn = Native.SignedInSessions()?.Count != 0;
            if (RestartPolicy.AllowsNow(policy, signedIn)) Tasks.Restart(log, signedIn ? 120 : 15, Flows.RepairFlow.RestartReason);
            else log.Info($"Waiting for a restart: {plan.Reason}. " + (policy == RestartPolicy.Never ? "The tool doesn't restart this device." : "The device restarts once nobody is signed in (checked hourly)."));
        }

        /// <summary>The unattended run that went on has ended. A plan it saved for another restart stays.</summary>
        public static void End(Logger log)
        {
            if (Current?.Unattended == true && Read(log)?.ContinuedUtc != null) Fs.DeleteFileIfExists(Paths.Resume);
        }

        /// <summary>Another run was started instead: the interrupted one no longer goes on.</summary>
        public static void Clear(Logger log)
        {
            if (!File.Exists(Paths.Resume)) return;
            Fs.DeleteFileIfExists(Paths.Resume);
            Tasks.Unregister(Paths.ResumeTaskName, log);
        }

        private static ResumePlan Read(Logger log)
        {
            if (!File.Exists(Paths.Resume)) return null;
            try
            {
                return Json.ReadFile<ResumePlan>(Paths.Resume);
            }
            catch (SerializationException ex)
            {
                log.Warn($"{Paths.Resume} is unreadable ({ex.Message}): the interrupted run isn't continued.");
                return null;
            }
        }
    }
}
