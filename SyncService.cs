using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace GameCrossSave;

public sealed class SyncService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ConfigStore _configStore;
    private readonly SnapshotService _snapshotService;
    private readonly BackupService _backupService;
    private readonly ArchiveService _archiveService;
    private readonly DiscoveryService _discoveryService;
    private readonly CoverService _coverService;
    private readonly HttpClient _metaClient;
    private readonly HttpClient _transferClient;

    public SyncService(
        ConfigStore configStore,
        SnapshotService snapshotService,
        BackupService backupService,
        ArchiveService archiveService,
        DiscoveryService discoveryService,
        CoverService coverService)
    {
        _configStore = configStore;
        _snapshotService = snapshotService;
        _backupService = backupService;
        _archiveService = archiveService;
        _discoveryService = discoveryService;
        _coverService = coverService;

        var directHandler = new HttpClientHandler { UseProxy = false };
        _metaClient = new HttpClient(directHandler) { Timeout = TimeSpan.FromSeconds(10) };
        _transferClient = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromMinutes(5) };
    }

    public async Task<List<PeerInfo>> GetPeersAsync(CancellationToken ct = default)
    {
        var cfg = _configStore.GetConfigSnapshot();
        var discovered = _discoveryService.GetDiscoveredPeers();
        var merged = new Dictionary<string, PeerInfo>(StringComparer.OrdinalIgnoreCase);

        foreach (var p in discovered)
        {
            merged[$"{p.Host}:{p.Port}"] = p;
        }

        var probeTasks = cfg.ManualPeers.Select(async entry =>
        {
            var normalized = ConfigStore.NormalizeHostPort(entry);
            var (host, port) = ParseHostPort(normalized, 19527);
            if (merged.TryGetValue($"{host}:{port}", out var existing))
            {
                existing.IsManual = true;
                return;
            }

            var probed = await ProbePeerAsync(host, port, ct);
            probed.IsManual = true;
            lock (merged)
            {
                if (!string.IsNullOrWhiteSpace(probed.DeviceId))
                {
                    var dup = merged.Values.FirstOrDefault(p =>
                        !string.IsNullOrWhiteSpace(p.DeviceId) &&
                        p.DeviceId.Equals(probed.DeviceId, StringComparison.OrdinalIgnoreCase));
                    if (dup is not null)
                    {
                        dup.IsManual = true;
                        return;
                    }
                }
                merged[$"{host}:{port}"] = probed;
            }
        });

        await Task.WhenAll(probeTasks);

        return merged.Values
            .OrderByDescending(p => p.Online)
            .ThenBy(p => p.DeviceName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<PeerInfo> ProbePeerAsync(string host, int port, CancellationToken ct = default)
    {
        var url = $"http://{host}:{port}/api/peer/ping";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await _metaClient.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return new PeerInfo
                {
                    DeviceName = $"{host}:{port}",
                    Host = host,
                    Port = port,
                    Online = false,
                    Error = $"HTTP {(int)resp.StatusCode}"
                };
            }

            var ping = await resp.Content.ReadFromJsonAsync<PeerOverviewDto>(JsonOptions, ct);
            return new PeerInfo
            {
                DeviceId = ping?.DeviceId ?? string.Empty,
                DeviceName = string.IsNullOrWhiteSpace(ping?.DeviceName) ? $"{host}:{port}" : ping.DeviceName,
                Host = host,
                Port = port,
                Online = true,
                LastSeenUtc = DateTime.UtcNow,
                AppVersion = ping?.AppVersion ?? "1.0.0"
            };
        }
        catch (Exception ex)
        {
            return new PeerInfo
            {
                DeviceName = $"{host}:{port}",
                Host = host,
                Port = port,
                Online = false,
                Error = ex.Message
            };
        }
    }

    public async Task<CompareResponse> CompareWithPeerAsync(string host, int port, CancellationToken ct = default)
    {
        var (overview, rttMs, clockOffsetSec) = await FetchPeerOverviewAsync(host, port, ct);
        var localGames = _configStore.GetGames();
        var localByName = localGames.ToDictionary(g => g.Name.Trim(), StringComparer.OrdinalIgnoreCase);
        var remoteByName = overview.Games.ToDictionary(g => g.Name.Trim(), StringComparer.OrdinalIgnoreCase);

        var allNames = localByName.Keys
            .Union(remoteByName.Keys, StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var items = new List<CompareItem>();
        foreach (var name in allNames)
        {
            localByName.TryGetValue(name, out var localGame);
            remoteByName.TryGetValue(name, out var remoteGame);

            if (localGame is null && remoteGame is not null)
            {
                items.Add(new CompareItem
                {
                    GameName = remoteGame.Name,
                    RemotePath = remoteGame.RawPath,
                    RemoteMode = remoteGame.Mode,
                    RemoteSnapshot = remoteGame.Snapshot,
                    Status = "remote_only_config",
                    Reason = "对方已配置此游戏，点击右侧即可导入到本机",
                    SuggestedAction = "import",
                    RemoteCoverHash = remoteGame.HasCover ? remoteGame.CoverHash : string.Empty
                });
                continue;
            }

            if (localGame is not null && remoteGame is null)
            {
                var localSnapOnly = _snapshotService.CaptureSnapshot(localGame);
                items.Add(new CompareItem
                {
                    GameName = localGame.Name,
                    LocalGameId = localGame.Id,
                    LocalPath = localGame.Path,
                    LocalMode = localGame.Mode,
                    LocalSnapshot = localSnapOnly,
                    Status = "local_only_config",
                    Reason = "对方尚未配置此游戏，请在对方设备点「从对方导入游戏配置」",
                    SuggestedAction = "none",
                    LocalCoverHash = _coverService.GetCoverFile(localGame) is not null ? localGame.CoverHash : string.Empty
                });
                continue;
            }

            var localSnap = _snapshotService.CaptureSnapshot(localGame!);
            var remoteSnap = remoteGame!.Snapshot;
            var record = _configStore.GetSyncRecord(localGame!.Name, overview.DeviceId);

            var (status, reason, suggested) = EvaluateStatus(localSnap, remoteSnap, record, clockOffsetSec);
            items.Add(new CompareItem
            {
                GameName = localGame.Name,
                LocalGameId = localGame.Id,
                LocalPath = localGame.Path,
                LocalMode = localGame.Mode,
                RemotePath = remoteGame.RawPath,
                RemoteMode = remoteGame.Mode,
                LocalSnapshot = localSnap,
                RemoteSnapshot = remoteSnap,
                Status = status,
                Reason = reason,
                SuggestedAction = suggested,
                LastSyncedAtUtc = record?.LastSyncedAtUtc,
                LocalCoverHash = _coverService.GetCoverFile(localGame) is not null ? localGame.CoverHash : string.Empty,
                RemoteCoverHash = remoteGame.HasCover ? remoteGame.CoverHash : string.Empty
            });
        }

        return new CompareResponse
        {
            PeerDeviceId = overview.DeviceId,
            PeerDeviceName = overview.DeviceName,
            PeerHost = host,
            PeerPort = port,
            ClockOffsetSeconds = Math.Round(clockOffsetSec, 2),
            RoundTripMs = rttMs,
            Items = items
        };
    }

    public async Task<SyncActionResult> PushGameAsync(string host, int port, string gameName, CancellationToken ct = default)
    {
        var localGame = _configStore.FindGameByName(gameName)
            ?? throw new KeyNotFoundException($"本地未配置游戏「{gameName}」");

        var cfg = _configStore.GetConfigSnapshot();
        var tempZip = await _archiveService.PackGameToTempZipAsync(localGame, cfg, ct);
        try
        {
            var localSnap = _snapshotService.CaptureSnapshot(localGame);
            var url = $"http://{host}:{port}/api/peer/games/{Uri.EscapeDataString(localGame.Name)}/upload";

            await using var fs = new FileStream(tempZip, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var content = new StreamContent(fs);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");

            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
            req.Headers.Add("X-Sync-Token", cfg.PairCode);
            req.Headers.Add("X-Device-Id", cfg.DeviceId);

            using var resp = await _transferClient.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var errMsg = await ReadErrorMessageAsync(resp, ct);
                throw new InvalidOperationException(errMsg);
            }

            var payload = await resp.Content.ReadFromJsonAsync<UploadAckDto>(JsonOptions, ct);
            if (!string.IsNullOrWhiteSpace(payload?.DeviceId))
            {
                _configStore.SetSyncRecord(localGame.Name, payload.DeviceId, localSnap.ContentHash, "push");
            }

            return new SyncActionResult
            {
                GameName = localGame.Name,
                Action = "push",
                Success = true,
                Message = "已推送到对方（对方旧存档已自动备份）",
                ContentHash = localSnap.ContentHash
            };
        }
        finally
        {
            try
            {
                if (File.Exists(tempZip))
                {
                    File.Delete(tempZip);
                }
            }
            catch
            {
            }
        }
    }

    public async Task<SyncActionResult> PullGameAsync(string host, int port, string gameName, CancellationToken ct = default)
    {
        var localGame = _configStore.FindGameByName(gameName)
            ?? throw new KeyNotFoundException($"本地未配置游戏「{gameName}」");

        var cfg = _configStore.GetConfigSnapshot();
        var url = $"http://{host}:{port}/api/peer/games/{Uri.EscapeDataString(localGame.Name)}/download";

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("X-Sync-Token", cfg.PairCode);
        req.Headers.Add("X-Device-Id", cfg.DeviceId);

        using var resp = await _transferClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var errMsg = await ReadErrorMessageAsync(resp, ct);
            throw new InvalidOperationException(errMsg);
        }

        var peerDeviceId = resp.Headers.TryGetValues("X-Device-Id", out var ids) ? ids.FirstOrDefault() ?? string.Empty : string.Empty;
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);

        var manifest = await _archiveService.ApplyArchiveAsync(localGame, stream, "pre_pull", _backupService, _snapshotService, ct);
        var effectivePeerId = !string.IsNullOrWhiteSpace(peerDeviceId) ? peerDeviceId : manifest.SourceDeviceId;
        if (!string.IsNullOrWhiteSpace(effectivePeerId))
        {
            _configStore.SetSyncRecord(localGame.Name, effectivePeerId, manifest.ContentHash, "pull");
        }

        // Notify peer so it also updates its sync_state baseline for future conflict detection.
        try
        {
            var ackUrl = $"http://{host}:{port}/api/peer/games/{Uri.EscapeDataString(localGame.Name)}/ack-sync";
            using var ackReq = new HttpRequestMessage(HttpMethod.Post, ackUrl)
            {
                Content = JsonContent.Create(new AckSyncRequest
                {
                    DeviceId = cfg.DeviceId,
                    ContentHash = manifest.ContentHash,
                    Direction = "remote_pulled"
                }, options: JsonOptions)
            };
            ackReq.Headers.Add("X-Sync-Token", cfg.PairCode);
            using var _ = await _metaClient.SendAsync(ackReq, ct);
        }
        catch
        {
        }

        return new SyncActionResult
        {
            GameName = localGame.Name,
            Action = "pull",
            Success = true,
            Message = "已拉取到本机（本机旧存档已自动备份）",
            ContentHash = manifest.ContentHash
        };
    }

    public async Task<SyncAllResponse> SyncAllAsync(string host, int port, CancellationToken ct = default)
    {
        var compare = await CompareWithPeerAsync(host, port, ct);
        var response = new SyncAllResponse();

        foreach (var item in compare.Items)
        {
            if (item.Status is "synced" or "both_empty" or "local_only_config" or "remote_only_config")
            {
                continue;
            }

            if (item.Status == "conflict")
            {
                response.SkippedConflictCount++;
                response.Results.Add(new SyncActionResult
                {
                    GameName = item.GameName,
                    Action = "skip_conflict",
                    Success = false,
                    Message = "存在双向修改冲突，已自动跳过，请手动选择覆盖方向"
                });
                continue;
            }

            try
            {
                if (item.Status == "local_newer")
                {
                    var res = await PushGameAsync(host, port, item.GameName, ct);
                    response.PushedCount++;
                    response.Results.Add(res);
                }
                else if (item.Status == "remote_newer")
                {
                    var res = await PullGameAsync(host, port, item.GameName, ct);
                    response.PulledCount++;
                    response.Results.Add(res);
                }
            }
            catch (Exception ex)
            {
                response.FailedCount++;
                response.Results.Add(new SyncActionResult
                {
                    GameName = item.GameName,
                    Action = item.SuggestedAction,
                    Success = false,
                    Message = ex.Message
                });
            }
        }

        return response;
    }

    public async Task<List<GameEntry>> ImportGamesFromPeerAsync(string host, int port, CancellationToken ct = default)
    {
        var (overview, _, _) = await FetchPeerOverviewAsync(host, port, ct);
        var cfg = _configStore.GetConfigSnapshot();
        var imported = new List<GameEntry>();

        foreach (var rg in overview.Games)
        {
            if (_configStore.FindGameByName(rg.Name) is not null)
            {
                continue;
            }

            var added = _configStore.AddGame(new GameEntry
            {
                Name = rg.Name,
                Mode = rg.Mode,
                Path = rg.RawPath,
                ExcludePatterns = rg.ExcludePatterns.ToList(),
                ProcessName = rg.ProcessName
            });

            if (rg.HasCover)
            {
                try
                {
                    await PullCoverFromPeerAsync(host, port, rg.Name, added.Id, cfg.PairCode, ct);
                }
                catch
                {
                }
            }

            imported.Add(added);
        }

        return imported;
    }

    public async Task<SyncCoversResponse> SyncCoversAsync(string host, int port, CancellationToken ct = default)
    {
        var (overview, _, _) = await FetchPeerOverviewAsync(host, port, ct);
        var cfg = _configStore.GetConfigSnapshot();
        var localByName = _configStore.GetGames().ToDictionary(g => g.Name.Trim(), StringComparer.OrdinalIgnoreCase);
        var remoteByName = overview.Games.ToDictionary(g => g.Name.Trim(), StringComparer.OrdinalIgnoreCase);

        var response = new SyncCoversResponse();
        foreach (var (name, localGame) in localByName)
        {
            if (!remoteByName.TryGetValue(name, out var remoteGame))
            {
                continue;
            }

            var localCover = _coverService.GetCoverFile(localGame);
            var localHasCover = localCover is not null;

            try
            {
                if (localHasCover && (!remoteGame.HasCover ||
                                      !localGame.CoverHash.Equals(remoteGame.CoverHash, StringComparison.OrdinalIgnoreCase)))
                {
                    await PushCoverToPeerAsync(host, port, localGame, localCover!.Value, cfg.PairCode, ct);
                    response.PushedCount++;
                    response.Details.Add($"{localGame.Name}：已推送封面到对方");
                }
                else if (!localHasCover && remoteGame.HasCover)
                {
                    await PullCoverFromPeerAsync(host, port, localGame.Name, localGame.Id, cfg.PairCode, ct);
                    response.PulledCount++;
                    response.Details.Add($"{localGame.Name}：已从对方拉取封面");
                }
                else
                {
                    response.SkippedCount++;
                }
            }
            catch (Exception ex)
            {
                response.FailedCount++;
                response.Details.Add($"{localGame.Name}：{ex.Message}");
            }
        }

        return response;
    }

    private async Task PushCoverToPeerAsync(
        string host,
        int port,
        GameEntry localGame,
        (string FullPath, string MimeType) coverFile,
        string pairCode,
        CancellationToken ct)
    {
        var bytes = await File.ReadAllBytesAsync(coverFile.FullPath, ct);
        var url = $"http://{host}:{port}/api/peer/games/{Uri.EscapeDataString(localGame.Name)}/cover";
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(coverFile.MimeType);

        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        req.Headers.Add("X-Sync-Token", pairCode);

        using var resp = await _metaClient.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var errMsg = await ReadErrorMessageAsync(resp, ct);
            throw new InvalidOperationException(errMsg);
        }
    }

    private async Task PullCoverFromPeerAsync(
        string host,
        int port,
        string gameName,
        string localGameId,
        string pairCode,
        CancellationToken ct)
    {
        var url = $"http://{host}:{port}/api/peer/games/{Uri.EscapeDataString(gameName)}/cover";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("X-Sync-Token", pairCode);

        using var resp = await _metaClient.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var errMsg = await ReadErrorMessageAsync(resp, ct);
            throw new InvalidOperationException(errMsg);
        }

        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        var ext = CoverService.GetExtensionFromContentType(resp.Content.Headers.ContentType?.MediaType);
        _coverService.SaveCoverFromBytes(localGameId, bytes, ext);
    }

    private async Task<(PeerOverviewDto Overview, long RttMs, double ClockOffsetSec)> FetchPeerOverviewAsync(
        string host,
        int port,
        CancellationToken ct)
    {
        var cfg = _configStore.GetConfigSnapshot();
        var url = $"http://{host}:{port}/api/peer/overview";

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("X-Sync-Token", cfg.PairCode);

        var t0 = DateTime.UtcNow;
        using var resp = await _metaClient.SendAsync(req, ct);
        var t1 = DateTime.UtcNow;

        if (!resp.IsSuccessStatusCode)
        {
            var msg = await ReadErrorMessageAsync(resp, ct);
            throw new InvalidOperationException(msg);
        }

        var overview = await resp.Content.ReadFromJsonAsync<PeerOverviewDto>(JsonOptions, ct)
            ?? throw new InvalidDataException("对方返回了空的状态数据");

        var rttMs = (long)(t1 - t0).TotalMilliseconds;
        var midLocalUtc = t0 + TimeSpan.FromMilliseconds(rttMs / 2.0);
        var clockOffset = (overview.UtcNow - midLocalUtc).TotalSeconds;
        return (overview, rttMs, clockOffset);
    }

    private static (string Status, string Reason, string Suggested) EvaluateStatus(
        SaveSnapshot local,
        SaveSnapshot remote,
        SyncRecord? record,
        double clockOffsetSec)
    {
        if (!string.IsNullOrEmpty(local.Error))
        {
            return ("conflict", $"本机读取异常: {local.Error}", "choose");
        }
        if (!string.IsNullOrEmpty(remote.Error))
        {
            return ("conflict", $"对方读取异常: {remote.Error}", "choose");
        }

        var localHas = local.Exists && local.FileCount > 0;
        var remoteHas = remote.Exists && remote.FileCount > 0;

        if (!localHas && !remoteHas)
        {
            return ("both_empty", "两端目录目前都没有存档文件", "none");
        }

        if (localHas && !remoteHas)
        {
            return ("local_newer", "对方尚无存档，可直接推送本机存档", "push");
        }

        if (!localHas && remoteHas)
        {
            return ("remote_newer", "本机尚无存档，可直接拉取对方存档", "pull");
        }

        if (string.Equals(local.ContentHash, remote.ContentHash, StringComparison.OrdinalIgnoreCase))
        {
            return ("synced", "两端存档内容完全一致，无需同步", "none");
        }

        if (record is not null && !string.IsNullOrWhiteSpace(record.LastSyncedHash))
        {
            var localChanged = !string.Equals(local.ContentHash, record.LastSyncedHash, StringComparison.OrdinalIgnoreCase);
            var remoteChanged = !string.Equals(remote.ContentHash, record.LastSyncedHash, StringComparison.OrdinalIgnoreCase);

            if (localChanged && !remoteChanged)
            {
                return ("local_newer", "本机有新进度，建议推送到对方", "push");
            }

            if (!localChanged && remoteChanged)
            {
                return ("remote_newer", "对方有新进度，建议拉取到本机", "pull");
            }

            if (localChanged && remoteChanged)
            {
                return ("conflict", "上次同步后双方都改过存档，请手动选择保留哪一边", "choose");
            }
        }

        // First sync (no baseline hash): compare adjusted latest write timestamps.
        if (local.LatestWriteUtc.HasValue && remote.LatestWriteUtc.HasValue)
        {
            var adjustedRemoteUtc = remote.LatestWriteUtc.Value - TimeSpan.FromSeconds(clockOffsetSec);
            var diffSec = (local.LatestWriteUtc.Value - adjustedRemoteUtc).TotalSeconds;
            if (diffSec > 2.0)
            {
                return ("local_newer", "首次同步：按修改时间判定本机较新，建议推送到对方", "push");
            }
            if (diffSec < -2.0)
            {
                return ("remote_newer", "首次同步：按修改时间判定对方较新，建议拉取到本机", "pull");
            }
        }

        return ("conflict", "首次同步且两端时间相近，请手动确认以哪边为准", "choose");
    }

    private static async Task<string> ReadErrorMessageAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            return "配对码不一致（401），请检查两台设备「设置」中的配对码";
        }

        try
        {
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!string.IsNullOrWhiteSpace(body))
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("error", out var errProp))
                {
                    return errProp.GetString() ?? body;
                }
                return body;
            }
        }
        catch
        {
        }

        return $"请求失败: HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase})";
    }

    public static (string Host, int Port) ParseHostPort(string hostPort, int defaultPort)
    {
        var idx = hostPort.LastIndexOf(':');
        if (idx > 0 && int.TryParse(hostPort[(idx + 1)..], out var parsedPort) && parsedPort > 0 && parsedPort <= 65535)
        {
            return (hostPort[..idx], parsedPort);
        }
        return (hostPort, defaultPort);
    }

    public sealed class UploadAckDto
    {
        public bool Success { get; set; }
        public string DeviceId { get; set; } = string.Empty;
        public string ContentHash { get; set; } = string.Empty;
    }

    public sealed class AckSyncRequest
    {
        public string DeviceId { get; set; } = string.Empty;
        public string ContentHash { get; set; } = string.Empty;
        public string Direction { get; set; } = string.Empty;
    }
}
