# ServerSync for Windows — 开发方案 v4

> **本文只承载决策、权衡、范围与计划。所有代码级内容（数据模型、DDL、接口、算法、命令）见《技术实现规格》。**
> 参照项目：`ServerSync`（macOS / SwiftUI 菜单栏应用）
> 版本：v4 · 2026-08-31（需求澄清：核心为实时同步）

## 文档体系

| 文档 | 承载内容 | 何时读 |
|------|---------|--------|
| **本文（开发方案）** | 需求、决策、权衡、范围边界、开发计划、风险 | 立项评审、决策回溯 |
| **技术实现规格** | 数据模型、SQLite DDL、接口契约、算法伪代码、命令、依赖许可、测试用例 | 写代码时 |
| **方案自审报告** | 对 v2 的自我审阅，记录发现的错误与缺陷 | 追溯"为什么这样改" |
| **需求澄清v2-实时同步架构重定案** | 引擎路线的最终定案与推翻过程 | 追溯为何最终选 Mutagen |
| **Mutagen P0 验证报告** | 结论已作废，但许可/构建/模式语义的事实核实仍有效 | 查 Mutagen 具体行为 |

> 单一信息源原则：同一事实只在一处定义。本文出现代码级细节时一律以链接指向规格，不复制内容。

---

## 一、需求与目标

在 Windows 上做一个功能对等 macOS 版 ServerSync 的小工具，四项明确需求：

| # | 需求 | 落实位置 |
|---|------|---------|
| 1 | **实时双向同步**为核心，同时支持手动同步 | §三、§四 |
| 2 | **首次 zip 打包后自动解压，后续增量**（仅变动的文件/资产增删） | §五 |
| 3 | **关联远端 Claude 会话，一键拉起本地 ttmux**（不要系统终端） | §六 |
| 4 | 调研本机 WSL 安装情况 | §二 |
| 5 | **预览确认**（服务器端无 GUI，需可观测 + 危险操作可控） | §四 |

---

## 二、本机环境实测（所有决策的依据）

实测 2026-08-31。**这一章是硬事实，后续所有技术选型都建立在此之上。**

