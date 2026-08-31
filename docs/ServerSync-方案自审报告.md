# ServerSync 方案自审报告

> 审阅对象：`docs/ServerSync-Windows-开发方案.md`(v2) 与 `docs/ServerSync-技术实现规格.md`(v1)
> 审阅方式：重读源仓库全部源文件（含首轮漏读的 `README.md`、`.gitignore`）+ 逐行复核自撰文档 + 联网核实事实性声明
> 日期：2026-08-31

---

## 结论摘要

两份文档的**架构判断成立**，但存在 **3 个必须修的错误（P0）**、**5 个设计缺陷（P1）**、**1 个可能改变技术路线的重大遗漏（P0-架构）**，以及若干可改进项。

最严重的问题是：**我从未评估过"复用现成的开源双向同步引擎"这条路**，直接跳到了自研。这可能让 P1+P5 的 8–10 个工作日白花。

| 级别 | 数量 | 说明 |
|------|------|------|
| P0 | 4 | 逻辑错误 / 事实错误 / 架构遗漏，必须修 |
| P1 | 5 | 设计缺陷，会导致运行期问题 |
| P2 | 6 | 改进项，不修也能跑 |

---

## 一、P0-架构：我漏评了"复用现成引擎"这条路

### 问题

技术规格 §2.3 我写了一套三方比较算法，方案 §5 决定"自研 BuiltInEngine"。但我**从未论证过为什么不用现成的开源双向同步引擎**——这是方案评审里最基本的一步（用户明确要求过"调研 GitHub 成熟方案作为设计依据，不接受拍脑袋实现"，我违背了这条）。

### 联网核实的结果

**Mutagen**（`mutagen-io/mutagen`，Docker Inc. 2023 年收购）：

| 维度 | 情况 |
|------|------|
| 许可 | **MIT**（`Copyright (c) 2016-present Docker, Inc.`）——但有陷阱，见下 |
| 语言 | Go，编译为单个静态 exe |
| 双向同步 | ✅ 原生支持，含**自动冲突解决 + 无法自动解决时标记冲突** |
| 传输 | ✅ SSH（复用系统 ssh，无需远端预装任何东西——自动注入 agent 二进制） |
| Windows 适配 | ✅ 官方明确处理"大小写敏感性、HFS 伪 NFD 归一化、无 POSIX 可执行位的文件系统、NTFS 备用数据流" |
| 性能 | ✅ 文件系统缓存 + rsync 算法 + 传输流水线，官方称"GB 级、10 万文件不费力" |
| 增量能力 | ✅ 低延迟文件系统监听 + 差分传输 |
| 维护状态 | ✅ 活跃（2026-04 仍有提交） |
| 控制方式 | CLI + gRPC（`mutagen sync create/list/flush/terminate`，有 JSON 输出） |

**这几乎是我在文档里描述的 BuiltInEngine 的完整超集，且已经过多年生产验证。**

### ⚠ 关键合规陷阱（必须写进方案）

LICENSE 原文（已逐字核实）：

> From Mutagen v0.17 onward, SSPL-licensed code is included by default in official Mutagen release builds. Users wishing to create a Mutagen build with only MIT-licensed and non-copyleft-licensed code can do so by running the build script and omitting the `--sspl` flag.

即：**v0.17 起的官方预编译发布版默认含 SSPL 代码**。SSPL 是比 GPL 更激进的强 copyleft，随私有工具分发风险极高。

**合规做法**：自行从源码构建并**省略 `--sspl` flag**，得到纯 MIT + 非 copyleft 的构建产物。这需要一次 Go 构建流程，但只做一次，产物可固化。

> 这个细节如果漏掉，等于把之前"为了避开 rsync 的 GPLv3 才自研引擎"的全部努力作废——SSPL 比 GPLv3 更严格。

### 三条路线对比

