# ServerSync for Windows

本地目录与远程开发机的双向同步工具，带远程 Claude Code 会话入口。

参照 macOS 版 `ServerSync` 设计，架构决策见 `docs/`。

## 功能

- **实时同步**（默认）：两端改动自动双向同步，活动流可观测
- **手动同步**：扫描差异 → 完整清单 → 确认 → 执行
- **镜像同步**：单向覆盖（原版 Upload/Download 语义）
- **首包**：目标为空时全量打包传输（tar.gz 流式 / zip+manifest），含完整 Git 历史，后续增量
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
已验证的两端文件哈希会按工作区缓存，只有路径或元数据变化时才重新读取内容。
跨 Windows/Linux 比较时，已识别的文本文件会将 CRLF 与 LF 规范化后校验；图片、压缩包、
PPTX 等二进制文件仍按原始字节校验。该规范化只用于判定内容是否一致，不会改写文件行尾。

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
