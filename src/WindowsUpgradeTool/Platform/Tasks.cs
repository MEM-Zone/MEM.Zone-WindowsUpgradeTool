using System;
using System.IO;
using System.Text;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    internal enum RestartRequestResult { Scheduled, AlreadyScheduled, InProgress }

    internal static class Tasks
    {
        public static void RegisterFinish(Logger log) => Register(Paths.TaskName, TaskXml.FinishTask(Paths.ExeCopy, DateTime.Now.AddMinutes(5)), log);

        public static void UnregisterFinish(Logger log) => Unregister(Paths.TaskName, log);

        public static void RegisterConfirm(Logger log) => Register(Paths.ConfirmTaskName, TaskXml.ConfirmTask(Paths.ExeCopy), log);

        public static void RegisterSetup(string wrapper, Logger log) => Register(Paths.SetupTaskName, TaskXml.SetupTask(Paths.Cmd, wrapper), log);

        public static void RegisterResume(bool unattended, Logger log) =>
            Register(Paths.ResumeTaskName, TaskXml.ResumeTask(Paths.ExeCopy, unattended, DateTime.Now.AddHours(1)), log);

        /// <summary>Starts a registered task now.</summary>
        public static void Run(string name, Logger log)
        {
            var r = Proc.Run(Paths.Schtasks, $"/Run /TN \"{name}\"", log);
            if (r.ExitCode != 0) throw new ToolException($"Couldn't start the {name} task ({r.Hex}): {r.Tail()}");
        }

        private static void Register(string name, string xml, Logger log)
        {
            var xmlPath = Path.Combine(Paths.WorkDir, name + ".xml");
            File.WriteAllText(xmlPath, xml, Encoding.Unicode);
            var r = Proc.Run(Paths.Schtasks, $"/Create /TN \"{name}\" /XML \"{xmlPath}\" /F", log);
            File.Delete(xmlPath);
            if (r.ExitCode != 0) throw new ToolException($"Couldn't register the {name} task ({r.Hex}): {r.Tail()}");
            log.Detail("Registered task " + name);
        }

        public static bool Exists(string name, Logger log) => Proc.Run(Paths.Schtasks, $"/Query /TN \"{name}\"", log).ExitCode == 0;

        public static void Unregister(string name, Logger log)
        {
            var r = Proc.Run(Paths.Schtasks, $"/Delete /TN \"{name}\" /F", log);
            if (r.ExitCode != 0) log.Detail($"Task {name} not removed ({r.Hex}); it may not exist.");
        }

        /// <summary>Restarts straight into the firmware's settings (UEFI only).</summary>
        public static void RestartToFirmware(Logger log)
        {
            var r = Proc.Run(Paths.Shutdown, "/r /fw /t 0", log);
            if (r.ExitCode != 0) throw new ToolException($"Restart into the firmware settings failed ({r.Hex}).");
        }

        public static void Restart(Logger log, int delaySeconds, string reason)
        {
            log.Info($"Restarting in {delaySeconds} seconds: {reason}");
            // The comment is what a signed-in user sees: how long it may take too.
            RestartWithMessage(log, delaySeconds, RestartWords.Comment(reason, Branding.Current), force: false);
        }

        internal static string ShutdownComment(string message)
        {
            var comment = (message ?? "").Replace('"', '\'').Replace('\r', ' ').Replace('\n', ' ').Trim();
            return comment.Length > 512 ? comment.Substring(0, 512) : comment;
        }

        public static RestartRequestResult RestartWithMessage(Logger log, int delaySeconds, string fullMessage, bool force = true)
        {
            var comment = ShutdownComment(fullMessage);
            var forceFlag = force ? "/f " : "";
            var r = Proc.Run(Paths.Shutdown, $"/r {forceFlag}/t {delaySeconds} /c \"{comment}\"", log);
            // 1115: a shutdown is in progress; 1190: one is already scheduled.
            if (r.ExitCode == 1115)
            {
                log.Info($"A restart is already in progress ({r.Hex}).");
                return RestartRequestResult.InProgress;
            }
            if (r.ExitCode == 1190)
            {
                log.Info($"A restart is already scheduled ({r.Hex}).");
                return RestartRequestResult.AlreadyScheduled;
            }
            if (r.ExitCode != 0) throw new ToolException($"Restart request failed ({r.Hex}).");
            return RestartRequestResult.Scheduled;
        }
    }
}