| | A. 自研 BuiltInEngine（现方案） | B. 集成 Mutagen（自建纯 MIT 版） | C. 混合 |
|---|---|---|---|
| 开发量 | P1+P5 约 8–10d | 约 3–4d（进程封装 + 状态解析 + 冲突 UI 映射） | 约 5–6d |
| 双向 + 冲突 | 自己写，需大量测试 | 现成，已生产验证 | 现成 |
| Windows 边界（大小写/NFD/长路径/文件锁） | **全部自己踩** | 官方已处理 | 官方已处理 |
| 实时监听 | 未规划（只有定时轮询） | 原生支持 | 原生支持 |
| 体积 | +0（纯 C#） | +约 60–100MB（Go 静态二进制 + agent bundle；官方包实测 97.5MB） | 同 B |
| 合规 | 干净 | **需自建以剥离 SSPL** | 需自建 |
| 可控性 | 完全可控 | 受制于其 CLI/gRPC 接口 | 中 |
| 首包 zip/tar | 自己做（Mutagen 无此概念） | **仍需自己做** | 自己做 |
| 风险 | 自研 bug、性能不达标 | 外部依赖、构建流程复杂度 | 中 |

**修订建议**：把 **B 设为首选**，A 降级为"B 不可行时的回退"。理由：
1. 双向同步 + 冲突检测 + Windows 边界处理是本项目**技术风险最高**的部分，用生产验证过的实现比自研更稳
2. 省下的 5–6 天可以投到 UI 与首包体验上——那才是这个工具的差异化价值
3. 首包 zip/tar.gz 逻辑**两条路线都要自己写**，不受影响

**但需在 P0 阶段实测验证**（约半天）：
- 自建纯 MIT 版（省 `--sspl`）能否正常工作
- 对 `managed-example` / `example-host` 做一次真实双向同步
- 单向模式（`--sync-mode=one-way-safe`）能否满足"镜像"语义
- `--ignore` 规则能否覆盖现有 exclude 列表
- 冲突状态能否从 CLI/gRPC 稳定读出并映射到我们的裁决 UI

---

## 二、P0-1：三方比较算法有逻辑漏洞

### 问题定位

技术规格 §2.3 第 185–190 行：

```csharp
if (b is not null && l is null && Same(r, b)) { changes.Add(PushDelete(b)); continue; }
if (b is not null && r is null && Same(l, b)) { changes.Add(PullDelete(b)); continue; }
if (b is not null && l is null && r is not null)
{ conflicts.Add(new(path, ConflictKind.DeletedVsModified, null, r)); continue; }
```

**漏洞**：第 1 行 `Same(r, b)` 为 false 时（即"本地删了、远端改了"），不 continue，会落到第 3 行——这是对的。但反过来，如果 `r is null`（远端也删了），第 1 行的 `Same(r, b)` 中 `r` 为 null、`b` 非 null，`Same` 返回 false，**不会命中 PushDelete**，然后第 2 行 `Same(l, b)` 中 `l` 为 null 也返回 false，第 3、4 行的 `r is not null`/`l is not null` 也都不满足——**该 path 静默掉进"修改"分支**，而 `l` 和 `r` 都是 null，`Same(null, null)` 返回 true，`lChanged`/`rChanged` 都是 false，最终 `continue`。

结果侥幸正确，但**纯属巧合**：第 184 行的"两端都删"其实已经提前 continue 了，所以这条路走不到。逻辑虽然没错，但**依赖了分支顺序的隐式保证**，任何人改动顺序都会引入 bug。

### 更严重的：命名冲突

```csharp
public SyncPlan Plan(Snapshot base, Tree local, Tree remote)
```
**`base` 是 C# 关键字**，不能作为参数名。这段代码根本编译不过。必须改成 `baseline` 或 `@base`。

### 另一处：`Same` 的 null 语义被滥用

