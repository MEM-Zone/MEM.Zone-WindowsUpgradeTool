using System;
using System.Linq;

namespace WindowsUpgradeTool.Core
{
    /// <summary>A Windows Firewall rule as the registry holds it: "v2.30|Action=Allow|Active=TRUE|Dir=In|…|LPort=445|RA4=LocalSubnet|".</summary>
    public static class FirewallRule
    {
        public static bool Allows(string rule) => Has(rule, "Active=TRUE") && Has(rule, "Action=Allow");

        /// <summary>
        /// Setup switched the rule off and changed nothing else. One whose ports, profiles or addresses differ now isn't the
        /// rule an administrator allowed: switched on, it could let in more than before.
        /// </summary>
        public static bool OnlySwitchedOff(string before, string now) =>
            Allows(before) && Has(now, "Active=FALSE") && Rest(before).SequenceEqual(Rest(now), StringComparer.OrdinalIgnoreCase);

        private static bool Has(string rule, string part) => (rule ?? "").Split('|').Contains(part, StringComparer.OrdinalIgnoreCase);

        /// <summary>Without the format's version, which every Windows version raises, and the switch itself.</summary>
        private static string[] Rest(string rule) =>
            (rule ?? "").Split('|').Skip(1).Where(p => !p.StartsWith("Active=", StringComparison.OrdinalIgnoreCase)).ToArray();
    }
}
