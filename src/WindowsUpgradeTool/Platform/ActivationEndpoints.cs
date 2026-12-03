using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading.Tasks;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>
    /// Whether this device reaches Microsoft's activation addresses, as Set-WindowsESU's Test-ActivationEndpoint does: a
    /// TCP connect, then a TLS 1.2 handshake whose certificate must be trusted (a proxy inspecting TLS fails here), or for the
    /// revocation list any HTTP answer. All at once, five seconds each at most.
    /// </summary>
    internal static class ActivationEndpoints
    {
        private const int TimeoutMs = 5000;

        public static List<EndpointResult> Test(Logger log)
        {
            var tests = EsuStatus.HttpsEndpoints.Select(host => Task.Run(() => TestOne(host, 443, https: true)))
                .Concat(new[] { Task.Run(() => TestOne(EsuStatus.CrlEndpoint, 80, https: false)) }).ToArray();
            Task.WaitAll(tests);
            var results = tests.Select(t => t.Result).ToList();
            var failed = results.Where(r => !r.Ok).ToList();
            log.Detail($"Activation addresses: {results.Count - failed.Count} of {results.Count} reachable.");
            foreach (var r in failed) log.Warn($"Activation address {r.Host}:{r.Port}: {r.Status} ({r.Detail})");
            return results;
        }

        private static EndpointResult TestOne(string host, int port, bool https)
        {
            var result = new EndpointResult { Host = host, Port = port };
            using (var tcp = Network.CreateTcpClient())
            {
                try
                {
                    var connect = tcp.BeginConnect(host, port, null, null);
                    if (!connect.AsyncWaitHandle.WaitOne(TimeoutMs)) return Fail(result, "port closed", $"TCP connect timed out after {TimeoutMs} ms");
                    tcp.EndConnect(connect);
                }
                catch (SocketException ex)
                {
                    bool dns = ex.SocketErrorCode == SocketError.HostNotFound || ex.SocketErrorCode == SocketError.NoData || ex.SocketErrorCode == SocketError.TryAgain;
                    return Fail(result, dns ? "name not found" : "port closed", (dns ? "DNS: " : "TCP: ") + ex.SocketErrorCode);
                }
                return https ? Tls(result, tcp, host) : Http(result, host);
            }
        }

        private static EndpointResult Tls(EndpointResult result, TcpClient tcp, string host)
        {
            var errors = SslPolicyErrors.None;
            try
            {
                // Accept any certificate so the handshake completes, then judge the certificate: activation needs it trusted.
                using (var ssl = new SslStream(tcp.GetStream(), false, (sender, certificate, chain, policyErrors) => { errors = policyErrors; return true; }))
                {
                    ssl.ReadTimeout = ssl.WriteTimeout = TimeoutMs;
                    ssl.AuthenticateAsClient(host, null, SslProtocols.Tls12, false);
                    if (errors == SslPolicyErrors.None)
                    {
                        result.Ok = true;
                        result.Status = "OK";
                        result.Detail = $"TLS {ssl.SslProtocol}, certificate trusted";
                        return result;
                    }
                    return Fail(result, "certificate not trusted", $"TLS {ssl.SslProtocol} handshake OK, certificate {errors}: a proxy inspecting TLS?");
                }
            }
            catch (Exception ex) when (ex is AuthenticationException || ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException)
            {
                // The outer message is generic ("A call to SSPI failed"); the reason is in the innermost one.
                var inner = ex;
                while (inner.InnerException != null) inner = inner.InnerException;
                return Fail(result, "TLS failed", inner.Message);
            }
        }

        private static EndpointResult Http(EndpointResult result, string host)
        {
            var request = (HttpWebRequest)WebRequest.Create("http://" + host + "/");
            request.Method = "HEAD";
            request.Timeout = TimeoutMs;
            request.AllowAutoRedirect = false;
            try
            {
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    result.Ok = true;
                    result.Status = "OK";
                    result.Detail = "HTTP " + (int)response.StatusCode;
                    return result;
                }
            }
            catch (WebException ex)
            {
                // Any answer, even an error page, proves the address is reachable.
                if (ex.Response is HttpWebResponse answer)
                {
                    using (answer)
                    {
                        result.Ok = true;
                        result.Status = "OK";
                        result.Detail = "HTTP " + (int)answer.StatusCode;
                        return result;
                    }
                }
                return Fail(result, "HTTP failed", ex.Message);
            }
        }

        private static EndpointResult Fail(EndpointResult result, string status, string detail)
        {
            result.Ok = false;
            result.Status = status;
            result.Detail = detail;
            return result;
        }
    }
}
