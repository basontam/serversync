using ServerSync.Core.Models;
using ServerSync.Core.Mutagen;

namespace ServerSync.Core.Scanning;

public static class SyncAccessGuard
{
    public static void ThrowIfEndpointProblems(IEnumerable<MutagenSession> sessions)
    {
        var problems = new List<string>();
        foreach (var session in sessions)
        {
            foreach (var (label, endpoint) in new[] { ("本地", session.Alpha), ("远端", session.Beta) })
            {
                problems.AddRange((endpoint.ScanProblems ?? [])
                    .Select(problem => $"{label}扫描：{problem.Path}\n{problem.Error}"));
                problems.AddRange((endpoint.TransitionProblems ?? [])
                    .Select(problem => $"{label}传输：{problem.Path}\n{problem.Error}"));
                if (endpoint.ExcludedScanProblems + endpoint.ExcludedTransitionProblems > 0)
                {
                    problems.Add($"{label}还有未展开的访问问题");
                }
            }
        }
        ThrowIfAny(problems);
    }

    /// <summary>只试开句柄，不读取正文或改写文件；在移动旧版本前检查本地访问能力。</summary>
    public static void EnsureLocalAccess(Workspace workspace, IEnumerable<FileChange> changes)
    {
        var targets = changes.Where(change => !change.IsExcluded && change.Flow == ChangeFlow.RemoteToLocal)
            .Select(change => change.Path).ToList();
        var scan = new LocalScanner().Scan(workspace.LocalPath, workspace.ExcludeRules,
            includeGitMetadata: false);
        var problems = scan.Skipped.Select(path => $"本地无法扫描：{path}").ToList();
        foreach (var entry in scan.Entries.Values.Where(entry => !entry.IsDir && !entry.IsSymlink))
        {
            var target = targets.Any(path => entry.Path == path || entry.Path.StartsWith(path + "/", StringComparison.Ordinal));
            try
            {
                using var stream = new FileStream(Path.Combine(workspace.LocalPath, entry.Path),
                    FileMode.Open, target ? FileAccess.ReadWrite : FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problems.Add($"本地：{entry.Path}\n{ex.Message}");
            }
        }
        ThrowIfAny(problems);
    }

    private static void ThrowIfAny(IReadOnlyList<string> problems)
    {
        if (problems.Count == 0) { return; }
        throw new IOException("文件被占用或无法访问，同步已中止，尚未确认两端对齐。\n\n" +
            string.Join("\n\n", problems.Take(10)) +
            (problems.Count > 10 ? $"\n另有 {problems.Count - 10} 项问题。" : "") +
            "\n\n请保存并关闭相关文档（如 Excel、Word、PowerPoint），然后重新扫描差异并执行。" +
            "若关闭后仍失败，请根据上述原因检查权限或连接；不会自动忽略这些文件。");
    }
}