```csharp
bool Same(Entry? x, Entry? y) {
    if (x is null || y is null) return x is null && y is null;
    ...
}
```
`Same(null, null)` 返回 true，语义上是"两个不存在的文件相同"，这在"修改"分支被当作"都没动"用。可行但极易误读。应拆成两个函数：`ContentEqual(Entry, Entry)`（要求非 null）与显式的 null 判断。

### 修订后的算法（建议改为显式状态机）

```csharp
enum Presence { Absent, Present }

// 先把 (b, l, r) 的存在性映射成 8 种状态，逐一穷举，杜绝隐式 fallthrough
(Presence b, Presence l, Presence r) key = (P(b), P(l), P(r));

var plan = key switch
{
    (Absent,  Absent,  Absent ) => Skip(),                       // 不可能，防御性
    (Absent,  Present, Absent ) => PushAdd(l),
    (Absent,  Absent,  Present) => PullAdd(r),
    (Absent,  Present, Present) => ContentEqual(l, r) ? Skip() : Conflict(BothAdded, l, r),
    (Present, Absent,  Absent ) => Skip(),                       // 两端都删，与基线一致
    (Present, Present, Absent ) => ContentEqual(l, b) ? PullDelete(b) : Conflict(DeletedVsModified, l, null),
    (Present, Absent,  Present) => ContentEqual(r, b) ? PushDelete(b) : Conflict(DeletedVsModified, null, r),
    (Present, Present, Present) => ResolveModify(b, l, r),
};

SyncAction ResolveModify(Entry b, Entry l, Entry r)
{
    var lChanged = !ContentEqual(l, b);
    var rChanged = !ContentEqual(r, b);
    return (lChanged, rChanged) switch {
        (false, false) => Skip(),
        (true,  false) => PushModify(l),
        (false, true ) => PullModify(r),
        (true,  true ) => ContentEqual(l, r) ? Skip() : Conflict(BothModified, l, r),
    };
}
```
`switch` 表达式在所有分支穷举后编译器会做完备性检查，比一串 `if...continue` 安全得多。

---

## 三、P0-2：`ModifyWindow` 的比较基准是错的

### 问题

技术规格 §2.3：
```csharp
if (Math.Abs(x.MtimeMs - y.MtimeMs) > options.ModifyWindowSeconds * 1000) return false;
```

用于 **local vs remote** 比较时合理（两个文件系统时间戳精度不同）。但用于 **local vs baseline** 或 **remote vs baseline** 时**逻辑上是错的**：基线快照里存的就是上次同步时读到的精确值，本应精确相等；引入 ±1s 容差会**掩盖真实的修改**——一个文件在 1 秒内被改回相同大小（如自动格式化工具改了缩进但字节数不变），会被判定为"未修改"而漏同步。

### 修订

```csharp
// 与基线比：要求精确相等（基线值来自我们自己上次的读取）
bool EqualToBaseline(Entry cur, Entry base) =>
    cur.Size == base.Size && cur.MtimeMs == base.MtimeMs;

// 跨端比：允许容差（不同文件系统精度不同）
bool EqualAcrossEnds(Entry a, Entry b) =>
    a.Size == b.Size && Math.Abs(a.MtimeMs - b.MtimeMs) <= modifyWindowMs;
```

并在文档中明确：`ModifyWindowSeconds` **仅**作用于跨端比较。

### 附带问题：mtime + size 不足以检测所有修改

同大小、同 mtime 但内容不同是可能的（例如 `git checkout` 恢复文件后手动 `touch`，或构建工具保留时间戳）。方案里 `ChecksumPolicy.SizeAndTime` 是默认值，应在文档中**显式声明这个已知限制**，并建议：对配置文件类小文件（`*.json` `*.yaml` `*.env` `*.toml`，<1MB）**强制走 hash**，代价可忽略而收益明显。

---

## 四、P0-3：`Directory.EnumerateFiles` 的 API 用错了

### 问题

技术规格 §2.2：
```csharp
var e = new DirectoryEnumerationOptions { ... };
Directory.EnumerateFiles(localRoot, "*", e)
```

