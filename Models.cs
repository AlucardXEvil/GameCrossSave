using System.Text.Json.Serialization;

namespace GameCrossSave;

public sealed class AppConfig
{
    public string DeviceId { get; set; } = Guid.NewGuid().ToString("N");
    public string DeviceName { get; set; } = Environment.MachineName;
    public int Port { get; set; } = 19527;
    public int UdpPort { get; set; } = 19528;
    public string PairCode { get; set; } = "195270";
    public int MaxBackupsPerGame { get; set; } = 30;
    public bool NoticeAcknowledged { get; set; }
    public string CustomBackupDir { get; set; } = string.Empty;
    public List<GameEntry> Games { get; set; } = [];
    public List<string> ManualPeers { get; set; } = [];
}

public sealed class GameEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string SyncKey { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string Mode { get; set; } = "folder"; // "folder" or "file"
    public string Path { get; set; } = string.Empty;
    public List<string> IncludePatterns { get; set; } = [];
    public List<string> ExcludePatterns { get; set; } = ["*.tmp", "*.log", "*.bak", "Thumbs.db", "desktop.ini"];
    public string ProcessName { get; set; } = string.Empty;
    public string CoverFile { get; set; } = string.Empty;
    public string CoverHash { get; set; } = string.Empty;
}

public sealed class SyncStateStore
{
    public Dictionary<string, SyncRecord> Records { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public static string MakeKey(string gameName, string peerDeviceId) =>
        $"{gameName.Trim().ToLowerInvariant()}|{peerDeviceId.Trim()}";
}

public sealed class SyncRecord
{
    public string LastSyncedHash { get; set; } = string.Empty;
    public DateTime LastSyncedAtUtc { get; set; }
    public string LastDirection { get; set; } = string.Empty;
}

public sealed class SaveFileEntry
{
    public string RelativePath { get; set; } = string.Empty;
    public long Size { get; set; }
    public DateTime LastWriteUtc { get; set; }
    public string Sha256 { get; set; } = string.Empty;
}

public sealed class SaveSnapshot
{
    public bool Exists { get; set; }
    public string ResolvedPath { get; set; } = string.Empty;
    public string Mode { get; set; } = "folder";
    public int FileCount { get; set; }
    public long TotalBytes { get; set; }
    public DateTime? LatestWriteUtc { get; set; }
    public string ContentHash { get; set; } = string.Empty;
    public List<SaveFileEntry> Files { get; set; } = [];
    public string? Error { get; set; }
}

public sealed class PeerInfo
{
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; }
    public bool IsManual { get; set; }
    public bool Online { get; set; }
    public DateTime LastSeenUtc { get; set; }
    public string AppVersion { get; set; } = RuntimeOptions.AppVersion;
    public bool VersionCompatible { get; set; } = true;
    public string? Error { get; set; }
}

public sealed class PeerBeacon
{
    public string Type { get; set; } = "gamecrosssave-beacon";
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
    public int Port { get; set; }
    public string AppVersion { get; set; } = RuntimeOptions.AppVersion;
}

public sealed class PeerOverviewDto
{
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
    public int Port { get; set; }
    public string AppVersion { get; set; } = RuntimeOptions.AppVersion;
    public DateTime UtcNow { get; set; }
    public List<PeerGameDto> Games { get; set; } = [];
}

