using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// Lightweight UDP LAN discovery responder (port 8767) so the Android companion's PC Switcher
/// can find running PhoneBox hosts on the local network automatically.
/// Only responds with public metadata (host name, TLS fingerprint, LAN port) — never tokens or secrets.
/// </summary>
public sealed class LanDiscoveryService(ConfigStore config, string fingerprint, ILogger<LanDiscoveryService> log) : BackgroundService
{
    public const int DiscoveryPort = 8767;
    private const string ProbePrefix = "PHONEBOX_DISCOVER";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        UdpClient? udp = null;
        try
        {
            udp = new UdpClient();
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
        }
        catch (Exception ex)
        {
            log.LogDebug("LAN discovery UDP port {Port} unavailable: {Msg}", DiscoveryPort, ex.Message);
            udp?.Dispose();
            return;
        }

        using (udp)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var result = await udp.ReceiveAsync(stoppingToken);
                    var cfg = config.Get().Lan;
                    if (!cfg.Enabled) continue;

                    var text = Encoding.UTF8.GetString(result.Buffer);
                    if (!text.StartsWith(ProbePrefix, StringComparison.Ordinal)) continue;

                    var reply = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        app = "phonebox",
                        id = fingerprint,
                        name = Environment.MachineName,
                        port = cfg.Port,
                    });
                    await udp.SendAsync(reply, result.RemoteEndPoint, stoppingToken);
                }
                catch (OperationCanceledException) { break; }
                catch { }
            }
        }
    }
}