.NET 里**没有 `DirectoryEnumerationOptions` 这个类型**（那是 AlphaFS 第三方库的名字）。BCL 里的正确类型是 **`EnumerationOptions`**。

### 修订

```csharp
var opts = new EnumerationOptions {
    RecurseSubdirectories = true,
    IgnoreInaccessible    = true,
    AttributesToSkip      = FileAttributes.ReparsePoint,   // 跳过 junction/symlink
    MatchType             = MatchType.Simple,
};
foreach (var path in Directory.EnumerateFiles(localRoot, "*", opts)) { ... }
```

**另外两点要修**：
1. `AttributesToSkip` 的**默认值**是 `Hidden | System`，我在文档里只写了 `ReparsePoint`，等于**悄悄放弃了跳过隐藏/系统文件**——这会把 `.git` 内部文件、`desktop.ini`、`Thumbs.db` 全都纳入同步。应显式写全：`FileAttributes.ReparsePoint`（且**不要**包含 Hidden，因为 `.env`、`.gitignore` 在 Windows 上常被标记为隐藏，业务上需要同步）。这个取舍必须在文档里说清。
2. `EnumerateFiles` **只返回文件，不返回空目录**。而 rsync 的 `-a` 会同步空目录结构。**方案完全没提空目录处理** —— 这是一个功能缺失（见 P1-1）。

---

## 五、P1 级设计缺陷

### P1-1：空目录会丢失

`Directory.EnumerateFiles` 不返回目录，`snapshot_entries` 表也只有文件条目。结果：源端的空目录（如 `logs/`、`tmp/`、构建输出的占位目录）**不会被同步**。

原版用 rsync `-a` 是自动处理的，我们自研引擎会**功能退化**。

**修订**：
- `snapshot_entries` 加 `is_dir INTEGER NOT NULL DEFAULT 0` 列
- 枚举时用 `Directory.EnumerateFileSystemEntries` 或额外跑一遍 `EnumerateDirectories`
- 比对时目录只关心"存在性"（不比 size/mtime）
- 删除目录必须**后序**（先删内容再删目录）；创建目录必须**前序**

### P1-2：执行顺序未定义，会产生失败

方案里只说"传输 / 删除"，没定义顺序。实际必须严格排序，否则必然出错：

```
1. 创建目录（前序，父先子后）
2. 传输文件（可并发）
3. 删除文件
4. 删除目录（后序，子先父后）
```

还有两个隐藏陷阱：
- **文件/目录类型互换**：源端把 `config` 从文件改成了目录（或反之）。必须先删旧的再建新的，否则 SFTP 报错。
- **大小写重命名**：`Foo.txt` → `foo.txt`。Windows 上 `File.Move` 同名不同大小写可能失败，需先移到临时名再移回。

### P1-3：并发删除到回收站会撞车

方案 §10.1 说"删除 move 到 `.serversync-trash/<yyyyMMdd-HHmm>/`"。批次目录用**分钟**粒度，同一分钟内两次同步（或一次同步内不同工作区）会写进同一批次目录，**同名文件互相覆盖**。

**修订**：批次目录改为 `<yyyyMMdd-HHmmss>-<syncId 前 8 位>`，并在 `trash` 表里存原始相对路径以支持还原。回收站内保留原始目录结构，而非平铺。

### P1-4：`.serversync-trash` 必须自动加入排除规则

回收站放在 `<target>/.serversync-trash/`，即**同步目录内部**。下一次同步会把它当作普通目录同步过去——本地的回收站会被推到远端，远端的推到本地，无限膨胀。

**修订**：`.serversync-trash/`、`.serversync-tmp-*`、`.serversync-manifest.jsonl` 必须**硬编码进排除规则**（不可被用户删除的内置规则），且不出现在差异列表里。

> 这是一个会立刻炸的 bug，我在原方案里完全没考虑。

### P1-5：SFTP 并发连接数与服务端限制冲突

