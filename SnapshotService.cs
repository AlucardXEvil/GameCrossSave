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

            var driveRoot = Path.GetPathRoot(resolved);
            if (!string.IsNullOrWhiteSpace(driveRoot) && !Directory.Exists(driveRoot))
            {
                snapshot.Exists = false;
                snapshot.Error = $"本机不存在磁盘 {driveRoot}，请重新设置本机存档路径";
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
                if (!IsFileIncluded(rel, game))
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
                if (!IsFileIncluded(rel, game))
                {
                    continue;
                }
                EnsureFileNotLocked(file);
            }
        }
    }

    public static bool IsFileIncluded(string relativePath, GameEntry game)
    {
        if (game.IncludePatterns is { Count: > 0 } && !PathHelper.MatchesGlob(relativePath, game.IncludePatterns))
        {
            return false;
        }

        if (PathHelper.MatchesGlob(relativePath, game.ExcludePatterns))
        {
            return false;
        }

        return true;
    }

    private static readonly HashSet<string> BinaryGuardExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".sys", ".msi", ".pak"
    };

    public PathMatchValidationResult ValidatePathMatch(
        string mode,
        string rawLocalPath,
        List<string>? includePatterns,
        List<string>? excludePatterns,
        SaveSnapshot remoteSnapshot)
    {
        var normMode = string.Equals(mode?.Trim(), "file", StringComparison.OrdinalIgnoreCase) ? "file" : "folder";
        var result = new PathMatchValidationResult
        {
            RemoteFileCount = remoteSnapshot.FileCount,
            RemoteTotalBytes = remoteSnapshot.TotalBytes,
            RemoteSampleFiles = remoteSnapshot.Files.Select(f => f.RelativePath).Take(6).ToList()
        };

        if (string.IsNullOrWhiteSpace(rawLocalPath))
        {
            result.Reason = "请先选择或输入本机存档路径";
            return result;
        }

        string resolved;
        try
        {
            resolved = PathHelper.ExpandPath(rawLocalPath);
        }
        catch (Exception ex)
        {
            result.Reason = $"路径格式无效：{ex.Message}";
            return result;
        }

        if (string.IsNullOrWhiteSpace(resolved))
        {
            result.Reason = "请先选择或输入本机存档路径";
            return result;
        }

        result.ResolvedLocalPath = resolved;

        var driveRoot = Path.GetPathRoot(resolved);
        if (!string.IsNullOrWhiteSpace(driveRoot) && !Directory.Exists(driveRoot))
        {
            result.Reason = $"本机不存在磁盘 {driveRoot}，请点击「浏览选择」选择本机真实的存档目录";
            return result;
        }

        if (normMode == "folder")
        {
            var trimmedResolved = resolved.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var root = (Path.GetPathRoot(resolved) ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.IsNullOrEmpty(root) && trimmedResolved.Equals(root, StringComparison.OrdinalIgnoreCase))
            {
                result.Reason = "不能直接选择磁盘根目录或系统根目录，请选择具体游戏的存档子文件夹";
                return result;
            }

            var specialDirs = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
            };

            foreach (var sp in specialDirs)
            {
                if (string.IsNullOrWhiteSpace(sp)) continue;
                var spTrimmed = Path.GetFullPath(sp).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (trimmedResolved.Equals(spTrimmed, StringComparison.OrdinalIgnoreCase))
                {
                    result.Reason = "不能直接选择磁盘根目录或系统根目录，请选择具体游戏的存档子文件夹";
                    return result;
                }
            }

            if (File.Exists(resolved))
            {
                result.Reason = "对方配置的是「文件夹」模式，但你选择的是单个文件，请选择存档所在的文件夹";
                return result;
            }
        }
        else
        {
            if (Directory.Exists(resolved))
            {
                result.Reason = "对方配置的是「单文件」模式，但你选择的是文件夹，请重新选择具体存档文件";
                return result;
            }
        }

        var localSnap = CaptureSnapshot(new GameEntry
        {
            Mode = normMode,
            Path = rawLocalPath,
            IncludePatterns = includePatterns ?? [],
            ExcludePatterns = excludePatterns ?? ["*.tmp", "*.log", "*.bak", "Thumbs.db", "desktop.ini"]
        });

        result.LocalFileCount = localSnap.FileCount;
        result.LocalTotalBytes = localSnap.TotalBytes;
        result.LocalSampleFiles = localSnap.Files.Select(f => f.RelativePath).Take(6).ToList();

        if (!string.IsNullOrEmpty(localSnap.Error))
        {
            result.Reason = localSnap.Error;
            return result;
        }

        if (!localSnap.Exists || localSnap.FileCount == 0)
        {
            result.Matched = true;
            result.Level = "empty_ready";
            result.Reason = "本机该位置暂无存档文件（新装游戏或空目录常见），校验通过，保存后可直接从对方拉取存档";
            return result;
        }

        if (!remoteSnapshot.Exists || remoteSnapshot.FileCount == 0)
        {
            result.Matched = true;
            result.Level = "remote_empty";
            result.Reason = "对方当前尚无存档文件，校验通过，保存后可直接把本机存档推送给对方";
            return result;
        }

        if (normMode == "file")
        {
            var localName = Path.GetFileName(localSnap.Files[0].RelativePath);
            var remoteName = Path.GetFileName(remoteSnapshot.Files[0].RelativePath);

            if (localName.Equals(remoteName, StringComparison.OrdinalIgnoreCase))
            {
                result.Matched = true;
                result.Level = "exact";
                result.CommonFiles = [localName];
                result.Reason = $"文件名完全一致（{localName}），校验通过";
                return result;
            }

            var localExt = Path.GetExtension(localName);
            var remoteExt = Path.GetExtension(remoteName);
            if (!string.IsNullOrEmpty(localExt) && localExt.Equals(remoteExt, StringComparison.OrdinalIgnoreCase))
            {
                result.Matched = true;
                result.Level = "extension";
                result.CommonExtensions = [localExt.ToLowerInvariant()];
                result.Reason = $"扩展名一致（均为 {localExt}），校验通过（注意文件名不同：{localName} vs {remoteName}）";
                return result;
            }

            result.Reason = $"文件类型不匹配：本机为「{localName}」，对方为「{remoteName}」，请确认是否选错了文件";
            return result;
        }

        // Folder mode: suspicious game-root guard when whitelist is not set.
        if ((includePatterns?.Count ?? 0) == 0)
        {
            var localHasBinary = localSnap.Files.Any(f => BinaryGuardExtensions.Contains(Path.GetExtension(f.RelativePath)));
            var remoteHasBinary = remoteSnapshot.Files.Any(f => BinaryGuardExtensions.Contains(Path.GetExtension(f.RelativePath)));
            if (localHasBinary && !remoteHasBinary)
            {
                result.Reason = "本机目录包含 .exe/.dll/.pak 等程序文件而对方没有，疑似选成了游戏安装根目录（若存档与游戏本体混在同一目录，请先在「仅同步匹配文件」填写 *.sav 等规则）";
                return result;
            }

            if (localSnap.FileCount > 100 && localSnap.FileCount > remoteSnapshot.FileCount * 5)
            {
                result.Reason = $"文件数量悬殊（本机 {localSnap.FileCount} 个文件 vs 对方 {remoteSnapshot.FileCount} 个文件），疑似选错了上一级目录或游戏本体目录";
                return result;
            }
        }

        if (!string.IsNullOrEmpty(localSnap.ContentHash) &&
            localSnap.ContentHash.Equals(remoteSnapshot.ContentHash, StringComparison.OrdinalIgnoreCase))
        {
            result.Matched = true;
            result.Level = "exact";
            result.CommonFiles = localSnap.Files.Select(f => f.RelativePath).Take(6).ToList();
            result.Reason = "两端存档内容哈希完全一致，确认为同一款游戏！";
            return result;
        }

        var remoteRelSet = new HashSet<string>(remoteSnapshot.Files.Select(f => f.RelativePath), StringComparer.OrdinalIgnoreCase);
        var remoteBaseSet = new HashSet<string>(remoteSnapshot.Files.Select(f => Path.GetFileName(f.RelativePath)), StringComparer.OrdinalIgnoreCase);

        var commonMatches = new List<string>();
        foreach (var lf in localSnap.Files)
        {
            if (remoteRelSet.Contains(lf.RelativePath))
            {
                commonMatches.Add(lf.RelativePath);
            }
            else
            {
                var baseName = Path.GetFileName(lf.RelativePath);
                if (remoteBaseSet.Contains(baseName))
                {
                    commonMatches.Add(baseName);
                }
            }
        }

        var distinctCommon = commonMatches.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (distinctCommon.Count > 0)
        {
            result.Matched = true;
            result.Level = "exact";
            result.CommonFiles = distinctCommon.Take(6).ToList();
            result.Reason = $"发现 {distinctCommon.Count} 个同名存档文件，目录结构匹配成功！";
            return result;
        }

        var localExts = localSnap.Files
            .Select(f => Path.GetExtension(f.RelativePath).ToLowerInvariant())
            .Where(e => !string.IsNullOrEmpty(e) && !BinaryGuardExtensions.Contains(e))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var remoteExts = remoteSnapshot.Files
            .Select(f => Path.GetExtension(f.RelativePath).ToLowerInvariant())
            .Where(e => !string.IsNullOrEmpty(e) && !BinaryGuardExtensions.Contains(e))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var commonExts = localExts.Intersect(remoteExts, StringComparer.OrdinalIgnoreCase).OrderBy(e => e).ToList();
        if (commonExts.Count > 0)
        {
            result.Matched = true;
            result.Level = "extension";
            result.CommonExtensions = commonExts.Take(6).ToList();
            result.Reason = $"文件名不同但扩展名一致（{string.Join(", ", result.CommonExtensions.Take(5))}），可能为不同存档槽位，校验通过";
            return result;
        }

        result.Reason = "未发现任何与对方相同的文件名或存档扩展名，疑似选错了游戏目录，已拦截保存！请对照下方双方文件清单重新选择。";
        return result;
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
