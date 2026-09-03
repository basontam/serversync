using ServerSync.Core.Models;
using ServerSync.Core.Platform;
using ServerSync.Core.Scanning;

namespace ServerSync.Core.Git;

/// <summary>一端 Git 工作树的轻量状态，不读取文件内容。</summary>
public sealed record GitRepositoryState(
    bool IsRepository,
    string Branch,
    string Head,
    bool IsDetached,
    bool IsDirty,
    bool HasHead,
    string? Error = null);

/// <summary>Git 历史交接结果。</summary>
public sealed record GitHistoryReconcileResult(
    bool Success,
    bool Changed,
    string Message,
    GitRepositoryState? Local = null,
    GitRepositoryState? Remote = null);

/// <summary>两端 Git 状态的只读探测结果。</summary>
public sealed record GitHistoryProbeResult(
    GitRepositoryState Local,
    GitRepositoryState Remote);

/// <summary>
/// 两端 Git 历史的安全交接。
///
/// .git 不通过 Mutagen 或首包后的普通文件差异逐个覆盖。需要交接时，
/// 远端先导出 bundle，本地导入全部分支和标签；只有一端是另一端祖先时
/// 才执行 fast-forward。历史分叉或工作区未提交时停止，避免静默丢提交。
/// </summary>
public sealed class GitHistoryBridge(ProcessRunner? runner = null)
{
    private readonly ProcessRunner _runner = runner ?? new ProcessRunner();

    private const string RemoteTrackingPrefix = "refs/remotes/serversync-remote/";
    private const string LocalTrackingPrefix = "refs/remotes/serversync-local/";

    /// <summary>
    /// 只读探测两端 Git 状态。首包复核使用它确认 .git 确实落位，
    /// 不会导出 bundle，也不会切换分支或修改工作树。
    /// </summary>
    public async Task<GitHistoryProbeResult> InspectAsync(
        Workspace workspace,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        var local = await InspectLocalAsync(workspace.LocalPath, ct).ConfigureAwait(false);
        var remote = await InspectRemoteAsync(workspace, ct).ConfigureAwait(false);
        return new GitHistoryProbeResult(local, remote);
    }

