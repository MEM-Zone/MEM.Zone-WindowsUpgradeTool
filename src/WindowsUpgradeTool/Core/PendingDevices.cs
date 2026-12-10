using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;

namespace WindowsUpgradeTool.Core
{
    /// <summary>
    /// remote-devices.json: devices whose upgrade was started from this computer and hadn't ended when it was last looked at.
    /// Their results and logs are fetched from them once it has: when they're followed, or the next time the tool opens.
    /// </summary>
    [DataContract]
    public sealed class PendingDevices
    {
        /// <summary>A device that's never seen again (switched off, reinstalled) isn't looked for longer than this.</summary>
        public static readonly TimeSpan GiveUp = TimeSpan.FromDays(30);

        [DataMember(Order = 1)] public List<PendingDevice> Devices { get; set; } = new List<PendingDevice>();

        public void Add(string computer, string account, DateTime nowUtc)
        {
            Remove(computer);
            Devices.Add(new PendingDevice { Computer = computer, Account = account, StartedUtc = FinishPlanner.FormatUtc(nowUtc) });
        }

        public void Remove(string computer) => Devices.RemoveAll(d => Same(d.Computer, computer));

        public PendingDevice Find(string computer) => Devices.FirstOrDefault(d => Same(d.Computer, computer));

        public void DropOld(DateTime nowUtc) => Devices.RemoveAll(d => !(FleetResults.Parse(d.StartedUtc) is DateTime started) || nowUtc - started > GiveUp);

        private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    [DataContract]
    public sealed class PendingDevice
    {
        /// <summary>As it was reached: a name or an address.</summary>
        [DataMember(Order = 1)] public string Computer { get; set; }
        [DataMember(Order = 2)] public string StartedUtc { get; set; }
        /// <summary>The account it was reached with when that wasn't the operator's own. Its password isn't kept, so it's asked for again.</summary>
        [DataMember(Order = 3)] public string Account { get; set; }
    }

    /// <summary>How a run was started, for the list of every computer.</summary>
    public static class StartedFrom
    {
        public const string Remote = "Remote", Stick = "Stick", Share = "Share", Device = "Device", Unattended = "Unattended";

        public static string Label(string value)
        {
            switch (value)
            {
                case Remote: return "Remotely";
                case Stick: return "From a stick";
                case Share: return "From a share";
                case Device: return "On the device";
                case Unattended: return "Unattended (ConfigMgr, Intune)";
                default: return "";
            }
        }
    }
}
