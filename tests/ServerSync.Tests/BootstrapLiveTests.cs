using FluentAssertions;
using ServerSync.Core.Bootstrap;
using ServerSync.Core.Models;
using ServerSync.Core.Observability;
using ServerSync.Core.Platform;
using ServerSync.Core.Scanning;
using Xunit;
using Xunit.Abstractions;

namespace ServerSync.Tests;

// 显式启用才连接真实主机，只下载到测试临时目录，不覆盖用户的项目或 Git。
public sealed class LiveSshFactAttribute : FactAttribute
{
    internal static string Host => Environment.GetEnvironmentVariable("SERVERSYNC_LIVE_HOST") ?? string.Empty;
    public LiveSshFactAttribute(bool needsSource = false)
    {
        if (Environment.GetEnvironmentVariable("SERVERSYNC_LIVE_SSH") != "1" || string.IsNullOrWhiteSpace(Host) ||
            (needsSource && Environment.GetEnvironmentVariable("SERVERSYNC_LIVE_SOURCE")?.StartsWith('/') != true))
        {
            Skip = "真实 SSH 验证需要显式启用并提供测试主机；首包验证还需指定源目录";
        }
    }
}

public class BootstrapLiveTests(ITestOutputHelper output)
{
    private sealed class DirectProgress(Action<BootstrapProgress> report) : IProgress<BootstrapProgress>
    {
        public void Report(BootstrapProgress value) => report(value);
    }

    [LiveSshFact(needsSource: true)]
    public async Task Pull_DownloadThenExtractAndStreamBothAlignAfterRepeatedDownload()
    {
        var root = Path.Combine(Path.GetTempPath(), "serversync-live-" + Guid.NewGuid().ToString("N"));
        var local = Path.Combine(root, "download");
        var ws = new Workspace
        {
            Name = "首包隔离验证", SshHost = LiveSshFactAttribute.Host, LocalPath = local,
            RemotePath = Environment.GetEnvironmentVariable("SERVERSYNC_LIVE_SOURCE")!,
        };
        // 测试仅排除大体积编译产物；项目源码和完整 .git 都参与真实下载核验。
        ws.ExcludeRules.Add("release");
        ws.ExcludeRules.Add("release/**");
        var archives = new HashSet<string>();
        var progress = new DirectProgress(value =>
        {
            output.WriteLine($"{value.Phase}：{value.Message}");
            var match = System.Text.RegularExpressions.Regex.Match(value.Message, @"/tmp/serversync-[0-9a-f]+\.tar\.gz");
            if (match.Success) { archives.Add(match.Value); }
        });
        try
        {
            using var state = new StateStore(Path.Combine(root, "state.db"));
            foreach (var (stored, scp) in new[] { (true, true), (true, false), (false, false) })
            {
                ws.Options.DownloadBeforeExtract = stored;
                ws.Options.UseScpDownload = scp;
                var result = await new BootstrapService().PullAsync(ws, progress, state);
                output.WriteLine($"完整下载={stored}；SCP={scp}；{result.Elapsed}；日志={result.DiagnosticLogPath}；错误={result.Error}");
                result.Success.Should().BeTrue(result.Error);
                result.FileCount.Should().BeGreaterThan(0);
                result.GitHistoryIncluded.Should().BeTrue();
                Directory.EnumerateDirectories(local, ".serversync-tmp-*").Should().BeEmpty();
                Directory.EnumerateFiles(local, "*.tar.gz").Should().BeEmpty();
            }

            var remote = await new RemoteScanner().ScanAsync(ws.SshHost, ws.RemotePath, ws.ExcludeRules, includeGitMetadata: false);
            var target = new LocalScanner().Scan(local, ws.ExcludeRules, includeGitMetadata: false);
            target.Entries.Keys.Should().BeEquivalentTo(remote.Entries.Keys);
            var hashes = await new RemoteScanner().HashAsync(ws.SshHost, ws.RemotePath,
                remote.Entries.Values.Where(entry => !entry.IsDir && !entry.IsSymlink).Select(entry => entry.Path));
            hashes.FailedPaths.Should().BeEmpty();
            foreach (var (path, hash) in hashes.Hashes)
            {
                using var file = File.OpenRead(Path.Combine(local, path));
                ContentHasher.Compute(file, path).Should().Equal(hash, path);
            }
            output.WriteLine($"逐文件内容校验通过：{hashes.Hashes.Count} 个文件");
            archives.Should().HaveCount(2);
            foreach (var archive in archives)
            {
                var check = await new ProcessRunner().RunAsync(ToolLocator.FindSsh()!,
                    ["-o", "BatchMode=yes", ws.SshHost, $"test ! -e {RemoteScanner.ShellQuote(archive)}"], TimeSpan.FromSeconds(10));
                check.Success.Should().BeTrue($"远端本次临时包应已删除：{archive}");
            }
        }
        finally
        {
            // 仅清理本测试创建的、已解析的独立目录。
            if (Directory.Exists(root))
            {
                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
                }
                Directory.Delete(root, true);
            }
        }
    }
}
