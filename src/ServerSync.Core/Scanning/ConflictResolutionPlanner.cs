using ServerSync.Core.Models;

namespace ServerSync.Core.Scanning;

/// <summary>
/// 把用户对冲突的选择转换成同步前的目标端准备动作。
///
/// Mutagen v0.18.1 没有可供本应用调用的“按路径 resolve”子命令，
/// 因此先安全替换目标端文件，再让同步会话确认两端一致。
/// </summary>
public static class ConflictResolutionPlanner
{
    public static bool IsExecutable(ConflictResolution resolution) =>
        resolution is ConflictResolution.KeepLocal or ConflictResolution.KeepRemote;

    /// <summary>
    /// 生成冲突裁决对应的文件变化。
    /// KeepLocal = 本地版本覆盖远端；KeepRemote = 远端版本覆盖本地。
    /// </summary>
    public static IReadOnlyList<FileChange> BuildChanges(
        IEnumerable<ConflictItem> conflicts)
    {
        ArgumentNullException.ThrowIfNull(conflicts);

        var changes = new List<FileChange>();
        foreach (var conflict in conflicts)
        {
            if (!IsExecutable(conflict.Resolution))
            {
                continue;
            }

            var keepLocal = conflict.Resolution == ConflictResolution.KeepLocal;
            var source = keepLocal ? conflict.Local : conflict.Remote;
            var target = keepLocal ? conflict.Remote : conflict.Local;
            var flow = keepLocal
                ? ChangeFlow.LocalToRemote
                : ChangeFlow.RemoteToLocal;

            if (source is null)
            {
                // 选择的一端是“已删除”：把另一端也删除，才能真正对齐。
                if (target is null)
                {
                    continue;
                }

                changes.Add(new FileChange(
                    Kind: ChangeKind.Delete,
                    Flow: flow,
                    Path: conflict.Path,
                    IsDir: target.IsDir,
                    SourceBytes: target.Size,
                    TargetBytes: 0,
                    SourceMtime: DateTimeOffset.FromUnixTimeMilliseconds(target.MtimeMs)));
                continue;
            }

            changes.Add(new FileChange(
                Kind: target is null ? ChangeKind.Add : ChangeKind.Modify,
                Flow: flow,
                Path: conflict.Path,
                IsDir: source.IsDir,
                SourceBytes: source.Size,
                TargetBytes: target?.Size ?? 0,
                SourceMtime: DateTimeOffset.FromUnixTimeMilliseconds(source.MtimeMs),
                TargetMtime: target is null
                    ? null
                    : DateTimeOffset.FromUnixTimeMilliseconds(target.MtimeMs))
            {
                // 两端均有对象时安全替换目标端旧版本；不支持的目录类型冲突会明确报错。
                RequiresTargetReset = target is not null,
            });
        }

        return changes;
    }
}