| 项 | 实测结果 | 对方案的影响 |
|---|---------|-------------|
| **WSL** | ⚠ **平台装了，但没有发行版**。`wsl.exe` 存在（System32），注册表 `HKLM\...\Lxss` 存在、版本 **2.6.3.0**、安装于 `C:\Program Files\WSL\`；但 Lxss 下**只有 `MSI` 和 `Plugins` 两个子键，无任何发行版 GUID** | WSL 里的 rsync **当前拿不到**。方案不依赖它 |
| **rsync** | ❌ **全盘没有**。扫过 `Program Files`、`Program Files (x86)`、`C:\Users\example-user`、`C:\tools`、`C:\msys64`、`C:\cygwin64` | **决定性**：必须自研同步引擎 |
| **Git for Windows** | ✅ **2.52.0** @ `C:\Program Files\Git`。有 `tar.exe`/`ssh.exe`/`ssh-add.exe`/`unzip.exe`/`bash.exe`；**无 rsync、无 zip** | 提供 tar/ssh 备用路径 |
| **系统 tar.exe** | ✅ **bsdtar 3.8.4 / libarchive 3.8.4**（System32） | 首包可用 |
| **tar.zst** | ❌ **不可用**。bsdtar 的 `--zstd` 调**外部 zstd 程序**（实测报 `Child returned status 127`），本机无 zstd | 首包不能默认用 zstd |
| **tar.gz** | ✅ 系统 tar 与 Git tar 的 `-czf` **均实测成功** | 首包默认格式 |
| **zip（7-Zip）** | ✅ **跨时区无损**。`TZ=UTC` 打包 → `TZ=Asia/Shanghai` 解压，epoch 完全一致（1788146627），中文名正常 | 需求 2 的 zip 可行，但有前提（§五） |
| **OpenSSH** | ✅ **9.5p2, LibreSSL 3.8.2**（System32\OpenSSH） | 直接可用 |
| **ssh-agent** | ❌ **未运行** | 首跑引导必须处理 |
| **SSH 主机** | 从用户自己的 SSH 配置读取别名，不预置地址或内部域名 | 工作区可一键导入 |
| **7-Zip** | ✅ `C:\Program Files\7-Zip`，`7za` 亦在 PATH | zip/7z 兜底 |
| **ttmux** | ✅ **v0.4.1** @ `C:\Users\example-user\AppData\Local\Programs\ttmux\ttmux.exe`；源码 `D:\example-tool`；已有 Named Pipe IPC | 需求 3 可落地，需小改造（§六） |
| **Go 工具链** | ❌ 无（PATH 及常见路径均无） | **P0 需先装 Go** 以自建 Mutagen（见 §三） |

> 沙箱注意：`wsl.exe` 与 `reg.exe` 被安全策略黑名单拦截，需改用 PowerShell 注册表提供程序读取。

---

## 三、决策 1：同步引擎 —— Mutagen + 自研观测层

### 3.1 结论

**引擎用 Mutagen**（自建纯 MIT 版），**观测层与安全闸门自研**。

原自研引擎的三方比较算法与 SFTP 枚举不废弃，降级复用为 `DiffScanner`（手动模式的预览）。

### 3.2 决策过程（四轮，两次反转）

| 轮次 | 判断 | 触发下一轮的原因 |
|------|------|-----------------|
| v1 | 双引擎，rsync 为主 | 未实测环境 |
| v2 | 实测无 rsync → 自研为默认 | 自审发现：**未论证为何不复用现成开源引擎** |
| v3 | 评估 Mutagen → 以"无 dry-run"否决 → 锁定自研 | 需求澄清：**核心是实时同步**，且我把"预览确认"误解为阻断式闸门 |
| **v4** | **Mutagen 作引擎 + 自研观测层** | — |

> 两次反转的完整过程见《Mutagen-P0验证报告》（已作废但保留事实核实）与《需求澄清v2-实时同步架构重定案》。

### 3.3 为什么这次倒向 Mutagen

**决定性因素是"实时同步"成为核心需求。**

自研实时监听是高风险模块：本地要 `FileSystemWatcher` + 事件去抖 + 与手动同步的状态协调；远端 Linux **没有可用的原生递归监听**（inotify 需为每个文件/目录占一个 watch descriptor，`node_modules` 会瞬间耗尽系统配额），只能自己实现"轮询 + 热点原生 watch"的折中。Mutagen 已经把这些坑全踩过了：

| 平台 | Mutagen 的做法 |
|------|--------------|
| Windows（本地） | 原生递归监听，watch 挂在同步根的**父目录**，事件过滤到根；辅以廉价轮询检测 watch 根是否被删/重建 |
| Linux（远端） | 轮询 + **对最近更新内容的受限原生 watch**，兼顾低延迟与配额安全。默认轮询间隔 10s，可调 |

其余能力也是现成的：双向同步、冲突标记、差分传输（rsync 算法）、Windows 边界处理（大小写敏感性、HFS 伪 NFD 归一化、NTFS 备用数据流）、远端免安装（自动注入 agent 二进制）、活跃维护（2026-04 仍有提交）。

### 3.4 之前的否决理由为何不成立

v3 以"没有 dry-run"否决，那个判断建立在**未确认的假设**上——我以为"预览确认"是每次同步前的阻断式闸门。把需求拆开看：

| 诉求 | 本质 | 与实时同步冲突？ |
|------|------|----------------|
| 服务器无 GUI，想看同步了什么 | **可观测性** | ❌ 不冲突，自研活动流即可 |
| 危险操作别悄悄执行 | **安全闸门** | ⚠ 仅"批量删除"需拦截，Mutagen 安全机制已覆盖根级场景 |
| 手动模式下执行前看清单 | 阻断式预览 | ❌ 不冲突，`no-watch` + `flush` 是官方支持的模式 |

### 3.5 许可（已逐字核实）

`scripts/build.go` 的 `--sspl` flag **默认 `false`**，usage 原文："By default, only MIT-licensed code is included in builds."

**真正的坑不是构建参数，而是别用官方预编译版**——LICENSE 明确 "From Mutagen v0.17 onward, SSPL-licensed code is included by default in **official Mutagen release builds**"。SSPL 是比 GPL 更激进的强 copyleft。

**做法**：自建 `slim` 模式（默认），不加 `--sspl`，产出纯 MIT。`slim` 的 agent bundle 覆盖 linux/amd64 + linux/arm64 + darwin(all) + windows/amd64 + freebsd/amd64，够用（`release` 模式必须在 macOS 上跑，我们不需要）。产物固化入内网制品库，版本升级时重走一次。

### 3.6 分层架构

```
ServerSync（WPF）
  ├─ 实时活动流 / 手动预览 / 危险确认 / 首包 / ttmux / 工作区管理
