# ServerSync for Windows

ServerSync 在 Windows 本地目录与 SSH 远端目录之间同步文件，也可以通过 [ttmux](https://github.com/basontam/ttmux) 接回远端 tmux 中的 Claude Code 会话。文件同步和会话恢复可独立使用。

## 选择同步模式

| 模式 | 适用场景 | 执行方式 |
| --- | --- | --- |
| 实时（默认） | 两端都需要持续接收修改 | 首次确认目录并执行后，自动双向同步。切换工作区不会停止已建立的同步。 |
| 手动 | 本地编辑不应立即传到服务器 | 先扫描差异，确认文件清单和冲突处理方式后再执行。 |
| 镜像 | 需要目标目录与指定源目录一致 | 单向同步。目标端独有文件可能被删除，执行前请核对方向和删除清单。 |

首次同步可通过压缩包传输完整目录，后续按差异同步。启用“首包完整下载后自动解压”时，两端都需要留出临时空间。Git 项目在首包中保留历史，后续通过 Git bundle 交接；遇到分叉或未提交的改动时会停止并提示处理。

## 连接与使用

1. 在 Windows 配好 SSH 主机（可从 `~/.ssh/config` 导入），在 ServerSync 中检查连接。
2. 选择工作区和 Claude 会话，确认并保存本地与远端目录，再选择同步模式。仅保存路径不会启动实时同步。
3. 手动或镜像同步前检查差异、冲突和删除数量。同步失败时查看历史记录；首包诊断日志位于 `%LOCALAPPDATA%\ServerSync\logs\bootstrap-*.log`。

只需接回会话时，不必配置同步目录。可在设置中指定 `ttmux.exe`，也可将完整的 `ttmux-win32-x64` 目录放在 `ServerSync.exe` 旁边。手动指定的有效路径优先，其次查找同目录的 `ttmux.exe` 和 `ttmux-win32-x64\ttmux.exe`，然后查找已安装版本。已运行的 ttmux 会被复用。

普通 SSH 主机不需要额外设置。对于受控容器主机，可在启动 ServerSync 前设置 `SERVERSYNC_MANAGED_HOST`（SSH 别名）和 `SERVERSYNC_MANAGED_ROOT`（宿主机绝对路径）。仓库不预置实际主机地址。

使用 `claudeuk` 的工作区可在本地工作区配置中设置 `ClaudeCommand` 为 `claudeuk`，`RemoteRootPath` 为容器内 `/workspace` 对应的宿主机挂载目录，`RemoteClaudeConfigDir` 为 SSH 用户可读的持久化 `.claude` 目录。连接检查通过 Python 3 离线查看 OAuth 记录的有效期，会话列表读取同一目录的历史记录。点击启动并选择已有会话时，ServerSync 优先接回该会话绑定的 tmux，否则调用 `claudeuk --resume <会话 UUID>`。

## Mutagen 运行时

同步引擎使用 [Mutagen v0.18.1](https://github.com/mutagen-io/mutagen/tree/v0.18.1)。仓库不包含运行时二进制文件。运行应用时，可将 `mutagen.exe` 和同版本的 `mutagen-agents.tar.gz` 放在应用目录的 `runtime\mutagen\` 下；从源码调试时也可以将包含这两个文件的目录加入 PATH。

本项目对外分发时只打包从该版本源码构建、未启用 SSPL 组件的运行时。在 Mutagen 源码根目录执行 `go run scripts/build.go --mode=slim`，不要加 `--sspl`。将生成的 Windows x64 CLI 和 agent 包放到 **ServerSync 仓库**的 `runtime\mutagen\` 下，再运行发布脚本。用于内部联调的官方预编译包不要直接随项目分发。

## 构建与测试

在 Windows x64 上安装 .NET 8 SDK，在仓库根目录运行：

```powershell
dotnet build ServerSync.sln
dotnet test tests/ServerSync.Tests/ServerSync.Tests.csproj
dotnet run --project src/ServerSync.App
```

测试默认不连接服务器。真实 SSH 联调需要显式设置 `SERVERSYNC_LIVE_SSH=1` 和 `SERVERSYNC_LIVE_HOST`；首包下载测试还需要 `SERVERSYNC_LIVE_SOURCE` 指向专用测试 Git 目录。不要使用生产目录做测试。

准备好 Mutagen 运行时后，可在 Windows 上执行 `powershell -File tools/publish.ps1`，生成 `dist/ServerSync-<版本>-win-x64.zip`。目标机器无需另装 .NET 运行时。发布脚本会停止本机正在运行的 ServerSync，打包前请保存配置、结束传输。

## 许可说明

- 本项目代码未声明开源许可证。
- Mutagen：MIT，Copyright (c) 2016-present Docker, Inc.
- SSH.NET、CommunityToolkit.Mvvm 和 Hardcodet.NotifyIcon.Wpf（≥ 2.0.1）：MIT。
- 不随项目分发 rsync；测试使用 FluentAssertions 7.x。
