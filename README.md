# ServerSync for Windows

本地目录与远程开发机的双向同步工具，带远程 Claude Code 会话入口。

参照 macOS 版 `ServerSync` 设计，架构决策见 `docs/`。

## 功能

- **实时同步**（默认）：两端改动自动双向同步，活动流可观测
- **手动同步**：扫描差异 → 完整清单 → 确认 → 执行
- **镜像同步**：单向覆盖（原版 Upload/Download 语义）
- **首包**：默认经 SSH 完整下载压缩包后自动解压，可选 SCP 或 tar.gz 边下边解；含完整 Git 历史，后续增量
- **删除保护**：阈值确认 + 回收站（手动模式）/ 快照回滚（实时模式）
- **冲突裁决**：保留本地 / 保留远端 / 两端都留 / 跳过
- **ttmux 集成**：一键拉起本地 ttmux 并关联远端 tmux 里的 Claude 会话
- **多工作区**：从 `~/.ssh/config` 一键导入主机

Git 元数据目录 `.git` 在首包中完整传输；后续交接使用 Git bundle 同步提交对象、分支和标签，
不再把 `.git/index`、reflog 等易变文件交给 Mutagen 逐个覆盖。两端 HEAD 能快进时自动对齐，
历史分叉或 agent 留有未提交改动时会停止并提示处理，避免无声丢失 commit。

每次显式同步在引擎 flush 后还会复扫本地与远端：路径、类型必须一致；启用内容校验时以
内容哈希为准，大小不同的同路径文件也会先校验内容，全部通过才写入新的共同基线并记录“成功”；
仍有残留时保留差异计划，不会把未对齐状态伪装成完成。
首包后首次增量会按扫描确认的方向准备目标旧版本，再建立同步会话，避免新引擎缺少首包基线而误报双方新增冲突。
已有会话在扫描后出现冲突时，执行前同样补齐准备动作；使用默认回收站设置时，替换掉的旧版本仍可恢复。
已验证的两端文件哈希会按工作区缓存，只有路径或元数据变化时才重新读取内容。
显式同步遇到文件占用或访问失败时会中止并弹窗列出路径，提示关闭相关文件后重新扫描、执行；不会自动忽略文件。
跨 Windows/Linux 比较时，已识别的文本文件会将 CRLF 与 LF 规范化后校验；图片、压缩包、
PPTX 等二进制文件仍按原始字节校验。该规范化只用于判定内容是否一致，不会改写文件行尾。

连接检查结果按主机和远端目录持久化，保存路径、启动会话不会无故清空；重启或切换回来
显示“上次”结果和检查时间，启动时静默复查，不把历史检查成功当成持续在线保证。

同步页先选择 Claude 会话，再选择同步目录。已保存的本地目录、远端目录和 tmux 会话名
按工作区及 Claude 会话 ID 记忆，切回时自动恢复，重启后仍有效；手动修改并保存会更新该会话的记忆。
首次选择的会话须确认并保存目录后才允许同步；目录切换时不把旧项目的快照当作新项目的基线，
旧快照仍保留在历史中。
启动/恢复 Claude 与同步路径解耦：未配置本地或远端同步目录也可启动，启动按钮不保存同步路径。
恢复优先使用会话记录的远端工作目录，无记录时使用同会话已保存目录，再回退到远端浏览根或 SSH 用户 HOME。
会话刷新只保留用户指定的 ID，不按同步目录或最近更新时间自动切换；只有同步操作要求确认目录。
ttmux 已运行时通过现有 IPC 打开新任务，不重复启动 exe；本地工作区及远端 tmux 会话
按主机和 Claude 会话 ID 隔离，同一会话重复恢复则复用，不受同步目录切换影响，不覆盖其它活跃会话。

首包下载设置在“设置 → 同步选项 → 首包完整下载后自动解压”，按工作区保存；完整包传输可单独选择 SCP。
开启时远端生成临时包，完整下载并检查包大小后自动解压，再校验和落位；两端需要临时存包空间。
关闭时 TarGz 使用流式管道，Zip/7z 仍需完整下载。优先使用远端现有的 pigz 双线程压缩，
没有 pigz 则使用 gzip；已压缩的包关闭 SSH 二次压缩。正常完成后自动删除两端本次临时包，
失败时也尽力清理；远端无法清理时在历史中告警，不删除项目原文件。
首包诊断日志位于 `%LOCALAPPDATA%\ServerSync\logs\bootstrap-*.log`，记录阶段时间、速度和异常堆栈。
重复首包下载的覆盖/目录合并不是整棵目录的原子事务；下载和解压校验通过前不移动原有文件。

## 快速开始

```powershell
# 构建 + 测试
dotnet build ServerSync.sln
dotnet test tests/ServerSync.Tests/ServerSync.Tests.csproj

# 运行主程序（需先把 Mutagen 放到 runtime/mutagen/，见下）
dotnet run --project src/ServerSync.App

# 调试 CLI
src/ServerSync.Cli/bin/Debug/net8.0/sscli.exe doctor
```

## Mutagen runtime

同步引擎为 [Mutagen](https://github.com/mutagen-io/mutagen) v0.18.1（MIT），运行时位置 `runtime/mutagen/`。

⚠ **合规**：官方预编译版自 v0.17 起包含 SSPL 代码，**仅限内部开发联调**。
对外分发前必须在构建机自建纯 MIT 版（`go run scripts/build.go --mode=slim`，不加 `--sspl`），详见《技术实现规格》§3.1。

## 发布

```powershell
powershell -File tools/publish.ps1
# 产物: dist/ServerSync-<版本>-win-x64.zip（self-contained，目标机免装 Runtime）
```

## 文档

| 文档 | 内容 |
|------|------|
| `docs/ServerSync-Windows-开发方案.md` | 需求、决策、权衡、计划（v4） |
| `docs/ServerSync-技术实现规格.md` | 数据模型、DDL、契约、算法（v3） |
| `docs/需求澄清v2-实时同步架构重定案.md` | 引擎选型定案 |
| `docs/Mutagen-P0验证报告.md` | 选型验证（结论已作废，事实仍有效） |
| `docs/ServerSync-方案自审报告.md` | 缺陷追溯 |

## 三种工作模式

| 模式 | 行为 | 删除保护 | 误删找回 |
|------|------|---------|---------|
| 实时（默认） | 自动双向同步 | 事后告警 + 根级拦截 | 快照回滚（会话级） |
| 手动 | 事前完整清单确认 | 事前拦截 | 单文件回收站 |
| 镜像 | 单向覆盖 | 事前拦截 | 单文件回收站 |

## 许可

- 本项目代码：内部工具
- Mutagen：MIT, Copyright (c) 2016-present Docker, Inc.
- SSH.NET / CommunityToolkit.Mvvm / Hardcodet.NotifyIcon.Wpf (≥2.0.1)：MIT
- 不分发 rsync（GPLv3）；不使用 FluentAssertions v8+（商业许可）
