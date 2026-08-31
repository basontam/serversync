# Mutagen P0 验证报告

> ## ⛔ 本报告的结论已作废（2026-08-31 同日）
>
> **作废原因**：用户澄清「**核心是实时同步**（也支持手动同步），但也最好能有预览确认，因为服务器端我们无 GUI」。
>
> 本报告以"Mutagen 没有 dry-run"为由否决它，建立在一个**未经确认的假设**上——我把"预览确认"理解为**阻断式闸门**（每次同步前必须点确认）。实际需求是**可观测性**（服务器无 GUI，需要看到同步了什么）+ **危险操作兜底**，两者都不与实时同步冲突。
>
> 且"实时同步"是核心需求，自研实时监听（本地 `FileSystemWatcher` + 远端无 inotify 配额只能轮询 + 事件去抖）是高风险模块，天平因此彻底倒向 Mutagen。
>
> **最新结论见《需求澄清v2-实时同步架构重定案.md》：采用 Mutagen 作引擎 + 自研观测层与闸门层。**
>
> 本报告**保留**，因为以下内容仍然有效：
> - §一 许可核实（`--sspl` 默认 false，官方预编译版才含 SSPL）
> - §二 构建可行性（`slim` 模式的 agent 覆盖范围）
> - §三 四种同步模式的精确语义、冲突裁决方式、无 dry-run 这些**事实**
> - §四 从 Mutagen 吸收的四点改进

---

> 目的：验证《方案自审报告》提出的「路线 B：集成 Mutagen」是否可行，据此决定两份主文档的修订方向
> 方式：源码级核实（LICENSE / BUILDING.md / scripts/build.go）+ 官方文档核实（synchronization / getting-started）+ 本机环境探测
> 日期：2026-08-31
> **未执行真机同步**（本机无 Go 工具链，构建需先装 Go）

---

## 结论：路线 B 不适用，应锁定路线 A（自研引擎）

> ⚠ **此结论已被上方需求澄清推翻，仅作决策过程留档。**

**当时的判断依据：Mutagen 没有 dry-run / preview。**

我们方案的核心安全价值链是：

```
扫描差异 → 展示文件级清单 → 敏感文件放行 → 删除保护二次确认 → 用户点执行 → 回收站兜底
```

Mutagen 的模型是：

```
创建 session → 守护进程持续实时同步（自动应用变更）
```

这两者不是"配置差异"，而是**架构级互斥**。详见 §三。

---

## 一、许可核实：我在自审报告里的描述需要纠正

### 1.1 事实（已逐字核实）

**LICENSE**（`mutagen-io/mutagen/LICENSE`）：

> Unless otherwise specified, all code in this repository is made available under the terms of the MIT License... All code that resides under the `sspl` directory is made available under the terms of the Server Side Public License...
>
> **From Mutagen v0.17 onward, SSPL-licensed code is included by default in official Mutagen release builds.** Users wishing to create a Mutagen build with only MIT-licensed and non-copyleft-licensed code can do so by running the build script and omitting the `--sspl` flag.

**`scripts/build.go`** 的实际 flag 定义（共 4 个）：

| flag | 类型 | 默认值 | 作用 |
|------|------|--------|------|
| `--help` / `-h` | bool | – | 帮助 |
| `--mode` / `-m` | string | `slim` | `local` / `slim` / `release` / `release-slim` |
| `--macos-codesign-identity` | string | `""` | macOS 签名 |
| `--sspl` | bool | **`false`** | 是否包含 SSPL 增强功能 |

脚本 usage 原文：

> If `--sspl` is specified, then SSPL-licensed enhancements will be included in the build output. **By default, only MIT-licensed code is included in builds.**

实现机制：`--sspl` 会给 `go build` 追加构建标签 `mutagensspl`。

### 1.2 我的表述错在哪

自审报告里我写"**必须自行构建并省略 `--sspl`**，否则合规作废"——**动作是对的，但把风险性质描述反了**：

- ❌ 我暗示"省略 `--sspl`"是一个容易漏掉的主动规避动作
- ✅ 实际上 `--sspl` **默认就是 false**，自建时**什么都不做就是纯 MIT**

**真正的陷阱是**：从 GitHub Releases 下载的**官方预编译二进制**才是带 SSPL 的。也就是说——

> 图省事直接下载官方 exe 分发 = 踩 SSPL
> 老老实实跑一次 `go run scripts/build.go` = 干净的 MIT

这个纠正很重要：原表述会让人误以为"构建时要小心加/不加某个 flag"，而真实风险点在"**别用官方预编译版**"。

### 1.3 结论

许可**不是** Mutagen 的否决理由。自建即纯 MIT，可控。

---

## 二、构建可行性：可行但有成本

### 2.1 本机环境（实测）

| 项 | 结果 |
|---|---|
| Go 工具链 | ❌ **PATH 及常见路径均无 go**（`C:\Program Files\Go`、`C:\Go`、`D:\Go`、`~/go/bin`、scoop 均无） |
| 已装 mutagen | ❌ 无 |
| GitHub 可达 | ✅ HTTP 200，1.0s |

