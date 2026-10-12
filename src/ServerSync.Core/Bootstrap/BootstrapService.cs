using System.IO.Compression;
using System.Text;
using ServerSync.Core.Git;
using ServerSync.Core.Models;
using ServerSync.Core.Observability;
using ServerSync.Core.Platform;
using ServerSync.Core.Scanning;

namespace ServerSync.Core.Bootstrap;

public sealed class BootstrapException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public enum BootstrapPhase
{
    Probing,
    Packing,
    Transferring,
    Extracting,
    Restoring,
    Verifying,
    Committing,
}

/// <summary>
/// 首包进度。OverallFraction 为三阶段加权的总进度：
/// 打包 [0.05,0.15) / 传输 [0.15,0.75) / 解压 [0.75,0.95)，见规格 §8.5。
/// </summary>
public sealed record BootstrapProgress(
    BootstrapPhase Phase,
    string Message,
    long CompletedBytes = 0,
    long TotalBytes = 0,
    int CompletedItems = 0,
    int TotalItems = 0)
{
    /// <summary>
    /// 加权总进度，恒在 [0,1]。总量未知时取该阶段起点；
    /// 估算偏小导致超出总量时钳制到阶段上限。
    /// </summary>
    public double OverallFraction => Phase switch
    {
        BootstrapPhase.Probing => 0.02,
        BootstrapPhase.Packing => 0.05 + 0.10 * Frac(CompletedItems, TotalItems),
        BootstrapPhase.Transferring => 0.15 + 0.60 * Frac(CompletedBytes, TotalBytes),
        BootstrapPhase.Extracting => 0.75 + 0.20 * Frac(CompletedItems, TotalItems),
        BootstrapPhase.Restoring => 0.95,
        BootstrapPhase.Verifying => 0.97,
        BootstrapPhase.Committing => 1.0,
        _ => 0,
    };

    private static double Frac(long done, long total) =>
        total <= 0 ? 0 : Math.Clamp((double)done / total, 0, 1);
}

public sealed record BootstrapResult(
    bool Success,
    ArchiveFormat Format,
    int FileCount,
    int DirCount,
    long TotalBytes,
    TimeSpan Elapsed,
    string? Error = null,
    List<string>? Warnings = null)
{
    /// <summary>首包是否同时复核了两端完整 Git 历史。</summary>
    public bool GitHistoryIncluded { get; init; }

    public string? DiagnosticLogPath { get; init; }

    public static BootstrapResult Fail(string error, TimeSpan elapsed) =>
        new(false, ArchiveFormat.Auto, 0, 0, 0, elapsed, error);
}

/// <summary>
/// 首包同步：目标端为空时，全量打包 → 传输 → 原子落位 → 写基线快照。
///
/// 格式决策（方案 §5.2）：
///   tar.gz（默认）：可管道流式；mtime/权限/软链原生保真，无需还原
///   zip/7z：中央目录在尾部无法流式 → 整包落盘；mtime 保真取决于打包工具
///           → 强制 manifest + RestoreAttributes 还原 pass
///
/// 原子性：解压到 &lt;target&gt;/.serversync-tmp-&lt;guid&gt;/ → 校验 → MoveContentsUp。
/// 临时目录必须在 target 内部以保证同卷（放 %TEMP% 可能跨卷，rename 退化成复制）。
/// </summary>
public sealed class BootstrapService(ProcessRunner? runner = null)
{
    private readonly ProcessRunner _runner = runner ?? new ProcessRunner();

    // ================================================================
    //  首包判定
    // ================================================================

    /// <summary>
    /// 三条件任一成立即走首包：目录不存在 / 为空 / 无基线快照。
    /// 比原版只判「本地目录为空」更完备（补上远程为空与无快照两种场景）。
    /// </summary>
    public static bool NeedsBootstrap(bool rootExists, bool isEmpty, bool hasBaseline) =>
        !rootExists || isEmpty || !hasBaseline;

    // ================================================================
    //  下载（远端 → 本地）
    // ================================================================

