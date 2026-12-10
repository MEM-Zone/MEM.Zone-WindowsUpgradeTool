using System;

namespace WindowsUpgradeTool.Core
{
    public enum Reach
    {
        Ready,
        NameNotFound,
        /// <summary>Nothing answers: off, asleep, off the network, or a firewall that drops everything. They look the same from here.</summary>
        NoAnswer,
        /// <summary>The device answers, port 445 doesn't.</summary>
        PortClosed,
        Restarting,
        AccessDenied,
        /// <summary>Port 445 answers, but the device's Server service or administrative shares are off.</summary>
        SharingOff,
        /// <summary>The admin share opens, the service manager doesn't.</summary>
        ServiceRefused,
        /// <summary>A Windows error none of the above covers.</summary>
        Other,
    }

    public enum PortAnswer { NoAnswer, Refused, Open }

    /// <summary>What the launcher saw of a device, in the order it looked. Null errors: not tried.</summary>
    public sealed class ReachFacts
    {
        public bool NameFound { get; set; }
        public bool Pings { get; set; }
        /// <summary>Port 445: file sharing, which the copy and the service both go through.</summary>
        public PortAnswer Smb { get; set; }
        /// <summary>Another Windows port (RPC, Remote Desktop, WinRM) answered, open or refused: the device is on.</summary>
        public bool OtherPortAnswers { get; set; }
        /// <summary>On this computer's own subnet it answered ARP, which no firewall blocks: the device is on.</summary>
        public bool AnswersArp { get; set; }
        /// <summary>Something of the device answered, whatever port 445 does.</summary>
        public bool Online => Pings || OtherPortAnswers || AnswersArp || Smb != PortAnswer.NoAnswer;
        /// <summary>Win32 error of opening ADMIN$; 0 worked.</summary>
        public int? ShareError { get; set; }
        /// <summary>Win32 error of opening the service manager; 0 worked.</summary>
        public int? ServiceError { get; set; }
        /// <summary>A restart of this device is under way as far as is known: its upgrade is staged or was last heard of restarting.</summary>
        public bool RestartExpected { get; set; }

        /// <summary>The first error Windows gave, for the words and the log; 0 without one.</summary>
        public int Error => ShareError is int share && share != 0 ? share : ServiceError ?? 0;
    }

    /// <summary>Why a device can't be reached for a remote run, told apart from what was seen and nothing more.</summary>
    public static class RemoteReach
    {
        public static Reach Of(ReachFacts f)
        {
            if (!f.NameFound) return Reach.NameNotFound;
            if (f.Smb != PortAnswer.Open)
            {
                if (f.RestartExpected) return Reach.Restarting;
                return f.Online ? Reach.PortClosed : Reach.NoAnswer;
            }
            if (f.ShareError is int share && share != 0) return OfError(share, f.RestartExpected);
            if (f.ServiceError is int service && service != 0)
            {
                var reach = OfError(service, f.RestartExpected);
                // The same account just opened ADMIN$, so the password is right and it's an administrator there.
                return reach == Reach.Restarting ? reach : Reach.ServiceRefused;
            }
            return Reach.Ready;
        }

        /// <summary>What a Win32 error of the admin share or the service manager means for the device.</summary>
        public static Reach OfError(int error, bool restartExpected = false)
        {
            switch (error)
            {
                case 0: return Reach.Ready;
                case 1115: // a shutdown is in progress
                case 1255: // the server is shutting down
                    return Reach.Restarting;
                case 5:
                case 86:
                case 1326:
                case 1327: // account restriction
                case 1328: // logon hours
                case 1329: // not allowed on this workstation
                case 1330: // password expired
                case 1331: // account disabled
                case 1385: // logon type not granted
                case 1907: // password must change
                case 1909: // locked out
                    return Reach.AccessDenied;
                case 67:
                case 2114: // the Server service isn't started
                case 2310: // no such share
                    return Reach.SharingOff;
                case 51:
                case 53:
                case 64:
                case 121:
                case 1231:
                case 1722:
                    return restartExpected ? Reach.Restarting : Reach.NoAnswer;
                default: return Reach.Other;
            }
        }

