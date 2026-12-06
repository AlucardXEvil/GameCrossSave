using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;

namespace GameCrossSave;

public sealed class ArchiveService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ConfigStore _configStore;
    private readonly SnapshotService _snapshotService;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gameLocks = new(StringComparer.OrdinalIgnoreCase);

    public ArchiveService(ConfigStore configStore, SnapshotService snapshotService)
    {
        _configStore = configStore;
        _snapshotService = snapshotService;
    }

    private SemaphoreSlim GetLock(string gameName) =>
        _gameLocks.GetOrAdd(gameName.Trim(), _ => new SemaphoreSlim(1, 1));

    public async Task<string> PackGameToTempZipAsync(GameEntry game, AppConfig cfg, CancellationToken ct = default)
    {
        var sem = GetLock(game.Name);
        await sem.WaitAsync(ct);
        try
        {
            var snapshot = _snapshotService.CaptureSnapshot(game);
            if (!snapshot.Exists || snapshot.FileCount == 0)
            {
                throw new InvalidOperationException($"游戏「{game.Name}」当前没有可同步的存档文件");
            }

            Directory.CreateDirectory(_configStore.StagingRootDir);
            var tempZip = Path.Combine(_configStore.StagingRootDir, $"pack_{Guid.NewGuid():N}.zip");

            var manifest = new ArchiveManifest
            {
                GameName = game.Name,
                Mode = game.Mode,
                ContentHash = snapshot.ContentHash,
                CreatedAtUtc = DateTime.UtcNow,
                SourceDeviceId = cfg.DeviceId,
                SourceDeviceName = cfg.DeviceName,
                Files = snapshot.Files
            };

            try
            {
                using var fs = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None);
                using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

                var manifestEntry = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
                await using (var ms = manifestEntry.Open())
                {
                    await JsonSerializer.SerializeAsync(ms, manifest, JsonOptions, ct);
                }

                foreach (var file in snapshot.Files)
                {
                    ct.ThrowIfCancellationRequested();
                    var srcPath = string.Equals(game.Mode, "file", StringComparison.OrdinalIgnoreCase)
                        ? snapshot.ResolvedPath
                        : PathHelper.EnsureSubPath(snapshot.ResolvedPath, file.RelativePath);

                    var entryName = "files/" + PathHelper.NormalizeRelativePath(file.RelativePath);
                    zip.CreateEntryFromFile(srcPath, entryName, CompressionLevel.Optimal);
                }

                return tempZip;
            }
            catch
            {
                TryDeleteFile(tempZip);
                throw;
            }
        }
        finally
        {
            sem.Release();
        }
    }

    public async Task<(ArchiveManifest Manifest, string? BackupFileName)> ApplyArchiveAsync(
        GameEntry game,
        Stream zipStream,
        string backupReason,
        BackupService backupService,
        SnapshotService snapshotService,
        CancellationToken ct = default)
    {
        var sem = GetLock(game.Name);
        await sem.WaitAsync(ct);

        Directory.CreateDirectory(_configStore.StagingRootDir);
        var batchId = Guid.NewGuid().ToString("N");
        var tempZip = Path.Combine(_configStore.StagingRootDir, $"recv_{batchId}.zip");
        var extractDir = Path.Combine(_configStore.StagingRootDir, $"extract_{batchId}");
        var rollbackDir = Path.Combine(_configStore.StagingRootDir, $"rollback_{batchId}");

        try
        {
            // 1. Check process and file locks before doing anything destructive.
            snapshotService.CheckWritable(game);

            // 2. Buffer incoming stream to staging zip.
            await using (var outFs = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await zipStream.CopyToAsync(outFs, ct);
            }

            // 3. Extract and verify manifest + every file's SHA-256 + overall ContentHash.
            Directory.CreateDirectory(extractDir);
            ArchiveManifest manifest;
            var stagedFiles = new List<(SaveFileEntry Meta, string StagedFullPath)>();

            using (var zip = ZipFile.OpenRead(tempZip))
            {
                var manifestEntry = zip.GetEntry("manifest.json")
                    ?? throw new InvalidDataException("存档包缺少 manifest.json，已取消覆盖");

                await using (var ms = manifestEntry.Open())
                {
                    manifest = await JsonSerializer.DeserializeAsync<ArchiveManifest>(ms, JsonOptions, ct)
                        ?? throw new InvalidDataException("无法解析 manifest.json");
                }

                if (manifest.Files.Count == 0)
                {
                    throw new InvalidDataException("存档包内没有任何文件，已取消覆盖");
                }

                var entryLookup = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in zip.Entries)
                {
                    if (entry.FullName.EndsWith('/'))
                    {
                        continue;
                    }

                    var norm = PathHelper.NormalizeRelativePath(entry.FullName);
                    if (norm.StartsWith("files/", StringComparison.OrdinalIgnoreCase))
                    {
                        var rel = norm["files/".Length..];
                        // Zip Slip guard on every archive entry.
                        _ = PathHelper.EnsureSubPath(extractDir, rel);
                        entryLookup[rel] = entry;
                    }
                }

                var verifiedEntries = new List<SaveFileEntry>();
                foreach (var fileMeta in manifest.Files)
                {
                    ct.ThrowIfCancellationRequested();
                    var rel = PathHelper.NormalizeRelativePath(fileMeta.RelativePath);
                    if (!entryLookup.TryGetValue(rel, out var zipEntry))
                    {
                        throw new InvalidDataException($"存档包缺少文件: {rel}");
                    }

                    var destStaged = PathHelper.EnsureSubPath(extractDir, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(destStaged)!);
                    zipEntry.ExtractToFile(destStaged, overwrite: true);

                    var actualSha = SnapshotService.ComputeFileSha256(destStaged);
                    var actualSize = new FileInfo(destStaged).Length;
                    if (!actualSha.Equals(fileMeta.Sha256, StringComparison.OrdinalIgnoreCase) || actualSize != fileMeta.Size)
                    {
                        throw new InvalidDataException($"文件校验失败（传输可能损坏）: {rel}");
                    }

                    verifiedEntries.Add(new SaveFileEntry
                    {
                        RelativePath = rel,
                        Size = actualSize,
                        LastWriteUtc = fileMeta.LastWriteUtc,
                        Sha256 = actualSha
                    });
                    stagedFiles.Add((fileMeta, destStaged));
                }

                var recomputedHash = SnapshotService.ComputeContentHash(verifiedEntries);
                if (!recomputedHash.Equals(manifest.ContentHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("存档整体哈希校验不匹配，已取消覆盖");
                }
            }

            // 4. Re-check writable right before backup & swap.
            snapshotService.CheckWritable(game);

            // 5. Force backup existing local save before touching target.
            var preBackup = backupService.CreateBackup(game, backupReason);

            // 6. Atomic swap with rollback protection.
            var resolvedTarget = PathHelper.ExpandPath(game.Path);
            if (string.Equals(game.Mode, "file", StringComparison.OrdinalIgnoreCase))
            {
                ApplySingleFileWithRollback(resolvedTarget, stagedFiles[0], rollbackDir);
            }
            else
            {
                ApplyFolderWithRollback(resolvedTarget, game, stagedFiles, rollbackDir);
            }

            return (manifest, preBackup?.FileName);
        }
        finally
        {
            TryDeleteFile(tempZip);
            TryDeleteDirectory(extractDir);
            TryDeleteDirectory(rollbackDir);
            sem.Release();
        }
    }

    private static void ApplySingleFileWithRollback(
        string targetFile,
        (SaveFileEntry Meta, string StagedFullPath) staged,
        string rollbackDir)
    {
        var parent = Path.GetDirectoryName(targetFile);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        Directory.CreateDirectory(rollbackDir);
        var backupFile = Path.Combine(rollbackDir, Path.GetFileName(targetFile));
        var hadExisting = File.Exists(targetFile);

        try
        {
            if (hadExisting)
            {
                File.Move(targetFile, backupFile, overwrite: true);
            }

            File.Move(staged.StagedFullPath, targetFile, overwrite: true);
            if (staged.Meta.LastWriteUtc != default)
            {
                File.SetLastWriteTimeUtc(targetFile, staged.Meta.LastWriteUtc);
            }
        }
        catch
        {
            try
            {
                if (File.Exists(targetFile))
                {
                    File.Delete(targetFile);
                }
                if (hadExisting && File.Exists(backupFile))
                {
                    File.Move(backupFile, targetFile, overwrite: true);
                }
            }
            catch
            {
            }
            throw;
        }
    }

    private static void ApplyFolderWithRollback(
        string targetDir,
        GameEntry game,
        List<(SaveFileEntry Meta, string StagedFullPath)> stagedFiles,
        string rollbackDir)
    {
        Directory.CreateDirectory(targetDir);
        Directory.CreateDirectory(rollbackDir);

        var movedOut = new List<(string OriginalPath, string BackupPath)>();
        var movedIn = new List<string>();

        try
        {
            // Move existing included files into rollbackDir (leaving excluded and non-whitelisted files untouched).
            foreach (var existing in Directory.EnumerateFiles(targetDir, "*", SearchOption.AllDirectories))
            {
                var rel = PathHelper.NormalizeRelativePath(Path.GetRelativePath(targetDir, existing));
                if (!SnapshotService.IsFileIncluded(rel, game))
                {
                    continue;
                }

                var rbDest = PathHelper.EnsureSubPath(rollbackDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(rbDest)!);
                File.Move(existing, rbDest, overwrite: true);
                movedOut.Add((existing, rbDest));
            }

            // Move verified staged files into targetDir and restore exact timestamps.
            foreach (var (meta, stagedPath) in stagedFiles)
            {
                var destPath = PathHelper.EnsureSubPath(targetDir, meta.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                File.Move(stagedPath, destPath, overwrite: true);
                if (meta.LastWriteUtc != default)
                {
                    File.SetLastWriteTimeUtc(destPath, meta.LastWriteUtc);
                }
                movedIn.Add(destPath);
            }

            // Clean up any empty subdirectories left behind.
            RemoveEmptySubdirectories(targetDir);
        }
        catch
        {
            foreach (var placed in movedIn)
            {
                TryDeleteFile(placed);
            }
            foreach (var (orig, rb) in movedOut)
            {
                try
                {
                    if (File.Exists(rb))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(orig)!);
                        File.Move(rb, orig, overwrite: true);
                    }
                }
                catch
                {
                }
            }
            throw;
        }
    }

    private static void RemoveEmptySubdirectories(string rootDir)
    {
        foreach (var sub in Directory.GetDirectories(rootDir, "*", SearchOption.AllDirectories)
                     .OrderByDescending(d => d.Length))
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(sub).Any())
                {
                    Directory.Delete(sub);
                }
            }
            catch
            {
            }
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}
