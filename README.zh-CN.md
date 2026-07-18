# Claude Remote Workspace

Claude Remote Workspace 是一个 macOS 菜单栏工具，用于管理本地项目目录、远程 SSH 工作区，以及远程环境中的 Claude Code。

## 主要功能

- 使用 SwiftUI 和 `MenuBarExtra` 构建的原生菜单栏应用。
- 支持创建、编辑、删除和切换多个工作区。
- 支持本地到服务器、服务器到本地的同步预览和执行。
- 使用 `rsync` 做增量同步，支持新增、修改、删除文件的预览。
- 首次服务器到本地同步时，如果本地目标目录为空，会使用远程压缩流下载，避免大目录首次扫描超时。
- 后续同步会按变更文件增量传输。
- 同步执行时提供绿色进度条、百分比、当前文件名和处理数量。
- 支持 SSH 连接检查、远程目录检查、Claude 登录状态检查。
- 支持打开远程终端和通过 cmux 启动远程 Claude Code。
- 支持 Claude 更新命令。
- 本地 JSON 配置持久化和操作日志记录。

## 默认配置

- SSH Host: `example-ssh-host`
- 本地目录: `~/Claude`
- 远程目录: `/srv/example`
- Claude 命令: `claude`
- 配置文件: `~/Library/Application Support/Claude Remote Workspace/config.json`
- 日志文件: `~/Library/Logs/Claude Remote Workspace/app.log`

这些默认值只是占位示例。实际服务器、目录和 Claude 命令请在应用的 Workspace Management 中配置。

## 同步机制

CRW 使用 `rsync` 做日常同步：

```bash
rsync -az --delete --itemize-changes
```

- `-a`: 保留目录结构、权限、时间戳等。
- `-z`: 传输时压缩。
- `--delete`: 删除目标端多余文件，使目标目录与源目录保持一致。
- `--itemize-changes`: 输出新增、修改、删除的文件列表，用于预览、日志和进度展示。

默认变更判断使用文件大小和修改时间，这是 `rsync` 的高性能默认模式，适合开发工作区。

## 默认排除规则

以下文件或目录默认不参与同步：

```text
node_modules
dist
build
.next
.turbo
.cache
.venv
venv
__pycache__
.pytest_cache
.mypy_cache
.DS_Store
*.pyc
```

可以在 Workspace Management 中按工作区调整排除规则。

## 安全说明

仓库中不应提交以下内容：

- 真实服务器 IP 或专用 SSH host。
- SSH 私钥、证书、`.env`、token、密码等敏感信息。
- 本地日志、Xcode 用户状态、构建产物。

本仓库包含 `.gitignore`，用于排除常见本地文件和密钥文件。提交前仍建议执行敏感信息扫描。

## 构建

可以直接用 Xcode 打开：

```bash
open ClaudeRemoteWorkspace.xcodeproj
```

也可以在命令行构建：

```bash
xcodebuild -project ClaudeRemoteWorkspace.xcodeproj -scheme ClaudeRemoteWorkspace -configuration Debug build
```

## 使用建议

1. 打开 Workspace Management。
2. 配置 SSH Host、本地路径、远程路径和 Claude 命令。
3. 先点击 Check Connection 确认连接和远程目录状态。
4. 第一次下载远程项目到本地时，选择服务器目标目录和本地保存目录。
5. 后续同步前可先 Preview Download 或 Preview Upload 查看变更。
6. 确认方向正确后，再执行 Download to Local 或 Upload to Server。

同步是单向操作：下载时服务器是源，本地是目标；上传时本地是源，服务器是目标。方向选择错误可能会覆盖目标目录内容。