public sealed class PeerGameDto
{
    public string Id { get; set; } = string.Empty;
    public string SyncKey { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Mode { get; set; } = "folder";
    public string RawPath { get; set; } = string.Empty;
    public List<string> IncludePatterns { get; set; } = [];
    public List<string> ExcludePatterns { get; set; } = [];
    public string ProcessName { get; set; } = string.Empty;
    public SaveSnapshot Snapshot { get; set; } = new();
    public bool HasCover { get; set; }
    public string CoverHash { get; set; } = string.Empty;
}

public sealed class CompareItem
{
    public string SyncKey { get; set; } = string.Empty;
    public string GameName { get; set; } = string.Empty;
    public string? RemoteGameName { get; set; }
    public string? LocalGameId { get; set; }
    public string? LocalPath { get; set; }
    public string? LocalMode { get; set; }
    public string? RemotePath { get; set; }
    public string? RemoteMode { get; set; }
    public bool RemotePathExistsLocally { get; set; }
    public List<string>? RemoteIncludePatterns { get; set; }
    public List<string>? RemoteExcludePatterns { get; set; }
    public string? RemoteProcessName { get; set; }
    public string? SuggestedLocalGameId { get; set; }
    public string? SuggestedLocalGameName { get; set; }
    public string? SuggestedMatchReason { get; set; }
    public SaveSnapshot? LocalSnapshot { get; set; }
    public SaveSnapshot? RemoteSnapshot { get; set; }
    public string Status { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public string SuggestedAction { get; set; } = "none";
    public DateTime? LastSyncedAtUtc { get; set; }
    public string LocalCoverHash { get; set; } = string.Empty;
    public string RemoteCoverHash { get; set; } = string.Empty;
}

public sealed class PathMatchValidationResult
{
    public bool Matched { get; set; }
    public string Level { get; set; } = "mismatch"; // "exact", "extension", "empty_ready", "remote_empty", "mismatch"
    public string Reason { get; set; } = string.Empty;
    public string ResolvedLocalPath { get; set; } = string.Empty;
    public int LocalFileCount { get; set; }
    public long LocalTotalBytes { get; set; }
    public int RemoteFileCount { get; set; }
    public long RemoteTotalBytes { get; set; }
    public List<string> CommonFiles { get; set; } = [];
    public List<string> CommonExtensions { get; set; } = [];
    public List<string> LocalSampleFiles { get; set; } = [];
    public List<string> RemoteSampleFiles { get; set; } = [];
}

public sealed class CompareResponse
{
    public string PeerDeviceId { get; set; } = string.Empty;
    public string PeerDeviceName { get; set; } = string.Empty;
    public string PeerHost { get; set; } = string.Empty;
    public int PeerPort { get; set; }
    public double ClockOffsetSeconds { get; set; }
    public long RoundTripMs { get; set; }
    public List<CompareItem> Items { get; set; } = [];
}

public sealed class BackupEntry
{
    public string FileName { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
    public string Reason { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public int FileCount { get; set; }
    public string Note { get; set; } = string.Empty;
}

public sealed class ArchiveManifest
{
    public string GameName { get; set; } = string.Empty;
    public string Mode { get; set; } = "folder";
    public string ContentHash { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
    public string SourceDeviceId { get; set; } = string.Empty;
    public string SourceDeviceName { get; set; } = string.Empty;
    public string Note { get; set; } = string.Empty;
    public List<SaveFileEntry> Files { get; set; } = [];
}

public sealed class SyncHistoryEntry
{
    public DateTime TimestampUtc { get; set; }
    public string GameName { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty; // "push", "pull", "receive", "restore", "backup"
    public string PeerName { get; set; } = string.Empty;
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public string BackupFile { get; set; } = string.Empty;
}

public sealed class SyncActionResult
{
    public string GameName { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public string? ContentHash { get; set; }
}

public sealed class SyncAllResponse
{
    public int PushedCount { get; set; }
    public int PulledCount { get; set; }
    public int SkippedConflictCount { get; set; }
    public int FailedCount { get; set; }
    public List<SyncActionResult> Results { get; set; } = [];
}

public sealed class SyncCoversResponse
{
    public int PushedCount { get; set; }
    public int PulledCount { get; set; }
    public int SkippedCount { get; set; }
    public int FailedCount { get; set; }
    public List<string> Details { get; set; } = [];
}

public sealed class RuntimeOptions
{
    public string DataDir { get; set; } = AppContext.BaseDirectory;
    public int? PortOverride { get; set; }
    public int? UdpPortOverride { get; set; }
    public bool NoBrowser { get; set; }
    public bool Headless { get; set; }
    public bool BrowserMode { get; set; }
    public bool HasCustomDataDir { get; set; }
    public string? VersionOverride { get; set; }

    [JsonIgnore]
    public const string AppVersion = "1.1.0";

    [JsonIgnore]
    public string EffectiveVersion => string.IsNullOrWhiteSpace(VersionOverride) ? AppVersion : VersionOverride.Trim();
}
