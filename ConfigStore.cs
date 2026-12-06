using System.Text.Json;

namespace GameCrossSave;

public sealed class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _dataDir;
    private readonly string _configPath;
    private readonly string _syncStatePath;
    private readonly string _historyPath;
    private readonly object _lock = new();
    private AppConfig _config;
    private SyncStateStore _syncState;
    private List<SyncHistoryEntry> _history;

    public ConfigStore(RuntimeOptions options)
    {
        _dataDir = Path.GetFullPath(options.DataDir);
        Directory.CreateDirectory(_dataDir);
        _configPath = Path.Combine(_dataDir, "config.json");
        _syncStatePath = Path.Combine(_dataDir, "sync_state.json");
        _historyPath = Path.Combine(_dataDir, "sync_history.json");

        _config = LoadConfigFromDisk();
        var changed = false;

        if (string.IsNullOrWhiteSpace(_config.DeviceId))
        {
            _config.DeviceId = Guid.NewGuid().ToString("N");
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(_config.DeviceName))
        {
            _config.DeviceName = Environment.MachineName;
            changed = true;
        }

        if (_config.Port <= 0)
        {
            _config.Port = 19527;
            changed = true;
        }

        if (_config.UdpPort <= 0)
        {
            _config.UdpPort = 19528;
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(_config.PairCode))
        {
            _config.PairCode = "195270";
            changed = true;
        }

        if (_config.MaxBackupsPerGame <= 0)
        {
            _config.MaxBackupsPerGame = 30;
            changed = true;
        }

        if (options.PortOverride is > 0 and <= 65535 && _config.Port != options.PortOverride.Value)
        {
            _config.Port = options.PortOverride.Value;
            changed = true;
        }

        if (options.UdpPortOverride is > 0 and <= 65535 && _config.UdpPort != options.UdpPortOverride.Value)
        {
            _config.UdpPort = options.UdpPortOverride.Value;
            changed = true;
        }

        foreach (var game in _config.Games)
        {
            if (string.IsNullOrWhiteSpace(game.SyncKey))
            {
                game.SyncKey = Guid.NewGuid().ToString("N");
                changed = true;
            }
        }

        if (changed || !File.Exists(_configPath))
        {
            SaveJsonAtomic(_configPath, _config);
        }

        _syncState = LoadSyncStateFromDisk();
        _history = LoadHistoryFromDisk();
    }

    public string DataDir => _dataDir;
    public string BackupsRootDir
    {
        get
        {
            string? custom;
            lock (_lock)
            {
                custom = _config.CustomBackupDir;
            }
            if (!string.IsNullOrWhiteSpace(custom))
            {
                return PathHelper.ExpandPath(custom);
            }
            return Path.Combine(_dataDir, "backups");
        }
    }
    public string CoversRootDir => Path.Combine(_dataDir, "covers");
    public string StagingRootDir => Path.Combine(_dataDir, ".staging");

    public AppConfig GetConfigSnapshot()
    {
        lock (_lock)
        {
            var json = JsonSerializer.Serialize(_config, JsonOptions);
            return JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? new AppConfig();
        }
    }

    public AppConfig UpdateSettings(string? deviceName, string? pairCode, int? maxBackupsPerGame, string? customBackupDir = null)
    {
        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(deviceName))
            {
                _config.DeviceName = deviceName.Trim();
            }

            if (!string.IsNullOrWhiteSpace(pairCode))
            {
                _config.PairCode = pairCode.Trim();
            }

            if (maxBackupsPerGame is >= 1 and <= 500)
            {
                _config.MaxBackupsPerGame = maxBackupsPerGame.Value;
            }

            if (customBackupDir is not null)
            {
                var trimmedDir = customBackupDir.Trim();
                if (!string.IsNullOrEmpty(trimmedDir))
                {
                    _ = PathHelper.ExpandPath(trimmedDir);
                }
                _config.CustomBackupDir = trimmedDir;
            }

            SaveJsonAtomic(_configPath, _config);
            return CloneConfig(_config);
        }
    }

    public void AcknowledgeNotice()
    {
        lock (_lock)
        {
            if (!_config.NoticeAcknowledged)
            {
                _config.NoticeAcknowledged = true;
                SaveJsonAtomic(_configPath, _config);
            }
        }
    }

    public List<GameEntry> GetGames()
    {
        lock (_lock)
        {
            return _config.Games.Select(CloneGame).ToList();
        }
    }

    public GameEntry? FindGameById(string id)
    {
        lock (_lock)
        {
            var found = _config.Games.FirstOrDefault(g => g.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            return found is null ? null : CloneGame(found);
        }
    }

    public GameEntry? FindGameByName(string name)
    {
        var key = name.Trim();
        lock (_lock)
        {
            var found = _config.Games.FirstOrDefault(g => g.Name.Trim().Equals(key, StringComparison.OrdinalIgnoreCase));
            return found is null ? null : CloneGame(found);
        }
    }

    public GameEntry? FindGameBySyncKey(string? syncKey)
    {
        if (string.IsNullOrWhiteSpace(syncKey))
        {
            return null;
        }

        var key = syncKey.Trim();
        lock (_lock)
        {
            var found = _config.Games.FirstOrDefault(g =>
                !string.IsNullOrWhiteSpace(g.SyncKey) &&
                g.SyncKey.Trim().Equals(key, StringComparison.OrdinalIgnoreCase));
            return found is null ? null : CloneGame(found);
        }
    }

    public GameEntry? FindGameBySyncKeyOrName(string? syncKey, string? name)
    {
        if (!string.IsNullOrWhiteSpace(syncKey))
        {
            var bySync = FindGameBySyncKey(syncKey);
            if (bySync is not null)
            {
                return bySync;
            }
        }

        return string.IsNullOrWhiteSpace(name) ? null : FindGameByName(name);
    }

    public GameEntry SetGameSyncKey(string id, string newSyncKey)
    {
        var trimmed = newSyncKey?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new InvalidOperationException("配对标识不能为空");
        }

        lock (_lock)
        {
            var existing = _config.Games.FirstOrDefault(g => g.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                ?? throw new KeyNotFoundException("未找到指定的游戏配置");

            var dup = _config.Games.FirstOrDefault(g =>
                !g.Id.Equals(id, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(g.SyncKey) &&
                g.SyncKey.Trim().Equals(trimmed, StringComparison.OrdinalIgnoreCase));
            if (dup is not null)
            {
                throw new InvalidOperationException($"本机已有游戏「{dup.Name}」绑定了相同的配对标识");
            }

            existing.SyncKey = trimmed;
            SaveJsonAtomic(_configPath, _config);
            return CloneGame(existing);
        }
    }

    public GameEntry AddGame(GameEntry input)
    {
        lock (_lock)
        {
            var trimmedName = input.Name.Trim();
            if (string.IsNullOrWhiteSpace(trimmedName))
            {
                throw new InvalidOperationException("游戏名称不能为空");
            }

            if (string.IsNullOrWhiteSpace(input.Path))
            {
                throw new InvalidOperationException("存档路径不能为空");
            }

            if (_config.Games.Any(g => g.Name.Trim().Equals(trimmedName, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"已存在同名游戏「{trimmedName}」");
            }

            var syncKey = string.IsNullOrWhiteSpace(input.SyncKey) ? Guid.NewGuid().ToString("N") : input.SyncKey.Trim();
            var dupSync = _config.Games.FirstOrDefault(g =>
                !string.IsNullOrWhiteSpace(g.SyncKey) &&
                g.SyncKey.Trim().Equals(syncKey, StringComparison.OrdinalIgnoreCase));
            if (dupSync is not null)
            {
                throw new InvalidOperationException($"本机已有游戏「{dupSync.Name}」绑定了相同的配对标识");
            }

            var mode = NormalizeMode(input.Mode);
            var entry = new GameEntry
            {
                Id = string.IsNullOrWhiteSpace(input.Id) ? Guid.NewGuid().ToString("N") : input.Id.Trim(),
                SyncKey = syncKey,
                Name = trimmedName,
                Mode = mode,
                Path = input.Path.Trim(),
                IncludePatterns = NormalizeIncludes(input.IncludePatterns),
                ExcludePatterns = NormalizeExcludes(input.ExcludePatterns),
                ProcessName = input.ProcessName?.Trim() ?? string.Empty
            };

            _config.Games.Add(entry);
            SaveJsonAtomic(_configPath, _config);
            return CloneGame(entry);
        }
    }

    public GameEntry UpdateGame(string id, GameEntry input)
    {
        lock (_lock)
        {
            var existing = _config.Games.FirstOrDefault(g => g.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                ?? throw new KeyNotFoundException("未找到指定的游戏配置");

            var trimmedName = input.Name.Trim();
            if (string.IsNullOrWhiteSpace(trimmedName))
            {
                throw new InvalidOperationException("游戏名称不能为空");
            }

            if (string.IsNullOrWhiteSpace(input.Path))
            {
                throw new InvalidOperationException("存档路径不能为空");
            }

            if (_config.Games.Any(g => !g.Id.Equals(id, StringComparison.OrdinalIgnoreCase) &&
                                       g.Name.Trim().Equals(trimmedName, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"已存在同名游戏「{trimmedName}」");
            }

            existing.Name = trimmedName;
            existing.Mode = NormalizeMode(input.Mode);
            existing.Path = input.Path.Trim();
            existing.IncludePatterns = NormalizeIncludes(input.IncludePatterns);
            existing.ExcludePatterns = NormalizeExcludes(input.ExcludePatterns);
            existing.ProcessName = input.ProcessName?.Trim() ?? string.Empty;

            SaveJsonAtomic(_configPath, _config);
            return CloneGame(existing);
        }
    }

    public GameEntry SetGameCover(string id, string coverFile, string coverHash)
    {
        lock (_lock)
        {
            var existing = _config.Games.FirstOrDefault(g => g.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                ?? throw new KeyNotFoundException("未找到指定的游戏配置");

            existing.CoverFile = coverFile;
            existing.CoverHash = coverHash;
            SaveJsonAtomic(_configPath, _config);
            return CloneGame(existing);
        }
    }

    public bool DeleteGame(string id)
    {
        lock (_lock)
        {
            var removed = _config.Games.RemoveAll(g => g.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                SaveJsonAtomic(_configPath, _config);
                return true;
            }
            return false;
        }
    }

    public List<string> AddManualPeer(string hostPort)
    {
        var normalized = NormalizeHostPort(hostPort);
        lock (_lock)
        {
            if (!_config.ManualPeers.Any(p => p.Equals(normalized, StringComparison.OrdinalIgnoreCase)))
            {
                _config.ManualPeers.Add(normalized);
                SaveJsonAtomic(_configPath, _config);
            }
            return _config.ManualPeers.ToList();
        }
    }

    public List<string> RemoveManualPeer(string hostPort)
    {
        var normalized = NormalizeHostPort(hostPort);
        lock (_lock)
        {
            _config.ManualPeers.RemoveAll(p =>
                p.Equals(hostPort.Trim(), StringComparison.OrdinalIgnoreCase) ||
                p.Equals(normalized, StringComparison.OrdinalIgnoreCase));
            SaveJsonAtomic(_configPath, _config);
            return _config.ManualPeers.ToList();
        }
    }

    public SyncRecord? GetSyncRecord(string gameName, string peerDeviceId, string? syncKey = null)
    {
        lock (_lock)
        {
            SyncRecord? rec = null;
            if (!string.IsNullOrWhiteSpace(syncKey))
            {
                var syncStateKey = SyncStateStore.MakeKey(syncKey, peerDeviceId);
                _syncState.Records.TryGetValue(syncStateKey, out rec);
            }

            if (rec is null && !string.IsNullOrWhiteSpace(gameName))
            {
                var nameKey = SyncStateStore.MakeKey(gameName, peerDeviceId);
                _syncState.Records.TryGetValue(nameKey, out rec);
            }

            if (rec is not null)
            {
                return new SyncRecord
                {
                    LastSyncedHash = rec.LastSyncedHash,
                    LastSyncedAtUtc = rec.LastSyncedAtUtc,
                    LastDirection = rec.LastDirection
                };
            }
            return null;
        }
    }

    public void SetSyncRecord(string gameName, string peerDeviceId, string contentHash, string direction, string? syncKey = null)
    {
        if (string.IsNullOrWhiteSpace(peerDeviceId))
        {
            return;
        }

        var idPart = !string.IsNullOrWhiteSpace(syncKey) ? syncKey : gameName;
        var key = SyncStateStore.MakeKey(idPart, peerDeviceId);
        lock (_lock)
        {
            _syncState.Records[key] = new SyncRecord
            {
                LastSyncedHash = contentHash,
                LastSyncedAtUtc = DateTime.UtcNow,
                LastDirection = direction
            };
            SaveJsonAtomic(_syncStatePath, _syncState);
        }
    }

    public List<SyncHistoryEntry> GetHistory()
    {
        lock (_lock)
        {
            return _history.Select(CloneHistory).ToList();
        }
    }

    public void AddHistoryEntry(SyncHistoryEntry entry)
    {
        lock (_lock)
        {
            var item = CloneHistory(entry);
            if (item.TimestampUtc == default)
            {
                item.TimestampUtc = DateTime.UtcNow;
            }

            _history.Insert(0, item);
            if (_history.Count > 50)
            {
                _history.RemoveRange(50, _history.Count - 50);
            }

            SaveJsonAtomic(_historyPath, _history);
        }
    }

    public void ClearHistory()
    {
        lock (_lock)
        {
            _history.Clear();
            SaveJsonAtomic(_historyPath, _history);
        }
    }

    public static string NormalizeHostPort(string input)
    {
        var trimmed = input.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new InvalidOperationException("设备地址不能为空");
        }

        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed["http://".Length..];
        }
        else if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed["https://".Length..];
        }

        trimmed = trimmed.TrimEnd('/');
        if (!trimmed.Contains(':'))
        {
            return $"{trimmed}:19527";
        }

        return trimmed;
    }

    private static string NormalizeMode(string? mode) =>
        string.Equals(mode?.Trim(), "file", StringComparison.OrdinalIgnoreCase) ? "file" : "folder";

    private static List<string> NormalizeIncludes(List<string>? patterns) =>
        patterns is null
            ? []
            : patterns.Select(p => p.Trim()).Where(p => !string.IsNullOrEmpty(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static List<string> NormalizeExcludes(List<string>? patterns) =>
        patterns is null
            ? ["*.tmp", "*.log", "*.bak", "Thumbs.db", "desktop.ini"]
            : patterns.Select(p => p.Trim()).Where(p => !string.IsNullOrEmpty(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private AppConfig LoadConfigFromDisk()
    {
        if (!File.Exists(_configPath))
        {
            return new AppConfig();
        }

        try
        {
            var json = File.ReadAllText(_configPath);
            return JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? new AppConfig();
        }
        catch
        {
            return new AppConfig();
        }
    }

    private SyncStateStore LoadSyncStateFromDisk()
    {
        if (!File.Exists(_syncStatePath))
        {
            return new SyncStateStore();
        }

        try
        {
            var json = File.ReadAllText(_syncStatePath);
            var loaded = JsonSerializer.Deserialize<SyncStateStore>(json, JsonOptions) ?? new SyncStateStore();
            loaded.Records = new Dictionary<string, SyncRecord>(loaded.Records, StringComparer.OrdinalIgnoreCase);
            return loaded;
        }
        catch
        {
            return new SyncStateStore();
        }
    }

    private List<SyncHistoryEntry> LoadHistoryFromDisk()
    {
        if (!File.Exists(_historyPath))
        {
            return [];
        }

        try
        {
            var json = File.ReadAllText(_historyPath);
            return JsonSerializer.Deserialize<List<SyncHistoryEntry>>(json, JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static SyncHistoryEntry CloneHistory(SyncHistoryEntry src) => new()
    {
        TimestampUtc = src.TimestampUtc,
        GameName = src.GameName,
        Action = src.Action,
        PeerName = src.PeerName,
        Success = src.Success,
        Message = src.Message,
        BackupFile = src.BackupFile
    };

    private static AppConfig CloneConfig(AppConfig src) => new()
    {
        DeviceId = src.DeviceId,
        DeviceName = src.DeviceName,
        Port = src.Port,
        UdpPort = src.UdpPort,
        PairCode = src.PairCode,
        MaxBackupsPerGame = src.MaxBackupsPerGame,
        NoticeAcknowledged = src.NoticeAcknowledged,
        CustomBackupDir = src.CustomBackupDir,
        Games = src.Games.Select(CloneGame).ToList(),
        ManualPeers = src.ManualPeers.ToList()
    };

    private static GameEntry CloneGame(GameEntry src) => new()
    {
        Id = src.Id,
        SyncKey = src.SyncKey,
        Name = src.Name,
        Mode = src.Mode,
        Path = src.Path,
        IncludePatterns = src.IncludePatterns?.ToList() ?? [],
        ExcludePatterns = src.ExcludePatterns?.ToList() ?? [],
        ProcessName = src.ProcessName,
        CoverFile = src.CoverFile,
        CoverHash = src.CoverHash
    };

    private static void SaveJsonAtomic<T>(string targetPath, T value)
    {
        var dir = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(dir);
        var tempPath = targetPath + ".tmp";
        var json = JsonSerializer.Serialize(value, JsonOptions);
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, targetPath, overwrite: true);
    }
}