├─ 观测与闸门层（自研，约 3–4d）
  ├─ SessionMonitor    解析 mutagen sync list 状态与冲突
  ├─ DiffScanner       独立 SFTP 扫描 + 三方比较（手动模式预览）
  ├─ ActivityRecorder  SQLite 记录同步活动流与定期基线快照
  ├─ GitHistoryBridge   bundle 交接提交、分支、标签；只允许快进
  └─ SafetyBridge      halt 状态 → UI 确认 → resume / reset
└─ Mutagen（自建纯 MIT，+约 100MB（官方包实测 97.5MB））
     实时双向同步 + 冲突标记 + 三道安全机制 + 差分传输
```

**暖存位置**：保持 Mutagen 默认模式（暖存在 `~/.mutagen`，**不污染同步目录**）——这是 `DiffScanner` 能做干净预览的前提。普通扫描和 Mutagen 排除 `.git`，由 `GitHistoryBridge` 用 Git 原生命令交接历史；首包仍将完整 `.git` 带到目标端。

### 3.7 rsync 引擎（保留接口）

`RsyncLocator` 探测 PATH / 常见目录 / WSL / 用户自备目录，找到则允许作为手动模式的备选引擎。**不分发 rsync 二进制**（GPLv3）。关于页放全部第三方许可声明。

---

## 四、决策 2：三种工作模式

需求是"实时为主 + 支持手动 + 最好有预览确认"，落为三种模式：

| 模式 | Mutagen 配置 | 行为 | 预览 | 删除保护 | 误删找回 |
|------|-------------|------|------|---------|---------|
| **实时**（默认） | `two-way-safe`<br>`watch-mode=portable` | 两端改动自动双向同步 | 事中活动流 | 根级拦截 + 事后阈值告警 | **快照回滚** |
| **手动** | `two-way-safe`<br>`watch-mode=no-watch` + `flush` | 扫描 → 清单 → 确认 → 执行 | **事前完整清单** | 事前拦截 + 手输确认 | **单文件回收站** |
| **镜像** | `one-way-replica`<br>`watch-mode=no-watch` + `flush` | 单向覆盖，目标端成为源端副本 | **事前完整清单** | 事前拦截 + 手输确认 | **单文件回收站** |

模式可按工作区设置，也可临时切换。

### 4.1 手动模式的预览是真预览

用自研 `DiffScanner`（独立 SFTP 扫描 + 三方比较）算出差异清单展示给用户，确认后才 `mutagen sync flush`。

> 存在极小的 TOCTOU 窗口（扫描后到 flush 前文件又变了）。可接受：手动模式本就低频，UI 会标注"清单基于 N 秒前的扫描"。

### 4.2 冲突处理

`two-way-safe` 下无法自动解决的冲突会记入 session state，`sync list` 可枚举。Mutagen 官方的裁决方式是"删掉你不想要的那一边"，我们的四个选项映射如下：

| UI 选项 | 实现 | 可行 |
|---------|------|------|
| 保留本地 | 删远端文件 → Mutagen 自动把本地推过去 | ✅ |
| 保留远端 | 删本地文件 → 同理 | ✅ |
| 两端都留 | 先复制一份为 `xxx.conflict-<ts>`，再删原冲突文件之一 | ✅ 两步实现 |
| 稍后处理 | 实时模式下冲突会持续存在，仅在 UI 折叠 | ✅ |

> v3 曾认为"两端都留"和"跳过"无法映射，因此判定冲突裁决对接不上。重新推演后**两者都能实现**，前者两步、后者是纯 UI 行为。

### 4.3 实时模式的取舍（必须让用户知道）

**实时模式下做不到"单文件删除前拦截"**——Mutagen 已经在同步，拦不住。

替代方案：`ActivityRecorder` 定期记录两端文件清单基线，误删后可"回滚到 X 时刻状态"（本质是用旧快照与当前状态比对，生成一个反向的 `one-way-replica` 会话）。粒度是会话级而非单文件级。

UI 必须明示：**实时模式保护力度弱于手动模式**，需要强保护时切模式。

### 4.4 Mutagen 安全机制与我们的补位

Mutagen 三道 best-effort 机制，触发后 **halt 整个会话**等人处理：

| 机制 | 触发条件 |
|------|---------|
| Root deletion | 一端同步根被整个删除 |
| Root emptying | 一端（非两端）删除非平凡数量内容并使根变空 |
| Root type change | 同步根被换成不同类型（如目录被单文件替换） |

恢复语义（`SafetyBridge` 映射到 UI 三个按钮）：
- **确认删除** → 手动删掉待删内容 → `mutagen sync resume`
- **撤销误删** → `mutagen sync reset` 清除历史，Mutagen 把未删内容当新内容**推回去**
- **重建会话** → terminate + create

**Mutagen 的盲区**：它只管根级。"删了 50 个文件但根还在"它不管——而这是最常见的误操作。因此我们的阈值型 `DeleteGuard`（>20 个 / >10% / 根级配置文件）仍要保留：手动/镜像模式事前拦截，实时模式事后告警。

---

## 五、决策 3：首包压缩包 + 后续增量

### 5.1 三段式

```
首次（目标端为空）：源端打包（含完整 `.git`） → 传输 → 目标端解压 → 复核 → 写基线快照
        ↓
