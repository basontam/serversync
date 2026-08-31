using ServerSync.Core.Models;
using ServerSync.Core.Platform;

namespace ServerSync.Core.Services;

/// <summary>
/// 通过 SSH 探测登录用户的远端根目录。
/// 这里只执行 HOME/pwd，不依赖 Claude Code、容器包装器或任何远端工具。
/// </summary>
public sealed class RemoteRootProbe(ProcessRunner? runner = null)
{
    private const string ProbeCommand =
        "if test -n \"${HOME:-}\" && test -d \"$HOME\"; then " +
        "cd \"$HOME\" || exit 1; " +
        "fi; pwd -P";

    private readonly ProcessRunner _runner = runner ?? new ProcessRunner();

    /// <summary>通过当前 SSH 配置探测登录用户 Home 所在的物理路径。</summary>
    public async Task<string> DetectAsync(
        Workspace ws,
        string? sshPath = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ws);

        var ssh = sshPath ?? ToolLocator.FindSsh()
            ?? throw new InvalidOperationException("未找到 ssh.exe");

        var result = await _runner.RunAsync(
            ssh,
            [
                "-o", "BatchMode=yes",
                "-o", "ConnectTimeout=10",
                ws.SshHost,
                ProbeCommand,
            ],
            TimeSpan.FromSeconds(20),
            ct: ct).ConfigureAwait(false);

        if (!result.Success)
        {
            throw new ProcessException($"SSH 根目录探测失败：{result.Combined}", result);
        }

        return ParseRoot(result.StdOut);
    }

    /// <summary>解析 SSH 命令输出中的最后一个绝对路径。</summary>
    internal static string ParseRoot(string output)
    {
        var root = output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim().TrimEnd('\r'))
            .LastOrDefault(line => line.Length > 0);

        if (root is null || root[0] != '/' ||
            root.Contains('\0'))
        {
            throw new FormatException($"SSH 根目录输出无效：{output}");
        }

        return root.Length > 1 ? root.TrimEnd('/') : root;
    }

    internal static string BuildProbeCommand() => ProbeCommand;
}
