using System.Text.RegularExpressions;

namespace SharedQuickSearch;

public static partial class PathRules
{
    /// <summary>Windows 上统一成反斜杠（UNC 保留开头两个）；其它系统（只用于跑后端测试）保持正斜杠。</summary>
    public static string Normalize(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";
        var value = input.Trim().Trim('"', '\'', '“', '”', '‘', '’');
        if (!OperatingSystem.IsWindows())
        {
            value = value.Replace('\\', '/');
            while (value.Contains("//", StringComparison.Ordinal)) value = value.Replace("//", "/");
            return value.Length > 1 ? value.TrimEnd('/') : value;
        }

        // 只换真正的分隔符。全角的 ／ ＼ 在 Windows 文件名里是合法字符，中文命名常用，不能动
        value = value.Replace('/', '\\');
        if (value.StartsWith("\\"))
        {
            value = @"\\" + RepeatedSlash().Replace(value.TrimStart('\\'), @"\");
        }
        else
        {
            value = RepeatedSlash().Replace(value, @"\");
        }

        if (value.Length > 3) value = value.TrimEnd('\\');
        return value;
    }

    public static char Separator => OperatingSystem.IsWindows() ? '\\' : '/';

    /// <summary>全组共用缩略图缓存的文件夹名。索引、实时监听都跳过它，缓存文件不会被当成素材搜出来。</summary>
    public const string TeamCacheFolderName = ".共享速搜缓存";

    /// <summary>
    /// NAS 和系统自己用的文件夹：回收站、快照、缩略图缓存。不管在第几层都不进索引。
    /// 快照里是整个共享盘的历史副本，收进来会让索引成倍变大，还会搜出一堆旧文件。
    /// </summary>
    private static readonly HashSet<string> SystemFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "@Recycle", "#recycle", "$RECYCLE.BIN", ".Trash", ".Trashes",
        "@Recently-Snapshot", "#snapshot", ".snapshot", "~snapshot",
        "@eaDir", ".@__thumb", "@__thumb", ".streams", "@tmp", ".AppleDouble",
        "System Volume Information", "lost+found"
    };

    public static bool IsSystemFolderName(string name) =>
        SystemFolders.Contains(name) || name.StartsWith(".Trash-", StringComparison.OrdinalIgnoreCase);

    /// <summary>在全组缓存或者系统文件夹里（或者就是它）：索引和实时监听都跳过。</summary>
    public static bool IsInIgnoredFolder(string path)
    {
        for (var start = 0; start < path.Length;)
        {
            var end = path.AsSpan(start).IndexOfAny('\\', '/');
            end = end < 0 ? path.Length : start + end;
            // 绝大多数文件夹名第一个字就对不上，不用取子串
            if (end > start && path[start] is '@' or '#' or '$' or '.' or '~' or 'S' or 's' or 'L' or 'l')
            {
                var name = path[start..end];
                if (IsSystemFolderName(name) || name.Equals(TeamCacheFolderName, StringComparison.OrdinalIgnoreCase)) return true;
            }
            start = end + 1;
        }
        return false;
    }

    /// <summary>路径就是缓存文件夹，或者在它里面。</summary>
    public static bool IsInTeamCache(string path)
    {
        if (!path.Contains(TeamCacheFolderName, StringComparison.OrdinalIgnoreCase)) return false;
        return path.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries)
            .Any(part => part.Equals(TeamCacheFolderName, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsSameOrChild(string candidate, string parent)
    {
        var child = Normalize(candidate);
        var root = Normalize(parent);
        return root.Length > 0 && (child.Equals(root, StringComparison.OrdinalIgnoreCase)
            || child.StartsWith(root + Separator, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsExcluded(string path, IEnumerable<string> exclusions) =>
        exclusions.Any(exclusion => IsSameOrChild(path, exclusion));

    /// <summary>
    /// 和 IsExcluded 一样，但两边都已经是 Normalize 过的写法，不再重复整理。几十万条索引逐条判断时用。
    /// </summary>
    public static bool IsUnderAny(string normalizedPath, IReadOnlyList<string> normalizedFolders)
    {
        for (var i = 0; i < normalizedFolders.Count; i++)
        {
            var folder = normalizedFolders[i];
            if (folder.Length == 0 || !normalizedPath.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) continue;
            if (normalizedPath.Length == folder.Length || folder[^1] is '\\' or '/' || normalizedPath[folder.Length] is '\\' or '/') return true;
        }
        return false;
    }

    public static IReadOnlyList<string> NormalizeDistinct(IEnumerable<string> paths) => paths
        .Select(Normalize).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public static string CompactForSearch(string value) =>
        value.Replace("-", "", StringComparison.Ordinal)
             .Replace("_", "", StringComparison.Ordinal)
             .Replace(" ", "", StringComparison.Ordinal)
             .ToLowerInvariant();

    [GeneratedRegex(@"\\{2,}")]
    private static partial Regex RepeatedSlash();
}
