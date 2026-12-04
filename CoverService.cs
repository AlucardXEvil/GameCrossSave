using System.Security.Cryptography;

namespace GameCrossSave;

public sealed class CoverService
{
    public const int MaxCoverBytes = 15 * 1024 * 1024; // 15 MB

    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif"
    };

    private readonly ConfigStore _configStore;

    public CoverService(ConfigStore configStore)
    {
        _configStore = configStore;
    }

    public (string CoverFile, string CoverHash) SaveCoverFromFile(string gameId, string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            throw new InvalidOperationException("图片路径不能为空");
        }

        var full = PathHelper.ExpandPath(sourcePath);
        if (!File.Exists(full))
        {
            throw new FileNotFoundException("未找到指定的图片文件", full);
        }

        var ext = Path.GetExtension(full);
        if (!AllowedExtensions.Contains(ext))
        {
            throw new InvalidOperationException("仅支持 PNG、JPG、WebP、BMP、GIF 格式图片");
        }

        var info = new FileInfo(full);
        if (info.Length <= 0 || info.Length > MaxCoverBytes)
        {
            throw new InvalidOperationException("封面图片大小必须在 1 字节到 15 MB 之间");
        }

        var bytes = File.ReadAllBytes(full);
        return SaveCoverFromBytes(gameId, bytes, ext);
    }

    public (string CoverFile, string CoverHash) SaveCoverFromBytes(string gameId, byte[] bytes, string ext)
    {
        var game = _configStore.FindGameById(gameId)
            ?? throw new KeyNotFoundException("未找到指定的游戏配置");

        if (bytes is null || bytes.Length == 0)
        {
            throw new InvalidOperationException("图片内容为空");
        }

        if (bytes.Length > MaxCoverBytes)
        {
            throw new InvalidOperationException("封面图片不能超过 15 MB");
        }

        var normalizedExt = NormalizeExtension(ext, bytes);
        if (!AllowedExtensions.Contains(normalizedExt))
        {
            throw new InvalidOperationException("仅支持 PNG、JPG、WebP、BMP、GIF 格式图片");
        }

        Directory.CreateDirectory(_configStore.CoversRootDir);

        var fileName = BuildCoverFileName(game, normalizedExt);
        var targetPath = PathHelper.EnsureSubPath(_configStore.CoversRootDir, fileName);
        var tempPath = targetPath + ".tmp";

        File.WriteAllBytes(tempPath, bytes);
        File.Move(tempPath, targetPath, overwrite: true);

        if (!string.IsNullOrWhiteSpace(game.CoverFile) &&
            !game.CoverFile.Equals(fileName, StringComparison.OrdinalIgnoreCase))
        {
            TryDeleteCoverFile(game.CoverFile);
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        _configStore.SetGameCover(game.Id, fileName, hash);
        return (fileName, hash);
    }

    public void RenameCoverIfNeeded(string gameId)
    {
        var game = _configStore.FindGameById(gameId);
        if (game is null || string.IsNullOrWhiteSpace(game.CoverFile))
        {
            return;
        }

        var current = GetCoverFile(game);
        if (current is null)
        {
            return;
        }

        var ext = Path.GetExtension(current.Value.FullPath);
        var desiredName = BuildCoverFileName(game, ext);
        if (desiredName.Equals(game.CoverFile, StringComparison.Ordinal))
        {
            return;
        }

        var desiredPath = PathHelper.EnsureSubPath(_configStore.CoversRootDir, desiredName);
        if (desiredName.Equals(game.CoverFile, StringComparison.OrdinalIgnoreCase))
        {
            // Case-only rename on Windows requires an intermediate temp path.
            var midPath = PathHelper.EnsureSubPath(_configStore.CoversRootDir, $"{game.Id}_{Guid.NewGuid():N}.renametmp");
            File.Move(current.Value.FullPath, midPath, overwrite: true);
            File.Move(midPath, desiredPath, overwrite: true);
        }
        else
        {
            File.Move(current.Value.FullPath, desiredPath, overwrite: true);
        }

        _configStore.SetGameCover(game.Id, desiredName, game.CoverHash);
    }

    private string BuildCoverFileName(GameEntry game, string ext)
    {
        var baseName = PathHelper.SanitizeFolderName(game.Name);
        var normExt = (ext.StartsWith('.') ? ext : "." + ext).ToLowerInvariant();
        var candidate = $"{baseName}{normExt}";

        var allGames = _configStore.GetGames();
        var hasCollision = allGames.Any(other =>
            !other.Id.Equals(game.Id, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(other.CoverFile) &&
            other.CoverFile.Equals(candidate, StringComparison.OrdinalIgnoreCase));

        if (!hasCollision)
        {
            return candidate;
        }

        var suffix = game.Id[..Math.Min(6, game.Id.Length)];
        return $"{baseName}_{suffix}{normExt}";
    }

    public (string FullPath, string MimeType)? GetCoverFile(GameEntry game)
    {
        if (string.IsNullOrWhiteSpace(game.CoverFile))
        {
            return null;
        }

        try
        {
            var fullPath = PathHelper.EnsureSubPath(_configStore.CoversRootDir, game.CoverFile);
            if (!File.Exists(fullPath))
            {
                return null;
            }

            var mime = GetMimeType(Path.GetExtension(fullPath));
            return (fullPath, mime);
        }
        catch
        {
            return null;
        }
    }

    public void ClearCover(string gameId)
    {
        var game = _configStore.FindGameById(gameId);
        if (game is null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(game.CoverFile))
        {
            TryDeleteCoverFile(game.CoverFile);
        }

        _configStore.SetGameCover(game.Id, string.Empty, string.Empty);
    }

    public static string GetMimeType(string ext) => ext.ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        ".gif" => "image/gif",
        _ => "application/octet-stream"
    };

    public static string GetExtensionFromContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return string.Empty;
        }

        var media = contentType.Split(';')[0].Trim().ToLowerInvariant();
        return media switch
        {
            "image/png" => ".png",
            "image/jpeg" or "image/jpg" => ".jpg",
            "image/webp" => ".webp",
            "image/bmp" => ".bmp",
            "image/gif" => ".gif",
            _ => string.Empty
        };
    }

    public static async Task<byte[]> ReadBytesLimitedAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[64 * 1024];
        var total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                throw new InvalidOperationException($"封面图片不能超过 {maxBytes / (1024 * 1024)} MB");
            }

            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    private static string NormalizeExtension(string ext, byte[] bytes)
    {
        if (!string.IsNullOrWhiteSpace(ext))
        {
            var clean = ext.StartsWith('.') ? ext.Trim() : "." + ext.Trim();
            if (AllowedExtensions.Contains(clean))
            {
                return clean.ToLowerInvariant();
            }
        }

        // Detect from magic header if extension wasn't explicitly supplied.
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
        {
            return ".png";
        }
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            return ".jpg";
        }
        if (bytes.Length >= 12 &&
            bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F' &&
            bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
        {
            return ".webp";
        }
        if (bytes.Length >= 6 && bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F')
        {
            return ".gif";
        }
        if (bytes.Length >= 2 && bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
        {
            return ".bmp";
        }

        return string.Empty;
    }

    private void TryDeleteCoverFile(string coverFile)
    {
        try
        {
            var full = PathHelper.EnsureSubPath(_configStore.CoversRootDir, coverFile);
            if (File.Exists(full))
            {
                File.Delete(full);
            }
        }
        catch
        {
        }
    }
}
