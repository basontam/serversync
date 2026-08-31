using ServerSync.Core.Mutagen;

namespace ServerSync.Core.Observability;

/// <summary>用户对 halt 的处置选择。</summary>
public enum HaltResolution
{
    /// <summary>确认删除 → 手动删掉待删内容后 resume。</summary>
    ConfirmDeletion,

    /// <summary>撤销误删 → reset 清历史，未删内容被当作新内容推回。</summary>
    UndoDeletion,

    /// <summary>重建会话 → terminate + create。</summary>
    RecreateSession,
}

/// <summary>Mutagen 安全机制的类型判定。</summary>
public enum HaltCause
{
    Unknown,
    RootDeletion,
    RootEmptying,
    RootTypeChange,
    ConnectionLost,
}

public sealed record HaltDiagnosis(
    HaltCause Cause,
    string Title,
    string Explanation,
    IReadOnlyList<HaltResolution> Options)
{
    /// <summary>
    /// Mutagen 的安全机制是 best-effort：目录删除非原子，
    /// 它可能在察觉"整个根被删"之前已经传播了大部分删除。
    /// 因此 UI 文案不能承诺"一定拦得住"。
    /// </summary>
    public string Caveat =>
        "提示：引擎的保护是尽力而为的——目录删除不是原子操作，" +
        "部分删除可能已经同步过去。如需完整回退，请使用快照回滚。";
}

/// <summary>
/// 把 Mutagen 的 halt 状态桥接为 UI 可操作的语义。
/// 三道安全机制：Root deletion / Root emptying / Root type change。
/// </summary>
public sealed class SafetyBridge(MutagenBridge bridge, StateStore store)
{
    /// <summary>根据 status 与 lastError 判断 halt 原因。</summary>
    public static HaltDiagnosis Diagnose(string status, string? lastError)
    {
        var text = $"{status} {lastError}".ToLowerInvariant();

        if (Contains(text, "root deletion", "root was deleted", "rootdeletion"))
        {
            return new HaltDiagnosis(
                HaltCause.RootDeletion,
                "同步根被整个删除",
                "一端的同步根目录整体消失了。这可能是误删，也可能是容器/临时文件系统被重建。",
                [HaltResolution.UndoDeletion, HaltResolution.ConfirmDeletion, HaltResolution.RecreateSession]);
        }

        if (Contains(text, "root emptying", "root emptied", "rootemptying"))
        {
            return new HaltDiagnosis(
                HaltCause.RootEmptying,
                "同步根被清空",
                "一端删除了根目录内的大量内容并使其变空。常见于非持久化文件系统。",
                [HaltResolution.UndoDeletion, HaltResolution.ConfirmDeletion, HaltResolution.RecreateSession]);
        }

        if (Contains(text, "root type", "type change", "roottypechange"))
        {
            return new HaltDiagnosis(
                HaltCause.RootTypeChange,
                "同步根类型改变",
                "同步根被替换成了不同类型（例如目录被单个文件取代）。",
                [HaltResolution.RecreateSession, HaltResolution.ConfirmDeletion]);
        }

        if (Contains(text, "connect", "dial", "unreachable", "timeout", "ssh"))
        {
            return new HaltDiagnosis(
                HaltCause.ConnectionLost,
                "连接中断",
                "无法连接到远端。请检查网络与 SSH 配置，恢复后可直接继续。",
                [HaltResolution.ConfirmDeletion]);   // 此处 resume 即"重连"
        }

        return new HaltDiagnosis(
            HaltCause.Unknown,
            "同步已暂停",
            lastError ?? "引擎报告了一个未分类的错误。",
            [HaltResolution.ConfirmDeletion, HaltResolution.UndoDeletion, HaltResolution.RecreateSession]);

        static bool Contains(string haystack, params string[] needles) =>
            needles.Any(n => haystack.Contains(n, StringComparison.Ordinal));
    }

    /// <summary>
    /// 执行用户选择的处置。
    /// RecreateSession 需调用方在返回后自行重建（本类不持有 Workspace 配置）。
    /// </summary>
    public async Task<bool> ResolveAsync(
        Guid workspaceId,
        string sessionName,
        HaltResolution resolution,
        CancellationToken ct = default)
    {
        var (action, result) = resolution switch
        {
            HaltResolution.ConfirmDeletion =>
                ("HaltResolve/Resume", await Try(() => bridge.ResumeAsync(sessionName, ct))),

            HaltResolution.UndoDeletion =>
                ("HaltResolve/Reset", await Try(() => bridge.ResetAsync(sessionName, ct))),

            HaltResolution.RecreateSession =>
                ("HaltResolve/Terminate", await Try(() => bridge.TerminateAsync(sessionName, ct))),

            _ => ("HaltResolve/Unknown", false),
        };

        store.AppendHistory(
            workspaceId, action, result ? "OK" : "Failed", resolution.ToString());

        return result;

        static async Task<bool> Try(Func<Task<Platform.ProcessResult>> op)
        {
            try
            {
                var r = await op().ConfigureAwait(false);
                return r.Success;
            }
            catch
            {
                return false;
            }
        }
    }

    public static string DescribeResolution(HaltResolution r) => r switch
    {
        HaltResolution.ConfirmDeletion =>
            "确认继续 —— 我知道这些删除是有意的，请按现状继续同步",
        HaltResolution.UndoDeletion =>
            "撤销删除 —— 把还在的文件当作新内容推回另一端",
        HaltResolution.RecreateSession =>
            "重建会话 —— 清除同步历史，从当前状态重新开始",
        _ => r.ToString(),
    };
}
