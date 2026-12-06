using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace GameCrossSave;

public sealed class DiscoveryService : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ConfigStore _configStore;
    private readonly RuntimeOptions _options;
    private readonly ConcurrentDictionary<string, PeerInfo> _discoveredPeers = new(StringComparer.OrdinalIgnoreCase);

    public DiscoveryService(ConfigStore configStore, RuntimeOptions options)
    {
        _configStore = configStore;
        _options = options;
    }

    public List<PeerInfo> GetDiscoveredPeers()
    {
        var now = DateTime.UtcNow;
        var list = new List<PeerInfo>();
        foreach (var kv in _discoveredPeers)
        {
            if ((now - kv.Value.LastSeenUtc).TotalSeconds <= 10)
            {
                list.Add(kv.Value);
            }
            else
            {
                _discoveredPeers.TryRemove(kv.Key, out _);
            }
        }
        return list.OrderBy(p => p.DeviceName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static List<string> GetLocalLanIps()
    {
        var ips = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                var props = ni.GetIPProperties();
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                    {
                        ips.Add(ua.Address.ToString());
                    }
                }
            }
        }
        catch
        {
        }

        return ips.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var cfg = _configStore.GetConfigSnapshot();
        var udpPort = cfg.UdpPort > 0 ? cfg.UdpPort : 19528;

        var listenTask = ListenLoopAsync(udpPort, stoppingToken);
        var broadcastTask = BroadcastLoopAsync(udpPort, stoppingToken);

        await Task.WhenAll(listenTask, broadcastTask);
    }

    private async Task ListenLoopAsync(int udpPort, CancellationToken ct)
    {
        UdpClient? listener = null;
        try
        {
            listener = new UdpClient();
            listener.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            listener.Client.Bind(new IPEndPoint(IPAddress.Any, udpPort));
        }
        catch
        {
            listener?.Dispose();
            return;
        }

        using (listener)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var result = await listener.ReceiveAsync(ct);
                    var json = Encoding.UTF8.GetString(result.Buffer);
                    var beacon = JsonSerializer.Deserialize<PeerBeacon>(json, JsonOptions);
                    if (beacon is null ||
                        !string.Equals(beacon.Type, "gamecrosssave-beacon", StringComparison.OrdinalIgnoreCase) ||
                        string.IsNullOrWhiteSpace(beacon.DeviceId))
                    {
                        continue;
                    }

                    var localCfg = _configStore.GetConfigSnapshot();
                    if (beacon.DeviceId.Equals(localCfg.DeviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var ip = result.RemoteEndPoint.Address;
                    if (ip.IsIPv4MappedToIPv6)
                    {
                        ip = ip.MapToIPv4();
                    }

                    var remoteVer = string.IsNullOrWhiteSpace(beacon.AppVersion) ? "unknown" : beacon.AppVersion.Trim();
                    var peer = new PeerInfo
                    {
                        DeviceId = beacon.DeviceId,
                        DeviceName = string.IsNullOrWhiteSpace(beacon.DeviceName) ? ip.ToString() : beacon.DeviceName,
                        Host = ip.ToString(),
                        Port = beacon.Port > 0 ? beacon.Port : 19527,
                        IsManual = false,
                        Online = true,
                        LastSeenUtc = DateTime.UtcNow,
                        AppVersion = remoteVer,
                        VersionCompatible = string.Equals(remoteVer, _options.EffectiveVersion, StringComparison.OrdinalIgnoreCase)
                    };

                    _discoveredPeers[beacon.DeviceId] = peer;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    await Task.Delay(500, ct).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task BroadcastLoopAsync(int udpPort, CancellationToken ct)
    {
        using var sender = new UdpClient();
        sender.EnableBroadcast = true;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var cfg = _configStore.GetConfigSnapshot();
                var beacon = new PeerBeacon
                {
                    Type = "gamecrosssave-beacon",
                    DeviceId = cfg.DeviceId,
                    DeviceName = cfg.DeviceName,
                    Port = cfg.Port,
                    AppVersion = _options.EffectiveVersion
                };

                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(beacon, JsonOptions));
                foreach (var targetIp in GetBroadcastTargets())
                {
                    try
                    {
                        await sender.SendAsync(bytes, bytes.Length, new IPEndPoint(targetIp, udpPort));
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }

            try
            {
                await Task.Delay(2500, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static List<IPAddress> GetBroadcastTargets()
    {
        var targets = new HashSet<IPAddress> { IPAddress.Broadcast };
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask is null)
                    {
                        continue;
                    }

                    var ipBytes = ua.Address.GetAddressBytes();
                    var maskBytes = ua.IPv4Mask.GetAddressBytes();
                    var broadcastBytes = new byte[4];
                    for (var i = 0; i < 4; i++)
                    {
                        broadcastBytes[i] = (byte)(ipBytes[i] | ~maskBytes[i]);
                    }
                    targets.Add(new IPAddress(broadcastBytes));
                }
            }
        }
        catch
        {
        }

        return targets.ToList();
    }
}
