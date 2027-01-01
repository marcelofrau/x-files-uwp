using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Networking;
using Windows.Networking.Connectivity;

namespace XFiles.Services
{
    /// <summary>
    /// LAN UDP auto-discovery client for XB Homebrew Vault Companion Relay (Desktop/Android >= 3.0.0).
    /// Broadcasts an <c>xbv-discover</c> datagram to UDP port 8767 with <c>xboxPort=0</c>
    /// and waits for a unicast <c>xbv-relay-offer</c> reply.
    /// </summary>
    internal static class CompanionRelayDiscovery
    {
        public static async Task<CompanionRelayInfo> DiscoverAsync(
            string appVersion,
            int timeoutMs = 1200,
            CancellationToken ct = default)
        {
            string packetText = CompanionRelayCore.BuildDiscoverPacket(appVersion);
            byte[] payload = Encoding.UTF8.GetBytes(packetText);
            var targets = GetBroadcastEndpoints(CompanionRelayCore.DefaultDiscoveryUdpPort);

            using (var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0)))
            {
                udp.EnableBroadcast = true;

                await SendBroadcastsAsync(udp, payload, targets);

                long startMs = Environment.TickCount;
                bool sentRetry = false;
                int retryAtMs = Math.Min(420, timeoutMs / 2);
                Task<UdpReceiveResult> pendingReceive = null;

                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        int elapsed = unchecked(Environment.TickCount - (int)startMs);
                        int remaining = timeoutMs - elapsed;
                        if (remaining <= 0) break;

                        if (!sentRetry && elapsed >= retryAtMs)
                        {
                            sentRetry = true;
                            await SendBroadcastsAsync(udp, payload, targets);
                        }

                        int sliceMs = !sentRetry ? Math.Min(remaining, Math.Max(50, retryAtMs - elapsed)) : remaining;
                        try
                        {
                            if (pendingReceive == null)
                            {
                                pendingReceive = udp.ReceiveAsync();
                                // Observe ObjectDisposedException if the socket closes on timeout
                                // so TaskScheduler.UnobservedTaskException never triggers the error overlay.
                                _ = pendingReceive.ContinueWith(
                                    t => { var _ = t.Exception; },
                                    TaskContinuationOptions.OnlyOnFaulted);
                            }

                            var delayTask = Task.Delay(sliceMs, ct);
                            var finished = await Task.WhenAny(pendingReceive, delayTask).ConfigureAwait(false);
                            if (finished != pendingReceive) continue;

                            var res = await pendingReceive.ConfigureAwait(false);
                            pendingReceive = null;
                            string body = Encoding.UTF8.GetString(res.Buffer);
                            if (CompanionRelayCore.TryParseRelayOffer(body, out var offer))
                            {
                                Log.Info("CompanionRelay.Discovery: found '{Host}' ({Platform} v{Ver}) at {Url} from {Ep} (fullWdp={Full})",
                                    offer.DisplayLabel, offer.Platform, offer.Version, offer.RelayUrl,
                                    res.RemoteEndPoint, offer.FullWdp);
                                return offer;
                            }
                            Log.Dbg("CompanionRelay.Discovery: ignoring non-offer UDP reply from {Ep}", res.RemoteEndPoint);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                        catch (ObjectDisposedException)
                        {
                            break;
                        }
                        catch (Exception ex)
                        {
                            Log.Warn("CompanionRelay.Discovery: receive error: {Msg}", ex.Message);
                            break;
                        }
                    }
                }
                finally
                {
                    // Close socket first; any fault on pendingReceive is already observed above.
                    try { udp.Close(); } catch { }
                }
            }

            Log.Dbg("CompanionRelay.Discovery: no XB Homebrew Vault Companion found within {Ms}ms", timeoutMs);
            return null;
        }

        private static async Task SendBroadcastsAsync(UdpClient udp, byte[] payload, List<IPEndPoint> targets)
        {
            foreach (var ep in targets)
            {
                try
                {
                    await udp.SendAsync(payload, payload.Length, ep).ConfigureAwait(false);
                    Log.Verb("CompanionRelay.Discovery: sent xbv-discover to {Ep}", ep);
                }
                catch (Exception ex)
                {
                    Log.Dbg("CompanionRelay.Discovery: broadcast to {Ep} failed: {Msg}", ep, ex.Message);
                }
            }
        }

        /// <summary>
        /// Returns 255.255.255.255:port plus directed subnet broadcast addresses derived
        /// from local IPv4 adapters (improves discovery reliability on some routers/Wi-Fi).
        /// </summary>
        private static List<IPEndPoint> GetBroadcastEndpoints(int port)
        {
            var list = new List<IPEndPoint> { new IPEndPoint(IPAddress.Broadcast, port) };
            var seen = new HashSet<string>(StringComparer.Ordinal) { "255.255.255.255" };

            try
            {
                var hostNames = NetworkInformation.GetHostNames();
                foreach (var hn in hostNames)
                {
                    if (hn.Type != HostNameType.Ipv4 || hn.IPInformation == null) continue;
                    if (!IPAddress.TryParse(hn.CanonicalName, out var ip)) continue;
                    if (IPAddress.IsLoopback(ip)) continue;

                    byte[] ipBytes = ip.GetAddressBytes();
                    if (ipBytes.Length != 4) continue;

                    byte? prefixLen = hn.IPInformation.PrefixLength;
                    uint mask = (prefixLen.HasValue && prefixLen.Value > 0 && prefixLen.Value <= 32)
                        ? (~0u << (32 - prefixLen.Value))
                        : 0xFFFFFF00u;

                    uint ipUint = ((uint)ipBytes[0] << 24) | ((uint)ipBytes[1] << 16) | ((uint)ipBytes[2] << 8) | ipBytes[3];
                    uint bcastUint = ipUint | ~mask;
                    var bcastBytes = new byte[]
                    {
                        (byte)(bcastUint >> 24),
                        (byte)(bcastUint >> 16),
                        (byte)(bcastUint >> 8),
                        (byte)(bcastUint)
                    };
                    var bcastIp = new IPAddress(bcastBytes);
                    string key = bcastIp.ToString();
                    if (seen.Add(key))
                        list.Add(new IPEndPoint(bcastIp, port));
                }
            }
            catch (Exception ex)
            {
                Log.Dbg("CompanionRelay.Discovery: subnet broadcast enumeration skipped: {Msg}", ex.Message);
            }

            return list;
        }
    }
}
