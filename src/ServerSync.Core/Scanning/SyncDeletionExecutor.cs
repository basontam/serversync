using System.Globalization;
using ServerSync.Core.Models;
using ServerSync.Core.Observability;
using ServerSync.Core.Platform;

namespace ServerSync.Core.Scanning;

/// <summary>
/// 落实 DiffScanner 产生的删除计划。
///
/// Mutagen 的 flush 只会根据它自己的同步状态做合并，不能保证应用刚刚展示的
///「远端已删、本地也删」计划不会被仍存在的一端重新推回。因此删除项必须在
/// flush/create 前先落地；普通新增和修改仍交给 Mutagen 处理，按时间选出的
/// 双端修改先完整暂存源文件，再原子替换目标，绝不制造可回传的删除。
/// </summary>
public sealed class SyncDeletionExecutor(ProcessRunner? runner = null)
{
    private readonly ProcessRunner _runner = runner ?? new ProcessRunner();

    /// <summary>
    /// 执行选中的删除项，以及已确认方向的目标文件安全替换。
    /// 默认移动到两端同步根下的内置回收站，避免误删不可恢复。
    /// 远端删除使用一条 SSH 命令批量完成，避免每个文件建立一次连接。
    /// </summary>
    public async Task<int> ApplyAsync(
        Workspace workspace,
        Guid operationId,
        IEnumerable<FileChange> changes,
        StateStore store,
        string? sshPath = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(store);

        var selectedChanges = changes.ToList();
        var deletes = TopLevelDeletes(selectedChanges);
        var batch = StateStore.NewTrashBatch(operationId);
        var applied = 0;
        foreach (var change in selectedChanges.Where(c =>
                     c.RequiresTargetReset && c.Kind == ChangeKind.Modify && !c.IsExcluded))
        {
            await ReplaceTargetAsync(workspace, change, batch, store, sshPath, ct).ConfigureAwait(false);
            applied++;
        }
        applied += ApplyLocalDeletes(workspace, deletes, batch, store);
        applied += await ApplyRemoteDeletesAsync(
            workspace, deletes, batch, store, sshPath, ct).ConfigureAwait(false);
        return applied;
    }

    private async Task ReplaceTargetAsync(Workspace ws, FileChange change, string batch,
        StateStore store, string? sshPath, CancellationToken ct)
    {
        var path = ValidateRelativePath(ws, change.Path);
        if (change.IsDir)
            throw new IOException($"目录类型冲突不能自动覆盖，请重新扫描并检查：{path}");
        var scp = ToolLocator.FindScp() ?? throw new IOException("未找到 scp，无法安全替换文件");
        var ssh = sshPath ?? ToolLocator.FindSsh() ?? throw new IOException("未找到 ssh");
        var trashPath = TrashRelativePath(batch, path);
        var local = LocalFullPath(ws, path);
        var remote = WinPath.ToRemote(ws.RemotePath, path);
        var token = Guid.NewGuid().ToString("N");
        var args = new List<string> { "-p", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10" };
        if (ws.SshPort is int port) { args.Add("-P"); args.Add(port.ToString(CultureInfo.InvariantCulture)); }
        async Task RunRemote(string command)
        {
            var sshArgs = new List<string> { "-o", "BatchMode=yes" };
            if (ws.SshPort is int p) { sshArgs.Add("-p"); sshArgs.Add(p.ToString(CultureInfo.InvariantCulture)); }
            sshArgs.Add(SshTarget(ws)); sshArgs.Add(command);
            var result = await _runner.RunAsync(ssh, sshArgs, TimeSpan.FromMinutes(2), ct: ct).ConfigureAwait(false);
            if (!result.Success) throw new IOException($"安全替换失败：{path}：{result.Combined}");
        }
        if (change.Flow == ChangeFlow.RemoteToLocal)
        {
            // 暂存与目标处于同一文件系统，目标始终存在；下载失败不触碰目标。
            var stage = LocalFullPath(ws, $".serversync-trash/staging-{token}/payload");
            Directory.CreateDirectory(Path.GetDirectoryName(stage)!);
            try
            {
                args.Add($"{SshTarget(ws)}:{remote}"); args.Add(stage);
                var copy = await _runner.RunAsync(scp, args, TimeSpan.FromMinutes(10), ct: ct).ConfigureAwait(false);
                if (!copy.Success) throw new IOException($"下载替换文件失败：{path}：{copy.Combined}");
                ct.ThrowIfCancellationRequested();
                Directory.CreateDirectory(Path.GetDirectoryName(local)!);
                var backup = LocalFullPath(ws, trashPath);
                var oldSize = File.Exists(local) ? new FileInfo(local).Length : 0;
                if (File.Exists(local))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                    File.Replace(stage, local, ws.Options.UseTrash ? backup : null);
                    if (ws.Options.UseTrash)
                        store.RecordTrash(ws.Id, batch, Endpoint.Local, path, trashPath, false,
                            oldSize, ws.Options.TrashRetentionDays);
                }
                else File.Move(stage, local);
            }
            finally { if (File.Exists(stage)) File.Delete(stage); }
        }
        else
        {
            var stage = WinPath.ToRemote(ws.RemotePath, $".serversync-trash/staging-{token}/payload");
            var backup = WinPath.ToRemote(ws.RemotePath, trashPath);
            var q = RemoteScanner.ShellQuote;
            await RunRemote($"mkdir -p -- {q(stage[..stage.LastIndexOf('/')])}");
            args.Add(local); args.Add($"{SshTarget(ws)}:{stage}");
            var copy = await _runner.RunAsync(scp, args, TimeSpan.FromMinutes(10), ct: ct).ConfigureAwait(false);
            if (!copy.Success) throw new IOException($"上传替换文件失败：{path}：{copy.Combined}");
            ct.ThrowIfCancellationRequested();
            // 备份用复制，随后同文件系统 rename；目标没有缺失窗口。
            await RunRemote("set -e; " +
                $"test ! -d {q(remote)}; mkdir -p -- {q(remote[..remote.LastIndexOf('/')])}; " +
                (ws.Options.UseTrash ? $"if [ -f {q(remote)} ]; then mkdir -p -- {q(backup[..backup.LastIndexOf('/')])}; cp -p -- {q(remote)} {q(backup)}; fi; " : "") +
                $"mv -f -- {q(stage)} {q(remote)}");
            if (ws.Options.UseTrash)
                store.RecordTrash(ws.Id, batch, Endpoint.Remote, path, trashPath, false,
                    change.TargetBytes, ws.Options.TrashRetentionDays);
        }
    }

