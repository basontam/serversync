using System.IO.Compression;
using System.Text;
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

        try
        {
            Report(progress, BootstrapPhase.Probing, "探测远端能力…");

            // 一次远端扫描三用：能力探测（并行）、zip 空间估算、软链数量对比
            var scanner = new RemoteScanner(_runner);
            var capsTask = scanner.ProbeAsync(ws.SshHost, ws.RemotePath, ct: ct);
            var remoteTask = scanner.ScanAsync(
                ws.SshHost, ws.RemotePath, ws.ExcludeRules, ct: ct);

            var caps = await capsTask.ConfigureAwait(false);
            var remote = await remoteTask.ConfigureAwait(false);

            if (!remote.RootExists)
            {
                return BootstrapResult.Fail("远端源目录不存在", sw.Elapsed);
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

            Directory.CreateDirectory(ws.LocalPath);
            // 临时目录放在 target 内部 → 同卷 → MoveContentsUp 的 rename 是原子的
            var tmp = Path.Combine(ws.LocalPath, $".serversync-tmp-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmp);   // 必须先建：本地 tar -C 需要已存在的目录

            try
            {
                int fileCount, dirCount;
                long totalBytes;

                switch (format)
                {
                    case ArchiveFormat.TarGz:
                        (fileCount, dirCount, totalBytes) =
                            await PullTarGzAsync(ws, tmp, progress, ct).ConfigureAwait(false);
                        break;

                    case ArchiveFormat.Zip:
                    case ArchiveFormat.SevenZip:
                        (fileCount, dirCount, totalBytes) =
                            await PullArchiveAsync(ws, tmp, format, caps, progress, warnings, ct)
                                .ConfigureAwait(false);
                        break;

                    default:
                        throw new BootstrapException("FORMAT", $"暂不支持：{format}");
                }

                // 校验：文件数差异超 5% 视为异常
                Report(progress, BootstrapPhase.Verifying, "校验文件数量…");
                var actualFiles = Directory.EnumerateFiles(tmp, "*", SearchOption.AllDirectories).Count();
                if (Math.Abs(actualFiles - fileCount) > Math.Max(5, fileCount * 0.05))
                {
                    throw new BootstrapException("COUNT_MISMATCH",
                        $"解压结果不符：期望 {fileCount} 文件，实际 {actualFiles}");
                }

                // 写基线快照（成功才写；失败路径不写，下次仍是首包状态）
                Report(progress, BootstrapPhase.Committing, "写基线快照并落位…");
                var scanned = await Task.Run(
                    () => new LocalScanner().Scan(tmp, null, ct: ct), ct).ConfigureAwait(false);

                var stateStore = store ?? new StateStore(StateStore.DefaultPath);
                try
                {
                    stateStore.CreateSnapshot(
                        ws.Id, scanned.Entries.Values.ToList(),
                        purpose: "baseline",
                        mode: ws.Options.WorkMode.ToString().ToLowerInvariant(),
                        status: "success",
                        note: $"bootstrap/{format}");
                }
                finally
                {
                    if (store is null)
                    {
                        stateStore.Dispose();
                    }
                }

                // 原子落位
                MoveContentsUp(tmp, ws.LocalPath);

                // manifest 不进入用户目录
                var manifestPath = Path.Combine(ws.LocalPath, Manifest.FileName);
                if (File.Exists(manifestPath))
                {
                    File.Delete(manifestPath);
                }

                sw.Stop();
                return new BootstrapResult(
                    true, format, fileCount, dirCount, totalBytes, sw.Elapsed,
                    Warnings: warnings);
            }
            finally
            {
                SafeDelete(tmp);   // MoveContentsUp 成功后 tmp 已不存在；失败时清现场
            }
        }
        catch (BootstrapException ex)
        {
            sw.Stop();
            return BootstrapResult.Fail($"[{ex.Code}] {ex.Message}", sw.Elapsed);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return BootstrapResult.Fail(ex.Message, sw.Elapsed);
        }
    }

    /// <summary>tar.gz：ssh 打包流式输出 → 本地 tar 边下边解，一次 IO。</summary>
    private async Task<(int Files, int Dirs, long Bytes)> PullTarGzAsync(
        Workspace ws, string tmp, IProgress<BootstrapProgress>? progress, CancellationToken ct)
    {
        Report(progress, BootstrapPhase.Packing, "远端打包中（tar -czf -）…");

        var ssh = ToolLocator.FindSsh() ?? throw new BootstrapException("NO_SSH", "未找到 ssh.exe");
        var tar = ToolLocator.FindTar() ?? throw new BootstrapException("NO_TAR", "未找到本地 tar.exe");

        var remoteCmd =
            $"cd {RemoteScanner.ShellQuote(ws.RemotePath)} && " +
            $"tar -czf - {BuildTarExcludes(ws)} .";

        var sshPsi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = ssh,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        sshPsi.ArgumentList.Add("-o");
        sshPsi.ArgumentList.Add("BatchMode=yes");
        sshPsi.ArgumentList.Add(ws.SshHost);
        sshPsi.ArgumentList.Add(remoteCmd);

        // tar.gz 流式无确定总量 → OverallFraction 停在传输段起点（契约行为）
        Report(progress, BootstrapPhase.Transferring, "流式传输中（边下边解）…");

        using var sshProc = System.Diagnostics.Process.Start(sshPsi)
            ?? throw new BootstrapException("SSH_START", "ssh 启动失败");

        var tarPsi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = tar,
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
        using var tarProc = System.Diagnostics.Process.Start(tarPsi)
            ?? throw new BootstrapException("TAR_START", "tar 启动失败");

        var pump = sshProc.StandardOutput.BaseStream.CopyToAsync(
            tarProc.StandardInput.BaseStream, 81920, ct);
        var stderr = sshProc.StandardError.ReadToEndAsync(ct);
        // 必须持续读取 tar 的输出和错误流，否则目录较大时可能因管道满而
        // 假死；错误流也必须展示给用户，才能区分路径、权限和压缩流问题。
        var tarStdout = tarProc.StandardOutput.ReadToEndAsync(ct);
        var tarStderr = tarProc.StandardError.ReadToEndAsync(ct);

        await pump.ConfigureAwait(false);
        tarProc.StandardInput.Close();
        await tarProc.WaitForExitAsync(ct).ConfigureAwait(false);
        await sshProc.WaitForExitAsync(ct).ConfigureAwait(false);

        _ = await tarStdout.ConfigureAwait(false);
        var tarError = await tarStderr.ConfigureAwait(false);

        if (sshProc.ExitCode != 0)
        {
            throw new BootstrapException("REMOTE_TAR",
                $"远端打包失败：{(await stderr.ConfigureAwait(false)).Trim()}");
        }

        if (tarProc.ExitCode != 0)
        {
            throw new BootstrapException("LOCAL_TAR",
                FormatLocalTarFailure(tarProc.ExitCode, tarError));
        }

        Report(progress, BootstrapPhase.Extracting, "统计解压结果…", completedItems: 1, totalItems: 1);

        var scanned = new LocalScanner().Scan(tmp, null, ct: ct);
        return (scanned.FileCount, scanned.DirCount, scanned.TotalBytes);
    }

    internal static string FormatLocalTarFailure(int exitCode, string? detail)
    {
        var text = detail?.Trim();
        return string.IsNullOrWhiteSpace(text)
            ? $"本地解压失败（exit={exitCode}）"
            : $"本地解压失败（exit={exitCode}）：{text}";
    }

    /// <summary>zip / 7z：远端打包落盘 → 整包下载（进度精确）→ 解压 → manifest 还原。</summary>
    private async Task<(int Files, int Dirs, long Bytes)> PullArchiveAsync(
        Workspace ws, string tmp, ArchiveFormat format, RemoteCapabilities caps,
        IProgress<BootstrapProgress>? progress, List<string> warnings, CancellationToken ct)
    {
        var ssh = ToolLocator.FindSsh() ?? throw new BootstrapException("NO_SSH", "未找到 ssh.exe");
        var ext = format == ArchiveFormat.SevenZip ? "7z" : "zip";
        var remoteArchive = $"/tmp/serversync-{Guid.NewGuid():N}.{ext}";

        try
        {
            // ---- 远端打包 ----
            Report(progress, BootstrapPhase.Packing, $"远端打包中（{ext}）…");

            var packer = format == ArchiveFormat.SevenZip
                ? (caps.HasSevenZip && !caps.HasZip ? "7z" : "7za")
                : "zip";

            var remotePack = packer == "zip"
                ? $"cd {RemoteScanner.ShellQuote(ws.RemotePath)} && " +
                  $"{packer} -q -r {RemoteScanner.ShellQuote(remoteArchive)} . && " +
                  $"stat -c %s {RemoteScanner.ShellQuote(remoteArchive)}"
                : $"cd {RemoteScanner.ShellQuote(ws.RemotePath)} && " +
                  $"{packer} a -tzip -mx=1 -bso0 {RemoteScanner.ShellQuote(remoteArchive)} . && " +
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
            var localArchive = Path.Combine(Path.GetTempPath(), Path.GetFileName(remoteArchive));
            await DownloadViaSshCatAsync(
                ssh, ws.SshHost, remoteArchive, localArchive, archiveSize, progress, ct)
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

            var files = manifest.Entries.Count(e => !e.IsDir && !e.IsSymlink);
            var dirs = manifest.Entries.Count(e => e.IsDir);
            var bytes = manifest.Entries.Where(e => !e.IsDir).Sum(e => e.Size);
            return (files, dirs, bytes);
        }
        finally
        {
            await TryRemoteCleanupAsync(ssh, ws.SshHost, remoteArchive, ct).ConfigureAwait(false);
        }
    }

    /// <summary>cat 远端包 → 本地文件，按字节报进度。</summary>
    private static async Task DownloadViaSshCatAsync(
        string ssh, string host, string remotePath, string localPath, long totalSize,
        IProgress<BootstrapProgress>? progress, CancellationToken ct)
    {
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = ssh,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("BatchMode=yes");
        psi.ArgumentList.Add(host);
        psi.ArgumentList.Add($"cat {RemoteScanner.ShellQuote(remotePath)}");

        using var proc = System.Diagnostics.Process.Start(psi)!;

        await using var fs = File.Create(localPath);
        var buf = new byte[81920];
        long received = 0;
        int n;

        while ((n = await proc.StandardOutput.BaseStream.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            await fs.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
            received += n;
            progress?.Report(new BootstrapProgress(
                BootstrapPhase.Transferring,
                $"{received / 1024.0 / 1024:N1} / {totalSize / 1024.0 / 1024:N1} MB",
                received, totalSize));
        }

        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        if (proc.ExitCode != 0)
        {
            throw new BootstrapException("DOWNLOAD", "下载压缩包失败");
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

        try
        {
            Report(progress, BootstrapPhase.Packing, "扫描本地…");
            var local = await Task.Run(
                () => new LocalScanner().Scan(ws.LocalPath, ws.ExcludeRules, ct: ct),
                ct).ConfigureAwait(false);

            if (local.IsEmpty)
            {
                return BootstrapResult.Fail("本地源目录为空", sw.Elapsed);
            }

            var ssh = ToolLocator.FindSsh() ?? throw new BootstrapException("NO_SSH", "未找到 ssh.exe");
            var tar = ToolLocator.FindTar() ?? throw new BootstrapException("NO_TAR", "未找到本地 tar.exe");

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

            Report(progress, BootstrapPhase.Committing, "写基线快照…");

            var stateStore = store ?? new StateStore(StateStore.DefaultPath);
            try
            {
                stateStore.CreateSnapshot(
                    ws.Id, local.Entries.Values.ToList(),
                    purpose: "baseline",
                    mode: ws.Options.WorkMode.ToString().ToLowerInvariant(),
                    status: "success",
                    note: "bootstrap/upload");
            }
            finally
            {
                if (store is null)
                {
                    stateStore.Dispose();
                }
            }

            sw.Stop();
            return new BootstrapResult(
                true, ArchiveFormat.TarGz, local.FileCount, local.DirCount,
                local.TotalBytes, sw.Elapsed);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return BootstrapResult.Fail(ex.Message, sw.Elapsed);
        }
    }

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
                if (Directory.Exists(dest))
                {
                    MoveContentsUp(entry, dest);   // 递归合并
                    Directory.Delete(entry, false);
                }
                else
                {
                    Directory.Move(entry, dest);
                }
            }
            else
            {
                if (File.Exists(dest))
                {
                    File.Delete(dest);
                }

                File.Move(entry, dest);
            }
        }

        Directory.Delete(source, true);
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
            ws.SshHost, ws.RemotePath, ws.ExcludeRules, ssh, ct).ConfigureAwait(false);

        return Manifest.From(
            scan.Entries.Values, ws.RemotePath, "zip", "remote-scan",
            timestampsReliable: false);
    }

    private static string BuildTarExcludes(Workspace ws) =>
        string.Join(' ', ws.ExcludeRules
            .Concat(Workspace.BuiltInExcludes)
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Distinct(StringComparer.Ordinal)
            .Select(r => $"--exclude={RemoteScanner.ShellQuote(r)}"));

    private static string QuoteWin(string path) => "\"" + path + "\"";

    private static string? FindSevenZip() => new[]
    {
        @"C:\Program Files\7-Zip\7z.exe",
        @"C:\Program Files (x86)\7-Zip\7z.exe",
    }.FirstOrDefault(File.Exists);

    private static async Task TryRemoteCleanupAsync(
        string ssh, string host, string remotePath, CancellationToken ct)
    {
        try
        {
            await new ProcessRunner().RunAsync(
                ssh, ["-o", "BatchMode=yes", host, $"rm -f {RemoteScanner.ShellQuote(remotePath)}"],
                TimeSpan.FromSeconds(30), ct: ct).ConfigureAwait(false);
        }
        catch
        {
            // /tmp 自行回收
        }
    }

    private static void SafeDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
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