### 2.2 构建要求（`BUILDING.md` + `scripts/build.go`）

- 需 Go 工具链（脚本设定 `minimumMacOSVersion = "12"`，因 Go 1.25 要求；说明其开发基线在 Go 1.25 附近）
- 必须在源码树内运行（脚本有路径校验）
- `slim`（默认模式）产出：
  - **CLI 仅本机平台**
  - **agent bundle 含 linux/amd64 + linux/arm64 + darwin(all) + windows/amd64 + freebsd/amd64** ✅ 覆盖我们的 example-host / managed-example
- `release` 模式**必须在 macOS 上**跑（macOS agent 需 cgo 支持 FSEvents）——我们只需 `slim`，不受此限
- 非 macOS 上构建会告警"macOS agents will be built without cgo support"——与我们无关

### 2.3 结论

构建可行（需先装 Go），`slim` 模式足够，agent 覆盖目标平台。**构建不是否决理由**，但会引入一条额外的构建链路（装 Go + 自建 + 产物固化入内网制品库 + 版本升级时重新走一遍）。

---

## 三、否决理由：交互模型架构级冲突

### 3.1 Mutagen 的四种同步模式（官方文档原文核实）

| 模式 | 行为 | 冲突 |
|------|------|------|
| `two-way-safe`（默认） | 双向，两端等权，**仅在不导致数据丢失时自动解决冲突** | 无法自动解决的存入 session state，`sync list` 可枚举 |
| `two-way-resolved` | 同上，但 **alpha 永远赢**，包括 alpha 的删除覆盖 beta 的修改 | **不会产生冲突** |
| `one-way-safe` | 单向 alpha→beta。beta 的删除会被 alpha 内容覆盖（内容回来），但 **beta 的修改/创建不会被 alpha 覆盖**；beta 上不冲突的额外内容**直接忽略** | 记入 session state |
| `one-way-replica` | **beta 成为 alpha 的精确副本**，beta 上的任何修改或额外内容"**instantly overwritten or removed**" | **不会产生冲突** |

### 3.2 与我方案的语义对不上

| 我的设计 | 最接近的 Mutagen 模式 | 差异 |
|---------|---------------------|------|
| **模式 A 镜像**（目标端镜像成源端，多余文件删除但进回收站，删除前需确认） | `one-way-replica` | ❌ 立即覆盖/删除，**无预览、无确认、无回收站** |
| **模式 A 的"温和版"**（不删除目标端多余文件） | `one-way-safe` | ⚠ 语义不同：它是"beta 多余内容**忽略**"，而非"询问是否删除" |
| **模式 B 合并**（三方比较 → 列出冲突 → 用户四选一裁决） | `two-way-safe` | ⚠ 冲突**解决方式完全不同**（见 3.3） |

### 3.3 冲突裁决方式无法对接（关键）

Mutagen 官方原文：

> Conflicts... can be resolved manually by **deleting the content on the endpoint which you wish to have lose the conflict**. Once deleted, the conflict will no longer exist since deletions can be overwritten.

即 Mutagen 的冲突裁决是：**你自己去删掉不想要的那一边的文件**。

而我方案设计的裁决 UI 是：每个冲突项四选一（保留本地 / 保留远端 / 两端都留并重命名 / 跳过本次）。

- "保留本地"→ 要删远端文件，可映射
- "保留远端"→ 要删本地文件，可映射
- **"两端都留"（远端存为 `xxx.conflict-<ts>`）→ 无法映射**，Mutagen 会立刻把重命名当作"新增文件"再同步回来
- **"跳过本次"→ 无法映射**，Mutagen 是持续会话，没有"本次"的概念

### 3.4 没有 dry-run / preview（决定性）

核实了 `getting-started` 全部 session 管理命令：`create` / `list` / `monitor` / `flush` / `pause` / `resume` / `reset` / `terminate`。

**没有任何 dry-run 或 preview 能力。**

最接近的组合是 `--no-watch` + `flush`（手动触发同步周期），但这只控制**何时开始同步**，不提供"先算出差异清单给人看，人确认后再应用"。`monitor` 显示的是**正在进行中**的状态（`Staging files on beta: 75% (8942/11782)`），已经在写了。

### 3.5 这为什么是否决理由

回看我方案对原版最有价值的三项改进：

| 改进 | 依赖什么 | Mutagen 下是否可行 |
|------|---------|------------------|
| 删除保护（>20 个或 >10% 需手输目录名确认） | **执行前拿到完整删除清单** | ❌ 不可能，删除已经发生 |
| 回收站（删除进 `.serversync-trash/` 保留 14 天） | **拦截删除动作** | ❌ 不可能，Mutagen 直接删 |
| 敏感文件放行（`.env` 标记后逐项勾选） | **执行前拦截并等待人工决策** | ❌ 只能用 ignore 规则**永久排除**，无法"这次放行" |

