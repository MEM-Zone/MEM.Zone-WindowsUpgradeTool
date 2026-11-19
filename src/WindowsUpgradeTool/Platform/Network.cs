using System;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Win32;

namespace WindowsUpgradeTool.Platform
{
    internal static class Network
    {
        public sealed class Endpoint
        {
            public string Host { get; set; }
            public int Port { get; set; }

            public override string ToString() => Host + ":" + Port;
        }

        /// <summary>Configured KeyManagementServiceName first, then the _vlmcs._tcp SRV record of the primary DNS suffix.</summary>
        public static Endpoint FindKmsHost(Logger log)
        {
            using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var spp = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SoftwareProtectionPlatform"))
            {
                var name = spp?.GetValue("KeyManagementServiceName") as string;
                if (!string.IsNullOrWhiteSpace(name))
                {
                    int.TryParse(spp.GetValue("KeyManagementServicePort") as string, out var port);
                    return new Endpoint { Host = name.Trim(), Port = port > 0 ? port : 1688 };
                }
            }

            var domain = IPGlobalProperties.GetIPGlobalProperties().DomainName;
            if (string.IsNullOrWhiteSpace(domain))
            {
                log.Detail("No DNS domain, so no KMS SRV lookup.");
                return null;
            }
            var target = Native.QuerySrv("_vlmcs._tcp." + domain).FirstOrDefault();
            if (target == null)
            {
                log.Detail($"No _vlmcs._tcp.{domain} record.");
                return null;
            }
            return new Endpoint { Host = target.Host, Port = target.Port };
        }

        public static bool TcpReachable(Endpoint endpoint, Logger log, int timeoutMs = 3000)
        {
            using (var client = new TcpClient())
            {
                try
                {
                    var connect = client.ConnectAsync(endpoint.Host, endpoint.Port);
                    return connect.Wait(timeoutMs) && client.Connected;
                }
                catch (AggregateException ex) when (ex.InnerException is SocketException)
                {
                    log.Detail($"{endpoint} unreachable: {ex.InnerException.Message}");
                    return false;
                }
            }
        }

        /// <summary>Any HTTP response, error statuses included, means the endpoint is reachable.</summary>
        public static bool HttpReachable(string url, Logger log)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = "HEAD";
            request.Timeout = 8000;
            try
            {
                using (request.GetResponse()) return true;
            }
            catch (WebException ex) when (ex.Response != null)
            {
                ex.Response.Dispose();
                return true;
            }
            catch (WebException ex)
            {
                log.Detail($"{url} unreachable: {ex.Status}");
                return false;
            }
        }
    }
}
