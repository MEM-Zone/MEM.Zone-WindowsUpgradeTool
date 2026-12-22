using System.Collections.Generic;
using System.Linq;

namespace WindowsUpgradeTool.Core
{
    /// <summary>One Microsoft activation address as tested from the device.</summary>
    public sealed class EndpointResult
    {
        public string Host { get; set; }
        public int Port { get; set; }
        public bool Ok { get; set; }
        /// <summary>In a few words: "name not found", "port closed", "certificate not trusted", "TLS failed", "HTTP failed".</summary>
        public string Status { get; set; }
        public string Detail { get; set; }
    }

    /// <summary>
    /// Whether a check kept from before still says how the device is, so it isn't run again: made by this version of the
    /// tool, on this Windows build, since the last restart (updates and licences mostly change at one), and within a day
    /// (Microsoft's newest update changes monthly). Actions that change the device forget it, and Check Again runs it anyway.
    /// </summary>
    public static class CheckCache
    {
        public static readonly System.TimeSpan MaxAge = System.TimeSpan.FromDays(1);

        public static bool Holds(System.DateTime checkedUtc, string checkedVersion, string checkedWindows,
            System.DateTime nowUtc, System.DateTime lastBootUtc, string version, string windows)
        {
            var checkedU = checkedUtc.Kind == System.DateTimeKind.Unspecified
                ? System.DateTime.SpecifyKind(checkedUtc, System.DateTimeKind.Utc)
                : checkedUtc.ToUniversalTime();
            var nowU = nowUtc.ToUniversalTime();
            var bootU = lastBootUtc.ToUniversalTime();
            return checkedVersion == version && checkedWindows == windows && checkedU > bootU && checkedU <= nowU && nowU - checkedU < MaxAge;
        }

        public static bool EsuHolds(System.DateTime checkedUtc, string checkedVersion, string checkedWindows,
            System.DateTime nowUtc, System.DateTime lastBootUtc, string version, string windows) =>
            Holds(checkedUtc, checkedVersion, checkedWindows, nowUtc, lastBootUtc, version, windows)
            && Keys.EsuYearFor(checkedUtc.ToLocalTime().Date) == Keys.EsuYearFor(nowUtc.ToLocalTime().Date);
    }

    /// <summary>
    /// Why an ESU year isn't active, in plain words, from what licensing and the network say: the checks of Set-WindowsESU's
    /// Test-ESUActivation and Test-ActivationConnectivity.
    /// </summary>
    public static class EsuStatus
    {
        /// <summary>
        /// Windows has Microsoft's newest cumulative update, or a newer one: it's listed by its number, or the device's build
        /// is at least the one it brings. Windows lists only the cumulative update installed last, so an out-of-band one or
        /// next month's hides this one. Without the build (its page unreachable) only the number counts.
        /// </summary>
        public static bool UpToDate(int deviceUbr, int newestUbr, bool listed) => listed || (newestUbr > 0 && deviceUbr >= newestUbr);

        /// <summary>The newest cumulative update a build brings, from its manifest; null for a manifest that doesn't list it.</summary>
        public static PackageEntry NewestIn(MediaManifest build) =>
            build?.EsuUpdates?.Where(u => u != null && u.Role == PackageRoles.LatestLcu).OrderByDescending(u => u.Ubr).FirstOrDefault();

        /// <summary>"Year 2", "Years 1 and 2".</summary>
        public static string Years(IList<int> years) => years.Count == 1 ? $"Year {years[0]}" : $"Years {string.Join(" and ", years)}";

        /// <summary>
        /// The addresses activation needs (Set-WindowsESU's list): each answers a TLS 1.2 handshake with a trusted certificate,
        /// except the revocation list, which is plain HTTP on port 80.
        /// </summary>
        public static readonly string[] HttpsEndpoints =
        {
            "go.microsoft.com", "login.live.com", "activation.sls.microsoft.com", "validation.sls.microsoft.com",
            "activation-v2.sls.microsoft.com", "validation-v2.sls.microsoft.com", "displaycatalog.mp.microsoft.com",
            "licensing.mp.microsoft.com", "purchase.mp.microsoft.com", "displaycatalog.md.mp.microsoft.com",
            "licensing.md.mp.microsoft.com", "purchase.md.mp.microsoft.com",
        };

        public const string CrlEndpoint = "crl.microsoft.com";

        /// <summary>SoftwareLicensingProduct.LicenseStatus, as a licence's state in words.</summary>
        public static string LicenceWords(uint? status)
        {
            switch (status)
            {
                case 1: return "activated";
                case 0: return "not activated";
                case 2: return "not activated yet (first grace period)";
                case 3: return "not activated (grace period after a hardware change)";
                case 4: return "not activated (marked non-genuine)";
                case 5: return "not activated, its grace period is over";
                case 6: return "not activated (extended grace period)";
                default: return "in an unknown state";
            }
        }

        /// <summary>
        /// Why a year with no active licence isn't active: no key, or a key that didn't activate; and when activation
        /// addresses can't be reached, which. <paramref name="endpoints"/> is null when they weren't tested.
        /// </summary>
        public static string WhyNotActive(int year, string partialKey, uint? status, IList<EndpointResult> endpoints)
        {
            var why = string.IsNullOrEmpty(partialKey) ? $"No Year {year} key is installed." : $"Its key …{partialKey} is installed but {LicenceWords(status)}.";
            var failed = endpoints?.Where(e => !e.Ok).ToList();
            if (failed != null && failed.Count > 0) return why + " " + Unreachable(failed);
            return why + (string.IsNullOrEmpty(partialKey)
                ? " Install ESU and Updates installs and activates it."
                : " Install ESU and Updates activates it; if Microsoft refuses the key, the log has the error.");
        }

        /// <summary>"Activation can't reach 2 Microsoft addresses: a (port closed); b (certificate not trusted). …"</summary>
        public static string Unreachable(IList<EndpointResult> failed) =>
            $"Activation can't reach {failed.Count} Microsoft address{(failed.Count == 1 ? "" : "es")}: "
            + string.Join("; ", failed.Select(f => $"{f.Host} ({f.Status})"))
            + ". Allow them through the firewall or proxy, or activate by phone with the Installation ID in the log.";
    }
}