技术规格 §2.1 写"每 worker 一条独立连接，默认 8"。但：
- OpenSSH 服务端 `MaxSessions` 默认 **10**，`MaxStartups` 默认 `10:30:100`
- 8 条枚举连接 + 8 条传输连接 = 16，**会被拒绝**
- 公司跳板机/堡垒机的限制通常更严

**修订**：
- 枚举与传输**复用同一个连接池**，池大小默认降到 **4**，可配 1–8
- 连接失败含 `MaxSessions`/`Administratively prohibited` 关键字时，**自动降级到 1 并提示**
- 优先复用**单个 SSH 连接上的多个 SFTP channel**（SSH 协议原生支持多路复用），而非开多个 TCP 连接——这是更正确的做法，`SSH.NET` 的 `SftpClient` 每个实例是一条独立连接，需要确认能否共享 `Session`

---

## 六、P2 级改进项

### P2-1：原版有个"设计缺陷"我误判成了"可修"

原版 `MenuBarView.checkRemoteChanges` 里，`rememberedSelection` 只在**上次手动同步过**之后才有值，否则"远端监听"直接不工作并弹窗提示。我在方案里把"远端变更监听"列为可迁移功能，但没注意到**它依赖手动同步建立书签**这个前置条件。Windows 版应改为：工作区配置好后即可监听（用 workspace 的 local/remote path 而非 bookmark）。

### P2-2：原版的 `parse(output:)` 计数逻辑有 bug，我在文档里没指出

```swift
} else if [">", "<", "c", "."].contains(where: { line.hasPrefix($0) }) {
    changed += 1
}
```
rsync itemize 输出里 `.d..t......` 这类**目录属性变更**也会被计入 `changed`，导致进度条分母虚高。而 `cd+++++++++`（新建目录）会因为含 `++++++` 先被判为 `added`。分类不准。我的方案改用 `--out-format` 自定义格式规避了，但**文档里应明确说明这是在修复原版的计数 bug**，否则实现者可能照抄原逻辑。

### P2-3：首包 zip 的"远端磁盘检查"阈值未定义

技术规格 §5.1 探测了 `df -Pk`，但没说阈值。应明确：**要求可用空间 > 预估包大小 × 1.2**，预估用 `du -sk` 的 40%（文本代码 gzip 比约 3:1，保守取 2.5:1）。不足时自动切 tar.gz 流式（不占额外磁盘）。

### P2-4：`ProcessRunner` 的超时会杀不掉子进程树

原版 `ShellCommand` 用 `process.terminate()`（SIGTERM），对 `ssh | tar` 这种管道只能杀掉外层。方案里我写了"+进程树 kill"但没给方法。Windows 上应用 **Job Object**（`CreateJobObject` + `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`）或 .NET 的 `Process.Kill(entireProcessTree: true)`（.NET 5+）。文档应写明后者。

### P2-5：SQLite 的 `snapshot_entries` 缺少清理机制说明

方案说"保留最近 3 次快照"，但 `snapshot_entries` 是 `WITHOUT ROWID` 表，删除大量行后**不会自动收缩文件**。应定期 `PRAGMA incremental_vacuum` 或在设置页提供"压缩数据库"。10 万文件 × 3 快照 ≈ 45MB，长期使用会到几百 MB。

### P2-6：缺少"同步前置钩子"这个实用能力

原版没有，但对开发工作流很有用：推送前跑 `npm run build`、拉取后跑 `npm install`。这是低成本高收益的功能（配置里加 `preSyncCommand` / `postSyncCommand`），建议纳入 P5。

---

## 七、两份文档的结构性问题

### 7-1：主方案与技术规格有重复且已出现不一致

- 依赖清单在两份文档都有，上一轮修正许可时**只改了规格、主方案是我手动同步的**，已经埋下不一致风险
- 数据模型（`SyncOptions` 等）在主方案 §7，但字段含义解释在规格里