    public async Task<GitHistoryReconcileResult> ReconcileAsync(
        Workspace workspace,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        var probe = await InspectAsync(workspace, ct).ConfigureAwait(false);
        var local = probe.Local;
        var remote = probe.Remote;

        if (!local.IsRepository && !remote.IsRepository)
        {
            return new GitHistoryReconcileResult(
                true,
                false,
                "未检测到 Git 仓库，普通文件同步继续",
                local,
                remote);
        }

        if (!local.IsRepository || !remote.IsRepository)
        {
            var missing = local.IsRepository ? "远端" : "本地";
            return new GitHistoryReconcileResult(
                false,
                false,
                $"Git 历史不完整：{missing}未发现工作树仓库。请重新执行对应首包，让两端先建立完整 .git，" +
                "再进行增量同步。",
                local,
                remote);
        }

        if (!local.HasHead || !remote.HasHead)
        {
            if (!local.HasHead && !remote.HasHead)
            {
                return new GitHistoryReconcileResult(
                    true,
                    false,
                    "两端 Git 仓库尚无提交，普通文件同步继续",
                    local,
                    remote);
            }

            return new GitHistoryReconcileResult(
                false,
                false,
                "Git 历史交接已停止：只有一端存在提交，先完成首包或在两端明确初始化同一项目。",
                local,
                remote);
        }

        if (string.Equals(local.Head, remote.Head, StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(local.Branch, remote.Branch, StringComparison.Ordinal) &&
                !local.IsDetached && !remote.IsDetached)
            {
                return new GitHistoryReconcileResult(
                    true,
                    false,
                    local.IsDirty || remote.IsDirty
                        ? $"Git 历史已对齐，未提交改动交由普通文件同步：{local.Branch}@{Short(local.Head)}"
                        : $"Git 历史已对齐：{local.Branch}@{Short(local.Head)}",
                    local,
                    remote);
            }

            if (local.IsDirty || remote.IsDirty || local.IsDetached || remote.IsDetached)
            {
                var dirtySides = string.Join(
                    "、",
                    new[]
                    {
                        local.IsDirty ? "本地" : null,
                        remote.IsDirty ? "远端" : null,
                    }.Where(side => side is not null));
                var dirtyHint = dirtySides.Length == 0
                    ? "两端必须处于命名分支"
                    : $"{dirtySides}工作区有未提交改动，不能切换分支";

                return new GitHistoryReconcileResult(
                    false,
                    false,
                    $"Git 历史交接已停止：{dirtyHint}。请让当前 agent 先提交或明确处理改动后再同步。",
                    local,
                    remote);
            }

            // 内容和提交完全相同，只统一本地活动分支名；不删除原分支。
            await CheckoutLocalBranchAtAsync(
                workspace.LocalPath,
                remote.Branch,
                remote.Head,
                ct).ConfigureAwait(false);

            return new GitHistoryReconcileResult(
                true,
                true,
                $"Git 提交已相同，已将本地活动分支切换为 {remote.Branch}@{Short(remote.Head)}",
                await InspectLocalAsync(workspace.LocalPath, ct).ConfigureAwait(false),
                remote);
        }

        if (local.IsDirty || remote.IsDirty)
        {
            var dirtySides = string.Join(
                "、",
                new[]
                {
                    local.IsDirty ? "本地" : null,
                    remote.IsDirty ? "远端" : null,
                }.Where(side => side is not null));

            return new GitHistoryReconcileResult(
                false,
                false,
                $"Git 历史交接已停止：{dirtySides}工作区有未提交改动。请让当前 agent 先提交或明确处理改动后再同步。",
                local,
                remote);
        }

        if (local.IsDetached || remote.IsDetached)
        {
            return new GitHistoryReconcileResult(
                false,
                false,
                "Git 历史交接已停止：两端都必须处于命名分支，不能从 detached HEAD 自动判断交接目标。",
                local,
                remote);
        }

        var git = RequireGit();
        var remoteBundle = $"/tmp/serversync-git-{Guid.NewGuid():N}.bundle";
        var localBundle = Path.Combine(
            Path.GetTempPath(),
            $"serversync-git-{Guid.NewGuid():N}.bundle");

        try
        {
            await DownloadRemoteBundleAsync(
                workspace,
                remoteBundle,
                localBundle,
                ct).ConfigureAwait(false);

            await FetchBundleAsync(
                git,
                workspace.LocalPath,
                localBundle,
                RemoteTrackingPrefix,
                ct).ConfigureAwait(false);

            var remoteRef = RemoteTrackingPrefix + remote.Branch;
            var localAhead = await IsAncestorAsync(
                git, workspace.LocalPath, local.Head, remoteRef, ct).ConfigureAwait(false);
            var remoteAhead = await IsAncestorAsync(
                git, workspace.LocalPath, remoteRef, local.Head, ct).ConfigureAwait(false);

            if (localAhead && !remoteAhead)
            {
                await CheckoutLocalBranchAtAsync(
                    workspace.LocalPath,
                    remote.Branch,
                    remoteRef,
                    ct).ConfigureAwait(false);

                var updatedLocal = await InspectLocalAsync(
                    workspace.LocalPath, ct).ConfigureAwait(false);
                if (!string.Equals(updatedLocal.Head, remote.Head,
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"本地 Git 快进后校验失败：期望 {remote.Head}，实际 {updatedLocal.Head}");
                }

                return new GitHistoryReconcileResult(
                    true,
                    true,
                    $"远端 Git 已快进到本地：{remote.Branch}@{Short(remote.Head)}；完整历史已导入",
                    updatedLocal,
                    remote);
            }

            if (remoteAhead && !localAhead)
            {
                await UploadLocalBundleAsync(
                    workspace,
                    git,
                    local.Head,
                    local.Branch,
                    localBundle,
                    ct).ConfigureAwait(false);

                var updatedRemote = await InspectRemoteAsync(
                    workspace, ct).ConfigureAwait(false);
                if (!string.Equals(updatedRemote.Head, local.Head,
                        StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(updatedRemote.Branch, local.Branch,
                        StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        "远端 Git 快进后校验失败：活动分支或 HEAD 与本地不一致");
                }

                return new GitHistoryReconcileResult(
                    true,
                    true,
                    $"本地 Git 已快进到远端：{local.Branch}@{Short(local.Head)}；完整历史已上传",
                    local,
                    updatedRemote);
            }

            return new GitHistoryReconcileResult(
                false,
                false,
                $"Git 历史已分叉，无法安全自动覆盖：本地 {local.Branch}@{Short(local.Head)}，" +
                $"远端 {remote.Branch}@{Short(remote.Head)}。请先在一端合并另一端分支，再重新扫描同步。",
                local,
                remote);
        }
        finally
        {
            TryDelete(localBundle);
            await TryRemoteCleanupAsync(workspace, remoteBundle).ConfigureAwait(false);
        }
    }

    /// <summary>用于单元测试和诊断：解析远端状态命令输出。</summary>
    internal static GitRepositoryState ParseRepositoryState(string output)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var separator = line.IndexOf(':', StringComparison.Ordinal);
            if (separator <= 0)
            {
                continue;
            }

            values[line[..separator]] = line[(separator + 1)..];
        }