    /// <summary>生成单项远端删除命令，供测试和诊断使用。</summary>
    public static string BuildRemoteDeleteCommand(
        Workspace workspace,
        string batch,
        string relativePath,
        bool useTrash)
    {
        var path = ValidateRelativePath(workspace, relativePath);
        ValidateBatch(batch);
        return BuildRemoteDeleteStep(workspace, batch, path, useTrash, marker: null);
    }

    private static List<FileChange> TopLevelDeletes(IEnumerable<FileChange> changes)
    {
        var candidates = changes
            .Where(c => c.Kind == ChangeKind.Delete && !c.IsExcluded)
            .Select(c => (Change: c, Path: NormalizeRelativePath(c.Path)))
            .OrderBy(x => x.Path, StringComparer.Ordinal)
            .ToList();

        return candidates
            .Where(candidate => !candidates.Any(parent =>
                parent.Change.IsDir &&
                candidate.Path.StartsWith(parent.Path + "/", StringComparison.Ordinal)))
            .Select(x => x.Change with { Path = x.Path })
            .ToList();
    }

    private int ApplyLocalDeletes(
        Workspace workspace,
        IReadOnlyList<FileChange> deletes,
        string batch,
        StateStore store)
    {
        var applied = 0;
        foreach (var change in deletes.Where(c => c.Flow == ChangeFlow.RemoteToLocal))
        {
            var path = ValidateRelativePath(workspace, change.Path);
            var fullPath = LocalFullPath(workspace, path);
            if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
            {
                continue;
            }

            var isDirectory = change.IsDir || Directory.Exists(fullPath);
            if (workspace.Options.UseTrash)
            {
                var trashRelativePath = TrashRelativePath(batch, path);
                var trashFullPath = LocalFullPath(workspace, trashRelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(trashFullPath)!);

                if (isDirectory)
                {
                    Directory.Move(fullPath, trashFullPath);
                }
                else
                {
                    File.Move(fullPath, trashFullPath);
                }

                store.RecordTrash(
                    workspace.Id,
                    batch,
                    Endpoint.Local,
                    path,
                    trashRelativePath,
                    isDirectory,
                    change.SourceBytes,
                    workspace.Options.TrashRetentionDays);
            }
            else if (isDirectory)
            {
                Directory.Delete(fullPath, recursive: true);
            }
            else
            {
                File.Delete(fullPath);
            }

            applied++;
        }

        return applied;
    }

    private async Task<int> ApplyRemoteDeletesAsync(
        Workspace workspace,
        IReadOnlyList<FileChange> deletes,
        string batch,
        StateStore store,
        string? sshPath,
        CancellationToken ct)
    {
        var remoteDeletes = deletes
            .Where(c => c.Flow == ChangeFlow.LocalToRemote)
            .Select(c => c with { Path = ValidateRelativePath(workspace, c.Path) })
            .ToList();

        if (remoteDeletes.Count == 0)
        {
            return 0;
        }

        var ssh = sshPath ?? ToolLocator.FindSsh()
            ?? throw new InvalidOperationException("未找到 ssh.exe，无法落实远端删除");

        var markers = remoteDeletes
            .Select((_, index) => $"serversync_deleted_{index}")
            .ToList();
        var command = "set -e; " + string.Join(
            " ; ",
            remoteDeletes.Select((change, index) =>
                BuildRemoteDeleteStep(
                    workspace,
                    batch,
                    change.Path,
                    workspace.Options.UseTrash,
                    markers[index])));

        var args = new List<string>
        {
            "-o", "BatchMode=yes",
            "-o", "ConnectTimeout=10",
            "-o", "ServerAliveInterval=30",
        };
        if (workspace.SshPort is int port)
        {
            args.Add("-p");
            args.Add(port.ToString(CultureInfo.InvariantCulture));
        }

        args.Add(SshTarget(workspace));
        args.Add(command);

        var result = await _runner.RunAsync(
            ssh,
            args,
            TimeSpan.FromMinutes(2),
            ct: ct).ConfigureAwait(false);

        if (!result.Success)
        {
            throw new ProcessException($"落实远端删除失败：{result.Combined}", result);
        }

        var applied = 0;
        foreach (var (change, marker) in remoteDeletes.Zip(markers))
        {
            if (!result.StdOut.Contains(marker, StringComparison.Ordinal))
            {
                continue;
            }

            if (workspace.Options.UseTrash)
            {
                var path = ValidateRelativePath(workspace, change.Path);
                store.RecordTrash(
                    workspace.Id,
                    batch,
                    Endpoint.Remote,
                    path,
                    TrashRelativePath(batch, path),
                    change.IsDir,
                    change.SourceBytes,
                    workspace.Options.TrashRetentionDays);
            }

            applied++;
        }

        return applied;
    }

