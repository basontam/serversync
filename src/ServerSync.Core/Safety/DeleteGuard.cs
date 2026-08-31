using ServerSync.Core.Models;
using ServerSync.Core.Mutagen;

namespace ServerSync.Core.Safety;

public sealed class DeleteGuardPolicy
{
    public int CountThreshold { get; set; } = 20;

    public double RatioThreshold { get; set; } = 0.10;

    public double BaselineInvalidRatio { get; set; } = 0.80;

    public string[] ProtectedRootFiles { get; set; } =
    [
        "package.json", "go.mod", "Cargo.toml", "*.sln",
        "pom.xml", "requirements.txt", "pyproject.toml",
    ];

    public static DeleteGuardPolicy FromOptions(SyncOptions o) => new()
    {
        CountThreshold = o.DeleteGuardThreshold,
        RatioThreshold = o.DeleteGuardRatio,
        BaselineInvalidRatio = o.BaselineInvalidRatio,
    };
}

public sealed record DropVerdict(
    bool IsSuspicious,
    ulong DroppedCount,
    double DroppedRatio,
    string? Reason);

/// <summary>
/// 删除保护。补 Mutagen 的盲区：它只管根级删除/清空/类型变更，
/// "删了 50 个文件但根还在"它不管——而这是最常见的误操作。
/// </summary>
public static class DeleteGuard
{
    /// <summary>
    /// 事前拦截（手动 / 镜像模式）：基于 DiffScanner 算出的计划评估。
    /// </summary>
    public static SafetyReport Evaluate(
        IReadOnlyList<FileChange> changes,
        int targetTotalFiles,
        DeleteGuardPolicy policy,
        IReadOnlyList<string>? sensitiveHits = null)
    {
        var report = new SafetyReport();

        var deletes = changes.Where(c => c.Kind == ChangeKind.Delete && !c.IsExcluded).ToList();
        report.DeleteCount = deletes.Count;
        report.DeleteRatio = targetTotalFiles > 0
            ? (double)deletes.Count / targetTotalFiles
            : 0;

        // 根级配置文件被删 —— 单独列出，无论数量多少都要确认
        foreach (var d in deletes)
        {
            if (IsProtectedRootFile(d.Path, policy.ProtectedRootFiles))
            {
                report.RootConfigDeletes.Add(d.Path);
            }
        }

        if (sensitiveHits is { Count: > 0 })
        {
            report.SensitiveHits.AddRange(sensitiveHits);
        }

        // 基线失效：变更量过大，疑似目录被重建
        var changedTotal = changes.Count(c => !c.IsExcluded);
        if (targetTotalFiles > 0 &&
            (double)changedTotal / targetTotalFiles >= policy.BaselineInvalidRatio)
        {
            report.BaselineSuspect = true;
        }

        // 敏感文件未放行 → 直接阻断
        if (report.SensitiveHits.Count > 0)
        {
            report.Level = SafetyLevel.Blocked;
            return report;
        }

        var needsConfirm =
            report.DeleteCount > policy.CountThreshold ||
            report.DeleteRatio >= policy.RatioThreshold ||
            report.RootConfigDeletes.Count > 0 ||
            report.BaselineSuspect;

        report.Level = needsConfirm ? SafetyLevel.NeedsConfirmation : SafetyLevel.Ok;
        return report;
    }

    /// <summary>
    /// 事后告警（实时模式）：直接用 Mutagen 的 EndpointState.files 比对，无需自己扫描。
    /// 注意：files 是上次扫描的计数，有一个扫描周期的延迟；
    /// pause 只能减少后续损失，无法回退已传播的删除，兜底仍是基线快照回滚。
    /// </summary>
    public static DropVerdict CheckFileDrop(
        ulong previousFiles,
        ulong currentFiles,
        DeleteGuardPolicy policy)
    {
        if (previousFiles == 0 || currentFiles >= previousFiles)
        {
            return new DropVerdict(false, 0, 0, null);
        }

        var dropped = previousFiles - currentFiles;
        var ratio = (double)dropped / previousFiles;

        if (dropped >= (ulong)policy.CountThreshold)
        {
            return new DropVerdict(
                true, dropped, ratio,
                $"文件数减少 {dropped} 个，超过阈值 {policy.CountThreshold}");
        }

        if (ratio >= policy.RatioThreshold)
        {
            return new DropVerdict(
                true, dropped, ratio,
                $"文件数减少 {ratio:P1}，超过阈值 {policy.RatioThreshold:P0}");
        }

        return new DropVerdict(false, dropped, ratio, null);
    }

    private static bool IsProtectedRootFile(string relativePath, string[] patterns)
    {
        // 只看根级（不含 '/'）
        if (relativePath.Contains('/', StringComparison.Ordinal))
        {
            return false;
        }

        return patterns.Any(p => MatchesGlob(p, relativePath));
    }

    /// <summary>简单 glob：仅支持 '*' 通配。</summary>
    public static bool MatchesGlob(string pattern, string name)
    {
        if (!pattern.Contains('*', StringComparison.Ordinal))
        {
            return string.Equals(pattern, name, StringComparison.OrdinalIgnoreCase);
        }

        var regex = "^" + System.Text.RegularExpressions.Regex
            .Escape(pattern)
            .Replace("\\*", ".*", StringComparison.Ordinal) + "$";

        return System.Text.RegularExpressions.Regex.IsMatch(
            name, regex, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }
}

/// <summary>敏感文件匹配。默认标记为"需放行"，可逐项勾选并入白名单。</summary>
public static class SensitiveGuard
{
    public static List<string> FindHits(
        IEnumerable<string> paths,
        IReadOnlyList<string>? patterns = null,
        IReadOnlyList<string>? allowlist = null)
    {
        var pats = patterns is { Count: > 0 }
            ? patterns
            : Workspace.DefaultSensitivePatterns;

        var allow = allowlist ?? [];
        var hits = new List<string>();

        foreach (var path in paths)
        {
            if (allow.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var fileName = path.Contains('/', StringComparison.Ordinal)
                ? path[(path.LastIndexOf('/') + 1)..]
                : path;

            if (pats.Any(p => DeleteGuard.MatchesGlob(p, fileName)))
            {
                hits.Add(path);
            }
        }

        return hits;
    }
}
