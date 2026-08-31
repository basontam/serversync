using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ServerSync.Core.Platform;

/// <summary>
/// 路径形态问题。写入本地前必须校验，见规格 §1.3。
/// </summary>
public enum PathIssue
{
    TooLong,
    ReservedName,
    InvalidChar,
    TrailingSpace,
}

/// <summary>
/// 三种路径形态的互转：Windows 本地 / MSYS2 / 远端 POSIX。
/// 内部统一表示为「相对路径 + '/' 分隔 + NFC 归一化」。
/// </summary>
public static partial class WinPath
{
    private const int MaxPathWithoutLongPathSupport = 259;

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>本地绝对路径 → 相对路径（'/' 分隔，NFC 归一化）。</summary>
    public static string ToRelative(string localRoot, string localFullPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(localFullPath);

        var root = NormalizeForCompare(localRoot);
        var full = NormalizeForCompare(localFullPath);

        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"路径不在同步根内。root={localRoot}, path={localFullPath}",
                nameof(localFullPath));
        }

        var rel = full[root.Length..].TrimStart('/');
        return Normalize(rel);
    }

    /// <summary>相对路径 → 远端绝对路径（POSIX）。</summary>
    public static string ToRemote(string remoteRoot, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteRoot);

        var root = remoteRoot.Replace('\\', '/').TrimEnd('/');
        var rel = Normalize(relativePath).TrimStart('/');
        return rel.Length == 0 ? root : $"{root}/{rel}";
    }

    /// <summary>相对路径 → 本地绝对路径（'\' 分隔）。</summary>
    public static string ToLocal(string localRoot, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localRoot);

        var root = localRoot.Replace('/', '\\').TrimEnd('\\');
        var rel = Normalize(relativePath).TrimStart('/').Replace('/', '\\');
        return rel.Length == 0 ? root : $"{root}\\{rel}";
    }

    /// <summary>
    /// Windows 绝对路径 → MSYS2 风格（仅 RsyncEngine 需要）。
    /// C:\foo\bar → /c/foo/bar；\\srv\share → //srv/share
    /// </summary>
    public static string ToMsys(string windowsPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(windowsPath);

        var p = windowsPath.Replace('\\', '/');

        // 已是 MSYS 风格
        if (p.StartsWith('/'))
        {
            return p;
        }

        // UNC：//srv/share
        if (p.StartsWith("//", StringComparison.Ordinal))
        {
            return p;
        }

        // 盘符：C:/foo → /c/foo（仅盘符小写，其余保留大小写）
        if (p.Length >= 2 && p[1] == ':' && char.IsAsciiLetter(p[0]))
        {
            var drive = char.ToLowerInvariant(p[0]);
            var rest = p.Length > 2 ? p[2..].TrimStart('/') : string.Empty;
            return rest.Length == 0 ? $"/{drive}" : $"/{drive}/{rest}";
        }

        return p;
    }

    /// <summary>加长路径前缀，规避 MAX_PATH=260。</summary>
    public static string ToExtended(string windowsPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(windowsPath);

        if (windowsPath.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return windowsPath;
        }

        // UNC 需要特殊前缀
        if (windowsPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return @"\\?\UNC\" + windowsPath.TrimStart('\\');
        }

        return @"\\?\" + windowsPath;
    }

    /// <summary>
    /// 相对路径合法性校验（Windows 侧）。
    /// longPathsEnabled=false 时会检查 260 长度限制。
    /// </summary>
    public static PathIssue? Validate(
        string relativePath,
        string? localRoot = null,
        bool longPathsEnabled = false)
    {
        if (string.IsNullOrEmpty(relativePath))
        {
            return null;
        }

        var normalized = Normalize(relativePath);
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);

        foreach (var seg in segments)
        {
            // 非法字符（'/' 已作为分隔符拆开，此处不含）
            if (InvalidCharRegex().IsMatch(seg))
            {
                return PathIssue.InvalidChar;
            }

            // 尾部空格或点：Windows 会静默去除，导致与远端不一致
            if (seg.EndsWith(' ') || seg.EndsWith('.'))
            {
                return PathIssue.TrailingSpace;
            }

            // 保留名：去扩展名后比较
            var stem = seg;
            var dot = seg.IndexOf('.', StringComparison.Ordinal);
            if (dot > 0)
            {
                stem = seg[..dot];
            }

            if (ReservedNames.Contains(stem))
            {
                return PathIssue.ReservedName;
            }
        }

        if (!longPathsEnabled)
        {
            var fullLength = localRoot is null
                ? normalized.Length
                : ToLocal(localRoot, normalized).Length;

            if (fullLength > MaxPathWithoutLongPathSupport)
            {
                return PathIssue.TooLong;
            }
        }

        return null;
    }

    /// <summary>
    /// 规范化：统一 '/'、折叠 '.' 与 '..'、NFC 归一化。
    /// 防目录穿越：结果不会以 '..' 开头。
    /// </summary>
    public static string Normalize(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return string.Empty;
        }

        var unified = path.Replace('\\', '/');
        var parts = unified.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>(parts.Length);

        foreach (var part in parts)
        {
            if (part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (stack.Count > 0)
                {
                    stack.RemoveAt(stack.Count - 1);
                }

                continue;
            }

            stack.Add(part);
        }

        var joined = string.Join('/', stack);

        // macOS 用 NFD，Linux/Windows 用 NFC。跨平台同步必须归一化，
        // 否则「看起来一样」的中文/带音标路径会被判为两个不同文件。
        return joined.IsNormalized(NormalizationForm.FormC)
            ? joined
            : joined.Normalize(NormalizationForm.FormC);
    }

    private static string NormalizeForCompare(string absolutePath)
    {
        var p = absolutePath.Replace('\\', '/').TrimEnd('/');
        return p.IsNormalized(NormalizationForm.FormC)
            ? p
            : p.Normalize(NormalizationForm.FormC);
    }

    [GeneratedRegex(@"[<>:""|?*\x00-\x1F]", RegexOptions.CultureInvariant)]
    private static partial Regex InvalidCharRegex();
}
