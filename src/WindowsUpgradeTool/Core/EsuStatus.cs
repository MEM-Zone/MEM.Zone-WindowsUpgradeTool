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
    /// Why an ESU year isn't active, in plain words, from what licensing and the network say: the checks of Set-WindowsESU's
    /// Test-ESUActivation and Test-ActivationConnectivity.
    /// </summary>
    public static class EsuStatus
    {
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
        /// Why a year with no active licence isn't active: no key, or a key that didn't activate and, when the network is
        /// the reason, which addresses failed. <paramref name="endpoints"/> is null when they weren't tested.
        /// </summary>
        public static string WhyNotActive(int year, string partialKey, uint? status, IList<EndpointResult> endpoints)
        {
            if (string.IsNullOrEmpty(partialKey)) return $"No Year {year} key is installed. Install ESU and Updates installs and activates it.";
            var why = $"Its key …{partialKey} is installed but {LicenceWords(status)}.";
            var failed = endpoints?.Where(e => !e.Ok).ToList();
            if (failed != null && failed.Count > 0) return why + " " + Unreachable(failed);
            return why + " Install ESU and Updates activates it; if Microsoft refuses the key, the log has the error.";
        }

        /// <summary>"Activation can't reach 2 Microsoft addresses: a (port closed); b (certificate not trusted). …"</summary>
        public static string Unreachable(IList<EndpointResult> failed) =>
            $"Activation can't reach {failed.Count} Microsoft address{(failed.Count == 1 ? "" : "es")}: "
            + string.Join("; ", failed.Select(f => $"{f.Host} ({f.Status})"))
            + ". Allow them through the firewall or proxy, or activate by phone with the Installation ID in the log.";
    }
}
