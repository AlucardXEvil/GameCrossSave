using System.Text.RegularExpressions;

namespace GameCrossSave;

public static class PathHelper
{
    public static string ExpandPath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return string.Empty;
        }

        var expanded = rawPath.Trim();
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!string.IsNullOrEmpty(docs))
        {
            expanded = expanded.Replace("%DOCUMENTS%", docs, StringComparison.OrdinalIgnoreCase);
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            expanded = expanded.Replace("%LOCALAPPDATA%", localAppData, StringComparison.OrdinalIgnoreCase);
        }

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrEmpty(appData))
        {
            expanded = expanded.Replace("%APPDATA%", appData, StringComparison.OrdinalIgnoreCase);
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(userProfile))
        {
            expanded = expanded.Replace("%USERPROFILE%", userProfile, StringComparison.OrdinalIgnoreCase);
        }

        expanded = Environment.ExpandEnvironmentVariables(expanded);
        return Path.GetFullPath(expanded);
    }

    public static string FoldToPortablePath(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return string.Empty;
        }

        var normalized = Path.GetFullPath(fullPath.Trim());
        var candidates = new (string Token, string Value)[]
        {
            ("%LOCALAPPDATA%", Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)),
            ("%APPDATA%", Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)),
            ("%DOCUMENTS%", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
            ("%PROGRAMDATA%", Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)),
            ("%PUBLIC%", Environment.GetEnvironmentVariable("PUBLIC") ?? string.Empty),
            ("%USERPROFILE%", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
        };

        var ordered = candidates
            .Where(c => !string.IsNullOrWhiteSpace(c.Value))
            .Select(c => (c.Token, Dir: Path.GetFullPath(c.Value).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)))
            .OrderByDescending(c => c.Dir.Length);

        foreach (var (token, dir) in ordered)
        {
            if (normalized.Equals(dir, StringComparison.OrdinalIgnoreCase))
            {
                return token;
            }

            if (normalized.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return token + normalized[dir.Length..];
            }
        }

        return normalized;
    }

    public static string SanitizeFolderName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "unnamed_game";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Trim().Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
        cleaned = cleaned.Trim().Trim('.');
        if (string.IsNullOrWhiteSpace(cleaned) || cleaned is "." or "..")
        {
            return "unnamed_game";
        }

        return cleaned;
    }

    public static string EnsureSubPath(string rootDir, string relativePath)
    {
        var fullRoot = Path.GetFullPath(rootDir);
        if (!fullRoot.EndsWith(Path.DirectorySeparatorChar))
        {
            fullRoot += Path.DirectorySeparatorChar;
        }

        var sanitizedRel = relativePath.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
        var combined = Path.GetFullPath(Path.Combine(fullRoot, sanitizedRel));
        if (!combined.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"检测到非法相对路径（越界写入被拒绝）: {relativePath}");
        }

        return combined;
    }

    public static string NormalizeRelativePath(string relativePath) =>
        relativePath.Replace('\\', '/').TrimStart('/');

    public static bool MatchesGlob(string relativePath, IEnumerable<string>? patterns)
    {
        if (patterns is null)
        {
            return false;
        }

        var rel = NormalizeRelativePath(relativePath);
        var fileName = Path.GetFileName(rel);

        foreach (var rawPattern in patterns)
        {
            var pattern = rawPattern?.Trim();
            if (string.IsNullOrEmpty(pattern))
            {
                continue;
            }

            var normPattern = NormalizeRelativePath(pattern);
            var target = normPattern.Contains('/') ? rel : fileName;
            if (GlobToRegex(normPattern).IsMatch(target))
            {
                return true;
            }
        }

        return false;
    }

    private static Regex GlobToRegex(string pattern)
    {
        var escaped = Regex.Escape(pattern)
            .Replace(@"\*", ".*")
            .Replace(@"\?", ".");
        return new Regex($"^{escaped}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
