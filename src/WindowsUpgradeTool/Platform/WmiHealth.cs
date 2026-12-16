using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management;
using System.ServiceProcess;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>
    /// The parts of WMI the tool reads (WmiParts), asked whether they answer, and put back when they don't. winmgmt's own
    /// check only looks at the repository's files: it calls a repository consistent that has lost a part's definitions.
    /// </summary>
    internal static class WmiHealth
    {
        private static readonly TimeSpan ServiceWait = TimeSpan.FromSeconds(30);

        private static string Wbem => Path.Combine(Paths.System32, "wbem");

        public static List<WmiFault> Faults(Logger log)
        {
            var faults = WmiParts.All.Select(Fault).Where(f => f != null).ToList();
            foreach (var fault in faults) log.Detail(fault + ".");
            return faults;
        }

        private static WmiFault Fault(WmiPart part)
        {
            // A Windows without the part (its definitions were never there) has nothing to repair.
            if (!part.Definitions.Any(d => File.Exists(Path.Combine(Wbem, d)))) return null;
            string error;
            try
            {
                using (var searcher = new ManagementObjectSearcher(part.Namespace, "SELECT * FROM " + part.Class))
                using (var found = searcher.Get())
                    error = found.Count == 0 && part.NeverEmpty ? $"{part.Class} is empty" : null;
            }
            catch (ManagementException ex) when (ex.ErrorCode != ManagementStatus.AccessDenied)
            {
                error = ex.Message.Trim();
            }
            catch (System.Runtime.InteropServices.COMException ex)
            {
                error = ex.Message.Trim();
            }
            return error == null ? null : new WmiFault { Part = part.Name, Namespace = part.Namespace, Error = error };
        }

        /// <summary>Puts back each part that doesn't answer, one step at a time until it does. What still doesn't.</summary>
        public static List<WmiFault> Repair(IEnumerable<WmiFault> faults, RepairLog repairs, Logger log)
        {
            var left = new List<WmiFault>();
            foreach (var fault in faults)
            {
                var part = WmiParts.All.First(p => p.Name == fault.Part);
                var record = repairs.Found(fault.ToString());
                var now = fault;
                if (part.Service != null && RestartService(part.Service, record, log)) now = Fault(part);
                foreach (var definition in part.Definitions.Select(d => Path.Combine(Wbem, d)).Where(File.Exists))
                {
                    if (now == null) break;
                    var r = Proc.Run(Path.Combine(Wbem, "mofcomp.exe"), $"\"{definition}\"", log);
                    if (record.Tried($"register {Path.GetFileName(definition)} again", r.ExitCode == 0, r.ExitCode == 0 ? null : $"{r.Hex}: {r.Tail(2)}")) now = Fault(part);
                }
                record.End(now == null);
                if (now == null) continue;
                record.Tried("ask WMI again", false, now.Error);
                left.Add(now);
            }
            return left;
        }

        private static bool RestartService(string name, RepairRecord record, Logger log)
        {
            var what = $"restart the {name} service";
            try
            {
                using (var service = new ServiceController(name))
                {
                    if (service.Status != ServiceControllerStatus.Stopped)
                    {
                        service.Stop();
                        service.WaitForStatus(ServiceControllerStatus.Stopped, ServiceWait);
                    }
                    if (HealthProbe.StartValue(name) == Health.Disabled)
                    {
                        var r = Proc.Run(Path.Combine(Paths.System32, "sc.exe"), $"config {name} start= demand", log);
                        if (!record.Tried($"turn the {name} service back on", r.ExitCode == 0, r.ExitCode == 0 ? null : $"{r.Hex}: {r.Tail(1)}")) return false;
                    }
                    service.Start();
                    service.WaitForStatus(ServiceControllerStatus.Running, ServiceWait);
                }
                return record.Tried(what, true);
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is System.ServiceProcess.TimeoutException)
            {
                return record.Tried(what, false, (ex.InnerException ?? ex).Message);
            }
        }
    }
}
