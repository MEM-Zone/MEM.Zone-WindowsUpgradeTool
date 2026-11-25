using System.Collections.Generic;
using System.Linq;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>Why ESU years aren't active, shown in words and logged with what IT needs: licence state, unreachable addresses, Installation IDs.</summary>
    internal static class EsuDiagnosis
    {
        /// <summary>
        /// A reason per year, with the activation addresses tested (activation needs them, with a key installed or not);
        /// <paramref name="tested"/> reuses a test this run already made. <paramref name="endpoints"/> receives the results.
        /// </summary>
        public static Dictionary<int, string> WhyNotActive(IEnumerable<int> years, Logger log, out List<EndpointResult> endpoints,
            List<EndpointResult> tested = null)
        {
            var infos = years.Distinct().OrderBy(y => y).ToDictionary(y => y, y => Licensing.Info(Keys.EsuActivationId(y)));
            endpoints = infos.Count == 0 ? null : tested ?? ActivationEndpoints.Test(log);
            var reasons = new Dictionary<int, string>();
            foreach (var pair in infos)
            {
                var info = pair.Value;
                reasons[pair.Key] = EsuStatus.WhyNotActive(pair.Key, info?.PartialKey, info?.Status, endpoints);
                log.Warn($"ESU Year {pair.Key} isn't active: {reasons[pair.Key]}");
                if (!string.IsNullOrEmpty(info?.InstallationId)) log.Info($"ESU Year {pair.Key} Installation ID, for phone activation: {info.InstallationId}");
            }
            return reasons;
        }
    }
}
