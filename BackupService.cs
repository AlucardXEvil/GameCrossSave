using System.Globalization;
using System.IO.Compression;
using System.Text.Json;

namespace GameCrossSave;

public sealed class BackupService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ConfigStore _configStore;
    private readonly SnapshotService _snapshotService;

    public BackupService(ConfigStore configStore, SnapshotService snapshotService)
    {
        _configStore = configStore;
        _snapshotService = snapshotService;
    }

    public string GetGameBackupDir(GameEntry game)
    {
        var folder = PathHelper.SanitizeFolderName(game.Name);
        return Path.Combine(_configStore.BackupsRootDir, folder);
    }

    public BackupEntry? CreateBackup(GameEntry game, string reason, string? note = null)
    {
        var snapshot = _snapshotService.CaptureSnapshot(game);
        if (!snapshot.Exists || snapshot.FileCount == 0)
        {
            return null;
        }

        var cfg = _configStore.GetConfigSnapshot();
        var backupDir = GetGameBackupDir(game);
        Directory.CreateDirectory(backupDir);

        var safeReason = PathHelper.SanitizeFolderName(string.IsNullOrWhiteSpace(reason) ? "manual" : reason);
        var cleanNote = (note ?? string.Empty).Trim();
        if (cleanNote.Length > 120)
        {
            cleanNote = cleanNote[..120];
        }
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
        var fileName = $"{stamp}_{safeReason}.zip";
        var targetZip = Path.Combine(backupDir, fileName);
        var tempZip = targetZip + ".tmp";

        var manifest = new ArchiveManifest
        {
            GameName = game.Name,
            Mode = game.Mode,
            ContentHash = snapshot.ContentHash,
            CreatedAtUtc = DateTime.UtcNow,
            SourceDeviceId = cfg.DeviceId,
            SourceDeviceName = cfg.DeviceName,
            Note = cleanNote,
            Files = snapshot.Files
        };

        try
        {
            using (var fs = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var manifestEntry = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
                using (var ms = manifestEntry.Open())
                {
                    JsonSerializer.Serialize(ms, manifest, JsonOptions);
                }

                var resolved = snapshot.ResolvedPath;
                foreach (var file in snapshot.Files)
                {
                    var srcPath = string.Equals(game.Mode, "file", StringComparison.OrdinalIgnoreCase)
                        ? resolved
                        : PathHelper.EnsureSubPath(resolved, file.RelativePath);

                    var entryName = "files/" + PathHelper.NormalizeRelativePath(file.RelativePath);
                    zip.CreateEntryFromFile(srcPath, entryName, CompressionLevel.Optimal);
                }
            }

            File.Move(tempZip, targetZip, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempZip))
            {
                try { File.Delete(tempZip); } catch { }
            }
            throw;
        }

        PruneOldBackups(backupDir, cfg.MaxBackupsPerGame);

        var fi = new FileInfo(targetZip);
        return new BackupEntry
        {
            FileName = fileName,
            CreatedAtUtc = manifest.CreatedAtUtc,
            Reason = safeReason,
            SizeBytes = fi.Length,
            FileCount = snapshot.FileCount,
            Note = cleanNote
        };
    }

    public List<BackupEntry> ListBackups(GameEntry game)
    {
        var backupDir = GetGameBackupDir(game);
        if (!Directory.Exists(backupDir))
        {
            return [];
        }

        var result = new List<BackupEntry>();
        foreach (var path in Directory.EnumerateFiles(backupDir, "*.zip", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var fi = new FileInfo(path);
                var name = fi.Name;
                var reason = "backup";
                var createdUtc = fi.CreationTimeUtc;
                var fileCount = 0;
                var note = string.Empty;

                var stem = Path.GetFileNameWithoutExtension(name);
                var parts = stem.Split('_', 4);
                if (parts.Length >= 3 && DateTime.TryParseExact(
                        $"{parts[0]}_{parts[1]}_{parts[2]}",
                        "yyyyMMdd_HHmmss_fff",
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeLocal,
                        out var parsedLocal))
                {
                    createdUtc = parsedLocal.ToUniversalTime();
                    if (parts.Length == 4 && !string.IsNullOrWhiteSpace(parts[3]))
                    {
                        reason = parts[3];
                    }
                }

                using (var zip = ZipFile.OpenRead(path))
                {
                    var manifestEntry = zip.GetEntry("manifest.json");
                    if (manifestEntry is not null)
                    {
                        using var s = manifestEntry.Open();
                        var manifest = JsonSerializer.Deserialize<ArchiveManifest>(s, JsonOptions);
                        if (manifest is not null)
                        {
                            fileCount = manifest.Files.Count;
                            note = manifest.Note?.Trim() ?? string.Empty;
                            if (manifest.CreatedAtUtc != default)
                            {
                                createdUtc = manifest.CreatedAtUtc;
                            }
                        }
                    }
                    else
                    {
                        fileCount = zip.Entries.Count(e => e.FullName.StartsWith("files/", StringComparison.OrdinalIgnoreCase) && !e.FullName.EndsWith('/'));
                    }
                }

                result.Add(new BackupEntry
                {
                    FileName = name,
                    CreatedAtUtc = createdUtc,
                    Reason = reason,
                    SizeBytes = fi.Length,
                    FileCount = fileCount,
                    Note = note
                });
            }
            catch
            {
                // Skip unreadable/corrupt backup file metadata without breaking listing.
            }
        }

        return result.OrderByDescending(b => b.CreatedAtUtc).ToList();
    }

    public async Task<(ArchiveManifest Manifest, string? PreBackupFile)> RestoreBackupAsync(GameEntry game, string backupFileName, ArchiveService archiveService)
    {
        if (string.IsNullOrWhiteSpace(backupFileName) ||
            backupFileName.Contains('/') ||
            backupFileName.Contains('\\') ||
            backupFileName.Contains(".."))
        {
            throw new InvalidOperationException("非法的备份文件名");
        }

        var backupDir = GetGameBackupDir(game);
        var fullPath = PathHelper.EnsureSubPath(backupDir, backupFileName);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("未找到指定的备份文件", backupFileName);
        }

        await using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return await archiveService.ApplyArchiveAsync(game, fs, "pre_restore", this, _snapshotService);
    }

    private static void PruneOldBackups(string backupDir, int maxBackups)
    {
        if (maxBackups <= 0)
        {
            return;
        }

        var files = new DirectoryInfo(backupDir)
            .GetFiles("*.zip")
            .OrderByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        for (var i = maxBackups; i < files.Count; i++)
        {
            try
            {
                files[i].Delete();
            }
            catch
            {
            }
        }
    }
}