    public async Task<BootstrapResult> PullAsync(
        Workspace ws,
        IProgress<BootstrapProgress>? progress = null,
        StateStore? store = null,
        CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var warnings = new List<string>();
        using var diagnostics = new BootstrapDiagnostics(ws.SshHost, ws.RemotePath, ws.LocalPath,
            ws.Options.DownloadBeforeExtract, progress);
        progress = diagnostics;

        try
        {
            Report(progress, BootstrapPhase.Probing, "探测远端能力…");

            // 一次远端扫描三用：能力探测（并行）、zip 空间估算、软链数量对比
            var scanner = new RemoteScanner(_runner);
            var capsTask = scanner.ProbeAsync(ws.SshHost, ws.RemotePath, ct: ct);
            var remoteTask = scanner.ScanAsync(
                ws.SshHost,
                ws.RemotePath,
                ws.ExcludeRules,
                ct: ct,
                includeGitMetadata: false);

            var caps = await capsTask.ConfigureAwait(false);
            var remote = await remoteTask.ConfigureAwait(false);

            if (!remote.RootExists)
            {
                diagnostics.Write("失败：远端源目录不存在");
                return BootstrapResult.Fail("远端源目录不存在", sw.Elapsed) with { DiagnosticLogPath = diagnostics.LogPath };
            }

            var remoteSymlinks = remote.Entries.Values.Count(e => e.IsSymlink);
            if (remoteSymlinks > 0)
            {
                warnings.Add(
                    $"远端含 {remoteSymlinks} 个符号链接。Windows 创建软链需要特权，" +
                    "本地扫描器默认跳过（ReparsePoint），这些条目不会同步 —— 属预期行为");
            }

            var format = caps.ChooseFormat(ws.Options.FirstSyncFormat);
            if (ws.Options.FirstSyncFormat != ArchiveFormat.Auto &&
                format != ws.Options.FirstSyncFormat)
            {
                warnings.Add($"偏好格式 {ws.Options.FirstSyncFormat} 远端不可用，回退 {format}");
            }

            // zip 需要远端额外一份磁盘（中央目录在尾部，无法流式）
            if (format is ArchiveFormat.Zip or ArchiveFormat.SevenZip &&
                !caps.HasRoomForArchive(remote.TotalBytes))
            {
                warnings.Add($"远端磁盘不足以打 {format} 包，回退 tar.gz");
                format = ArchiveFormat.TarGz;
            }

            // 首包下载是一次完整落位：远端没有的普通文件也要从本地移走，
            // 否则旧版本会残留并在后续扫描中再次显示为差异。.git 由 Git
            // 历史通道保留，不在这里删除，避免误丢本地提交对象。
            var localBefore = await Task.Run(
                () => new LocalScanner().Scan(
                    ws.LocalPath,
                    ws.ExcludeRules,
                    ct: ct,
                    includeGitMetadata: false),
                ct).ConfigureAwait(false);
            var localCleanup = BuildTargetCleanupChanges(
                localBefore.Entries,
                remote.Entries,
                ChangeFlow.RemoteToLocal);

            Directory.CreateDirectory(ws.LocalPath);
            // 临时目录放在 target 内部 → 同卷 → MoveContentsUp 的 rename 是原子的
            var tmp = Path.Combine(ws.LocalPath, $".serversync-tmp-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmp);   // 必须先建：本地 tar -C 需要已存在的目录

            try
            {
                switch (format)
                {
                    case ArchiveFormat.TarGz:
                        if (ws.Options.DownloadBeforeExtract)
                        {
                            await PullStoredTarGzAsync(ws, tmp, caps, progress, warnings, ct).ConfigureAwait(false);
                        }
                        else
                        {
                            await PullTarGzAsync(ws, tmp, progress, ct).ConfigureAwait(false);
                        }
                        break;

                    case ArchiveFormat.Zip:
                    case ArchiveFormat.SevenZip:
                        await PullArchiveAsync(ws, tmp, format, caps, progress, warnings, ct)
                                .ConfigureAwait(false);
                        break;

                    default:
                        throw new BootstrapException("FORMAT", $"暂不支持：{format}");
                }

                // 校验：只比较可在 Windows 工作树落位的实体文件，软链按既有
                // 约定告警而不把整包误判为失败。
                Report(progress, BootstrapPhase.Verifying, "校验解压结果…");
                var extracted = new LocalScanner().Scan(
                    tmp,
                    null,
                    ct: ct,
                    includeGitMetadata: false);
                var expectedFiles = remote.Entries.Values.Count(e =>
                    !e.IsDir && !e.IsSymlink);
                if (Math.Abs(extracted.FileCount - expectedFiles) >
                    Math.Max(5, expectedFiles * 0.05))
                {
                    throw new BootstrapException("COUNT_MISMATCH",
                        $"解压结果不符：期望 {expectedFiles} 文件，实际 {extracted.FileCount}");
                }

                VerifyEntries(remote.Entries, extracted.Entries, "临时解压目录");
                // 下载与解压成功之前不动原有本地内容。
                if (localCleanup.Count > 0)
                {
                    Report(progress, BootstrapPhase.Restoring,
                        $"将本地多余内容移入回收站（{localCleanup.Count} 项）…");
                    var removed = await ApplyBootstrapCleanupAsync(
                        ws, localCleanup, store, sshPath: null, ct).ConfigureAwait(false);
                    if (removed > 0) { warnings.Add($"已将 {removed} 个本地多余条目移入回收站"); }
                }

                // 先落位，再扫描真实目标。此前在 MoveContentsUp 之前写基线，
                // 一旦落位覆盖/合并失败，基线就会与本地目录不一致。
                Report(progress, BootstrapPhase.Committing, "落位并复核目标目录…");
                MoveContentsUp(tmp, ws.LocalPath);

                // manifest 不进入用户目录
                var manifestPath = Path.Combine(ws.LocalPath, Manifest.FileName);
                if (File.Exists(manifestPath))
                {
                    File.Delete(manifestPath);
                }

                var scanned = await Task.Run(
                    () => new LocalScanner().Scan(
                        ws.LocalPath,
                        ws.ExcludeRules,
                        ct: ct,
                        includeGitMetadata: false),
                    ct).ConfigureAwait(false);
                VerifyEntries(
                    remote.Entries,
                    scanned.Entries,
                    "下载后本地目录");
                var gitHistoryIncluded = await VerifyGitMetadataAsync(
                    ws, sourceIsRemote: true, ct).ConfigureAwait(false);

                // 普通同步清单不包含 .git；基线也必须使用同一套规则，
                // 否则下一次扫描会把完整 Git 历史误报成删除差异。
                CreateBaseline(
                    ws,
                    scanned,
                    store,
                    $"bootstrap/{format}");

                sw.Stop();
                diagnostics.Write($"成功：{scanned.FileCount} 文件，{scanned.TotalBytes} 字节；Git 历史核验={gitHistoryIncluded}");
                return new BootstrapResult(
                    true, format, scanned.FileCount, scanned.DirCount,
                    scanned.TotalBytes, sw.Elapsed,
                    Warnings: warnings)
                {
                    GitHistoryIncluded = gitHistoryIncluded,
                    DiagnosticLogPath = diagnostics.LogPath,
                };
            }
            finally
            {
                SafeDelete(tmp);   // MoveContentsUp 成功后 tmp 已不存在；失败时清现场
            }
        }
        catch (BootstrapException ex)
        {
            sw.Stop();
            diagnostics.Write(ex.ToString());
            return BootstrapResult.Fail($"[{ex.Code}] {ex.Message}", sw.Elapsed) with { DiagnosticLogPath = diagnostics.LogPath };
        }
        catch (Exception ex)
        {
            sw.Stop();
            diagnostics.Write(ex.ToString());
            return BootstrapResult.Fail(ex.Message, sw.Elapsed) with { DiagnosticLogPath = diagnostics.LogPath };
        }
    }

    /// <summary>tar.gz：ssh 打包流式输出 → 本地 tar 边下边解，一次 IO。</summary>
    private async Task PullTarGzAsync(
        Workspace ws, string tmp, IProgress<BootstrapProgress>? progress, CancellationToken ct)
    {
        Report(progress, BootstrapPhase.Packing, "远端打包中（有 pigz 时使用双线程压缩）…");

        var ssh = ToolLocator.FindSsh() ?? throw new BootstrapException("NO_SSH", "未找到 ssh.exe");
        var tar = ToolLocator.FindTar() ?? throw new BootstrapException("NO_TAR", "未找到本地 tar.exe");

        var sshPsi = BootstrapTransfer.SshStartInfo(ssh, ws.SshHost, BuildStreamingTarCommand(ws));

        // tar.gz 流式无确定总量 → OverallFraction 停在传输段起点（契约行为）
        Report(progress, BootstrapPhase.Transferring, "流式传输中（边下边解）…");

        var tarPsi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = tar,
            WorkingDirectory = tmp,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        // 使用 ArgumentList 传递目录，避免中文路径、空格或引号被 Windows
        // 命令行解析成错误的目标目录。
        tarPsi.ArgumentList.Add("-xzf");
        tarPsi.ArgumentList.Add("-");
        tarPsi.ArgumentList.Add("-C");
        tarPsi.ArgumentList.Add(tmp);
        var result = await BootstrapTransfer.RunPipeAsync(sshPsi, tarPsi, progress, ct).ConfigureAwait(false);
        // 解压器出错常会连带打断 SSH，优先展示本地真正的错误。
        if (result.ConsumerExitCode != 0)
        {
            throw new BootstrapException("LOCAL_TAR",
                FormatLocalTarFailure(result.ConsumerExitCode, result.ConsumerError));
        }

        if (result.ProducerExitCode != 0)
        {
            throw new BootstrapException("REMOTE_TAR", $"远端打包失败：{result.ProducerError.Trim()}");
        }

        if (result.PumpError is not null)
        {
            throw result.PumpError;
        }

        Report(progress, BootstrapPhase.Extracting, "统计解压结果…", completedItems: 1, totalItems: 1);

    }

    internal static string BuildStreamingTarCommand(Workspace ws) => BuildTarCommand(ws, "-");

    private static string BuildTarCommand(Workspace ws, string archive) =>
        $"cd {RemoteScanner.ShellQuote(ws.RemotePath)} && " +
        "if command -v pigz >/dev/null 2>&1; then " +
        $"tar -I 'pigz -p 2' -cf {RemoteScanner.ShellQuote(archive)} {BuildTarExcludes(ws)} .; " +
        $"else tar -czf {RemoteScanner.ShellQuote(archive)} {BuildTarExcludes(ws)} .; fi";

    private async Task PullStoredTarGzAsync(Workspace ws, string tmp, RemoteCapabilities caps,
        IProgress<BootstrapProgress>? progress, List<string> warnings, CancellationToken ct)
    {
        var ssh = ToolLocator.FindSsh() ?? throw new BootstrapException("NO_SSH", "未找到 ssh.exe");
        var tar = ToolLocator.FindTar() ?? throw new BootstrapException("NO_TAR", "未找到 tar.exe");
        if (caps.FreeSpaceKb <= 0)
        {
            throw new BootstrapException("REMOTE_SPACE", "无法确认远端临时空间，请选择边下边解或检查远端磁盘");
        }

        var remoteArchive = $"/tmp/serversync-{Guid.NewGuid():N}.tar.gz";
        var localArchive = Path.Combine(tmp, Path.GetFileName(remoteArchive));
        try
        {
            Report(progress, BootstrapPhase.Packing, $"远端生成完整 tar.gz 包：{remoteArchive}（有 pigz 时双线程压缩）…");
            var command = BuildTarCommand(ws, remoteArchive) +
                          $" && stat -c %s {RemoteScanner.ShellQuote(remoteArchive)}";
            var pack = await _runner.RunAsync(ssh,
                ["-T", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", ws.SshHost, command],
                TimeSpan.FromMinutes(20), ct: ct).ConfigureAwait(false);
            if (!pack.Success)
            {
                throw new BootstrapException("REMOTE_PACK", $"远端打包失败：{pack.Combined}");
            }

            if (!long.TryParse(pack.StdOut.Trim().Split('\n').Last().Trim(), out var size) || size <= 0)
            {
                throw new BootstrapException("REMOTE_PACK_SIZE", "远端未返回有效压缩包大小");
            }

            await DownloadArchiveAsync(ssh, ws.SshHost, remoteArchive, localArchive,
                size, ws.Options.UseScpDownload, progress, ct).ConfigureAwait(false);
            Report(progress, BootstrapPhase.Extracting, "完整下载已校验，自动解压…");
            var extract = await _runner.RunAsync(tar,
                ["-xzf", localArchive, "-C", tmp], TimeSpan.FromMinutes(20),
                workingDirectory: tmp, ct: ct).ConfigureAwait(false);
            if (!extract.Success)
            {
                throw new BootstrapException("LOCAL_TAR", FormatLocalTarFailure(extract.ExitCode, extract.StdErr));
            }
        }
        finally
        {
            try { if (File.Exists(localArchive)) { File.Delete(localArchive); } }
            finally
            {
                if (!await TryRemoteCleanupAsync(ssh, ws.SshHost, remoteArchive, CancellationToken.None).ConfigureAwait(false))
                {
                    warnings.Add($"远端临时压缩包未能自动清理：{remoteArchive}");
                }
                else { Report(progress, BootstrapPhase.Restoring, $"已删除远端临时压缩包：{remoteArchive}"); }
            }
        }
    }

    internal static string FormatLocalTarFailure(int exitCode, string? detail)
    {
        var text = detail?.Trim();
        return string.IsNullOrWhiteSpace(text)
            ? $"本地解压失败（exit={exitCode}）"
            : $"本地解压失败（exit={exitCode}）：{text}";
    }

    /// <summary>zip / 7z：远端打包落盘 → 整包下载（进度精确）→ 解压 → manifest 还原。</summary>
    private async Task PullArchiveAsync(
        Workspace ws, string tmp, ArchiveFormat format, RemoteCapabilities caps,
        IProgress<BootstrapProgress>? progress, List<string> warnings, CancellationToken ct)
    {
        var ssh = ToolLocator.FindSsh() ?? throw new BootstrapException("NO_SSH", "未找到 ssh.exe");
        var ext = format == ArchiveFormat.SevenZip ? "7z" : "zip";
        var remoteArchive = $"/tmp/serversync-{Guid.NewGuid():N}.{ext}";
        var localArchive = Path.Combine(tmp, Path.GetFileName(remoteArchive));

        try
        {
            // ---- 远端打包 ----
            Report(progress, BootstrapPhase.Packing, $"远端打包中（{ext}）…");

            var packer = format == ArchiveFormat.SevenZip
                ? (caps.HasSevenZip && !caps.HasZip ? "7z" : "7za")
                : "zip";

            var remotePack = packer == "zip"
                ? $"cd {RemoteScanner.ShellQuote(ws.RemotePath)} && " +
                  $"{packer} -q -r {RemoteScanner.ShellQuote(remoteArchive)} . " +
                  $"{BuildZipExcludeArguments(ws)} && " +
                  $"stat -c %s {RemoteScanner.ShellQuote(remoteArchive)}"
                : $"cd {RemoteScanner.ShellQuote(ws.RemotePath)} && " +
                  $"{packer} a -tzip -mx=1 -bso0 {RemoteScanner.ShellQuote(remoteArchive)} . " +
                  $"{BuildSevenZipExcludeArguments(ws)} && " +
                  $"stat -c %s {RemoteScanner.ShellQuote(remoteArchive)}";

            var pack = await _runner.RunAsync(
                ssh, ["-o", "BatchMode=yes", ws.SshHost, remotePack],
                TimeSpan.FromMinutes(10), ct: ct).ConfigureAwait(false);

            if (!pack.Success)
            {
                throw new BootstrapException("REMOTE_PACK", $"远端打包失败：{pack.Combined}");
            }

            long.TryParse(pack.StdOut.Trim().Split('\n').Last().Trim(), out var archiveSize);

            // ---- manifest（zip 的 mtime 保真不可控，还原 pass 是唯一可靠保障）----
            var manifest = await BuildManifestAsync(ws, ssh, ct).ConfigureAwait(false);

            // ---- 整包下载（有确定大小 → 进度精确）----
            await DownloadArchiveAsync(
                ssh, ws.SshHost, remoteArchive, localArchive, archiveSize, ws.Options.UseScpDownload, progress, ct)
                .ConfigureAwait(false);

            // ---- 解压 ----
            Report(progress, BootstrapPhase.Extracting, "本地解压…");

            if (format == ArchiveFormat.SevenZip)
            {
                var sevenZip = FindSevenZip()
                    ?? throw new BootstrapException("NO_7Z", "本地无 7-Zip，无法解压 7z 包");
                var extract = await _runner.RunAsync(
                    sevenZip, ["x", "-y", $"-o{QuoteWin(tmp)}", QuoteWin(localArchive)],
                    TimeSpan.FromMinutes(10), ct: ct).ConfigureAwait(false);

                if (!extract.Success)
                {
                    throw new BootstrapException("EXTRACT", $"7z 解压失败：{extract.Combined}");
                }
            }
            else
            {
                ZipFile.ExtractToDirectory(localArchive, tmp, overwriteFiles: true);
            }

            File.Delete(localArchive);

            // ---- manifest 还原 ----
            Report(progress, BootstrapPhase.Restoring, "还原 mtime 与权限…");
            RestoreAttributes(tmp, manifest, warnings);

        }
        finally
        {
            try { if (File.Exists(localArchive)) { File.Delete(localArchive); } }
            finally
            {
                if (!await TryRemoteCleanupAsync(ssh, ws.SshHost, remoteArchive, CancellationToken.None).ConfigureAwait(false))
                {
                    warnings.Add($"远端临时压缩包未能自动清理：{remoteArchive}");
                }
                else { Report(progress, BootstrapPhase.Restoring, $"已删除远端临时压缩包：{remoteArchive}"); }
            }
        }
    }

    /// <summary>cat 远端包 → 本地文件，按字节报进度。</summary>
    private async Task DownloadArchiveAsync(
        string ssh, string host, string remotePath, string localPath, long totalSize,
        bool useScp, IProgress<BootstrapProgress>? progress, CancellationToken ct)
    {
        var scp = useScp ? ToolLocator.FindScp() : null;
        if (scp is not null)
        {
            Report(progress, BootstrapPhase.Transferring, "SCP 下载完整压缩包…", totalBytes: totalSize);
            // SCP 自己写入文件；轮询文件长度，而非依赖交互式终端的进度文本。
            using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var transferCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var poll = ReportDownloadedFileAsync(localPath, totalSize, progress, transferCts, pollCts.Token);
            try
            {
                var copy = await _runner.RunAsync(scp,
                    ["-o", "BatchMode=yes", "-o", "Compression=no", "-o", "ConnectTimeout=10",
                     "-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=3",
                     $"{host}:{remotePath}", localPath], TimeSpan.FromHours(2), ct: transferCts.Token).ConfigureAwait(false);
                if (!copy.Success) { throw new BootstrapException("SCP_DOWNLOAD", $"SCP 下载失败：{copy.Combined}"); }
                var received = new FileInfo(localPath).Length;
                if (received != totalSize)
                {
                    throw new BootstrapException("DOWNLOAD_SIZE", $"压缩包不完整：期望 {totalSize} 字节，收到 {received} 字节");
                }

                Report(progress, BootstrapPhase.Transferring, "压缩包完整下载，准备解压", received, totalSize);
                return;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new BootstrapException("TRANSFER_TIMEOUT", "SCP 下载连续两分钟没有进展，请检查网络或本地磁盘");
            }
            finally
            {
                pollCts.Cancel();
                try { await poll.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
        }

        Report(progress, BootstrapPhase.Transferring,
            useScp ? "未找到 SCP，改用 SSH 下载完整包…" : "SSH 下载完整压缩包…", totalBytes: totalSize);
        var psi = BootstrapTransfer.SshStartInfo(ssh, host, $"cat {RemoteScanner.ShellQuote(remotePath)}");
        await using var fs = File.Create(localPath);
        await BootstrapTransfer.DownloadAsync(psi, fs, totalSize, progress, ct).ConfigureAwait(false);
    }

    private static async Task ReportDownloadedFileAsync(string path, long total,
        IProgress<BootstrapProgress>? progress, CancellationTokenSource transferCts, CancellationToken ct)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        long lastBytes = -1;
        while (true)
        {
            await Task.Delay(500, ct).ConfigureAwait(false);
            var file = new FileInfo(path);
            var bytes = file.Exists ? file.Length : 0;
            if (file.Exists && bytes != lastBytes)
            {
                transferCts.CancelAfter(TimeSpan.FromMinutes(2));
                lastBytes = bytes;
            }
            Report(progress, BootstrapPhase.Transferring,
                $"SCP：{bytes / 1048576.0:N1} / {total / 1048576.0:N1} MiB，{bytes / 1048576.0 / watch.Elapsed.TotalSeconds:N1} MiB/s",
                bytes, total);
        }
    }

    // ================================================================
    //  上传（本地 → 远端）
    // ================================================================

    public async Task<BootstrapResult> PushAsync(
        Workspace ws,
        IProgress<BootstrapProgress>? progress = null,
        StateStore? store = null,
        CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var warnings = new List<string>();

        try
        {
            Report(progress, BootstrapPhase.Packing, "扫描本地…");
            var local = await Task.Run(
                () => new LocalScanner().Scan(
                    ws.LocalPath,
                    ws.ExcludeRules,
                    ct: ct,
                    includeGitMetadata: false),
                ct).ConfigureAwait(false);

            if (local.IsEmpty)
            {
                return BootstrapResult.Fail("本地源目录为空", sw.Elapsed);
            }

            var ssh = ToolLocator.FindSsh() ?? throw new BootstrapException("NO_SSH", "未找到 ssh.exe");
            var tar = ToolLocator.FindTar() ?? throw new BootstrapException("NO_TAR", "未找到本地 tar.exe");

            // 首包上传也必须是完整落位：远端多出来的普通文件先移入回收站，
            // 否则远端旧版本会一直存在。Git 元数据不在这里删除，由历史通道
            // 保留提交对象和分支。
            Report(progress, BootstrapPhase.Probing, "探测远端目标目录…");
            var remote = await new RemoteScanner(_runner)
                .ScanAsync(
                    ws.SshHost,
                    ws.RemotePath,
                    ws.ExcludeRules,
                    ssh,
                    ct,
                    includeGitMetadata: false)
                .ConfigureAwait(false);
            var remoteCleanup = BuildTargetCleanupChanges(
                remote.Entries,
                local.Entries,
                ChangeFlow.LocalToRemote);
            if (remoteCleanup.Count > 0)
            {
                Report(progress, BootstrapPhase.Restoring,
                    $"移出远端多余内容（{remoteCleanup.Count} 项）…");
                var removed = await ApplyBootstrapCleanupAsync(
                    ws, remoteCleanup, store, ssh, ct).ConfigureAwait(false);
                if (removed > 0)
                {
                    warnings.Add($"首包上传前已将 {removed} 个远端多余条目移入回收站");
                }
            }

            Report(progress, BootstrapPhase.Transferring, "流式上传（tar | ssh tar）…");

            var remoteCmd =
                $"mkdir -p {RemoteScanner.ShellQuote(ws.RemotePath)} && " +
                $"cd {RemoteScanner.ShellQuote(ws.RemotePath)} && " +
                $"tar -xzf -";

            var tarPsi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = tar,
                Arguments = $"-czf - {BuildTarExcludes(ws)} -C {QuoteWin(ws.LocalPath)} .",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            var sshPsi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = ssh,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            sshPsi.ArgumentList.Add(ws.SshHost);
            sshPsi.ArgumentList.Add(remoteCmd);

            using var tarProc = System.Diagnostics.Process.Start(tarPsi)!;
            using var sshProc = System.Diagnostics.Process.Start(sshPsi)!;

            var pump = tarProc.StandardOutput.BaseStream.CopyToAsync(
                sshProc.StandardInput.BaseStream, 81920, ct);
            var tarError = tarProc.StandardError.ReadToEndAsync(ct);
            var sshOutput = sshProc.StandardOutput.ReadToEndAsync(ct);
            var sshError = sshProc.StandardError.ReadToEndAsync(ct);

            await pump.ConfigureAwait(false);
            sshProc.StandardInput.Close();
            await sshProc.WaitForExitAsync(ct).ConfigureAwait(false);
            await tarProc.WaitForExitAsync(ct).ConfigureAwait(false);

            var tarErrorText = (await tarError.ConfigureAwait(false)).Trim();
            var sshErrorText = (await sshError.ConfigureAwait(false)).Trim();
            await sshOutput.ConfigureAwait(false);

            if (tarProc.ExitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(tarErrorText)
                    ? $"本地打包失败（exit={tarProc.ExitCode}）"
                    : $"本地打包失败（exit={tarProc.ExitCode}）：{tarErrorText}";
                throw new BootstrapException("LOCAL_TAR", detail);
            }

            if (sshProc.ExitCode != 0)
            {
                throw new BootstrapException("REMOTE_EXTRACT",
                    $"远端解压失败：{sshErrorText}");
            }

            Report(progress, BootstrapPhase.Verifying, "复核两端目录…");
            var localAfter = await Task.Run(
                () => new LocalScanner().Scan(
                    ws.LocalPath,
                    ws.ExcludeRules,
                    ct: ct,
                    includeGitMetadata: false),
                ct).ConfigureAwait(false);
            var remoteAfter = await new RemoteScanner(_runner)
                .ScanAsync(
                    ws.SshHost,
                    ws.RemotePath,
                    ws.ExcludeRules,
                    ssh,
                    ct,
                    includeGitMetadata: false)
                .ConfigureAwait(false);
            VerifyEntries(
                localAfter.Entries,
                remoteAfter.Entries,
                "上传后远端目录");
            var gitHistoryIncluded = await VerifyGitMetadataAsync(
                ws, sourceIsRemote: false, ct).ConfigureAwait(false);

            // 只有实际复核通过后才写共同基线，并且与普通扫描一样排除 .git。
            Report(progress, BootstrapPhase.Committing, "写入已复核的共同基线…");
            var baseline = await Task.Run(
                () => new LocalScanner().Scan(
                    ws.LocalPath,
                    ws.ExcludeRules,
                    ct: ct,
                    includeGitMetadata: false),
                ct).ConfigureAwait(false);
            CreateBaseline(ws, baseline, store, "bootstrap/upload");

            sw.Stop();
            return new BootstrapResult(
                true, ArchiveFormat.TarGz, localAfter.FileCount, localAfter.DirCount,
                localAfter.TotalBytes, sw.Elapsed, Warnings: warnings)
            {
                GitHistoryIncluded = gitHistoryIncluded,
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return BootstrapResult.Fail(ex.Message, sw.Elapsed);
        }
    }

    private async Task<int> ApplyBootstrapCleanupAsync(
        Workspace workspace,
        IReadOnlyList<FileChange> changes,
        StateStore? store,
        string? sshPath,
        CancellationToken ct)
    {
        if (changes.Count == 0)
        {
            return 0;
        }

        var stateStore = store ?? new StateStore(StateStore.DefaultPath);
        try
        {
            return await new SyncDeletionExecutor(_runner)
                .ApplyAsync(
                    workspace,
                    Guid.NewGuid(),
                    changes,
                    stateStore,
                    sshPath,
                    ct)
                .ConfigureAwait(false);
        }
        finally
        {
            if (store is null)
            {
                stateStore.Dispose();
            }
        }
    }

    /// <summary>
    /// 生成首包前目标端的清理计划。只处理普通工作树内容，.git 由
    /// GitHistoryBridge 管理，不能用文件级删除破坏历史。
    /// </summary>
    internal static List<FileChange> BuildTargetCleanupChanges(
        IReadOnlyDictionary<string, Entry> target,
        IReadOnlyDictionary<string, Entry> source,
        ChangeFlow flow)
    {
        return target.Values
            .Where(entry => !IsGitMetadataPath(entry.Path))
            .Where(entry => !source.TryGetValue(entry.Path, out var sourceEntry) ||
                            sourceEntry.IsDir != entry.IsDir ||
                            sourceEntry.IsSymlink != entry.IsSymlink)
            .Select(entry => new FileChange(
                Kind: ChangeKind.Delete,
                Flow: flow,
                Path: entry.Path,
                IsDir: entry.IsDir,
                SourceBytes: entry.Size,
                SourceMtime: DateTimeOffset.FromUnixTimeMilliseconds(entry.MtimeMs)))
            .ToList();
    }

    /// <summary>
    /// 复核只比较路径、类型和文件长度；mtime 不参与，因为首包格式可能
    /// 需要还原时间，且时间本身不代表内容。符号链接按 Windows 端既有
    /// “不跟随、不落位”约定从复核集合中排除。
    /// </summary>
    private static void VerifyEntries(
        IReadOnlyDictionary<string, Entry> expected,
        IReadOnlyDictionary<string, Entry> actual,
        string targetLabel)
    {
        var expectedFiles = expected.Values
            .Where(entry => !entry.IsSymlink)
            .ToDictionary(entry => entry.Path, StringComparer.Ordinal);
        var actualFiles = actual.Values
            .Where(entry => !entry.IsSymlink)
            .ToDictionary(entry => entry.Path, StringComparer.Ordinal);

        var missing = expectedFiles.Keys
            .Except(actualFiles.Keys, StringComparer.Ordinal)
            .OrderBy(path => path, StringComparer.Ordinal)
            .Take(5)
            .ToList();
        var extra = actualFiles.Keys
            .Except(expectedFiles.Keys, StringComparer.Ordinal)
            .OrderBy(path => path, StringComparer.Ordinal)
            .Take(5)
            .ToList();
        var mismatched = expectedFiles.Keys
            .Intersect(actualFiles.Keys, StringComparer.Ordinal)
            .Where(path => expectedFiles[path].IsDir != actualFiles[path].IsDir ||
                           expectedFiles[path].Size != actualFiles[path].Size)
            .OrderBy(path => path, StringComparer.Ordinal)
            .Take(5)
            .ToList();

        if (missing.Count == 0 && extra.Count == 0 && mismatched.Count == 0)
        {
            return;
        }

        var detail = new List<string>();
        if (missing.Count > 0)
        {
            detail.Add($"缺少：{string.Join(", ", missing)}");
        }

        if (extra.Count > 0)
        {
            detail.Add($"多出：{string.Join(", ", extra)}");
        }

        if (mismatched.Count > 0)
        {
            detail.Add($"类型或大小不一致：{string.Join(", ", mismatched)}");
        }

        throw new BootstrapException(
            "VERIFY",
            $"{targetLabel}复核失败（期望 {expectedFiles.Count} 项，实际 {actualFiles.Count} 项）：" +
            string.Join("；", detail));
    }

    private static void CreateBaseline(
        Workspace workspace,
        LocalScanResult baseline,
        StateStore? store,
        string note)
    {
        if (!baseline.RootExists)
        {
            throw new BootstrapException("BASELINE", "本地同步目录不存在，无法写入共同基线");
        }

        if (baseline.Skipped.Count > 0 || baseline.Invalid.Count > 0)
        {
            throw new BootstrapException(
                "BASELINE",
                $"本地基线不完整：{baseline.Skipped.Count} 个条目无法读取，" +
                $"{baseline.Invalid.Count} 个路径非法");
        }

        var stateStore = store ?? new StateStore(StateStore.DefaultPath);
        try
        {
            stateStore.CreateSnapshot(
                workspace.Id,
                baseline.Entries.Values.ToList(),
                purpose: "baseline",
                mode: workspace.Options.WorkMode.ToString().ToLowerInvariant(),
                status: "success",
                note: note);
        }
        finally
        {
            if (store is null)
            {
                stateStore.Dispose();
            }
        }
    }

    private async Task<bool> VerifyGitMetadataAsync(
        Workspace workspace,
        bool sourceIsRemote,
        CancellationToken ct)
    {
        var probe = await new GitHistoryBridge(_runner)
            .InspectAsync(workspace, ct)
            .ConfigureAwait(false);

        if (probe.Local.IsRepository != probe.Remote.IsRepository)
        {
            throw new BootstrapException(
                "GIT_VERIFY",
                "首包已完成普通文件落位，但 .git 没有在两端同时建立；" +
                "不会写入共同基线，请检查首包包内容和远端 git 环境");
        }

        if (!probe.Local.IsRepository)
        {
            return false;
        }

        if (!probe.Local.HasHead || !probe.Remote.HasHead ||
            !string.Equals(probe.Local.Head, probe.Remote.Head,
                StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(probe.Local.Branch, probe.Remote.Branch,
                StringComparison.Ordinal))
        {
            var source = sourceIsRemote ? probe.Remote : probe.Local;
            var target = sourceIsRemote ? probe.Local : probe.Remote;
            throw new BootstrapException(
                "GIT_VERIFY",
                $"首包后的 Git 历史未对齐：源端 {source.Branch}@{source.Head}，" +
                $"目标端 {target.Branch}@{target.Head}");
        }

        return true;
    }

    private static bool IsGitMetadataPath(string path) =>
        path.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(".git/", StringComparison.OrdinalIgnoreCase);

    // ================================================================
    //  原子落位与还原（契约静态方法，测试直接覆盖）
    // ================================================================

    /// <summary>
    /// 把临时目录内容上移到目标目录，随后删除临时目录。
    /// 已存在的同名文件被覆盖（重做首包场景）。目录递归合并。
    /// </summary>
    public static void MoveContentsUp(string source, string target)
    {
        Directory.CreateDirectory(target);

        foreach (var entry in Directory.EnumerateFileSystemEntries(source))
        {
            var name = Path.GetFileName(entry);
            var dest = Path.Combine(target, name);

            if (Directory.Exists(entry))
            {
                // 首包重做时可能发生文件↔目录类型互换；先移除目标端
                // 冲突类型，避免 Directory.Move/File.Move 直接失败。
                if (File.Exists(dest))
                {
                    ClearReadOnly(dest);
                    File.Delete(dest);
                }

                if (Directory.Exists(dest))
                {
                    MoveContentsUp(entry, dest);   // 递归合并
                }
                else
                {
                    ClearReadOnly(entry);
                    Directory.Move(entry, dest);
                }
            }
            else
            {
                if (Directory.Exists(dest))
                {
                    DeleteDirectory(dest);
                }

                if (File.Exists(dest))
                {
                    ClearReadOnly(dest);
                    File.Delete(dest);
                }

                File.Move(entry, dest);
            }
        }

        ClearReadOnly(source);
        Directory.Delete(source, false);
    }

    private static void ClearReadOnly(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReadOnly) != 0)
        {
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        }
    }

    private static void DeleteDirectory(string path)
    {
        ClearReadOnly(path);
        // 不跟随 junction/符号链接进入用户目录之外的目标。
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(path))
            {
                if (Directory.Exists(entry)) { DeleteDirectory(entry); }
                else { ClearReadOnly(entry); File.Delete(entry); }
            }
        }

        Directory.Delete(path, false);
    }

    /// <summary>
    /// 按 manifest 还原 mtime 与 Unix 权限。
    /// 顺序要求：文件先、目录后 —— 写文件会更新父目录 mtime，目录必须最后设。
    /// 文件不存在：静默跳过（解压过滤差异属正常，不算告警）。
    /// 符号链接：mtime 语义特殊，不还原。
    /// 返回成功还原的条目数。
    /// </summary>
    public static int RestoreAttributes(
        string root, Manifest manifest, List<string> warnings)
    {
        var restored = 0;

        // 文件在前，目录在后
        foreach (var entry in manifest.Entries
                     .OrderBy(e => e.IsDir)          // false < true
                     .ThenBy(e => e.Path, StringComparer.Ordinal))
        {
            var full = Path.Combine(root, entry.Path.Replace('/', Path.DirectorySeparatorChar));

            try
            {
                if (entry.IsSymlink)
                {
                    continue;
                }

                if (entry.IsDir)
                {
                    if (Directory.Exists(full))
                    {
                        Directory.SetLastWriteTimeUtc(full,
                            DateTimeOffset.FromUnixTimeMilliseconds(entry.MtimeMs).UtcDateTime);
                        restored++;
                    }

                    continue;
                }

                if (File.Exists(full))
                {
                    File.SetLastWriteTimeUtc(full,
                        DateTimeOffset.FromUnixTimeMilliseconds(entry.MtimeMs).UtcDateTime);

                    if (entry.Mode is not null && !OperatingSystem.IsWindows())
                    {
                        File.SetUnixFileMode(full, (UnixFileMode)entry.Mode.Value);
                    }

                    restored++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"还原失败 {entry.Path}: {ex.Message}");
            }
        }

        return restored;
    }

    // ================================================================
    //  辅助
    // ================================================================

    private static async Task<Manifest> BuildManifestAsync(
        Workspace ws, string ssh, CancellationToken ct)
    {
        var scan = await new RemoteScanner().ScanAsync(
            ws.SshHost,
            ws.RemotePath,
            ws.ExcludeRules,
            ssh,
            ct,
            includeGitMetadata: false).ConfigureAwait(false);

        return Manifest.From(
            scan.Entries.Values, ws.RemotePath, "zip", "remote-scan",
            timestampsReliable: false);
    }

    private static string BuildTarExcludes(Workspace ws) =>
        string.Join(' ', Workspace.BuildEffectiveExcludeRules(ws.ExcludeRules)
            .Select(r => $"--exclude={RemoteScanner.ShellQuote(r)}"));

    /// <summary>构造 zip 的排除参数，保持首包与清单扫描使用同一套规则。</summary>
    private static string BuildZipExcludeArguments(Workspace ws)
    {
        var patterns = BuildArchiveExcludePatterns(ws);
        return patterns.Count == 0
            ? string.Empty
            : $"-x {string.Join(' ', patterns.Select(RemoteScanner.ShellQuote))}";
    }

    /// <summary>构造 7z 的递归排除参数，保持首包与清单扫描使用同一套规则。</summary>
    private static string BuildSevenZipExcludeArguments(Workspace ws) =>
        string.Join(' ', BuildArchiveExcludePatterns(ws)
            .Select(pattern => $"-xr!{RemoteScanner.ShellQuote(pattern)}"));

    private static List<string> BuildArchiveExcludePatterns(Workspace ws) =>
        Workspace.BuildEffectiveExcludeRules(ws.ExcludeRules)
            .SelectMany(rule => new[] { rule, $"{rule}/*", $"*/{rule}", $"*/{rule}/*" })
            .Distinct(StringComparer.Ordinal)
            .ToList();

    private static string QuoteWin(string path) => "\"" + path + "\"";

    private static string? FindSevenZip() => new[]
    {
        @"C:\Program Files\7-Zip\7z.exe",
        @"C:\Program Files (x86)\7-Zip\7z.exe",
    }.FirstOrDefault(File.Exists);

    private static async Task<bool> TryRemoteCleanupAsync(
        string ssh, string host, string remotePath, CancellationToken ct)
    {
        try
        {
            var result = await new ProcessRunner().RunAsync(
                ssh, ["-o", "BatchMode=yes", "-o", "ConnectTimeout=10", host, $"rm -f {RemoteScanner.ShellQuote(remotePath)}"],
                TimeSpan.FromSeconds(30), ct: ct).ConfigureAwait(false);
            return result.Success;
        }
        catch
        {
            return false;
        }
    }

    private static void SafeDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                DeleteDirectory(path);
            }
        }
        catch
        {
            // 尽力清理
        }
    }

    private static void Report(
        IProgress<BootstrapProgress>? progress, BootstrapPhase phase, string message,
        long completedBytes = 0, long totalBytes = 0,
        int completedItems = 0, int totalItems = 0) =>
        progress?.Report(new BootstrapProgress(
            phase, message, completedBytes, totalBytes, completedItems, totalItems));
}
