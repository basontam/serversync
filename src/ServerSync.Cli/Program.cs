using System.Text;
using System.Text.Json;
using ServerSync.Core.Models;
using ServerSync.Core.Mutagen;
using ServerSync.Core.Platform;
using ServerSync.Core.Safety;
using ServerSync.Core.Bootstrap;
using ServerSync.Core.Scanning;
using ServerSync.Core.Observability;
using ServerSync.Core.Terminal;

namespace ServerSync.Cli;

/// <summary>
/// 调试与 P0 验证用 CLI。
/// 核心用途：抓取 Mutagen 真实 JSON 输出以固化契约（规格 §10.1b）。
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        var cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "help";

        try
        {
            return cmd switch
            {
                "doctor" => await DoctorAsync(),
                "mutagen-version" => await MutagenVersionAsync(),
                "sessions" => await SessionsAsync(args),
                "raw" => await RawAsync(args),
                "create-args" => CreateArgs(args),
                "guard" => Guard(),
                "scan-local" => ScanLocal(args),
                "scan-remote" => await ScanRemoteAsync(args),
                "probe" => await ProbeAsync(args),
                "health" => await HealthAsync(args),
                "subdirs" => await SubdirsAsync(args),
                "diff" => await DiffAsync(args),
                "ttmux" => await TtmuxAsync(args),
                "bootstrap" => await BootstrapAsync(args),
                "help" or "-h" or "--help" => Help(),
                _ => Unknown(cmd),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[错误] {ex.Message}");
            return 1;
        }
    }

    // ---------- doctor：环境体检 ----------

    private static async Task<int> DoctorAsync()
    {
        Console.WriteLine("=== ServerSync 环境体检 ===\n");

        var config = new ServerSync.Core.Services.ConfigStore().Load();
        var mutagen = ToolLocator.FindMutagen();
        var ttmux = ToolLocator.FindTtmux(config.TtmuxPath);
        var ssh = ToolLocator.FindSsh();
        var tar = ToolLocator.FindTar();
        var rsync = ToolLocator.FindRsync();

        Report("Mutagen", mutagen, required: true);
        Report("ttmux", ttmux, required: true);
        Report("ssh", ssh, required: true);
        Report("tar", tar, required: true);
        Report("rsync", rsync, required: false, note: "可选，未找到则不启用 rsync 引擎");

        Console.WriteLine();
        var sshEnv = SshConfigReader.Inspect();
        Console.WriteLine($"ssh config : {(sshEnv.ConfigExists ? "存在" : "不存在")}  {sshEnv.ConfigPath}");
        Console.WriteLine($"ssh-agent  : {sshEnv.AgentAdvice}");

        if (sshEnv.Hosts.Count > 0)
        {
            Console.WriteLine($"可用主机   : {string.Join(", ", sshEnv.Hosts)}");
        }

        if (mutagen is not null)
        {
            Console.WriteLine();
            var bridge = new MutagenBridge(mutagen);
            try
            {
                var ver = await bridge.GetVersionAsync();
                Console.WriteLine($"Mutagen 版本: {ver}");

                var expected = new AppConfig().PinnedMutagenVersion;
                Console.WriteLine(ver == expected
                    ? $"版本校验    : 通过（锁定 {expected}）"
                    : $"版本校验    : 不匹配！锁定 {expected}，实际 {ver} —— 需重跑契约测试");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Mutagen 调用失败: {ex.Message}");
            }
        }

        Console.WriteLine();
        var blockers = new List<string>();
        if (mutagen is null)
        {
            blockers.Add("Mutagen 未找到");
        }

        if (ssh is null)
        {
            blockers.Add("ssh 未找到");
        }

        // ssh-agent 仅在私钥带 passphrase 时才可能必需；实际连接检查更可靠。
        if (sshEnv.NeedsAgent && !sshEnv.AgentRunning)
        {
            Console.WriteLine("提示：ssh-agent 未运行；若 SSH 私钥带密码，请启动 agent 并用 ssh-add 加载，最终以连接检查为准。");
        }

        if (blockers.Count == 0)
        {
            Console.WriteLine("结论：环境就绪。");
            return 0;
        }

        Console.WriteLine($"结论：有 {blockers.Count} 项待解决 —— {string.Join("；", blockers)}");
        return 2;
    }

    private static void Report(string name, string? path, bool required, string? note = null)
    {
        var mark = path is not null ? "[OK]  " : required ? "[缺失]" : "[无]  ";
        var detail = path ?? note ?? "未找到";
        Console.WriteLine($"{mark} {name,-9}: {detail}");
    }

    // ---------- mutagen-version ----------

    private static async Task<int> MutagenVersionAsync()
    {
        var path = RequireMutagen();
        Console.WriteLine(await new MutagenBridge(path).GetVersionAsync());
        return 0;
    }

    // ---------- sessions：解析后的结构化视图 ----------

    private static async Task<int> SessionsAsync(string[] args)
    {
        var path = RequireMutagen();
        var bridge = new MutagenBridge(path);

        Guid? wsId = null;
        if (args.Length > 1 && Guid.TryParse(args[1], out var parsed))
        {
            wsId = parsed;
        }

        var sessions = await bridge.ListAsync(wsId);

        if (sessions.Count == 0)
        {
            Console.WriteLine("无 ServerSync 会话。");
            return 0;
        }

        foreach (var s in sessions)
        {
            Console.WriteLine($"名称     : {s.Name ?? "(未命名)"}");
            Console.WriteLine($"标识     : {s.Identifier}");
            Console.WriteLine($"状态     : {s.Status}{(s.Paused ? "（已暂停）" : "")}");
            Console.WriteLine($"周期数   : {s.SuccessfulCycles}");
            Console.WriteLine($"alpha    : {s.Alpha.Path}  连接={s.Alpha.Connected}  文件={s.Alpha.Files}  字节={s.Alpha.TotalFileSize}");
            Console.WriteLine($"beta     : {s.Beta.Host}:{s.Beta.Path}  连接={s.Beta.Connected}  文件={s.Beta.Files}  字节={s.Beta.TotalFileSize}");

            if (s.IsHalted)
            {
                Console.WriteLine($"⚠ 已挂起 : {s.LastError}");
            }

            if (s.HasConflicts)
            {
                Console.WriteLine($"⚠ 冲突   : {s.ConflictCount} 项");
                foreach (var c in s.Conflicts!)
                {
                    Console.WriteLine($"           - {c.Root}");
                }
            }

            if (s.Alpha.HasProblems || s.Beta.HasProblems)
            {
                Console.WriteLine("⚠ 问题   :");
                PrintProblems("alpha/scan", s.Alpha.ScanProblems);
                PrintProblems("alpha/transition", s.Alpha.TransitionProblems);
                PrintProblems("beta/scan", s.Beta.ScanProblems);
                PrintProblems("beta/transition", s.Beta.TransitionProblems);
            }

            if (s.Beta.StagingProgress is { } sp)
            {
                Console.WriteLine($"传输中   : {sp.Path}  {sp.ReceivedFiles}/{sp.ExpectedFiles}  {sp.Fraction:P1}");
            }

            Console.WriteLine();
        }

        return 0;
    }

    private static void PrintProblems(string label, List<MutagenProblem>? problems)
    {
        if (problems is null)
        {
            return;
        }

        foreach (var p in problems)
        {
            Console.WriteLine($"           [{label}] {p.Path}: {p.Error}");
        }
    }

    // ---------- raw：抓取原始 JSON，用于固化契约样本 ----------

    private static async Task<int> RawAsync(string[] args)
    {
        var path = RequireMutagen();
        var runner = new ProcessRunner();

        var cliArgs = new List<string>
        {
            "sync", "list",
            "--label-selector", MutagenLabels.AnySelector,
            "--template={{ json . }}",
        };

        var r = await runner.RunAsync(path, cliArgs, TimeSpan.FromSeconds(20));

        if (!r.Success)
        {
            Console.Error.WriteLine($"命令失败（exit={r.ExitCode}）：{r.Combined}");
            Console.Error.WriteLine($"命令行：{r.DisplayCommand}");
            return 1;
        }

        // 美化输出便于人工核对字段
        var outFile = args.Length > 1 ? args[1] : null;
        var text = r.StdOut;

        try
        {
            using var doc = JsonDocument.Parse(text);
            text = JsonSerializer.Serialize(
                doc.RootElement, new JsonSerializerOptions { WriteIndented = true });
        }
        catch (JsonException)
        {
            // 保持原文
        }

        if (outFile is not null)
        {
            await File.WriteAllTextAsync(outFile, text, Encoding.UTF8);
            Console.WriteLine($"已写入 {outFile}（{text.Length} 字符）");
        }
        else
        {
            Console.WriteLine(text);
        }

        return 0;
    }

    // ---------- create-args：预览会话创建参数，不实际执行 ----------

    private static int CreateArgs(string[] args)
    {
        var mode = args.Length > 1 && Enum.TryParse<WorkMode>(args[1], true, out var m)
            ? m
            : WorkMode.Realtime;

        var ws = new Workspace
        {
            Name = "demo",
            SshHost = "example-host",
            LocalPath = @"D:\code\demo",
            RemotePath = "/opt/ws/demo",
        };

        var built = MutagenBridge.BuildCreateArgs(ws, mode);

        Console.WriteLine($"模式: {mode}");
        Console.WriteLine($"会话名: {MutagenBridge.SessionName(ws)}");
        Console.WriteLine($"ttmux workspace: {ws.EffectiveTtmuxWorkspace}");
        Console.WriteLine();
        Console.WriteLine("mutagen " + string.Join(' ', built.Select(a =>
            a.Contains(' ', StringComparison.Ordinal) ? $"\"{a}\"" : a)));
        return 0;
    }

    // ---------- guard：删除保护策略自检 ----------

    private static int Guard()
    {
        var policy = new DeleteGuardPolicy();
        Console.WriteLine($"阈值: 删除数 > {policy.CountThreshold} 或 比例 >= {policy.RatioThreshold:P0}");
        Console.WriteLine($"基线失效阈值: {policy.BaselineInvalidRatio:P0}\n");

        (ulong prev, ulong now)[] cases =
        [
            (1000, 1000), (1000, 995), (10000, 9970), (100, 88), (500, 100),
        ];

        foreach (var (prev, now) in cases)
        {
            var v = DeleteGuard.CheckFileDrop(prev, now, policy);
            var mark = v.IsSuspicious ? "⚠ 触发" : "  正常";
            Console.WriteLine(
                $"{mark}  {prev} → {now}  减少 {v.DroppedCount}（{v.DroppedRatio:P1}）{v.Reason}");
        }

        return 0;
    }

    // ---------- 辅助 ----------

    private static string RequireMutagen() =>
        ToolLocator.FindMutagen()
        ?? throw new InvalidOperationException(
            "未找到 mutagen.exe。请放到 <app>/runtime/mutagen/ 或加入 PATH，" +
            "或参见《技术实现规格》§3.1 自建。");

    // ---------- scan-local ----------

    private static int ScanLocal(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("用法: sscli scan-local <本地目录>");
            return 1;
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = new LocalScanner().Scan(args[1]);
        sw.Stop();

        if (!result.RootExists)
        {
            Console.WriteLine($"目录不存在: {args[1]}");
            return 1;
        }

        Console.WriteLine($"目录   : {args[1]}");
        Console.WriteLine($"文件   : {result.FileCount}");
        Console.WriteLine($"目录   : {result.DirCount}");
        Console.WriteLine($"总字节 : {result.TotalBytes:N0}");
        Console.WriteLine($"耗时   : {sw.ElapsedMilliseconds} ms");

        if (result.Skipped.Count > 0)
        {
            Console.WriteLine($"\n跳过（占用/无权限）{result.Skipped.Count} 项:");
            foreach (var s in result.Skipped.Take(10))
            {
                Console.WriteLine($"  {s}");
            }
        }

        if (result.Invalid.Count > 0)
        {
            Console.WriteLine($"\n路径非法 {result.Invalid.Count} 项:");
            foreach (var (path, issue) in result.Invalid.Take(10))
            {
                Console.WriteLine($"  [{issue}] {path}");
            }
        }

        var conflicts = LocalScanner.FindCaseConflicts(result.Entries);
        if (conflicts.Count > 0)
        {
            Console.WriteLine($"\n大小写冲突 {conflicts.Count} 项（会导致反复同步）:");
            foreach (var c in conflicts.Take(10))
            {
                Console.WriteLine($"  {c}");
            }
        }

        foreach (var e in result.Entries.Values
                     .OrderBy(x => x.Path, StringComparer.Ordinal).Take(15))
        {
            var kind = e.IsDir ? "D" : e.IsSymlink ? "L" : "F";
            Console.WriteLine($"  {kind} {e.Size,10:N0}  {e.Path}");
        }

        if (result.Entries.Count > 15)
        {
            Console.WriteLine($"  ... 另有 {result.Entries.Count - 15} 项");
        }

        return 0;
    }

    // ---------- scan-remote ----------

    private static async Task<int> ScanRemoteAsync(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("用法: sscli scan-remote <sshHost> <远端目录>");
            return 1;
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await new RemoteScanner().ScanAsync(args[1], args[2]);
        sw.Stop();

        if (!result.RootExists)
        {
            Console.WriteLine($"远端目录不存在: {args[1]}:{args[2]}（首包场景）");
            return 0;
        }

        Console.WriteLine($"远端   : {args[1]}:{args[2]}");
        Console.WriteLine($"文件   : {result.FileCount}");
        Console.WriteLine($"目录   : {result.DirCount}");
        Console.WriteLine($"总字节 : {result.TotalBytes:N0}");
        Console.WriteLine($"耗时   : {sw.ElapsedMilliseconds} ms（一次 SSH 往返）");

        foreach (var e in result.Entries.Values
                     .OrderBy(x => x.Path, StringComparer.Ordinal).Take(15))
        {
            var kind = e.IsDir ? "D" : e.IsSymlink ? "L" : "F";
            var mode = e.UnixMode is null ? "----" : Convert.ToString(e.UnixMode.Value, 8);
            Console.WriteLine($"  {kind} {mode,5} {e.Size,10:N0}  {e.Path}");
        }

        if (result.Entries.Count > 15)
        {
            Console.WriteLine($"  ... 另有 {result.Entries.Count - 15} 项");
        }

        return 0;
    }

    // ---------- probe ----------

    private static async Task<int> ProbeAsync(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("用法: sscli probe <sshHost> [远端目录]");
            return 1;
        }

        var remoteRoot = args.Length > 2 ? args[2] : "~";
        var caps = await new RemoteScanner().ProbeAsync(args[1], remoteRoot);

        Console.WriteLine($"远端能力: {args[1]}");
        Console.WriteLine($"  tar          : {Yn(caps.HasTar)}");
        Console.WriteLine($"  gzip         : {Yn(caps.HasGzip)}");
        Console.WriteLine($"  zstd         : {Yn(caps.HasZstd)}");
        Console.WriteLine($"  zip          : {Yn(caps.HasZip)}");
        Console.WriteLine($"  7z           : {Yn(caps.HasSevenZip)}");
        Console.WriteLine($"  tmux         : {Yn(caps.HasTmux)}");
        Console.WriteLine($"  find -printf : {Yn(caps.SupportsFindPrintf)}  ← 快速枚举依赖此项");
        Console.WriteLine($"  可用磁盘     : {caps.FreeSpaceKb / 1024.0 / 1024:N1} GB");
        Console.WriteLine();
        Console.WriteLine($"首包格式选择  : {caps.ChooseFormat(ArchiveFormat.Auto)}");

        return 0;

        static string Yn(bool v) => v ? "有" : "无";
    }

    // ---------- diff ----------

    private static async Task<int> DiffAsync(string[] args)
    {
        if (args.Length < 4)
        {
            Console.Error.WriteLine("用法: sscli diff <本地目录> <sshHost> <远端目录>");
            return 1;
        }

        var localTask = Task.Run(() => new LocalScanner().Scan(args[1]));
        var remoteTask = new RemoteScanner().ScanAsync(args[2], args[3]);

        var local = await localTask;
        var remote = await remoteTask;

        Console.WriteLine($"本地 {local.FileCount} 文件 / {local.DirCount} 目录");
        Console.WriteLine($"远端 {remote.FileCount} 文件 / {remote.DirCount} 目录");
        Console.WriteLine();

        // 无基线 → 首次比较，两端都有的视为已同步
        var plan = new DiffScanner().PlanMerge(
            DiffScanner.NoBaseline, local.Entries, remote.Entries, "cli", args[1], args[3]);

        Console.WriteLine($"新增 {plan.AddCount}  修改 {plan.ModifyCount}  " +
                          $"删除 {plan.DeleteCount}  冲突 {plan.Conflicts.Count}");
        Console.WriteLine($"总量 {plan.TotalBytes:N0} 字节");
        Console.WriteLine();

        foreach (var c in ExecutionOrder.Sort(plan.Changes).Take(20))
        {
            var arrow = c.Flow == ChangeFlow.LocalToRemote ? "→" : "←";
            var kind = c.Kind switch
            {
                ChangeKind.Add => "+",
                ChangeKind.Modify => "~",
                ChangeKind.Delete => "-",
                _ => "?",
            };
            Console.WriteLine($"  {kind} {arrow} {(c.IsDir ? "[D] " : "")}{c.Path}");
        }

        if (plan.Changes.Count > 20)
        {
            Console.WriteLine($"  ... 另有 {plan.Changes.Count - 20} 项");
        }

        foreach (var cf in plan.Conflicts.Take(10))
        {
            Console.WriteLine($"  ! 冲突 [{cf.Kind}] {cf.Path}");
        }

        return 0;
    }

    // ---------- ttmux ----------

    private static async Task<int> TtmuxAsync(string[] args)
    {
        var configuredTtmuxPath = new ServerSync.Core.Services.ConfigStore()
            .Load().TtmuxPath;
        var launcher = new TtmuxLauncher(ToolLocator.FindTtmux(configuredTtmuxPath));

        Console.WriteLine($"ttmux 路径: {launcher.TtmuxPath ?? "未找到"}");

        var client = new TtmuxPipeClient();
        var alive = await client.PingAsync();
        Console.WriteLine($"管道状态  : {(alive ? "已连接" : "未运行")}");

        if (alive)
        {
            try
            {
                var info = await client.CallAsync("info");
                Console.WriteLine($"info      : {info}");
            }
            catch (TtmuxException ex)
            {
                Console.WriteLine($"info 失败 : {ex.Message}");
            }

            try
            {
                var list = await client.CallAsync("list_workspaces");
                Console.WriteLine($"workspaces: {list}");
            }
            catch (TtmuxException ex)
            {
                Console.WriteLine($"list 失败 : {ex.Message}");
            }
        }

        // 预览将要执行的远端命令
        if (args.Length >= 4)
        {
            var ws = new Workspace
            {
                Name = args[1],
                SshHost = args[2],
                RemotePath = args[3],
                LocalPath = Directory.GetCurrentDirectory(),
            };

            Console.WriteLine();
            Console.WriteLine($"workspace : {ws.EffectiveTtmuxWorkspace}");
            Console.WriteLine($"远端命令  : {TtmuxLauncher.BuildRemoteCommand(ws)}");
        }
        else
        {
            Console.WriteLine();
            Console.WriteLine("提示: sscli ttmux <名称> <sshHost> <远端目录> 可预览启动命令");
        }

        // run_workspace 实测：在单次执行内完成 启动→等管道→调用（沙箱限制下进程无法跨命令存活）
        if (args.Length > 1 && args[1] is "test" or "run")
        {
            Console.WriteLine();
            Console.WriteLine("=== run_workspace 实测 ===");
            return await TestRunWorkspaceAsync(launcher);
        }

        return 0;
    }

    /// <summary>
    /// 完整链路实测：启动 ttmux → 等管道就绪 → run_workspace(echo) → 验证。
    /// 用 echo 而非真实 ssh，避免影响真实环境。
    /// </summary>
    private static async Task<int> TestRunWorkspaceAsync(TtmuxLauncher launcher)
    {
        var client = new TtmuxPipeClient();

        if (!await client.PingAsync())
        {
            Console.WriteLine("ttmux 未运行，尝试启动…");
            if (await launcher.OpenClaudeAsync(new Workspace
                {
                    Name = "pipe-test",
                    SshHost = "localhost",
                    LocalPath = Directory.GetCurrentDirectory(),
                    RemotePath = "/tmp",
                    ClaudeCommand = "echo",   // 不真连 SSH
                }).ConfigureAwait(false) is { Success: false })
            {
                Console.WriteLine("启动失败");
                return 1;
            }

            // OpenClaude 内部会等管道，但为稳妥再探一次
            if (!await client.PingAsync())
            {
                Console.WriteLine("管道仍未就绪");
                return 1;
            }
        }

        Console.WriteLine("管道就绪，调用 run_workspace…");

        try
        {
            var result = await client.CallAsync("run_workspace", new
            {
                name = "serversync/pipe-test",
                reuse = true,
                cwd = Directory.GetCurrentDirectory(),
                cmd = "echo PIPE_RUN_WORKSPACE_OK",
            }, TimeSpan.FromSeconds(15)).ConfigureAwait(false);

            Console.WriteLine($"run_workspace 返回: {result}");
            Console.WriteLine("\n✅ run_workspace 可用 —— TtmuxLauncher 主路径验证通过");
            return 0;
        }
        catch (TtmuxException ex)
        {
            Console.WriteLine($"\n❌ run_workspace 不可用: {ex.Message}");
            Console.WriteLine("   将走 send_keys 降级路径（v0.7.6 之前版本的预期行为）");
            return 2;
        }
    }

    // ---------- health：对齐原版 checkStatus ----------

    private static async Task<int> HealthAsync(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("用法: sscli health <sshHost> <远端目录>");
            return 1;
        }

        var ws = new Workspace
        {
            Name = "health-cli",
            SshHost = args[1],
            RemotePath = args[2],
            LocalPath = Directory.GetCurrentDirectory(),
        };

        var health = await new HealthService().CheckAsync(ws);
        foreach (var item in health.Items)
        {
            Console.WriteLine($"  {item.Symbol} {item.Name,-8} {item.Detail}");
        }
        Console.WriteLine($"\n整体: {health.Label}  Claude: {health.AuthSummary}");
        return health.Health == ConnectionHealth.Healthy ? 0 : 2;
    }

    // ---------- subdirs：对齐原版 remoteProjectDirectories ----------

    private static async Task<int> SubdirsAsync(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("用法: sscli subdirs <sshHost> <远端根目录>");
            return 1;
        }

        var ws = new Workspace
        {
            Name = "subdirs-cli",
            SshHost = args[1],
            RemotePath = args[2],
            LocalPath = Directory.GetCurrentDirectory(),
        };

        try
        {
            var dirs = await new RemoteDirectoryBrowser().ListAsync(ws);
            Console.WriteLine($"{ws.SshHost}:{ws.RemotePath} 下 {dirs.Count} 个子目录:");
            foreach (var d in dirs)
            {
                Console.WriteLine($"  {d}");
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"失败: {ex.Message}");
            return 1;
        }
    }

    // ---------- bootstrap ----------

    private static async Task<int> BootstrapAsync(string[] args)
    {
        if (args.Length < 4)
        {
            Console.Error.WriteLine("用法: sscli bootstrap <本地目录> <sshHost> <远端目录>");
            return 1;
        }

        var ws = new Workspace
        {
            Name = "bootstrap-cli",
            SshHost = args[2],
            RemotePath = args[3],
            LocalPath = args[1],
        };

        var progress = new Progress<BootstrapProgress>(p =>
        {
            Console.Write($"\r[{p.OverallFraction,6:P0}] {p.Phase}: {p.Message}          ");
        });

        try
        {
            var result = await new BootstrapService().PullAsync(ws, progress);

            Console.WriteLine();
            Console.WriteLine($"成功   : {result.Success}");
            Console.WriteLine($"格式   : {result.Format}");
            Console.WriteLine($"普通文件: {result.FileCount:N0}");
            Console.WriteLine($"目录   : {result.DirCount:N0}");
            Console.WriteLine($"总字节 : {result.TotalBytes:N0}");
            Console.WriteLine($"Git历史: {(result.GitHistoryIncluded ? "已核验" : "未检测到仓库")}");
            Console.WriteLine($"耗时   : {result.Elapsed.TotalSeconds:N1} s");

            if (result.Error is not null)
            {
                Console.WriteLine($"错误   : {result.Error}");
                return 1;
            }

            if (result.Warnings is { Count: > 0 })
            {
                Console.WriteLine($"告警   : {result.Warnings.Count} 条");
                foreach (var w in result.Warnings)
                {
                    Console.WriteLine($"  - {w}");
                }
            }

            return 0;
        }
        catch (BootstrapException ex)
        {
            Console.Error.WriteLine($"[{ex.Code}] {ex.Message}");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"失败: {ex.Message}");
            return 1;
        }
    }

    private static int Help()
    {
        Console.WriteLine("""
        sscli — ServerSync 调试工具

        环境:
          doctor                          环境体检（工具链 / ssh / 版本校验）
          mutagen-version                 打印 Mutagen 版本
          probe <host> [远端目录]         探测远端能力（tar/zip/find -printf/磁盘）
          ttmux [名称 host 远端目录]      检查 ttmux 管道，预览启动命令

        会话:
          sessions [workspaceId]          列出会话（解析后的结构化视图）
          raw [输出文件]                  抓取原始 JSON —— 用于固化契约样本
          create-args [mode]              预览创建参数（realtime|manual|mirror）

        扫描与比较:
          scan-local <目录>               本地枚举（含空目录/隐藏文件/大小写冲突）
          scan-remote <host> <目录>       远端枚举（一次 SSH 往返）
          diff <本地> <host> <远端>       三方比较并按执行顺序输出

        首包:
          bootstrap <本地目录> <host> <远端目录>
                                          首包下载（自动选格式 + 原子落位）

        安全:
          guard                           删除保护策略自检
        """);
        return 0;
    }

    private static int Unknown(string cmd)
    {
        Console.Error.WriteLine($"未知命令: {cmd}");
        Help();
        return 1;
    }
}