    private static string BuildRemoteDeleteStep(
        Workspace workspace,
        string batch,
        string relativePath,
        bool useTrash,
        string? marker)
    {
        var path = ValidateRelativePath(workspace, relativePath);
        ValidateBatch(batch);

        var source = WinPath.ToRemote(workspace.RemotePath, path);
        string action;
        if (useTrash)
        {
            var trash = WinPath.ToRemote(workspace.RemotePath, TrashRelativePath(batch, path));
            var parent = trash[..trash.LastIndexOf('/')];
            action = $"mkdir -p {RemoteScanner.ShellQuote(parent)} && " +
                     $"mv -- {RemoteScanner.ShellQuote(source)} {RemoteScanner.ShellQuote(trash)}";
        }
        else
        {
            action = $"rm -rf -- {RemoteScanner.ShellQuote(source)}";
        }

        var output = marker is null
            ? string.Empty
            : $" && printf '%s\\n' {RemoteScanner.ShellQuote(marker)}";

        return $"if [ -e {RemoteScanner.ShellQuote(source)} ] || " +
               $"[ -L {RemoteScanner.ShellQuote(source)} ]; then {action}{output}; fi";
    }

    private static string LocalFullPath(Workspace workspace, string relativePath)
    {
        var root = Path.GetFullPath(workspace.LocalPath);
        var full = Path.GetFullPath(Path.Combine(
            root,
            relativePath.Replace('/', Path.DirectorySeparatorChar)));
        var relative = Path.GetRelativePath(root, full);
        if (Path.IsPathRooted(relative) ||
            relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new ArgumentException($"删除路径不在本地同步根内：{relativePath}", nameof(relativePath));
        }

        return full;
    }

    private static string ValidateRelativePath(Workspace workspace, string relativePath) =>
        ValidateRelativePathCore(workspace, relativePath);

    private static string NormalizeRelativePath(string relativePath)
    {
        var raw = relativePath.Replace('\\', '/');
        if (raw.Length == 0 || raw.StartsWith("/", StringComparison.Ordinal) ||
            raw.EndsWith("/", StringComparison.Ordinal))
        {
            throw new ArgumentException($"删除路径不是有效的相对路径：{relativePath}", nameof(relativePath));
        }

        var parts = raw.Split('/');
        if (parts.Any(part => part.Length == 0 || part is "." or ".."))
        {
            throw new ArgumentException($"删除路径包含目录穿越或空段：{relativePath}", nameof(relativePath));
        }

        var normalized = WinPath.Normalize(raw);
        if (!string.Equals(raw, normalized, StringComparison.Ordinal))
        {
            throw new ArgumentException($"删除路径未规范化：{relativePath}", nameof(relativePath));
        }

        return normalized;
    }

    private static string ValidateRelativePathCore(Workspace workspace, string relativePath)
    {
        var path = NormalizeRelativePath(relativePath);
        var issue = WinPath.Validate(path, workspace.LocalPath, longPathsEnabled: true);
        if (issue is not null)
        {
            throw new ArgumentException($"删除路径不合法（{issue}）：{relativePath}", nameof(relativePath));
        }

        if (path.Equals(".serversync-trash", StringComparison.Ordinal) ||
            path.StartsWith(".serversync-trash/", StringComparison.Ordinal))
        {
            throw new ArgumentException("不能删除 ServerSync 内置回收站路径", nameof(relativePath));
        }

        return path;
    }

    private static string TrashRelativePath(string batch, string relativePath) =>
        $".serversync-trash/{batch}/{relativePath}";

    private static void ValidateBatch(string batch)
    {
        if (string.IsNullOrWhiteSpace(batch) ||
            batch.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
        {
            throw new ArgumentException("回收站批次名不合法", nameof(batch));
        }
    }

    private static string SshTarget(Workspace workspace)
    {
        var host = workspace.SshHost.Trim();
        return string.IsNullOrWhiteSpace(workspace.SshUser) || host.Contains('@', StringComparison.Ordinal)
            ? host
            : $"{workspace.SshUser}@{host}";
    }
}