**建议**：主方案只保留决策与权衡，把所有代码级内容（数据模型、DDL、接口、命令）**全部移到规格**，主方案用链接引用。单一信息源。

### 7-2：缺少"验收标准"与"不做什么"

两份文档都没有明确的**范围边界**。应补一节"明确不做"：
- 不做实时文件监听自动同步（v1 只做手动触发 + 定时检查）
- 不做多机器三方同步（只支持 1 本地 ↔ 1 远端）
- 不做文件内容级 diff/merge（冲突只能整文件二选一）
- 不做 Linux/macOS 版

### 7-3：估时偏乐观

现估 20–25 天，但没算：
- 测试编写（规格里列了约 100 个单测 + 12 个集成场景，至少 3–4 天）
- 真机联调（SSH 环境、编码、权限问题，经验值至少 2–3 天）
- 首跑引导与错误文案（19 个错误码 × 中文文案 + 引导流程，1–2 天）

**修订估时**：若走 Mutagen 路线约 **18–22 天**；若坚持自研约 **28–34 天**。

---

## 八、修订优先级清单

| # | 级别 | 项 | 动作 |
|---|------|---|------|
| 1 | P0 | 漏评现成引擎 | P0 阶段实测 Mutagen（自建纯 MIT 版），据结果决定路线 |
| 2 | P0 | Mutagen SSPL 陷阱 | 若采用，必须自建并省略 `--sspl`；写入合规声明 |
| 3 | P0 | `base` 是 C# 关键字 | 改 `baseline`；比较算法改写为穷举 switch |
| 4 | P0 | ModifyWindow 用错基准 | 拆 `EqualToBaseline` / `EqualAcrossEnds` |
| 5 | P0 | `DirectoryEnumerationOptions` 不存在 | 改 `EnumerationOptions`，并明确 `AttributesToSkip` 取舍 |
| 6 | P1 | 空目录丢失 | 加 `is_dir` 列 + 目录枚举 + 前序/后序处理 |
| 7 | P1 | 执行顺序未定义 | 明确四阶段顺序 + 类型互换 + 大小写重命名处理 |
| 8 | P1 | 回收站批次撞车 | 批次名加 syncId，保留目录结构 |
| 9 | P1 | 回收站未排除 | `.serversync-*` 硬编码进内置排除规则 |
| 10 | P1 | SFTP 并发超限 | 连接池降到 4，探测 MaxSessions 并自动降级 |
| 11 | P2 | 6 项改进 | 见 §六 |
| 12 | P2 | 文档结构 | 消除重复，补"明确不做"，修订估时 |

---

## 九、我做得对的部分（供保留）

为免过度自我否定，以下判断经复核仍然成立：

- **不分发 rsync（GPLv3）** —— 正确，且这次发现 Mutagen 的 SSPL 陷阱证明这条警惕是必要的
- **首包压缩包 + 后续增量的三段式** —— 正确，且"是否首次"的三条件判定（目录不存在/为空/无快照）比原版只判本地为空更完备
- **首包原子性（临时目录同卷 + rename）** —— 正确，且指出临时目录必须放 target 内以保证同卷，这是关键细节
- **zip 无法可靠流式** —— 正确，中央目录在尾部是硬约束
- **zip 需 manifest 兜底** —— 正确，且实测验证了 7-Zip 本身无损、风险在远端打包方
- **删除保护三层 + 回收站** —— 正确，是对原版最有价值的改进
- **依赖许可逐项核实** —— 正确，抓出 FluentAssertions v8 与 NotifyIcon v2.0.0 两处
- **ttmux 的 5 个 IPC 缺口** —— 正确，`run_workspace` 缺失确实会导致路径含空格时按键模拟出错
- **双向同步分 A/B 两种语义** —— 正确，这个区分避免了把高风险的合并模式当默认
- **WinPath 三态转换 + NFC 归一化** —— 正确，跨 mac/linux 时 NFD 问题真实存在
