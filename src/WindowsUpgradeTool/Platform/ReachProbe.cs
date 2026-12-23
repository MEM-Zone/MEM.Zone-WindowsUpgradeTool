using System;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>Looks at a device from the launcher: its name, port 445, ADMIN$ and the service manager. Changes nothing there.</summary>
    internal static class ReachProbe
    {
        private const int SmbPort = 445;
        /// <summary>
        /// RPC, Remote Desktop, WinRM, and network discovery, which Windows' firewall leaves open on private networks: any
        /// answer, a refusal too, says the device is on.
        /// </summary>
        private static readonly int[] OtherPorts = { 135, 3389, 5985, 5357 };
        private const int TimeoutMs = 3000;

        /// <param name="signIn">False while waiting for a device to come back: only whether it answers.</param>
        /// <param name="cancellable">True for foreground runs so Cancel interrupts DNS, port waits, SMB, and SCM immediately.</param>
        public static ReachFacts Look(string computer, bool restartExpected, Logger log, bool signIn = true, bool cancellable = false)
        {
            var cancel = cancellable ? Cancellation.Token : CancellationToken.None;
            if (cancellable) Cancellation.ThrowIfRequested();
            var facts = new ReachFacts { RestartExpected = restartExpected };
            IPAddress[] addresses;
            try
            {
                addresses = cancellable
                    ? Cancellation.RunCancellable(() => Dns.GetHostAddresses(computer))
                    : Dns.GetHostAddresses(computer);
            }
            catch (SocketException ex)
            {
                log.Detail($"{computer}: name lookup failed ({ex.SocketErrorCode})");
                return facts;
            }
            facts.NameFound = addresses.Length > 0;
            if (!facts.NameFound) return facts;

            if (cancellable) Cancellation.ThrowIfRequested();
            facts.Smb = Port(addresses, SmbPort, cancel);
            if (facts.Smb != PortAnswer.Open)
            {
                var ping = Task.Run(() => Pings(computer));
                var others = OtherPorts.Select(p => Task.Run(() => Port(addresses, p, cancel))).ToArray();
                var arp = Task.Run(() => addresses.Any(AnswersArp));
                var all = others.Cast<Task>().Concat(new Task[] { ping, arp }).ToArray();
                if (cancel.CanBeCanceled)
                {
                    Task.WaitAll(all, cancel);
                }
                else
                {
                    Task.WaitAll(all);
                }
                facts.AnswersArp = arp.Result;
                facts.Pings = ping.Result;
                facts.OtherPortAnswers = others.Any(o => o.Result != PortAnswer.NoAnswer);
            }
            else if (signIn)
            {
                if (cancellable) Cancellation.ThrowIfRequested();
                facts.ShareError = cancellable
                    ? Cancellation.RunCancellable(() => RemoteHost.AdminShareError(computer))
                    : RemoteHost.AdminShareError(computer);
                if (facts.ShareError == 0)
                {
                    if (cancellable) Cancellation.ThrowIfRequested();
                    facts.ServiceError = cancellable
                        ? Cancellation.RunCancellable(() => RemoteHost.ServiceManagerError(computer))
                        : RemoteHost.ServiceManagerError(computer);
                }
            }
            log.Detail($"{computer} ({string.Join(", ", addresses.Select(a => a.ToString()))}): 445 {facts.Smb}, ping {facts.Pings}, other ports {facts.OtherPortAnswers}, ARP {facts.AnswersArp}, " +
                       $"ADMIN$ {facts.ShareError?.ToString() ?? "-"}, services {facts.ServiceError?.ToString() ?? "-"}");
            return facts;
        }

        private static PortAnswer Port(IPAddress[] addresses, int port, CancellationToken cancel)
        {
            using (var client = Network.CreateTcpClient())
            {
                try
                {
                    var connect = client.ConnectAsync(addresses, port);
                    bool done = cancel.CanBeCanceled ? connect.Wait(TimeoutMs, cancel) : connect.Wait(TimeoutMs);
                    if (!done)
                    {
                        // Observed later: the connect fails once the client is disposed.
                        connect.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                        return PortAnswer.NoAnswer;
                    }
                    return PortAnswer.Open;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (ObjectDisposedException)
                {
                    return PortAnswer.NoAnswer;
                }
                catch (AggregateException ex) when (ex.InnerException is SocketException socket)
                {
                    return socket.SocketErrorCode == SocketError.ConnectionRefused ? PortAnswer.Refused : PortAnswer.NoAnswer;
                }
                catch (AggregateException ex) when (ex.InnerException is ObjectDisposedException)
                {
                    return PortAnswer.NoAnswer;
                }
            }
        }

        /// <summary>
        /// A fresh ARP answer from an IPv4 address on one of this computer's own subnets. Windows' firewall drops ping and
        /// closed ports without a word, so this is often all that tells a closed device from one that's off.
        /// </summary>
        private static bool AnswersArp(IPAddress address)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork) return false;
            var target = BitConverter.ToUInt32(address.GetAddressBytes(), 0);
            foreach (var card in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                                                                                       && n.Supports(NetworkInterfaceComponent.IPv4)))
            {
                var ip = card.GetIPProperties();
                foreach (var own in ip.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && a.PrefixLength < 31))
                {
                    if (own.IPv4Mask == null) continue;
                    var mask = BitConverter.ToUInt32(own.IPv4Mask.GetAddressBytes(), 0);
                    if ((BitConverter.ToUInt32(own.Address.GetAddressBytes(), 0) & mask) != (target & mask)) continue;
                    var v4 = ip.GetIPv4Properties();
                    if (v4 == null) continue;
                    var mac = Resolve(address, v4.Index);
                    // A router that answers for every address (proxy ARP, some VPNs) says nothing about the device.
                    return mac != null && !ip.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(address)
                                                                       && Resolve(g.Address, v4.Index) == mac);
                }
            }
            return false;
        }

        /// <summary>The address's MAC, asked for now: ResolveIpNetEntry2 drops what Windows remembered, which outlives a device that was just turned off.</summary>
        private static string Resolve(IPAddress address, int interfaceIndex)
        {
            // MIB_IPNET_ROW2: SOCKADDR_INET (28), interface index, LUID (at 32), MAC (at 40, 32 bytes), its length (at 72), state, flags, time.
            var row = new byte[88];
            BitConverter.GetBytes((ushort)AddressFamily.InterNetwork).CopyTo(row, 0);
            address.GetAddressBytes().CopyTo(row, 4);
            BitConverter.GetBytes(interfaceIndex).CopyTo(row, 28);
            if (ResolveIpNetEntry2(row, IntPtr.Zero) != 0) return null;
            int length = BitConverter.ToInt32(row, 72);
            return length > 0 && length <= 32 ? BitConverter.ToString(row, 40, length) : null;
        }

        [DllImport("iphlpapi.dll")]
        private static extern int ResolveIpNetEntry2([In, Out] byte[] row, IntPtr sourceAddress);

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
