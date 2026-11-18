using System;
using System.IO;
using System.Text;
using Win10Upgrade.Core;

namespace Win10Upgrade.Platform
{
    internal static class Tasks
    {
        public static void RegisterFinish(Logger log) => Register(Paths.TaskName, TaskXml.FinishTask(Paths.ExeCopy, DateTime.Now.AddMinutes(5)), log);

        public static void UnregisterFinish(Logger log) => Unregister(Paths.TaskName, log);

        public static void RegisterConfirm(Logger log) => Register(Paths.ConfirmTaskName, TaskXml.ConfirmTask(Paths.ExeCopy), log);

        private static void Register(string name, string xml, Logger log)
        {
            var xmlPath = Path.Combine(Paths.WorkDir, name + ".xml");
            File.WriteAllText(xmlPath, xml, Encoding.Unicode);
            var r = Proc.Run(Paths.Schtasks, $"/Create /TN \"{name}\" /XML \"{xmlPath}\" /F", log);
            File.Delete(xmlPath);
            if (r.ExitCode != 0) throw new ToolException($"Couldn't register the {name} task ({r.Hex}): {r.Tail()}");
            log.Detail("Registered task " + name);
        }

        public static void Unregister(string name, Logger log)
        {
            var r = Proc.Run(Paths.Schtasks, $"/Delete /TN \"{name}\" /F", log);
            if (r.ExitCode != 0) log.Detail($"Task {name} not removed ({r.Hex}); it may not exist.");
        }

        public static void Restart(Logger log, int delaySeconds, string reason)
        {
            log.Info($"Restarting in {delaySeconds} seconds: {reason}");
            var r = Proc.Run(Paths.Shutdown, $"/r /t {delaySeconds} /c \"Win10Upgrade: {reason}\"", log);
            if (r.ExitCode != 0) throw new ToolException($"Restart request failed ({r.Hex}).");
        }
    }

    internal static class Results
    {
        /// <summary>Writes result.json locally and, when configured, copies it with the logs to share\COMPUTER.</summary>
        public static void Publish(UpgradeResult result, string share, Logger log)
        {
            Directory.CreateDirectory(Paths.WorkDir);
            Json.WriteFile(Paths.Result, result);
            log.Info($"Result: {result.Outcome}{(string.IsNullOrEmpty(result.Detail) ? "" : " — " + result.Detail)}");
            if (string.IsNullOrWhiteSpace(share)) return;

            var target = Path.Combine(share, result.ComputerName);
            try
            {
                Directory.CreateDirectory(target);
                File.Copy(Paths.Result, Path.Combine(target, "result.json"), true);
                if (Directory.Exists(Paths.Logs)) Fs.CopyDirectory(Paths.Logs, Path.Combine(target, "Logs"));
                log.Detail("Result copied to " + target);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                log.Warn($"Couldn't copy the result to {target}: {ex.Message}");
            }
        }
    }
}
