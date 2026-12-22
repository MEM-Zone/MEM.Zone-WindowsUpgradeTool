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
            if (Devices == null) Devices = new List<PendingDevice>();
            Remove(computer);
            Devices.Add(new PendingDevice { Computer = computer, Account = account, StartedUtc = FinishPlanner.FormatUtc(nowUtc) });
        }

        public void Remove(string computer) => Devices?.RemoveAll(d => d != null && Same(d.Computer, computer));

        public PendingDevice Find(string computer) => Devices?.FirstOrDefault(d => d != null && Same(d.Computer, computer));

        /// <summary>Each of an upgrade's restarts is done well within this; a device that doesn't answer for longer may be stuck.</summary>
        public static readonly TimeSpan RestartWithin = TimeSpan.FromHours(1);

        /// <summary>It didn't answer the last time, and the time before that it did is over an hour ago. One waiting for its user to sign out still answers.</summary>
        /// <param name="computer">As it was reached, or by its own name.</param>
        public bool Overdue(string computer, DateTime nowUtc) =>
            Devices?.FirstOrDefault(d => d != null && (Same(d.Computer, computer)
                || (!string.IsNullOrEmpty(d.Computer) && Same(d.Computer.Split('.')[0], computer))
                || Same(d.Name, computer))) is PendingDevice device
            && device.Offline && nowUtc - FleetResults.Parse(device.SeenUtc ?? device.StartedUtc) > RestartWithin;

        public void Seen(string computer, string name, DateTime nowUtc)
        {
            if (!(Find(computer) is PendingDevice device)) return;
            device.Offline = false;
            device.SeenUtc = FinishPlanner.FormatUtc(nowUtc);
            device.Name = name ?? device.Name;
        }

        /// <summary>Its repairs need a restart; it goes on with the run by itself after it.</summary>
        public void WaitsForRestart(string computer)
        {
            if (Find(computer) is PendingDevice device) device.Repairing = true;
        }

        public void Missed(string computer)
        {
            if (Find(computer) is PendingDevice device) device.Offline = true;
        }

        public void DropOld(DateTime nowUtc) => Devices?.RemoveAll(d => d == null || !(FleetResults.Parse(d.StartedUtc) is DateTime started) || nowUtc - started > GiveUp);

        private static bool Same(string a, string b) => !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    [DataContract]
    public sealed class PendingDevice
    {
        /// <summary>As it was reached: a name or an address.</summary>
        [DataMember(Order = 1)] public string Computer { get; set; }
        [DataMember(Order = 2)] public string StartedUtc { get; set; }
        /// <summary>The account it was reached with when that wasn't the operator's own. Its password isn't kept, so it's asked for again.</summary>
        [DataMember(Order = 3)] public string Account { get; set; }
        /// <summary>When it last answered; <see cref="Offline"/> says whether it still did the last time it was looked for.</summary>
        [DataMember(Order = 4)] public string SeenUtc { get; set; }
        [DataMember(Order = 5)] public bool Offline { get; set; }
        /// <summary>The name it reports under, which isn't <see cref="Computer"/> when that's an address.</summary>
        [DataMember(Order = 6)] public string Name { get; set; }
        /// <summary>Nothing is staged there yet: it goes on after the restart its repairs need.</summary>
        [DataMember(Order = 7)] public bool Repairing { get; set; }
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