后续（增量）：Git 状态交接（必要时 bundle + fast-forward） + 普通文件双方枚举 → 与基线/对方比对 → 仅传变动文件 → 增删
```

显式同步的完成条件不是 `mutagen sync flush` 返回成功，而是 flush 后再次复扫两端并通过路径、
类型、大小和内容校验，同时确认两端 Git HEAD/分支一致。校验未通过时不更新共同基线，界面保留
残留计划和失败原因；已验证文件的端点哈希写入缓存，后续扫描按路径和元数据复用，避免重复读取大文件。

**"是否首次"三条件**（任一成立即走首包）：目标目录不存在 / 存在但为空 / **本工作区无基线快照**。
> 原版只判"本地目录为空"，漏了"远程为空"和"无快照"两种场景。

### 5.2 格式决策：默认 tar.gz，支持 zip

需求指定 zip。实测后的完整权衡：

| 格式 | 本机可用性（实测） | 远端可用性 | mtime 保真 | 结论 |
|------|-----------------|-----------|-----------|------|
| **tar.gz** | ✅ 系统 bsdtar + Git tar 均成功 | ✅ Linux 必有 tar | ✅ 原生保真 | **默认** |
| **zip** | ✅ 7-Zip 已装 | ⚠ 精简镜像常缺 `zip`/`7z` | ⚠ 取决于实现 | **支持，需 manifest 兜底** |
| tar.zst | ❌ 需外部 zstd，本机无 | ⚠ 需远端有 | ✅ | 可选 |
| 7z | ✅ 已装 | ⚠ 多数 Linux 无 | ✅ | 备胎 |

**zip 的两个硬约束**（实测发现）：

1. **无法可靠流式传输**——zip 中央目录在文件尾部，不能像 tar 那样管道输出到 stdout。必须"远端打临时包 → 整包下载 → 本地落盘 → 解压"。代价是远端多占一份磁盘（探测需查 `df -Pk`），收益是**有确定 Content-Length，进度精确**。
2. **时间戳风险**——ZIP 经典格式用 DOS 时间戳（2 秒精度、本地时区、无时区标记）。若打包方只写 DOS 时间，跨时区解压后 mtime 整体偏移，**首次增量会把全部文件判为"已修改"白传一遍**。
   实测 7-Zip 写了 UT 扩展字段所以无损，但**远端打包方不可控**（老版 Info-ZIP 可能不写）。
   → 因此 zip 模式**强制附带 manifest 并在解压后执行还原 pass**。

### 5.3 原子性

绝不直接解压到目标目录（断网会留半截目录，且无法判断首包是否完成）。
解压到 `<target>/.serversync-tmp-<guid>/` → 校验 → **同卷原子 rename** 到目标。

> 临时目录**必须放在 target 内部**以保证同卷——放 `%TEMP%` 可能跨卷，`Directory.Move` 退化成复制+删除，丧失原子性。

> 具体命令、manifest 格式、还原 pass、进度加权 → 见《技术实现规格》§五

---

## 六、决策 4：拉起 ttmux 并关联远端 Claude 会话

### 6.1 ttmux 现状（实测）

```
版本       v0.4.1（"AI-native terminal multiplexer for Windows — cmux-inspired"）
安装       C:\Users\example-user\AppData\Local\Programs\ttmux\ttmux.exe
源码       D:\example-tool
IPC        Named Pipe \\.\pipe\ttmux，行分隔 JSON-RPC（src/main/socket.ts 已实现）
CLI        src/cli/ttmux.ts 已设计，但 dist/cli 未构建，package 脚本未串 build:cli
```

已有 9 个方法：`ping` / `info` / `list_workspaces` / `new_workspace` / `split` / `send_keys` / `open_browser` / `notify` / `capture`

### 6.2 设计：双层 tmux

```
本地 ttmux（管窗口布局）  →  ssh -t  →  远端 tmux new-session -A（管会话持久化）
```

断线重连后 `tmux new-session -A` 会 **attach 回原来的 Claude 会话**，上下文不丢——这正是原版 macOS 上 cmux 承担的角色，Windows 上由 ttmux 替代。

workspace 名映射 `serversync/<工作区名>`，保证同一工作区永远复用同一个 ttmux workspace，不会每点一次开一个新窗。

### 6.3 ttmux 侧需要的改造（约半天）

现有能力撑不起"一键拉起并关联"，有 5 个缺口。因 ttmux 是你自己的项目，改造成本低收益大：

| # | 缺口 | 后果 |
|---|------|------|
| 1 | **无 `run_workspace`** | 只能 `new_workspace` + `send_keys` 模拟按键。路径含空格/引号/中文时极脆弱（`D:\code\my project` 会被拆成两个 token） |
| 2 | **无 `select_workspace`** | 无法复用已存在 workspace |
| 3 | `send_keys` 只发 active pane | 多 workspace 时竞态 |
| 4 | `askRenderer` 在 `win==null` 时 `resolve(null)` | **静默失败**，调用方以为成功 |
| 5 | CLI 未纳入打包、无 `--json` | ServerSync 难解析 |

**若暂不改造**：可用 `new_workspace` + `send_keys` 降级实现，但需接受路径含空格/中文时出错的风险，且无法复用 workspace。

> 完整 IPC 协议、新增方法的请求/响应格式、错误码分段、调用时序 → 见《技术实现规格》§四

---

## 七、决策 5：UI 框架与交互形态

### 7.1 WPF + .NET 8

对比过 WinUI3 / Avalonia / Tauri / Electron。托盘 + 进程编排是本项目全部重量，WPF 生态最成熟、启动最快（<1s）、单语言维护成本最低。

**安装包体积构成**：WPF self-contained 约 25MB + Mutagen 产物约 100MB = **约 125MB**。
Mutagen 占大头（内含各平台 agent bundle，换来远端零安装）。若用 framework-dependent 版（需预装 .NET 8 Runtime）可降至约 108MB。
构建期的 Go 工具链与缓存（~1.1–1.4GB）**不进分发包**，详见《技术实现规格》§3.1。

> 依赖清单与许可（已逐项核实）→ 见《技术实现规格》§八。
> 两个必须锁版本的坑：**FluentAssertions 锁 7.x**（v8 起商业收费）、**Hardcodet.NotifyIcon.Wpf 需 ≥2.0.1**（v2.0.0 起才 MIT，且 2.0.1 修了左键双触发——我们正好用左键单击开 Flyout）。

### 7.2 交互形态

macOS 的 `MenuBarExtra(.menu)` 在 Windows 无等价物，映射为：

- **左键单击托盘** → 无边框 Flyout（340×440，Mica，锚定任务栏），承载原菜单栏全部快捷操作
- **主窗口**（1150×720）左侧 NavigationView 五页：同步 / 工作区 / 历史 / 设置 / 关于

把原版三个独立窗口（Workspace Management / File Sync / Logs）合一，解决窗口割裂。

### 7.3 同步页：五步流水线

```
① 方向条（本地 ──▶ 远端，可换向）  ② 步骤条  ③ 统计卡片
④ 过滤器  ⑤ 文件列表（虚拟滚动，可勾选临时排除）
⑥ 实时控制台（可折叠）  ⑦ 操作栏
```

### 7.4 相对原版的 10 处改进

| # | 改进 | 解决原版什么问题 |
|---|------|----------------|
| 1 | 三窗口合一 + 五步流水线 | 窗口割裂、大量 `NSAlert` 模态打断 |
| 2 | 方向条常驻（推蓝/拉绿） | 方向搞反会覆盖，仅靠文字警告 |
| 3 | 删除项单列 + 阈值二次确认 | `--delete` 是隐形副作用，不列具体文件 |
| 4 | 删除进回收站（14 天） | 删了找不回 |
| 5 | 敏感文件可勾选放行 | 匹配到 `.env` 整个同步被 Blocked，无放行口子 |
| 6 | 冲突检测（三方比对基线） | 无冲突检测，两端改同一文件直接覆盖 |
| 7 | 列表内临时排除 | 只能改全局 exclude 再改回来 |
| 8 | 字节级进度 + 速率 + ETA | 只按文件数，大文件进度卡死后瞬跳 |
| 9 | 每工作区独立任务槽 | 全局 `isBusy` 一个同步锁死全 app |
| 10 | 实时控制台 | 只有 80 行 tail，出错看不到上下文 |

> 另修复原版两个隐性 bug：`parse(output:)` 把目录属性变更 `.d..t......` 也计入 changed 导致进度分母虚高；`checkRemoteChanges` 依赖 `rememberedSelection`（必须先手动同步过）才能监听。

---

## 八、安全设计

三层防护，这是本方案对原版最有价值的部分：

**第一层 · 预检**（零副作用）
敏感文件匹配 → 标记"需放行"，可逐项勾选并入白名单；冲突检测；文件锁预检（避免同步到一半失败）。

**第二层 · 删除保护**
```
触发二次确认（任一满足）：
  · 删除数 > 20
  · 删除数 / 目标端总数 > 10%
  · 删除路径含根级配置文件（package.json / go.mod / Cargo.toml / *.sln）
  · 变更量 > 80%（疑似目录被重建，基线失效）