        var repository = values.TryGetValue("repo", out var repo) && repo == "1";
        var branch = values.TryGetValue("branch", out var branchValue)
            ? branchValue.Trim()
            : string.Empty;
        var head = values.TryGetValue("head", out var headValue)
            ? headValue.Trim()
            : string.Empty;
        var dirty = values.TryGetValue("dirty", out var dirtyValue) && dirtyValue == "1";
        var detached = repository && (branch.Length == 0 ||
            string.Equals(branch, "DETACHED", StringComparison.Ordinal));

        return new GitRepositoryState(
            repository,
            branch,
            head,
            detached,
            dirty,
            repository && head.Length > 0);
    }

    /// <summary>用于测试：构造只读远端 Git 状态命令。</summary>
    internal static string BuildRemoteInspectionCommand(string remoteRoot) =>
        "if ! command -v git >/dev/null 2>&1; then " +
        $"if [ -e {RemotePathExpression($"{remoteRoot.TrimEnd('/')}/.git")} ]; then echo git-missing=1 >&2; exit 127; " +
        "else echo repo:0; exit 0; fi; fi; " +
        $"if ! git -C {RemotePathExpression(remoteRoot)} rev-parse --is-inside-work-tree " +
        ">/dev/null 2>&1; then echo repo:0; exit 0; fi; " +
        "echo repo:1; " +
        $"printf 'branch:%s\\n' \"$(git -C {RemotePathExpression(remoteRoot)} " +
        "symbolic-ref --quiet --short HEAD || printf DETACHED)\"; " +
        $"if git -C {RemotePathExpression(remoteRoot)} rev-parse --verify HEAD " +
        $">/dev/null 2>&1; then printf 'head:%s\\n' \"$(git -C {RemotePathExpression(remoteRoot)} rev-parse HEAD)\"; else echo head:; fi; " +
        $"if test -n \"$(git -C {RemotePathExpression(remoteRoot)} status " +
        "--porcelain=v1 --untracked-files=all -- " +
        "':(exclude).serversync-trash/**' " +
        "':(exclude).serversync-tmp-*' " +
        "':(exclude).serversync-manifest.jsonl' | head -n 1)\"; then " +
        "echo dirty:1; else echo dirty:0; fi";

    private async Task<GitRepositoryState> InspectLocalAsync(
        string localPath,
        CancellationToken ct)
    {
        var marker = Path.Combine(localPath, ".git");
        if (!Directory.Exists(marker) && !File.Exists(marker))
        {
            return EmptyState();
        }

        var git = RequireGit();
        var inside = await RunGitAsync(
            git, localPath, ["rev-parse", "--is-inside-work-tree"], ct)
            .ConfigureAwait(false);
        if (!inside.Success ||
            !inside.StdOut.Trim().Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            return new GitRepositoryState(
                false,
                string.Empty,
                string.Empty,
                false,
                false,
                false,
                "本地 .git 无法识别为工作树仓库");
        }

        var branchResult = await RunGitAsync(
            git, localPath, ["symbolic-ref", "--quiet", "--short", "HEAD"], ct)
            .ConfigureAwait(false);
        var branch = branchResult.Success
            ? branchResult.StdOut.Trim()
            : "DETACHED";

        var headResult = await RunGitAsync(
            git, localPath, ["rev-parse", "--verify", "HEAD"], ct)
            .ConfigureAwait(false);
        var head = headResult.Success ? headResult.StdOut.Trim() : string.Empty;

        var status = await RunGitAsync(
            git,
            localPath,
            [
                "status",
                "--porcelain=v1",
                "--untracked-files=all",
                "--",
                ":(exclude).serversync-trash/**",
                ":(exclude).serversync-tmp-*",
                ":(exclude).serversync-manifest.jsonl",
            ],
            ct)
            .ConfigureAwait(false);

        return new GitRepositoryState(
            true,
            branch,
            head,
            string.Equals(branch, "DETACHED", StringComparison.Ordinal) || branch.Length == 0,
            !status.Success || !string.IsNullOrWhiteSpace(status.StdOut),
            head.Length > 0,
            status.Success ? null : status.Combined);
    }

    private async Task<GitRepositoryState> InspectRemoteAsync(
        Workspace workspace,
        CancellationToken ct)
    {
        var ssh = ToolLocator.FindSsh()
            ?? throw new InvalidOperationException("未找到 ssh.exe，无法检查远端 Git 历史");
        var result = await RunSshAsync(
            workspace,
            ssh,
            BuildRemoteInspectionCommand(workspace.RemotePath),
            TimeSpan.FromMinutes(2),
            ct).ConfigureAwait(false);

        if (!result.Success && result.StdOut.Contains("repo:0", StringComparison.Ordinal))
        {
            return EmptyState();
        }

        if (!result.Success && result.StdErr.Contains("git-missing=1", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "远端同步目录存在 .git，但远端没有可用的 git 命令");
        }

        if (!result.Success)
        {
            throw new ProcessException($"检查远端 Git 状态失败：{result.Combined}", result);
        }

        return ParseRepositoryState(result.StdOut);
    }

    private async Task DownloadRemoteBundleAsync(
        Workspace workspace,
        string remoteBundle,
        string localBundle,
        CancellationToken ct)
    {
        var ssh = ToolLocator.FindSsh()
            ?? throw new InvalidOperationException("未找到 ssh.exe，无法导出远端 Git 历史");
        var scp = ToolLocator.FindScp()
            ?? throw new InvalidOperationException("未找到 scp.exe，无法传输 Git 历史");

        var create = await RunSshAsync(
            workspace,
            ssh,
            $"git -C {RemotePathExpression(workspace.RemotePath)} bundle create " +
            $"{RemoteScanner.ShellQuote(remoteBundle)} --all",
            TimeSpan.FromMinutes(5),
            ct).ConfigureAwait(false);
        if (!create.Success)
        {
            throw new ProcessException($"导出远端 Git 历史失败：{create.Combined}", create);
        }

        var copy = await _runner.RunAsync(
            scp,
            BuildScpArguments(workspace, remoteBundle, localBundle, download: true),
            TimeSpan.FromMinutes(10),
            ct: ct).ConfigureAwait(false);
        if (!copy.Success)
        {
            throw new ProcessException($"下载远端 Git 历史失败：{copy.Combined}", copy);
        }
    }

    private async Task FetchBundleAsync(
        string git,
        string localPath,
        string bundle,
        string trackingPrefix,
        CancellationToken ct)
    {
        var fetch = await RunGitAsync(
            git,
            localPath,
            [
                "fetch", "--force", bundle,
                $"refs/heads/*:{trackingPrefix}*",
                "+refs/tags/*:refs/tags/*",
            ],
            ct).ConfigureAwait(false);
        if (!fetch.Success)
        {
            throw new ProcessException($"导入 Git 历史失败：{fetch.Combined}", fetch);
        }
    }

    private async Task UploadLocalBundleAsync(
        Workspace workspace,
        string git,
        string localHead,
        string localBranch,
        string localBundle,
        CancellationToken ct)
    {
        var ssh = ToolLocator.FindSsh()
            ?? throw new InvalidOperationException("未找到 ssh.exe，无法更新远端 Git 历史");
        var scp = ToolLocator.FindScp()
            ?? throw new InvalidOperationException("未找到 scp.exe，无法传输 Git 历史");
        var remoteBundle = $"/tmp/serversync-git-{Guid.NewGuid():N}.bundle";

        var create = await RunGitAsync(
            git,
            workspace.LocalPath,
            ["bundle", "create", localBundle, "--all"],
            ct).ConfigureAwait(false);
        if (!create.Success)
        {
            throw new ProcessException($"导出本地 Git 历史失败：{create.Combined}", create);
        }

        try
        {
            var copy = await _runner.RunAsync(
                scp,
                BuildScpArguments(workspace, localBundle, remoteBundle, download: false),
                TimeSpan.FromMinutes(10),
                ct: ct).ConfigureAwait(false);
            if (!copy.Success)
            {
                throw new ProcessException($"上传本地 Git 历史失败：{copy.Combined}", copy);
            }

            var result = await RunSshAsync(
                workspace,
                ssh,
                BuildRemoteImportCommand(
                    workspace.RemotePath,
                    remoteBundle,
                    localBranch,
                    localHead),
                TimeSpan.FromMinutes(10),
                ct).ConfigureAwait(false);
            if (!result.Success)
            {
                throw new ProcessException($"更新远端 Git 工作树失败：{result.Combined}", result);
            }
        }
        finally
        {
            await TryRemoteCleanupAsync(workspace, remoteBundle).ConfigureAwait(false);
        }
    }

    /// <summary>用于测试：构造远端 bundle 导入和快进命令。</summary>
    internal static string BuildRemoteImportCommand(
        string remoteRoot,
        string bundle,
        string branch,
        string head)
    {
        var root = RemotePathExpression(remoteRoot);
        var bundlePath = RemoteScanner.ShellQuote(bundle);
        var remoteRef = RemoteScanner.ShellQuote(LocalTrackingPrefix + branch);
        var branchRef = RemoteScanner.ShellQuote($"refs/heads/{branch}");

        return "set -e; " +
            $"git -C {root} fetch --force {bundlePath} " +
            $"'refs/heads/*:{LocalTrackingPrefix}*' '+refs/tags/*:refs/tags/*'; " +
            $"if git -C {root} show-ref --verify --quiet {branchRef}; then " +
            $"git -C {root} checkout --quiet {RemoteScanner.ShellQuote(branch)}; " +
            "else " +
            $"git -C {root} checkout --quiet -b {RemoteScanner.ShellQuote(branch)} {remoteRef}; " +
            "fi; " +
            $"git -C {root} merge --ff-only {remoteRef}; " +
            $"test \"$(git -C {root} rev-parse HEAD)\" = {RemoteScanner.ShellQuote(head)}";
    }

    private async Task CheckoutLocalBranchAtAsync(
        string localPath,
        string branch,
        string reference,
        CancellationToken ct)
    {
        var git = RequireGit();
        ValidateBranch(branch);

        var branchRef = $"refs/heads/{branch}";
        var exists = await RunGitAsync(
            git,
            localPath,
            ["show-ref", "--verify", "--quiet", branchRef],
            ct).ConfigureAwait(false);
        if (exists.ExitCode > 1)
        {
            throw new ProcessException($"检查本地 Git 分支失败：{exists.Combined}", exists);
        }

        ProcessResult checkout;
        if (exists.Success)
        {
            checkout = await RunGitAsync(
                git, localPath, ["checkout", "--quiet", branch], ct).ConfigureAwait(false);
        }
        else
        {
            checkout = await RunGitAsync(
                git,
                localPath,
                ["checkout", "--quiet", "-b", branch, reference],
                ct).ConfigureAwait(false);
        }

        if (!checkout.Success)
        {
            throw new ProcessException($"切换本地 Git 分支失败：{checkout.Combined}", checkout);
        }

        var merge = await RunGitAsync(
            git, localPath, ["merge", "--ff-only", reference], ct).ConfigureAwait(false);
        if (!merge.Success)
        {
            throw new ProcessException($"本地 Git 快进失败：{merge.Combined}", merge);
        }
    }

    private async Task<bool> IsAncestorAsync(
        string git,
        string localPath,
        string ancestor,
        string descendant,
        CancellationToken ct)
    {
        var result = await RunGitAsync(
            git,
            localPath,
            ["merge-base", "--is-ancestor", ancestor, descendant],
            ct).ConfigureAwait(false);
        if (result.ExitCode is 0 or 1)
        {
            return result.ExitCode == 0;
        }

        throw new ProcessException($"判断 Git 历史关系失败：{result.Combined}", result);
    }

    private async Task<ProcessResult> RunGitAsync(
        string git,
        string localPath,
        IReadOnlyList<string> command,
        CancellationToken ct) =>
        await _runner.RunAsync(
            git,
            ["-C", localPath, .. command],
            TimeSpan.FromMinutes(10),
            ct: ct).ConfigureAwait(false);

    private async Task<ProcessResult> RunSshAsync(
        Workspace workspace,
        string ssh,
        string command,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var args = BuildSshArguments(workspace, command);
        return await _runner.RunAsync(ssh, args, timeout, ct: ct).ConfigureAwait(false);
    }

    private static List<string> BuildSshArguments(Workspace workspace, string command)
    {
        var args = new List<string>
        {
            "-o", "BatchMode=yes",
            "-o", "ConnectTimeout=10",
            "-o", "ServerAliveInterval=30",
        };
        if (workspace.SshPort is int port)
        {
            args.Add("-p");
            args.Add(port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        args.Add(SshTarget(workspace));
        args.Add(command);
        return args;
    }

    private static List<string> BuildScpArguments(
        Workspace workspace,
        string source,
        string target,
        bool download)
    {
        var args = new List<string>
        {
            "-q",
            "-o", "BatchMode=yes",
            "-o", "ConnectTimeout=10",
        };
        if (workspace.SshPort is int port)
        {
            args.Add("-P");
            args.Add(port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (download)
        {
            args.Add($"{SshTarget(workspace)}:{source}");
            args.Add(target);
        }
        else
        {
            args.Add(source);
            args.Add($"{SshTarget(workspace)}:{target}");
        }

        return args;
    }

    private async Task TryRemoteCleanupAsync(Workspace workspace, string remotePath)
    {
        try
        {
            var ssh = ToolLocator.FindSsh();
            if (ssh is null)
            {
                return;
            }

            await RunSshAsync(
                workspace,
                ssh,
                $"rm -f -- {RemoteScanner.ShellQuote(remotePath)}",
                TimeSpan.FromSeconds(30),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // 临时 bundle 位于 /tmp，清理失败不掩盖主流程结果。
        }
    }

    private string RequireGit() =>
        ToolLocator.FindGit()
        ?? throw new InvalidOperationException(
            "未找到 git.exe。Git 历史交接需要安装 Git；普通非 Git 项目仍可继续文件同步。");

    private static GitRepositoryState EmptyState() =>
        new(false, string.Empty, string.Empty, false, false, false);

    private static void ValidateBranch(string branch)
    {
        if (string.IsNullOrWhiteSpace(branch) ||
            string.Equals(branch, "DETACHED", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Git 分支名为空或处于 detached HEAD");
        }
    }

    private static string Short(string value) =>
        value.Length <= 12 ? value : value[..12];

    private static string SshTarget(Workspace workspace)
    {
        var host = workspace.SshHost.Trim();
        return string.IsNullOrWhiteSpace(workspace.SshUser) || host.Contains('@', StringComparison.Ordinal)
            ? host
            : $"{workspace.SshUser}@{host}";
    }

    private static string RemotePathExpression(string path)
    {
        var trimmed = path.Trim();
        if (trimmed == "~")
        {
            return "\"$HOME\"";
        }

        if (trimmed.StartsWith("~/", StringComparison.Ordinal))
        {
            return "\"$HOME/\"" + RemoteScanner.ShellQuote(trimmed[2..]);
        }

        return RemoteScanner.ShellQuote(trimmed);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 临时文件清理失败不掩盖 Git 交接结果。
        }
    }
}
