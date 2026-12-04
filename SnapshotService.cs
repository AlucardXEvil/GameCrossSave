using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace GameCrossSave;

public sealed class SnapshotService
{
    public SaveSnapshot CaptureSnapshot(GameEntry game)
    {
        var snapshot = new SaveSnapshot
        {
            Mode = game.Mode
        };

        try
        {
            var resolved = PathHelper.ExpandPath(game.Path);
            snapshot.ResolvedPath = resolved;

            if (string.IsNullOrWhiteSpace(resolved))
            {
                snapshot.Error = "未配置存档路径";
                return snapshot;
            }

            if (string.Equals(game.Mode, "file", StringComparison.OrdinalIgnoreCase))
            {
                if (!File.Exists(resolved))
                {
                    snapshot.Exists = false;
                    return snapshot;
                }

                var fi = new FileInfo(resolved);
                var rel = Path.GetFileName(resolved);
                var hash = ComputeFileSha256(resolved);
                var entry = new SaveFileEntry
                {
                    RelativePath = rel,
                    Size = fi.Length,
                    LastWriteUtc = fi.LastWriteTimeUtc,
                    Sha256 = hash
                };

                snapshot.Exists = true;
                snapshot.Files.Add(entry);
                snapshot.FileCount = 1;
                snapshot.TotalBytes = fi.Length;
                snapshot.LatestWriteUtc = fi.LastWriteTimeUtc;
                snapshot.ContentHash = ComputeContentHash(snapshot.Files);
                return snapshot;
            }

            if (!Directory.Exists(resolved))
            {
                snapshot.Exists = false;
                return snapshot;
            }

            snapshot.Exists = true;
            var dirInfo = new DirectoryInfo(resolved);
            var files = new List<SaveFileEntry>();
            DateTime? latest = null;
            long totalBytes = 0;

            foreach (var fi in dirInfo.EnumerateFiles("*", SearchOption.AllDirectories))
            {
                var rel = PathHelper.NormalizeRelativePath(Path.GetRelativePath(resolved, fi.FullName));
                if (PathHelper.MatchesGlob(rel, game.ExcludePatterns))
                {
                    continue;
                }

                var sha = ComputeFileSha256(fi.FullName);
                files.Add(new SaveFileEntry
                {
                    RelativePath = rel,
                    Size = fi.Length,
                    LastWriteUtc = fi.LastWriteTimeUtc,
                    Sha256 = sha
                });

                totalBytes += fi.Length;
                if (latest is null || fi.LastWriteTimeUtc > latest.Value)
                {
                    latest = fi.LastWriteTimeUtc;
                }
            }

            snapshot.Files = files.OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
            snapshot.FileCount = snapshot.Files.Count;
            snapshot.TotalBytes = totalBytes;
            snapshot.LatestWriteUtc = latest;
            snapshot.ContentHash = snapshot.FileCount > 0 ? ComputeContentHash(snapshot.Files) : string.Empty;
            return snapshot;
        }
        catch (Exception ex)
        {
            snapshot.Error = $"读取存档失败: {ex.Message}";
            return snapshot;
        }
    }

    public void CheckWritable(GameEntry game)
    {
        if (!string.IsNullOrWhiteSpace(game.ProcessName))
        {
            var procName = game.ProcessName.Trim();
            if (procName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                procName = procName[..^4];
            }

            if (!string.IsNullOrWhiteSpace(procName) && Process.GetProcessesByName(procName).Length > 0)
            {
                throw new InvalidOperationException($"检测到游戏进程「{game.ProcessName}」正在运行，请先关闭游戏再同步");
            }
        }

        var resolved = PathHelper.ExpandPath(game.Path);
        if (string.IsNullOrWhiteSpace(resolved))
        {
            throw new InvalidOperationException("未配置存档路径");
        }

        if (string.Equals(game.Mode, "file", StringComparison.OrdinalIgnoreCase))
        {
            if (File.Exists(resolved))
            {
                EnsureFileNotLocked(resolved);
            }
            return;
        }

        if (Directory.Exists(resolved))
        {
            foreach (var file in Directory.EnumerateFiles(resolved, "*", SearchOption.AllDirectories))
            {
                var rel = PathHelper.NormalizeRelativePath(Path.GetRelativePath(resolved, file));
                if (PathHelper.MatchesGlob(rel, game.ExcludePatterns))
                {
                    continue;
                }
                EnsureFileNotLocked(file);
            }
        }
    }

    public static string ComputeFileSha256(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var hash = SHA256.HashData(stream);
        return Convert.ToHexStringLower(hash);
    }

    public static string ComputeContentHash(IEnumerable<SaveFileEntry> files)
    {
        var lines = files
            .Select(f => $"{PathHelper.NormalizeRelativePath(f.RelativePath).ToLowerInvariant()}|{f.Size}|{f.Sha256.ToLowerInvariant()}\n")
            .OrderBy(l => l, StringComparer.Ordinal)
            .ToArray();

        if (lines.Length == 0)
        {
            return string.Empty;
        }

        var joined = string.Concat(lines);
        var bytes = Encoding.UTF8.GetBytes(joined);
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    private static void EnsureFileNotLocked(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException($"存档文件正被占用，无法安全写入: {Path.GetFileName(path)} ({ex.Message})");
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new InvalidOperationException($"没有权限写入存档文件: {Path.GetFileName(path)} ({ex.Message})");
        }
    }
}