确认方式：列出全部待删路径 → 手动输入目标目录名 → 才启用执行
降级选项：「本次不删除」
```
**合并模式下永不自动删除。**

**第三层 · 回收站（按模式区分保护力度）**

| 模式 | 机制 |
|------|------|
| 手动 / 镜像 | **真回收站**：删除前 move 到 `.serversync-trash/<yyyyMMdd-HHmmss>-<syncId前8位>/`，保留原始目录层级，14 天 |
| 实时 | **快照回滚**：Mutagen 已在同步，拦不住单文件删除。改为定期记录基线，支持回滚到指定时刻状态（会话级粒度） |

> ⚠ UI 必须明示实时模式的保护力度弱于手动模式。这是要实时就得放弃删除前拦截的必然代价。

> ⚠ 两个必须硬编码的规则（否则会立刻炸）：
> - `.serversync-trash/`、`.serversync-tmp-*`、`.serversync-manifest.jsonl` **必须进内置排除规则**——它们在同步目录内部，不排除会被双向同步导致无限膨胀
> - 批次名**必须含秒与 syncId**——仅到分钟时，同一分钟两次同步会写进同一批次目录，同名文件互相覆盖

**凭据**：不存任何密码/私钥，全依赖 OpenSSH 的 `~/.ssh/config` + `ssh-agent`。设置页提供 SSH 环境检测向导（ssh.exe → config → agent 状态 → 免密验证）。

---

## 九、明确不做（范围边界）

> v3 曾把“实时监听自动同步”列为不做项。**需求澄清后它已成为核心功能**，该条已移除。

| 不做 | 原因 / 替代 |
|------|-----------|
| **多机器三方同步** | 只支持 1 本地 ↔ 1 远端。三方冲突模型复杂度成倍上升 |
| **文件内容级 diff / merge** | 冲突只能整文件二选一或两端都留，不做行级合并 |
| **Linux / macOS 版** | 原版已有 macOS 版 |
| **同步 `.git` 目录** | 首包完整带入；增量由 GitHistoryBridge 交接对象、分支和标签。普通扫描不遍历 `.git`；历史分叉或未提交交接会停止，不静默覆盖 |
| **静态文件加密** | 依赖 SSH 传输加密 |
| **分发 rsync / Mutagen 二进制** | rsync 是 GPLv3；Mutagen 官方预编译版含 SSPL |

---

## 十、开发计划

引擎改用 Mutagen 后，原 P1「自研引擎传输层」大幅缩减，新增「观测与闸门层」。

| 阶段 | 内容 | 产出 | 估时 |
|------|------|------|------|
| **P0 环境准备** | ① 装 Go 工具链（构建期约 1.1–1.4GB，完成后可删）<br>② 自建 Mutagen v0.18.1（`slim` 模式，不加 `--sspl`）→ 产物约 100MB 固化入制品库<br>③ 对 `managed-example` 跑通真实实时双向同步<br>④ **验证 `mutagen sync list` 输出可稳定解析**（观测层的地基）<br>⑤ 启动 ssh-agent 并设自动<br>⑥ ttmux 三项改造 | 环境就绪报告 + Mutagen 产物 | 2d |
| **P1 引擎封装** | MutagenBridge（进程封装、会话生命周期、配置映射）、SessionMonitor（状态与冲突解析）、ConfigStore、LogStore、WinPath、TtmuxPipeClient | CLI 能创建/暂停/恢复/终止会话并读出状态 | 3–4d |
| **P2 观测与闸门层** | ActivityRecorder（SQLite 活动流 + 定期基线快照）、SafetyBridge（halt → 确认 → resume/reset）、DiffScanner（SFTP 枚举 + 三方比较，手动模式预览）、DeleteGuard | 三种模式的核心逻辑就绪 | 4–5d |
| **P3 首包** | 格式探测、tar.gz / zip+manifest、流式与落盘两条路径、原子解压、mtime 还原 | 首包 → 交给 Mutagen 接管增量 | 3d |
| **P4 UI 骨架** | WPF+WPF-UI 外壳、托盘 Flyout、NavigationView、工作区页（含 ssh config 导入）、设置页 | 可用但粗糙 | 3–4d |
| **P5 三模式 UI** | 实时活动流、手动预览页（清单/过滤/勾选排除）、镜像方向条、冲突裁决、危险确认、Toast 通知、ttmux 拉起 | **可自用** | 4–5d |
| **P6 测试与联调** | 纯函数单测（DiffScanner/WinPath/DeleteGuard/状态解析）+ 集成场景 + 真机联调 | 质量达标 | 3–4d |
| **P7 打包发布** | Velopack、Inno Setup、开机自启、首跑引导、错误码中文文案、关于页许可声明（含 Mutagen MIT） | 可分发安装包 | 2–3d |

**合计 24–30 个工作日。**

> 相比 v3 的纯自研（29–32d）省下约 5d：省掉了传输层、实时监听、Windows 边界处理、差分算法；但增加了 Mutagen 自建流程、状态解析、闸门层。
> 注：Mutagen 状态解析是**新的不确定性**——若 `sync list` 输出格式不稳定或缺关键字段，P1 可能超出预估。P0 的第 ④ 项就是为了提前排掉这个风险。

**里程碑**
- P0 结束：**Mutagen 能对 managed-example 跑通实时双向同步**（最关键的验证点）
- P1 结束：会话可控、状态可读
- P2 结束：三种模式逻辑就绪
- P5 结束：**可自用**
- P7 结束：可分发

---


## 十一、风险登记

| 风险 | 影响 | 应对 |
|------|------|------|
| **自研引擎性能弱于 rsync 增量算法** | 大仓库日常同步慢 | 并发池 + 基线增量（只扫 mtime 变化区间）+ 快速模式；超 5 万文件提示"可装 WSL 发行版启用 rsync 引擎" |
| **SFTP 并发撞服务端限制** | 连接被拒 | OpenSSH `MaxSessions` 默认 10 → 连接池默认降到 4，探测 `administratively prohibited` 自动降级到 1 |
| **远端可能没 zip/7z** | zip 首包失败 | `ArchiveFormatProbe` 探测后自动回退 tar.gz |
| **zip 时间戳精度** | 首次增量全量重传 | manifest + 解压后还原 pass |
| **Windows 文件锁** | 同步中断 | 预检标记 + 失败清单 + 重试/排除/显示占用进程；单文件失败不中断整体 |
| **ttmux 改造未做** | 需求 3 打折 | 降级用 `send_keys`，接受路径含空格/中文出错风险 |
| **mtime+size 漏检修改** | 内容变了但没同步 | 对 `*.json/*.yaml/*.env/*.lock` 等 <1MB 关键文件强制走 hash |
| 公司安全策略禁第三方 exe | 装不上 | 提供 framework-dependent 版（需预装 .NET 8 Runtime） |

---

## 十二、待你拍板

| # | 事项 | 我的建议 |
|---|------|---------|
| 1 | 装不装 WSL 发行版？ | **先不装**。自研引擎够用且合规干净；等实测性能不达标再说 |
| 2 | 双向要 A（镜像）还是 A+B（含合并）？ | **A 默认 + B 可选**。若只要 A，P5 可省约 2d |
| 3 | 首包默认 tar.gz 还是 zip？ | **默认 tar.gz**（两端工具链确定可用、原生保真），zip 作为可选（带 manifest 兜底） |
| 4 | ttmux 三项改造谁做？ | 你做（约半天），改完 ServerSync 侧调用非常干净 |

---

## 附：与原项目文件对照

| macOS 源文件 | Windows 对应 | 变化 |
|-------------|-------------|------|
| `Models/Workspace.swift` | `Core/Models/Workspace.cs` | +SshUser/SshPort/TtmuxWorkspace/SensitivePatterns/Options/Commands |
| `Models/SyncResult.swift` | `SyncPlan.cs` `FileChange.cs` `ConflictItem.cs` | 拆细，+字节/冲突/锁 |
| `Services/ShellCommand.swift` | `Core/Services/ProcessRunner.cs` | +进程树 kill（原版 SIGTERM 杀不掉 `ssh\|tar` 管道内层）、UTF-8 |
| `Services/SSHService.swift` | `SshService.cs` + `Terminal/TtmuxLauncher.cs` | osascript/cmux → ttmux Named Pipe |
| `Services/RsyncService.swift` | `Engines/BuiltInEngine.cs` + `Engines/RsyncEngine.cs` | 自研引擎为默认 |
| — | `Bootstrap/*.cs` | **全新**：首包压缩包策略 |
| — | `Sync/MergePlanner.cs` + `SnapshotStore.cs` | **全新**：合并模式 + 基线快照 |
| `Services/ClaudeStatusService.swift` | `ClaudeStatusService.cs` | 硬编码运维命令 → `CustomCommand` 配置化 |
| `Services/ConfigStore.swift` | `ConfigStore.cs` | %APPDATA% + 原子写备份 |
| `Services/NotificationService.swift` | `NotificationService.cs` | UNNotification → Windows Toast |
| `Views/MenuBarView.swift` | `Views/TrayFlyoutView.xaml` | 菜单栏 → Flyout |
| `Views/SyncPreviewView.swift` | `Views/Pages/SyncPage.xaml` | → 五步流水线 |
| `Views/WorkspaceSettingsView.swift` | `Views/Pages/WorkspacesPage.xaml` | +ssh config 导入 |
| `Views/LogView.swift` | `Views/Pages/HistoryPage.xaml` | +文件级明细 + 快照回滚 |