用户原始需求里，"首包 zip、后续增量"是明确要求；而**方案的差异化价值在于"可控的、可预览的、可回滚的同步"**——这正好是 Mutagen 主动放弃的部分（它追求的是"实时无感同步"，是另一个产品方向）。

**用 Mutagen 就得放弃预览/确认/回收站，那这个工具就退化成了 Mutagen 的一个 GUI 壳。**

---

## 四、Mutagen 仍然贡献了三个可借鉴点

否决集成，不等于调研无价值。以下三点应吸收进自研方案：

### 4.1 alpha / beta 命名法（应采纳）

Mutagen 刻意**不用** source/destination，而用 alpha/beta，理由是：双向模式下"源/目标"这组词没有意义，端点的**身份**（哪个是 alpha）与**角色**（谁往谁推）是两件事。

**采纳**：我们的 `SyncDirection` 目前是 `Push/Pull`，在合并模式下同样词不达意。应改为：
- 端点身份：`Local` / `Remote`（固定）
- 操作角色：`Push` / `Pull` / `Merge`（每次操作决定）

并在数据模型里把 `FileChange` 的方向字段独立出来，而不是靠 `SyncDirection` 隐含。

### 4.2 三方合并 + "最近一次达成一致的内容"（验证了我的设计）

> Internally, the synchronization algorithm uses a **three-way merge**... sessions track the **most-recently agreed-upon content** and use that information to detect the changes that each endpoint has made, as well as any conflicts.

这与我方案的 `SnapshotStore`（基线快照）+ 三方比较**完全一致**。一个多年生产验证的实现选了同样的路子，说明这个设计方向是对的。

### 4.3 两个我漏掉的约束（应补进规格）

Mutagen 官方明确的两条限制，我方案完全没考虑：

| 限制 | 原文 | 我们要做什么 |
|------|------|------------|
| **同步根不能是符号链接** | "Symbolic links aren't allowed as synchronization roots" | 工作区保存时校验 `LocalPath` / `RemotePath` 是否为 symlink/junction，是则拒绝并提示 |
| **不能跨文件系统边界** | "Synchronization of directory hierarchies that span filesystem boundaries is not allowed" | 本地侧检测目录树内是否有挂载点/不同卷（Windows 上是 junction 指向其他盘），有则告警。**这也解释了我方案里"临时目录必须同卷"的重要性** |

### 4.4 安全机制的启发

Mutagen 有 `sync reset` 命令，用于"安全机制触发后清除会话历史"。说明**基线快照会出现"不可信"状态**（例如远端目录被整个重建、文件系统被还原）。

**应补**：我们的 `SnapshotStore` 需要一个"基线失效检测"——若扫描发现变更量异常（如 >80% 文件都变了），应判定基线可能失效，提示用户"疑似目录被重建，建议重新建立基线"而不是直接生成一个删除几万文件的计划。这实际上是删除保护的一个补充维度。

---

## 五、最终建议

| | 决定 |
|---|---|
| 同步引擎 | **锁定路线 A：自研 BuiltInEngine**（`SSH.NET` SFTP + 三方比较 + SQLite 基线快照） |
| Mutagen | 不集成。但在《关于》页或 README 的"设计参考"中致谢其 alpha/beta 与三方合并思路 |
| rsync | 保留 `RsyncEngine` 接口，用户自备时启用，不分发（GPLv3） |
| 估时 | **28–34 个工作日**（自审修订后的路线 A 估时） |
| 待补设计 | alpha/beta 命名重构、同步根 symlink 校验、跨文件系统边界检测、基线失效检测 |

### 若将来想重新评估

以下情况下值得重开这个决策：
1. 用户明确表示"不要预览确认，就要实时自动同步"——那 Mutagen 是最优解，且开发量骤降
2. 自研引擎在 5 万文件以上性能不达标，且优化无效
3. Windows 边界问题（大小写/NFD/文件锁）实际踩坑成本远超预期

---

## 六、本次验证纠正的自审报告条目

| 自审报告原文 | 纠正 |
|------------|------|
| "P0-架构：应把 B 设为首选，A 降级为回退" | **反转**：B 不适用（无 dry-run，与预览/确认/回收站架构冲突），锁定 A |
| "必须自行构建并省略 `--sspl`，否则合规作废" | 表述有误导：`--sspl` **默认 false**，自建即纯 MIT。真正风险是**别用官方预编译版** |
| "省下的 5–6 天投到 UI" | 不成立，B 路线不采纳 |
| 估时"B: 18–22d / A: 28–34d" | 收敛为 **A: 28–34d** |

> 教训：调研成熟方案是必要的（这条自我批评是对的），但**评估必须落到交互模型层面**，不能只看功能清单勾选。Mutagen 的功能表几乎全绿，却因为"没有 dry-run"这一条而不适用——而这一条在功能对比表里根本不会出现。
