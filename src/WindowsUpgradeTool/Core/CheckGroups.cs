namespace WindowsUpgradeTool.Core
{
    /// <summary>
    /// The slow probe a check reads. Running one check again probes its group; quick facts (version, restart flags, power,
    /// free space, Setup running) and the media are always read fresh.
    /// </summary>
    public enum ProbeGroup { Quick, Activation, Security, Win11, Health }

    public static class CheckGroups
    {
        /// <summary>Keyed on Preflight's and Win11Rules' check ids.</summary>
        public static ProbeGroup Of(string checkId)
        {
            switch (checkId)
            {
                case "licence":
                case "kms":
                case "esu": return ProbeGroup.Activation;
                case "bitlocker":
                case "antivirus":
                case "encryption": return ProbeGroup.Security;
                case "hardware":
                case "win11":
                case "cpu":
                case "gpt":
                case "ram":
                case "secureboot":
                case "securebootsupport":
                case "storage":
                case "tpm":
                case "tpmversion":
                case "uefi": return ProbeGroup.Win11;
                case "reboot":
                case "uptime":
                case "privileges":
                case "services":
                case "leftovers":
                case "syspart":
                case "external":
                case "drivers":
                case "safeguard":
                case "wmi":
                case "mount":
                case "profiles":
                case "disk-health": return ProbeGroup.Health;
                default: return ProbeGroup.Quick;
            }
        }
    }
}
