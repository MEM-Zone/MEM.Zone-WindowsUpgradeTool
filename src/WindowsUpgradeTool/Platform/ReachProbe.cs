using System;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading.Tasks;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>Looks at a device from the launcher: its name, port 445, ADMIN$ and the service manager. Changes nothing there.</summary>
    internal static class ReachProbe
    {
        private const int SmbPort = 445;
        /// <summary>RPC, Remote Desktop, WinRM: any answer, a refusal too, says the device is on.</summary>
        private static readonly int[] OtherPorts = { 135, 3389, 5985 };
        private const int TimeoutMs = 3000;

        /// <param name="signIn">False while waiting for a device to come back: only whether it answers.</param>
        public static ReachFacts Look(string computer, bool restartExpected, Logger log, bool signIn = true)
        {
            var facts = new ReachFacts { RestartExpected = restartExpected };
            IPAddress[] addresses;
            try
            {
                addresses = Dns.GetHostAddresses(computer);
            }
            catch (SocketException ex)
            {
                log.Detail($"{computer}: name lookup failed ({ex.SocketErrorCode})");
                return facts;
            }
            facts.NameFound = addresses.Length > 0;
            if (!facts.NameFound) return facts;

            facts.Smb = Port(computer, SmbPort);
            if (facts.Smb != PortAnswer.Open)
            {
                var ping = Task.Run(() => Pings(computer));
                var others = OtherPorts.Select(p => Task.Run(() => Port(computer, p))).ToArray();
                Task.WaitAll(others.Cast<Task>().Concat(new Task[] { ping }).ToArray());
                facts.Pings = ping.Result;
                facts.OtherPortAnswers = others.Any(o => o.Result != PortAnswer.NoAnswer);
            }
            else if (signIn)
            {
                facts.ShareError = RemoteHost.AdminShareError(computer);
                if (facts.ShareError == 0) facts.ServiceError = RemoteHost.ServiceManagerError(computer);
            }
            log.Detail($"{computer} ({string.Join(", ", addresses.Select(a => a.ToString()))}): 445 {facts.Smb}, ping {facts.Pings}, other ports {facts.OtherPortAnswers}, " +
                       $"ADMIN$ {facts.ShareError?.ToString() ?? "-"}, services {facts.ServiceError?.ToString() ?? "-"}");
            return facts;
        }

        private static PortAnswer Port(string host, int port)
        {
            using (var client = Network.CreateTcpClient())
            {
                try
                {
                    var connect = client.ConnectAsync(host, port);
                    if (!connect.Wait(TimeoutMs))
                    {
                        // Observed later: the connect fails once the client is disposed.
                        connect.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                        return PortAnswer.NoAnswer;
                    }
                    return PortAnswer.Open;
                }
                catch (AggregateException ex) when (ex.InnerException is SocketException socket)
                {
                    return socket.SocketErrorCode == SocketError.ConnectionRefused ? PortAnswer.Refused : PortAnswer.NoAnswer;
                }
            }
        }

        private static bool Pings(string host)
        {
            using (var ping = new Ping())
            {
                try
                {
                    return ping.Send(host, TimeoutMs).Status == IPStatus.Success;
                }
                catch (PingException)
                {
                    return false;
                }
            }
        }
    }
}