        /// <summary>The process exit code for scripts: /Computer tells these apart from the device's own run.</summary>
        public static int ExitCodeOf(Reach reach)
        {
            switch (reach)
            {
                case Reach.Ready: return ExitCode.Ok;
                case Reach.NameNotFound:
                case Reach.NoAnswer: return ExitCode.DeviceNoAnswer;
                case Reach.PortClosed:
                case Reach.SharingOff:
                case Reach.ServiceRefused: return ExitCode.DevicePortsClosed;
                case Reach.Restarting: return ExitCode.DeviceRestarting;
                case Reach.AccessDenied: return ExitCode.DeviceAccessDenied;
                default: return ExitCode.Error;
            }
        }

        /// <summary>Windows itself said the device is shutting down, rather than it being gone while a restart was expected.</summary>
        private static bool ShuttingDown(int error) => error == 1115 || error == 1255;

        /// <summary>The window's headline.</summary>
        public static string Title(string computer, Reach reach, int error = 0)
        {
            switch (reach)
            {
                case Reach.Ready: return $"{computer} is ready";
                case Reach.NameNotFound: return $"{computer} wasn't found";
                case Reach.NoAnswer: return $"{computer} isn't responding";
                case Reach.PortClosed: return $"{computer} is online, but port 445 is closed";
                case Reach.Restarting: return ShuttingDown(error) ? $"{computer} is restarting" : $"{computer} is probably restarting";
                case Reach.AccessDenied: return $"Access denied on {computer}";
                case Reach.SharingOff: return $"{computer} is online, but file sharing is off";
                case Reach.ServiceRefused: return $"{computer} blocks remote service access";
                default: return $"Couldn't connect to {computer}";
            }
        }

        /// <summary>What to do about it. <paramref name="account"/> is who connected, for access denied.</summary>
        public static string Advice(Reach reach, int error = 0, string account = null)
        {
            switch (reach)
            {
                case Reach.Ready: return "";
                case Reach.NameNotFound: return "The name can't be resolved. Check the spelling, or use the full DNS name or the IP address.";
                case Reach.NoAnswer: return "It may be turned off, asleep, off the network or behind a firewall that blocks this computer.";
                case Reach.PortClosed: return "Allow File and Printer Sharing (TCP 445) in the device's firewall, then try again.";
                case Reach.Restarting:
                    return (ShuttingDown(error) ? "" : "It isn't responding, and its upgrade was in progress a short time ago. ") +
                           "Try again in a few minutes.";
                case Reach.AccessDenied: return Denied(error, account);
                case Reach.SharingOff:
                    return error == 2114 ? "Start the Server service on the device, then try again."
                        : "The administrative shares (ADMIN$) are disabled (AutoShareWks). Enable them, then try again.";
                case Reach.ServiceRefused: return $"File access works, but the Service Control Manager refuses the connection (error {error}). Check policies, the firewall and security software.";
                default: return "";
            }
        }

        private static string Denied(int error, string account)
        {
            var who = string.IsNullOrEmpty(account) ? "your account" : account;
            switch (error)
            {
                case 86:
                case 1326: return $"The device is online, but it rejected the user name or password{(string.IsNullOrEmpty(account) ? "" : " of " + account)}.";
                case 1330:
                case 1907: return $"The device is online, but the password has expired: {who}.";
                case 1331: return $"The device is online, but the account is disabled: {who}.";
                case 1909: return $"The device is online, but the account is locked out: {who}.";
                case 1327:
                case 1328:
                case 1329:
                case 1385: return $"The device is online, but a policy prevents this sign-in: {who}.";
                default: return $"The device is online, but the account needs administrator rights on it: {who}.";
            }
        }

        /// <summary>One line for the log and the console.</summary>
        public static string Words(string computer, Reach reach, int error = 0, string account = null) =>
            (Title(computer, reach, error) + ". " + Advice(reach, error, account)).Trim();

        /// <summary>While waiting for a device to come back: off and starting look different.</summary>
        public static string Waiting(string computer, ReachFacts f) =>
            f.Smb != PortAnswer.Open && f.Online
                ? $"{computer} is online; waiting for file sharing" : $"Waiting for {computer} to respond";
    }
}
