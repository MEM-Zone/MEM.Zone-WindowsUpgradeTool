using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using Microsoft.Win32;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>
    /// Windows' own rules for incoming file sharing (port 445), through which a remote upgrade is started and its results are
    /// collected. Setup switches locally enabled ones off; those from Group Policy live elsewhere and come back by themselves.
    /// </summary>
    internal static class FileSharingRules
    {
        private const string Key = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";
        private static readonly string[] Names = { "FPS-SMB-In-TCP", "FPS-SMB-In-TCP-NoScope", "FPS-SMB-In-TCP-V2" };

        /// <summary>Those that are on, before the upgrade.</summary>
        public static Dictionary<string, string> Open(Logger log)
        {
            try
            {
                return Read().Where(r => FirewallRule.Allows(r.Value)).ToDictionary(r => r.Key, r => r.Value);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException)
            {
                log.Detail("Couldn't read the firewall's file sharing rules: " + ex.Message);
                return null;
            }
        }

        /// <summary>The same rules on again after the upgrade, when they're otherwise unchanged.</summary>
        public static void Restore(IDictionary<string, string> before, Logger log)
        {
            if (before == null || before.Count == 0) return;
            try
            {
                var now = Read();
                foreach (var rule in before.Where(r => now.TryGetValue(r.Key, out var text) && !FirewallRule.Allows(text)))
                {
                    if (!FirewallRule.OnlySwitchedOff(rule.Value, now[rule.Key]))
                    {
                        log.Warn($"Windows Setup changed the firewall rule {rule.Key}, so it stays off. Allow File and Printer Sharing again to reach this device remotely.");
                        continue;
                    }
                    Proc.PowerShell("Enable-NetFirewallRule -Name " + Proc.Ps(rule.Key), log);
                    log.Info($"The firewall rule {rule.Key} (File and Printer Sharing) is on again, as before the upgrade.");
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException || ex is ToolException)
            {
                // The upgrade is done either way; the launcher says that port 445 is closed.
                log.Warn("Couldn't switch the firewall's file sharing rules on again: " + ex.Message);
            }
        }

        private static Dictionary<string, string> Read()
        {
            using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var rules = hklm.OpenSubKey(Key))
                return Names.Select(n => new KeyValuePair<string, string>(n, rules?.GetValue(n) as string)).Where(r => r.Value != null).ToDictionary(r => r.Key, r => r.Value);
        }
    }
}
