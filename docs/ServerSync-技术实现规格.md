# ServerSync for Windows — 技术实现规格 v3

> 配套文档：《ServerSync-Windows-开发方案.md》(v4) —— 决策与权衡在那里，**本文是唯一的代码级信息源**
> 架构定案：《需求澄清v2-实时同步架构重定案.md》—— Mutagen 作引擎 + 自研观测与闸门层
> 缺陷修订依据：《ServerSync-方案自审报告.md》
> 版本：v3 · 2026-08-31

## 本文覆盖范围

| § | 内容 |
|---|------|
| 一 | 路径转换规范 `WinPath` + 校验规则 + 单测用例表 |
| 二 | 数据模型（**唯一定义处**，主方案不再重复） |
| 三 | **Mutagen 契约**：CLI 命令、JSON 输出模型、状态解析、会话生命周期 |
| 四 | **观测与闸门层**：SessionMonitor / ActivityRecorder / SafetyBridge / DeleteGuard |
| 五 | DiffScanner（手动模式预览）：SFTP 枚举、连接池、三方比较、执行顺序 |
| 六 | SQLite 存储结构 |
| 七 | ttmux IPC 协议 |
| 八 | 首包规格 |
| 九 | 错误分类 |
| 十 | 测试策略 |
| 十一 | 依赖清单与许可（**唯一定义处**） |
| 十二 | 关键命令速查 |

---

## 〇、v3 相对 v2 的修订

架构从「纯自研引擎」改为「Mutagen + 观测层」，本文相应调整：

| 项 | v2 | v3 |
|---|---|---|
| 同步执行 | 自研 `BuiltInEngine`（枚举+比较+SFTP 传输） | **Mutagen 负责**（实时双向、差分传输、Windows 边界） |
| 自研比对逻辑 | 引擎核心 | **降级为 `DiffScanner`**，仅用于手动模式的事前预览 |
| SFTP 传输代码 | 需要 | **不再需要**（Mutagen 传） |
| 新增 | — | Mutagen 契约章、观测与闸门层章 |
| 回收站 | 统一实现 | **按模式分化**：手动/镜像=真回收站；实时=快照回滚 |
| 实时监听 | 未规划 | Mutagen 原生（Windows 原生递归 watch / Linux 轮询+热点 watch） |

> v2 的以下修订**仍然有效**，因为它们作用于 `DiffScanner`：
> `baseline` 命名（`base` 是 C# 关键字）、`EqualToBaseline`/`EqualAcrossEnds` 拆分、
> `EnumerationOptions` 正确类型、连接池默认 4、空目录 `is_dir`、执行顺序四阶段、内置排除规则。

---

## 一、路径转换规范（`WinPath`）

这是最容易埋雷的纯函数，**必须 100% 单测覆盖**。三种路径形态：

| 形态 | 示例 | 用途 |
|------|------|------|
| Windows 本地 | `D:\code\my project\src\a.txt` | 本地文件 IO |
| MSYS2 风格 | `/d/code/my project/src/a.txt` | 仅 RsyncEngine 需要（当前环境无 rsync，仅预留） |
| 远端 POSIX | `/opt/ws/my project/src/a.txt` | 远端 SFTP / shell |

### 1.1 核心 API

```csharp
public static class WinPath
{
    // 本地绝对路径 → 相对路径（统一用 '/' 分隔，作为全系统内部唯一表示）
    public static string ToRelative(string localRoot, string localFullPath);

    // 相对路径 → 远端绝对路径
    public static string ToRemote(string remoteRoot, string relativePath);

    // 相对路径 → 本地绝对路径（'/' → '\'）
    public static string ToLocal(string localRoot, string relativePath);

    // Windows 绝对路径 → MSYS2 风格（仅 RsyncEngine）
    public static string ToMsys(string windowsPath);

    // 加长路径前缀，规避 MAX_PATH=260
    public static string ToExtended(string windowsPath);

    // 路径合法性检查（Windows 侧）
    public static PathIssue? Validate(string relativePath);
}

public enum PathIssue
{
    TooLong,             // 完整路径 > 260 且未启用 LongPathsEnabled
    ReservedName,        // CON / PRN / AUX / NUL / COM1-9 / LPT1-9
    InvalidChar,         // 含 < > : " | ? * 或控制字符
    TrailingSpace,       // 以空格或点结尾
    CaseConflict,        // 同一目录下存在仅大小写不同的同名（远端合法、本地非法）
}
```

### 1.2 转换规则

```
ToRelative:
  1. 统一分隔符为 '/'
  2. 去掉 Windows 盘符与开头的 '/'
  3. 若不以 localRoot（规范化后）开头 → 抛异常
  4. 返回剩余部分（不带前置 '/'）
  5. NFC 归一化（macOS 的 NFD 会在远端产生"看起来一样但不同"的路径 —— 跨 mac/linux 必做）

ToRemote:
  1. remoteRoot 去尾部 '/'
  2. 拼 remoteRoot + '/' + relativePath
  3. 若含空格或单引号，调用方负责 shell 转义（terminalShellQuote）

ToMsys:
  C:\foo\bar      → /c/foo/bar          （盘符小写）
  \\srv\share\x   → //srv/share/x       （UNC）
  已为 /c/...     → 原样返回

ToExtended:
  D:\code\...     → \\?\D:\code\...
  已含 \\?\       → 原样返回
```

### 1.3 校验规则（写入本地前必须跑）

| 检查 | 阈值/规则 | 处理 |
|------|----------|------|
| 路径长度 | `ToLocal` 后 > 259 | 提示启用 `LongPathsEnabled`，否则标记 `PathIssue.TooLong` |
| 保留名 | 任一路径段（去扩展名）匹配 `^(CON\|PRN\|AUX\|NUL\|COM[1-9]\|LPT[1-9])$`（不区分大小写） | 标记并跳过 |
| 非法字符 | `[<>:"/\\|?*\x00-\x1F]`（`/` `\` 作为分隔符除外） | 标记并跳过 |
| 尾部空格/点 | 段以 ` ` 或 `.` 结尾 | 标记并告警（Windows 会自动去除，导致与远端不一致） |
| 大小写冲突 | 同一父目录下存在仅大小写不同的两个远端文件 | 标记 `CaseConflict`，**默认跳过后来者**并告警 |

### 1.4 单测用例清单（`WinPathTests`）

| 输入 | 期望 |
|------|------|
| `("D:\code", "D:\code\a.txt")` → ToRelative | `a.txt` |
| `("D:\code\", "D:\code\src\a.txt")` | `src/a.txt`（容忍 root 尾部斜杠） |
| `("D:\code", "D:\other\a.txt")` | 抛异常 |
| `("/opt/ws", "src/a.txt")` → ToRemote | `/opt/ws/src/a.txt` |
| `("/opt/ws/", "src/a.txt")` | `/opt/ws/src/a.txt`（不产生双斜杠） |
| `("/opt/ws", "src/my project/a.txt")` → ToLocal（root=`D:\code`） | `D:\code\src\my project\a.txt` |
| `("C:\foo\bar")` → ToMsys | `/c/foo/bar` |
| `("c:\FOO\Bar")` → ToMsys | `/c/FOO/Bar`（保留大小写，只小写字盘符） |
| `("\\srv\share\x")` → ToMsys | `//srv/share/x` |
| `("D:\code\a.txt")` → ToExtended | `\\?\D:\code\a.txt` |
| `("\\?\D:\code")` → ToExtended | 原样返回 |
| `("a/b/../../c.txt")` → 规范化 | `c.txt`（防目录穿越） |
| `("src/CON")` → Validate | `ReservedName` |
| `("src/con.txt")` → Validate | `ReservedName`（去扩展名后匹配） |
| `("src/a<b.txt")` → Validate | `InvalidChar` |
| `("src/a.")` → Validate | `TrailingSpace` |
| 260 字符路径 → Validate | `TooLong` |
| NFD 编码的中文路径 → ToRelative | NFC 归一化后与 NFC 输入相等 |

---

## 二、数据模型（唯一定义处）

> 主方案 v3 已移除重复的模型定义，此处为唯一信息源。

### 2.1 端点身份与操作角色分离（借鉴 Mutagen）

Mutagen 刻意不用 source/destination 而用 alpha/beta，理由是：双向模式下"源/目标"没有意义，端点的**身份**与**角色**是两件事。v1 的 `SyncDirection.Push/Pull` 把两者混在一起，合并模式下会词不达意。

```csharp
// 端点身份：固定不变
public enum Endpoint { Local, Remote }

// 操作角色：每次操作决定
public enum SyncRole { Push, Pull, Merge }

// 单个文件的流向：由比对算法逐项决定，不再从 SyncRole 隐含
public enum ChangeFlow { LocalToRemote, RemoteToLocal, None }
```

### 2.2 Workspace

```csharp
public sealed class Workspace {
    public Guid   Id { get; set; }
    public string Name { get; set; } = "";
    public string SshHost { get; set; } = "";       // ssh config 别名或 user@host，可从 ~/.ssh/config 导入
    public string? SshUser { get; set; }
    public int?   SshPort { get; set; }
    public string LocalPath { get; set; } = "";     // D:\code\proj
    public string RemotePath { get; set; } = "";    // /srv/example/proj
    public string ClaudeCommand { get; set; } = "claude";
    public string RemoteSessionId { get; set; } = "";   // 远端 tmux 会话名
    public string TtmuxWorkspace { get; set; } = "";    // 本地 ttmux workspace 名，默认 serversync/<Name>
    public List<string>  ExcludeRules { get; set; } = DefaultExcludes;
    public List<string>? SensitivePatterns { get; set; }   // 可按工作区覆盖
    public List<string>  SensitiveAllowlist { get; set; } = new();  // 已放行的敏感文件
    public SyncOptions   Options { get; set; } = new();
    public List<CustomCommand> Commands { get; set; } = DefaultCommands;
    public string? PreSyncCommand  { get; set; }    // 可选钩子：推送前 build
    public string? PostSyncCommand { get; set; }    // 可选钩子：拉取后 install
}

public static readonly string[] DefaultExcludes = {
    "node_modules", "dist", "build", ".next", ".turbo", ".cache",
    ".venv", "venv", "__pycache__", ".pytest_cache", ".mypy_cache",
    "Thumbs.db", "desktop.ini", ".DS_Store", "*.pyc",
};

// 首包完整携带 .git；增量不把 .git 当作普通文件逐个覆盖。
// GitHistoryBridge 通过 bundle 交接提交对象、分支和标签，只允许 fast-forward；
// 历史分叉或交接时存在未提交改动则停止，避免丢失 commit。

// 与原版 .gitignore 中的敏感规则保持一致
public static readonly string[] DefaultSensitivePatterns = {
    ".env", ".env.*", "*.pem", "*.key", "id_rsa", "id_ed25519",
    "*.p12", "*.pfx", "credentials*",
};
```

### 2.3 SyncOptions

```csharp
public sealed class SyncOptions {
    public WorkMode        WorkMode { get; set; } = WorkMode.Realtime;   // ★ v3：三种工作模式
    public SyncMode        Mode   { get; set; } = SyncMode.Mirror;      // Mirror(A) / Merge(B)，仅手动模式下有意义
    public SyncEngineKind  Engine { get; set; } = SyncEngineKind.Auto;  // Auto → BuiltIn（当前无 rsync）
    public ArchiveFormat   FirstSyncFormat { get; set; } = ArchiveFormat.Auto;  // Auto → TarGz

    // 删除保护
    public bool   Delete { get; set; } = true;
    public bool   UseTrash { get; set; } = true;
    public int    TrashRetentionDays { get; set; } = 14;
    public int    DeleteGuardThreshold { get; set; } = 20;
    public double DeleteGuardRatio { get; set; } = 0.10;
    public double BaselineInvalidRatio { get; set; } = 0.80;   // 变更量超此比例 → 疑似基线失效

    // 比对
    public ChecksumPolicy Checksum { get; set; } = ChecksumPolicy.SizeAndTime;
    public int  ModifyWindowSeconds { get; set; } = 1;          // 仅用于跨端比较
    public bool FollowSymlinks { get; set; } = false;

    // 传输（v3：实际传输由 Mutagen 负责；以下仅用于 DiffScanner 的枚举与回滚执行）
    public int  ConnectionPoolSize { get; set; } = 4;           // ← 不是 8，见 §5.1
    public int  ActivitySnapshotIntervalMinutes { get; set; } = 10;  // ★ v3：实时模式基线快照间隔
    public long LargeFileThresholdBytes { get; set; } = 100L * 1024 * 1024;
    public string RemoteEncoding { get; set; } = "UTF-8";
    public bool ConvertLineEndings { get; set; } = false;
    public List<string> TextExtensions { get; set; } = new();
}

public enum SyncMode       { Mirror, Merge }

// v3 新增：三种工作模式，映射到 Mutagen 的 sync-mode + watch-mode 组合（见 §3.4）
public enum WorkMode {
    Realtime,   // two-way-safe + watch-mode=portable   —— 默认
    Manual,     // two-way-safe + watch-mode=no-watch + flush
    Mirror,     // one-way-replica + watch-mode=no-watch + flush
}
public enum SyncEngineKind { Auto, BuiltIn, Rsync, WslRsync }
public enum ArchiveFormat  { Auto, TarGz, TarZst, Zip, SevenZip }
public enum ChecksumPolicy { SizeAndTime, Checksum, Always }
```

### 2.4 变更与计划

```csharp
public sealed record Entry(
    string Path,             // 相对路径，'/' 分隔，NFC 归一化
    bool   IsDir,            // ← 空目录必须建模，见 §五
    long   Size,
    long   MtimeMs,          // UTC epoch ms
    int?   UnixMode,
    bool   IsSymlink,
    string? LinkTarget,
    byte[]? Hash
);

public enum ChangeKind { Add, Modify, Delete, Attrib, Conflict, Skipped }

public sealed record FileChange(
    ChangeKind Kind,
    ChangeFlow Flow,          // ← 逐项决定流向，不从 SyncRole 隐含
    string     Path,
    bool       IsDir,
    long       SourceBytes, long TargetBytes,
    DateTimeOffset? SourceMtime, DateTimeOffset? TargetMtime,
    bool IsSensitive,         // 命中敏感规则且未放行
    bool IsLocked,            // Windows 文件被占用
    bool IsCaseConflict       // 同目录下存在仅大小写不同的同名
) {
    public bool IsExcluded { get; set; }   // 用户在列表里临时勾掉
}

public sealed class ConflictItem {
    public string       Path { get; set; } = "";
    public ConflictKind Kind { get; set; }
    public Entry?       Local { get; set; }
    public Entry?       Remote { get; set; }
    public ConflictResolution Resolution { get; set; } = ConflictResolution.Unresolved;
}

public enum ConflictKind { BothModified, BothAdded, DeletedVsModified }

public enum ConflictResolution {
    Unresolved,
    KeepLocal,      // 删远端 → 可映射
    KeepRemote,     // 删本地 → 可映射
    KeepBoth,       // 远端存为 xxx.conflict-<ts>
    Skip,           // 本次跳过
}

public sealed class SyncPlan {
    public Guid   Id { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public SyncRole Role { get; set; }
    public string WorkspaceName { get; set; } = "";
    public string LocalPath  { get; set; } = "";
    public string RemotePath { get; set; } = "";
    public IReadOnlyList<FileChange>   Changes   { get; set; } = Array.Empty<FileChange>();
    public IReadOnlyList<ConflictItem> Conflicts { get; set; } = Array.Empty<ConflictItem>();
    public SafetyReport Safety { get; set; } = new();

    // 只要有未裁决冲突或安全检查未通过，就不能执行
    public bool CanExecute =>
        Safety.Level != SafetyLevel.Blocked &&
        Conflicts.All(c => c.Resolution != ConflictResolution.Unresolved);
}

public sealed class SafetyReport {
    public SafetyLevel Level { get; set; } = SafetyLevel.Ok;
    public int  DeleteCount { get; set; }
    public double DeleteRatio { get; set; }
    public bool BaselineSuspect { get; set; }        // 变更量 > BaselineInvalidRatio
    public List<string> SensitiveHits { get; set; } = new();
    public List<string> RootConfigDeletes { get; set; } = new();
    public string? RequiredConfirmationToken { get; set; }  // 需用户手输的目录名
}

public enum SafetyLevel { Ok, NeedsConfirmation, Blocked }
```

### 2.5 进度

```csharp
public sealed class SyncProgress {
    public int  CompletedFiles { get; set; }
    public int  TotalFiles { get; set; }
    public long CompletedBytes { get; set; }
    public long TotalBytes { get; set; }
    public string CurrentFile { get; set; } = "";
    public double BytesPerSecond { get; set; }
    public TimeSpan? Eta { get; set; }
    public BootstrapPhase? Phase { get; set; }    // 首包三阶段，增量时为 null
    public bool  IsRunning { get; set; }
    public bool? IsSuccess { get; set; }
    public string OutputTail { get; set; } = "";
}

public enum BootstrapPhase { Packing, Transferring, Extracting, Restoring, Verifying }
```

### 2.6 同步根校验（借鉴 Mutagen 的两条约束）

Mutagen 官方明确两条限制，v1 完全没考虑：

```csharp
public enum RootIssue {
    IsSymlink,              // "Symbolic links aren't allowed as synchronization roots"
    SpansFilesystem,        // "Synchronization of directory hierarchies that span filesystem boundaries is not allowed"
    NotDirectory,
    NotAccessible,
}

// 工作区保存时校验，不通过则拒绝保存并提示
RootIssue? ValidateRoot(string localPath)
{
    var info = new DirectoryInfo(localPath);
    if (!info.Exists) return RootIssue.NotAccessible;
    if (info.LinkTarget is not null) return RootIssue.IsSymlink;      // .NET 6+
    if (HasMountPointInside(localPath)) return RootIssue.SpansFilesystem;
    return null;
}
```

> `SpansFilesystem` 检测在 Windows 上即"目录树内是否有指向其他卷的 junction"。
> 这也解释了为何首包临时目录必须与 target 同卷（§八）——跨卷会让 `Directory.Move` 失去原子性。

### 2.7 存储位置

```
配置     %APPDATA%\ServerSync\config.json            （原子写 + .bak 回滚）
日志     %LOCALAPPDATA%\ServerSync\logs\app.jsonl    （JSONL 追加，便于人工查看）
状态库   %LOCALAPPDATA%\ServerSync\state.db          （SQLite：快照/回收站/失败清单/历史）
引擎     %LOCALAPPDATA%\ServerSync\bin\              （用户自备的 rsync.exe，我们不分发）
```

---

---

## 三、Mutagen 契约

### 3.1 构建与分发

```bash
# 一次性：自建纯 MIT 版（--sspl 默认 false，不要加它）
git clone https://github.com/mutagen-io/mutagen
cd mutagen
git checkout v0.18.1                      # ★ 必须锁版本，见 §3.2 的格式稳定性说明
go run scripts/build.go --mode=slim
# 产物：build/mutagen.exe（本机 CLI）+ build/<agent bundle>
```

- `slim` 模式的 agent bundle 覆盖 linux/amd64、linux/arm64、darwin(all)、windows/amd64、freebsd/amd64 —— 够用
- `release` 模式必须在 macOS 上跑（macOS agent 需 cgo 做 FSEvents），**我们不需要**
- 关于页必须声明：Mutagen MIT, Copyright (c) 2016-present Docker, Inc.

> ⚠ **绝不使用 GitHub Releases 的预编译版** —— v0.17+ 官方发布版默认包含 SSPL 代码。

#### 存储占用（2026-08-31 核实）

**构建期间**（一次性，构建完可全部删除）：

| 项目 | 占用 | 位置 |
|------|------|------|
| Go 工具链 | ~550 MB | 安装包 66 MB（`go1.27.0.windows-amd64.msi`），解开后约 550 MB |
| Mutagen 源码 | ~30 MB | `git clone` |
| Go 模块缓存 | **~400–700 MB** | `%USERPROFILE%\go\pkg\mod`（gRPC / protobuf / k8s labels 等依赖，占比最大） |
| Go 构建缓存 | ~200–400 MB | `%LOCALAPPDATA%\go-build` |
| **构建期峰值合计** | **~1.1–1.4 GB** | |

**长期保留**（随 ServerSync 分发）：

| 项目 | 占用 |
|------|------|
| Mutagen 产物（CLI + agent bundle） | **~100 MB** |

体积参照：官方各平台发布归档均为 96.7–97.6 MiB（`mutagen_windows_amd64_v0.18.1.zip` = 102,206,512 字节），因为每个都内含完整 agent bundle。我们自建的 `slim` 模式**略小于此**，只打 5 个目标平台而非全部 32 个。

> 100 MB 中绝大部分是 agent bundle —— Mutagen 把各平台 agent 二进制全部内置，运行时按需注入远端。体积换来的是**远端零安装**，这是选它的重要理由之一。

#### 分发策略（推荐：构建机产出，开发机不装 Go）

```
构建机（Linux/CI，一次性）           内网制品库              开发机
go run scripts/build.go --mode=slim  →  mutagen-0.18.1/  →  <app>/runtime/mutagen/
                                        （~100 MB）           随安装包分发
```

- **开发机不需要装 Go**。只有升级 Mutagen 版本时才在构建机重跑一次
- 若在开发机本地构建：完成后可删除 Go 工具链与两个缓存目录，只留 `build/` 下的产物
- 产物需连同 `SHA256SUMS` 一起入库，安装时校验

### 3.2 输出解析：用 JSON，不要解析人类可读文本

Mutagen 自 **v0.15** 起为 `list` / `monitor` 提供 `--template` 与 `--template-file`，内置 `json` 渲染函数：

```bash
mutagen sync list --template='{{ json . }}'
```

顶层是 `Session` 数组。数据模型定义在 `pkg/api/models/synchronization`，官方明确"可供客户端程序解码 JSON 输出使用"。

> ⚠ 官方声明该格式 **尚未 100% 稳定**（"may evolve slightly for the next few minor releases"）。
> 应对：**锁定 Mutagen 版本**（随应用分发固定产物），升级时跑契约测试（§十）。

**锁定版本：v0.18.1**（2025-02-24 发布，含 Docker Engine v28+ 兼容修复，基于 Go 1.23.6）。
`MutagenBridge` 启动时校验 `mutagen version` 输出，与锁定值不一致则拒绝启动并提示需重跑契约测试（见 §10.1b）。

### 3.3 JSON 模型 → C# DTO（字段照实核实，勿凭猜）

```csharp
// 对应 pkg/api/models/synchronization.Session
public sealed class MutagenSession {
    [JsonPropertyName("identifier")]      public string Identifier { get; set; } = "";
    [JsonPropertyName("version")]         public int Version { get; set; }
    [JsonPropertyName("creationTime")]    public string CreationTime { get; set; } = "";  // RFC3339Nano
    [JsonPropertyName("creatingVersion")] public string CreatingVersion { get; set; } = "";
    [JsonPropertyName("name")]            public string? Name { get; set; }
    [JsonPropertyName("labels")]          public Dictionary<string,string>? Labels { get; set; }
    [JsonPropertyName("paused")]          public bool Paused { get; set; }
    [JsonPropertyName("status")]          public string Status { get; set; } = "";
    [JsonPropertyName("alpha")]           public MutagenEndpoint Alpha { get; set; } = new();
    [JsonPropertyName("beta")]            public MutagenEndpoint Beta { get; set; } = new();

    // ⚠ SessionState 在 Go 侧是嵌入指针，非暂停时才存在 → JSON 中这些字段被提升到顶层
    [JsonPropertyName("lastError")]         public string? LastError { get; set; }
    [JsonPropertyName("successfulCycles")]  public ulong SuccessfulCycles { get; set; }
    [JsonPropertyName("conflicts")]         public List<MutagenConflict>? Conflicts { get; set; }
    [JsonPropertyName("excludedConflicts")] public ulong ExcludedConflicts { get; set; }
}

// 对应 models/synchronization.Endpoint
public sealed class MutagenEndpoint {
    [JsonPropertyName("protocol")]  public string Protocol { get; set; } = "";
    [JsonPropertyName("user")]      public string? User { get; set; }
    [JsonPropertyName("host")]      public string? Host { get; set; }
    [JsonPropertyName("port")]      public int Port { get; set; }
    [JsonPropertyName("path")]      public string Path { get; set; } = "";
    [JsonPropertyName("connected")] public bool Connected { get; set; }

    // ⚠ EndpointState 同为嵌入指针，仅 connected 时存在 → 字段提升到 endpoint 层
    [JsonPropertyName("scanned")]        public bool Scanned { get; set; }
    [JsonPropertyName("directories")]    public ulong Directories { get; set; }
    [JsonPropertyName("files")]          public ulong Files { get; set; }
    [JsonPropertyName("symbolicLinks")]  public ulong SymbolicLinks { get; set; }
    [JsonPropertyName("totalFileSize")]  public ulong TotalFileSize { get; set; }

    [JsonPropertyName("scanProblems")]               public List<MutagenProblem>? ScanProblems { get; set; }
    [JsonPropertyName("excludedScanProblems")]       public ulong ExcludedScanProblems { get; set; }
    [JsonPropertyName("transitionProblems")]         public List<MutagenProblem>? TransitionProblems { get; set; }
    [JsonPropertyName("excludedTransitionProblems")] public ulong ExcludedTransitionProblems { get; set; }
    [JsonPropertyName("stagingProgress")]            public MutagenStagingProgress? StagingProgress { get; set; }
}
```

**两个必须注意的解析陷阱**：

1. **嵌入指针字段会被提升到父层级**。Go 侧 `Session` 嵌入 `*SessionState`、`Endpoint` 嵌入 `*EndpointState`，非 nil 时其字段直接出现在父对象的 JSON 中，**不是嵌套对象**。DTO 必须按提升后的扁平结构写。
2. **大量字段带 `omitempty`**。`conflicts`、`lastError`、`files` 等在零值时**整个键不出现**，C# 侧必须用可空类型或默认值，不能假设键一定存在。

`Configuration` 也是嵌入的，其字段同样提升到 `Session`/`Endpoint` 层。我们只需读少量配置字段做一致性校验，不必全量建模。

### 3.4 会话创建（三种模式的确切参数）

```csharp
static string[] BuildCreateArgs(Workspace ws, WorkMode mode)
{
    var args = new List<string> {
        "sync", "create",
        "--name", SessionName(ws),                 // serversync-<workspaceId 前 8 位>
        "--label", $"serversync-workspace={ws.Id}", // 用于精确筛选，避免误伤用户自建会话
    };

    // 同步模式
    args.AddRange(mode switch {
        WorkMode.Realtime => new[]{ "--mode", "two-way-safe" },
        WorkMode.Manual   => new[]{ "--mode", "two-way-safe" },
        WorkMode.Mirror   => new[]{ "--mode", "one-way-replica" },
    });

    // 监听模式：实时用 portable，手动/镜像用 no-watch（靠 flush 触发）
    args.AddRange(mode == WorkMode.Realtime
        ? new[]{ "--watch-mode", "portable" }
        : new[]{ "--watch-mode", "no-watch" });

    // 暖存：保持默认（~/.mutagen），不污染同步目录 —— DiffScanner 干净预览的前提
    // 若为性能改用 internal，必须把暖存目录加入 DiffScanner 排除规则

    foreach (var rule in BuildEffectiveExcludeRules(ws.ExcludeRules))
        args.AddRange(new[]{ "--ignore", rule });

    // 端点：alpha=本地，beta=远端（身份固定，与操作角色无关）
    args.Add(ws.LocalPath);
    args.Add($"{ws.SshHost}:{ws.RemotePath}");
    return args.ToArray();
}
```

**镜像模式的方向**：`one-way-replica` 是 alpha→beta。若要"从远端拉取覆盖本地"，需**交换端点顺序**创建会话（beta 成为本地）。因此镜像模式下换向 = terminate 后按反序重建，UI 必须提示这一点。

### 3.5 命令映射表

| 我们的操作 | Mutagen 命令 |
|-----------|-------------|
| 建立同步 | `sync create ...`（见 §3.4） |
| 读状态/冲突 | `sync list --label-selector=serversync-workspace=<id> --template='{{ json . }}'` |
| 手动触发一次同步 | `sync flush <name>` |
| 暂停 / 恢复 | `sync pause <name>` / `sync resume <name>` |
| 安全机制触发后确认继续 | `sync resume <name>`（需先手动删掉待删内容） |
| 撤销误删 | `sync reset <name>`（清历史，未删内容被当作新内容推回） |
| 删除会话 | `sync terminate <name>`（**不删除任何端点文件**） |
| 守护进程 | `daemon start` / `daemon stop` |

> `terminate` 官方明确不删文件，但提示"应在手动删除端点文件前执行，以免传播删除"。

### 3.6 轮询与守护进程

- ServerSync 启动时确保 `mutagen daemon start`（幂等）
- `SessionMonitor` 每 **2s** 跑一次 `sync list --template`，解析后推给 UI
  - 为什么不用 `sync monitor`：它是长驻流式输出，一次只跟一个会话；我们要同时看多个工作区，轮询 `list` 更简单可靠
- 轮询失败（daemon 挂了）→ 指数退避重试并尝试重启 daemon，UI 显示"引擎连接中断"

---

## 四、观测与闸门层

### 4.1 SessionMonitor

职责：轮询 → 解析 → 差分推送状态变化。

```csharp
public sealed class SessionMonitor
{
    public event Action<WorkspaceStatus>? StatusChanged;
    public event Action<IReadOnlyList<MutagenConflict>>? ConflictsChanged;
    public event Action<SafetyHalt>? SafetyHaltDetected;
    public event Action<SyncActivity>? ActivityObserved;

    // 关键：从 status 字符串识别安全机制触发
    // Mutagen 的 Status 是枚举的字符串化，halt 类状态需在 P0 阶段抓取真实取值后固化
    static bool IsHalted(MutagenSession s) =>
        !s.Paused && !string.IsNullOrEmpty(s.LastError);
}
```

> ⚠ **`Status` 枚举的确切字符串取值必须在 P0 阶段实测抓取**，不能凭猜。已知的人类可读形式有
> `Watching for changes`、`Staging files on beta`、`Connected`，但 JSON 中的枚举字符串可能不同。
> P0 验收标准：造出根删除场景，抓到 halt 时的 `status` 与 `lastError` 原文，写入常量表。

### 4.2 ActivityRecorder（服务器无 GUI 的核心价值）

实时模式没有事前预览，可观测性完全靠它。三类数据：

| 数据 | 来源 | 用途 |
|------|------|------|
| **活动流** | `successfulCycles` 递增 + `stagingProgress` 变化 + 两端 `files`/`totalFileSize` 变化 | UI 显示"14:32 同步了 12 个文件，1.4 MB" |
| **问题流** | `scanProblems` / `transitionProblems` | 权限、文件锁、非法文件名等非致命问题 |
| **基线快照** | 定期（默认 10 min）或在 `files` 数量显著变化时，用 `DiffScanner` 记录两端文件清单 | 误删后回滚的依据 |

**活动推断的注意点**：Mutagen 不提供"本次同步了哪些文件"的逐项清单。我们只能从统计量变化推断：
- `successfulCycles` +1 且两端 `files`/`totalFileSize` 有变 → 记一条活动
- 精确到文件名的信息**只有 `stagingProgress` 里的当前传输文件**（采样式，会漏）
- 因此活动流是**采样近似**，不是完整审计日志。文档与 UI 必须如实说明，不能让用户以为它是完整记录

需要完整清单时：切手动模式（有事前完整预览），或看基线快照之间的差异。

### 4.3 SafetyBridge

把 Mutagen 的 halt 状态映射到 UI 的三个动作：

```csharp
public enum HaltResolution {
    ConfirmDeletion,   // 确认删除 → 手动删掉待删内容 → sync resume
    UndoDeletion,      // 撤销误删 → sync reset（未删内容被当新内容推回）
    RecreateSession,   // 重建会话 → terminate + create
}
```

对应 Mutagen 三道 best-effort 机制：Root deletion / Root emptying / Root type change。

> ⚠ 官方措辞是 **best-effort**：目录删除非原子，Mutagen 可能在察觉"整个根被删"之前**已经传播了大部分删除**。
> 因此这不是可靠的最后防线，我们的基线快照回滚才是。UI 文案不能承诺"一定拦得住"。

### 4.4 DeleteGuard（补 Mutagen 只管根级的盲区）

Mutagen 只处理根级删除/清空/类型变更。"删了 50 个文件但根还在"它不管——而这是最常见的误操作。

| 模式 | 时机 | 实现 |
|------|------|------|
| 手动 / 镜像 | **事前拦截** | `DiffScanner` 出清单 → 命中阈值 → 要求手输目录名 → 才允许 `flush` |
| 实时 | **事后告警** | `files` 数量骤降超阈值 → 立即 `sync pause` + Toast 告警 + 提供回滚入口 |

```csharp
public sealed class DeleteGuardPolicy {
    public int    CountThreshold { get; set; } = 20;
    public double RatioThreshold { get; set; } = 0.10;
    public double BaselineInvalidRatio { get; set; } = 0.80;
    public string[] ProtectedRootFiles { get; set; } =
        { "package.json", "go.mod", "Cargo.toml", "*.sln", "pom.xml", "requirements.txt" };
}
```

**实时模式的事后告警可直接用 Mutagen 的统计量**，无需自己扫描：

```csharp
// EndpointState.Files 是"最近一次快照中可同步文件条目数"，直接比对即可
bool SuspiciousDrop(ulong prevFiles, ulong nowFiles, DeleteGuardPolicy p)
{
    if (prevFiles == 0) return false;
    var dropped = prevFiles > nowFiles ? prevFiles - nowFiles : 0;
    return dropped >= (ulong)p.CountThreshold
        || (double)dropped / prevFiles >= p.RatioThreshold;
}
```
> 这是本轮核实字段后的简化：v2 计划自己扫描算删除比例，现在 `files` 字段直接给了。
> 注意它是"上次扫描快照"的计数，存在一个扫描周期的延迟；`sync pause` 只能减少后续损失，无法回退已传播的删除 —— 兜底仍是基线快照回滚。

### 4.5 实时模式的回滚（用户已确认接受此降级）

**做不到单文件删除前拦截**（Mutagen 已在同步，拦不住）。替代：

```
1. ActivityRecorder 定期用 DiffScanner 记录两端文件清单到 snapshots 表
2. 用户选择"回滚到 <时刻>"
3. 以该快照为期望状态，与当前实际状态做比对 → 生成变更清单
4. 展示清单（这里有完整预览）→ 确认 → 执行
5. 执行方式：pause 实时会话 → 用 DiffScanner 的执行器或临时 one-way-replica 会话恢复 → resume
```

粒度是**会话级**（回到某时刻的整体状态），不是单文件级。UI 必须明示：

> 实时模式：变更立即双向同步，保护依赖定期快照（默认 10 分钟）。
> 需要逐文件确认时请切换到手动模式。

#### 4.6 显式同步的收口条件

`sync flush` 成功只表示 Mutagen 接受并完成了一个同步周期，不足以作为共同基线的写入条件。
ServerSync 在 flush 后重新枚举两端普通工作树，并按 `ChecksumPolicy` 校验路径、类型及文件内容；
启用内容校验时以哈希为准，大小不同的同路径文件也会先计算哈希，未启用内容校验时才直接以大小作为保守条件；
`.git` 则由 `GitHistoryBridge` 复核两端活动分支与 HEAD。全部通过后才写入 `after-sync/verified` 基线。
若仍有新增、删除、类型/大小/内容不一致或无法读取哈希的路径，操作记为失败，不覆盖旧基线，
并保留残留差异供用户继续处理。端点哈希按工作区持久化，路径或大小、mtime 等元数据变化才重新读取。
内容哈希对已识别的文本文件先将每行末尾的 CRLF 规范化为 LF，因而 Windows 工作区与 Linux
工作区仅有行尾差异时不会被列为修改；PPTX、图片、压缩包等二进制文件仍按原始字节校验。
规范化只作用于比较过程，不会改变端点上的实际文件。

---

## 五、DiffScanner（手动模式预览）

> **定位变更（v2 → v3）**：本章内容原为自研引擎 `BuiltInEngine` 的核心。
> 架构改为 Mutagen 后，**传输与实时同步由 Mutagen 负责**，本章代码降级为两个用途：
> 1. **手动/镜像模式的事前预览** —— 算出差异清单给用户确认
> 2. **基线快照采集** —— 供实时模式的回滚与 DeleteGuard 使用
>
> 因此：SFTP **枚举**逻辑保留，SFTP **传输**逻辑不再需要（Mutagen 传）。
> §5.3 的执行顺序仅在"回滚执行"与"镜像模式执行"时用到。


### 5.1 远端枚举

`SSH.NET` 的 `SftpClient` **不是线程安全的**（内部请求队列会乱序），且**每个 `SftpClient` 实例是一条独立 TCP 连接**。

> ⚠ **并发数必须保守。** 旧版写"默认 8 条枚举连接"，实测会撞上服务端限制：
> - OpenSSH 服务端 `MaxSessions` **默认 10**，`MaxStartups` 默认 `10:30:100`
> - 8 条枚举 + 8 条传输 = 16 条，**会被拒绝**（`Administratively prohibited`）
> - 公司跳板机 / 堡垒机的限制通常更严

```csharp
// 枚举与传输共用同一个连接池，池大小默认 4（可配 1–8）
sealed class SftpPool : IAsyncDisposable
{
    readonly SemaphoreSlim gate;
    readonly ConcurrentBag<SftpClient> idle = new();
    readonly ConnectionInfo ci;
    int size;

    public SftpPool(ConnectionInfo ci, int size = 4)   // ← 默认 4，不是 8
    {
        this.ci = ci; this.size = size;
        gate = new SemaphoreSlim(size, size);
    }

    public async Task<Lease> RentAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        if (!idle.TryTake(out var c) || !c.IsConnected)
        {
            c = new SftpClient(ci);
            try { await c.ConnectAsync(ct); }
            catch (SshException ex) when (IsSessionLimit(ex))
            {
                gate.Release();
                await DegradeToSingleAsync();    // 自动降级到 1 并上报 UI
                throw new SyncException("SSH_SESSION_LIMIT",
                    "服务端并发会话数已达上限，已自动降为单连接模式。可在设置中调低并发数。");
            }
        }
        return new Lease(this, c);
    }

    static bool IsSessionLimit(SshException ex) =>
        ex.Message.Contains("administratively prohibited", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("MaxSessions", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("open failed", StringComparison.OrdinalIgnoreCase);
}
```

**更优做法（待验证）**：SSH 协议原生支持在**单条连接上开多个 channel**。若 `SSH.NET` 能共享 `Session` 复用 channel，则只占 1 个 session 配额，是最正确的方案。需在 P0 阶段实测确认 `SftpClient` 是否支持传入既有 `Session`。

```csharp
// 目录树遍历（配合上面的连接池）
var queue = new ConcurrentQueue<string>(new[] { remoteRoot });
var results = new ConcurrentBag<Entry>();

await Parallel.ForEachAsync(
    Enumerable.Range(0, pool.Size),
    new ParallelOptions { MaxDegreeOfParallelism = pool.Size, CancellationToken = ct },
    async (_, token) =>
    {
        while (queue.TryDequeue(out var dir))
        {
            using var lease = await pool.RentAsync(token);
            foreach (var f in lease.Client.ListDirectory(dir))
            {
                if (f.Name is "." or "..") continue;
                if (f.IsDirectory) { queue.Enqueue(f.FullName); results.Add(ToDirEntry(f)); }
                else if (f.IsRegularFile) results.Add(ToEntry(f));
            }
        }
    });
```
> 注意：目录也要 `results.Add`（见 §5.2 的空目录问题）。

要点：
- `SftpFile.Attributes.LastWriteTime` 是 **UTC**，直接存 epoch 毫秒
- 符号链接：`f.IsSymbolicLink`，需 `SftpClient.GetLinkTarget()` 取目标
- 缓存：内存缓存 60s，key = `(host, remoteRoot)`，任何写操作后立即失效
- 失败重试：指数退避 100ms / 300ms / 900ms，最多 3 次；仍失败则记入 `failures` 表并继续（不中断整体）

### 5.2 本地枚举

> ⚠ **本节已按《方案自审报告》P0-3 / P1-1 修订。**
> 旧版写的 `DirectoryEnumerationOptions` 是 AlphaFS 第三方库的类型，**BCL 里不存在**，代码编译不过。

```csharp
var opts = new EnumerationOptions          // 正确类型：System.IO.EnumerationOptions
{
    RecurseSubdirectories = true,
    IgnoreInaccessible    = true,          // 必须开，否则遇到无权限目录直接抛异常
    AttributesToSkip      = FileAttributes.ReparsePoint,   // 见下方取舍说明
    MatchType             = MatchType.Simple,
};

// 注意：必须用 EnumerateFileSystemEntries 或额外枚举目录，
// 因为 EnumerateFiles 不返回空目录（见 §3.2）
foreach (var path in Directory.EnumerateFiles(localRoot, "*", opts)) { ... }
foreach (var dir  in Directory.EnumerateDirectories(localRoot, "*", opts)) { ... }
```

#### `AttributesToSkip` 的取舍（必须显式设置，不能用默认值）

`EnumerationOptions.AttributesToSkip` 的**默认值是 `Hidden | System`**。若不显式覆盖：

| 若沿用默认 | 后果 |
|---|---|
| 跳过 Hidden | ❌ **`.env`、`.gitignore`、`.npmrc` 在 Windows 上常被标记为隐藏属性，会被静默漏掉** |
| 跳过 System | ✅ 合理（`desktop.ini`、`Thumbs.db`） |

**决策**：设为 `FileAttributes.ReparsePoint`（只跳过 junction/symlink），**不含 Hidden**——因为点开头的配置文件必须同步。`desktop.ini` / `Thumbs.db` 改由默认排除规则处理，而非依赖文件属性。

#### 空目录必须单独处理

`EnumerateFiles` 只返回文件。原版用 rsync `-a` 会自动同步空目录结构，自研引擎若只枚举文件会**功能退化**——`logs/`、`tmp/` 这类空占位目录会丢失。

对应改动：
- `snapshot_entries` 表加 `is_dir INTEGER NOT NULL DEFAULT 0` 列
- 目录条目只比较**存在性**，不比 size/mtime
- **创建目录用前序**（父先子后），**删除目录用后序**（子先父后）

#### 其他要点
- 用 `File.GetUnixFileMode()`（.NET 7+）读 Unix 权限位
- 符号链接需 `new FileInfo(path).LinkTarget`（.NET 6+）取目标

### 5.3 执行顺序（未定义会必然出错）

比对产出的动作**不能乱序执行**，必须严格四阶段：

```
1. 创建目录        前序（父 → 子）
2. 传输文件        可并发
3. 删除文件        —
4. 删除目录        后序（子 → 父）
```

两个隐藏陷阱：

| 陷阱 | 场景 | 处理 |
|------|------|------|
| **文件/目录类型互换** | 源端把 `config` 从文件改成目录（或反之） | 必须先删旧对象再建新对象，否则 SFTP 报 `SSH_FX_FILE_ALREADY_EXISTS` |
| **仅大小写重命名** | `Foo.txt` → `foo.txt` | Windows 上直接 `File.Move` 同名不同大小写会失败；需 `Foo.txt` → `<临时名>` → `foo.txt` 两步 |

### 5.4 三方比较

> ⚠ **本节已按《方案自审报告》P0-1 / P0-2 修订。**
> 旧版用一串 `if...continue`，依赖分支顺序的隐式保证，且参数名 `base` 是 C# 关键字（编译不过）。
> 现改为**存在性穷举 switch**，编译器可做完备性检查。

```csharp
enum Presence { Absent, Present }
static Presence P(Entry? e) => e is null ? Presence.Absent : Presence.Present;

public SyncPlan Plan(Snapshot baseline, Tree local, Tree remote)   // 注意：不能叫 base
{
    var actions = new List<SyncAction>();

    foreach (var path in baseline.Paths.Union(local.Paths).Union(remote.Paths))
    {
        var b = baseline.Get(path);
        var l = local.Get(path);
        var r = remote.Get(path);

        SyncAction action = (P(b), P(l), P(r)) switch
        {
            // 基线无记录 —— 新增场景
            (Absent,  Absent,  Absent ) => Skip(path),                  // 防御性，理论不可达
            (Absent,  Present, Absent ) => PushAdd(l!),
            (Absent,  Absent,  Present) => PullAdd(r!),
            (Absent,  Present, Present) => EqualAcrossEnds(l!, r!)
                                            ? Skip(path)
                                            : Conflict(path, BothAdded, l, r),

            // 基线有记录 —— 删除场景
            (Present, Absent,  Absent ) => Skip(path),                  // 两端都删，与基线一致
            (Present, Present, Absent ) => EqualToBaseline(l!, b!)
                                            ? PullDelete(b!)            // 远端删了、本地未动 → 本地也删
                                            : Conflict(path, DeletedVsModified, l, null),
            (Present, Absent,  Present) => EqualToBaseline(r!, b!)
                                            ? PushDelete(b!)            // 本地删了、远端未动 → 远端也删
                                            : Conflict(path, DeletedVsModified, null, r),

            // 三方俱在 —— 修改场景
            (Present, Present, Present) => ResolveModify(path, b!, l!, r!),
        };

        actions.Add(action);
    }

    return SyncPlan.From(actions);
}

SyncAction ResolveModify(string path, Entry b, Entry l, Entry r)
{
    var lChanged = !EqualToBaseline(l, b);
    var rChanged = !EqualToBaseline(r, b);

    return (lChanged, rChanged) switch
    {
        (false, false) => Skip(path),
        (true,  false) => PushModify(l),
        (false, true ) => PullModify(r),
        (true,  true ) => EqualAcrossEnds(l, r)                          // 两端改成了一样
                            ? Skip(path)
                            : Conflict(path, BothModified, l, r),
    };
}
```

#### 两种相等判定必须分开

这是我上一版的实质性错误：把同一个带容差的 `Same()` 同时用在"与基线比"和"跨端比"上。

```csharp
// 与基线比：要求精确相等。
// 基线值来自我们自己上次同步时的读取，本应逐位一致；
// 引入容差会掩盖真实修改（例如格式化工具改了缩进但字节数不变，且在 1 秒内完成）。
bool EqualToBaseline(Entry cur, Entry baseEntry)
    => cur.Size == baseEntry.Size
    && cur.MtimeMs == baseEntry.MtimeMs
    && (policy != ChecksumPolicy.Always || cur.Hash.SequenceEqual(baseEntry.Hash));

// 跨端比：允许容差。
// NTFS 精度 100ns、ext4 1ns、SFTP 协议只保证秒级，且跨 DST 边界可能有偏差。
bool EqualAcrossEnds(Entry a, Entry b)
{
    if (a.Size != b.Size) return false;
    if (Math.Abs(a.MtimeMs - b.MtimeMs) > options.ModifyWindowSeconds * 1000L) return false;

    return options.Checksum switch {
        ChecksumPolicy.SizeAndTime => true,
        ChecksumPolicy.Checksum    => a.Hash is null || b.Hash is null || a.Hash.SequenceEqual(b.Hash),
        ChecksumPolicy.Always      => a.Hash.SequenceEqual(b.Hash),
        _ => true,
    };
}
```

**`ModifyWindowSeconds` 仅作用于跨端比较**，绝不用于与基线比较。

#### 已知限制：mtime + size 无法检测所有修改（必须写进用户文档）

同大小、同 mtime 但内容不同是**真实可能**的：`git checkout` 恢复文件后 `touch` 回原时间戳、构建工具刻意保留时间戳、`sed -i` 等长替换。

`ChecksumPolicy.SizeAndTime` 是默认值，因此**必须补一条强制规则**：

```csharp
// 小体积关键文件强制走 hash —— 代价可忽略，收益明显
static readonly string[] AlwaysHashPatterns =
    { "*.json", "*.yaml", "*.yml", "*.toml", "*.env", "*.env.*", "*.config", "*.lock" };
const long AlwaysHashMaxBytes = 1L * 1024 * 1024;   // 1MB

bool MustHash(Entry e) =>
    e.Size <= AlwaysHashMaxBytes &&
    AlwaysHashPatterns.Any(p => FileSystemName.MatchesSimpleExpression(p, Path.GetFileName(e.Path)));
```

#### 内置排除规则（会立刻炸的 bug）

回收站与临时目录位于**同步目录内部**，若不排除，会被当作普通文件双向同步，导致无限膨胀。

```csharp
// 硬编码，不可被用户配置删除，且不出现在差异列表中
static readonly string[] BuiltInExcludes =
{
    ".serversync-trash/",
    ".serversync-tmp-*/",
    ".serversync-manifest.jsonl",
};
```

**性能**：`baseline`/`local`/`remote` 都建成 `Dictionary<string, Entry>`，整体 O(n)。10 万文件 < 1s。

### 5.5 快照增量优化（可选）

若工作区文件数 > 50,000，启用快速模式：
```
1. 从快照取 lastSyncAt
2. 本地：只枚举 mtime > lastSyncAt - modifyWindow 的目录树（用 USN 日志更佳）
3. 远端：仍全量列举（SFTP 无增量接口）
4. 未变动部分直接沿用快照条目
```
风险：若有人在 App 外手动改过 mtime（如 git checkout），会漏检。因此**快速模式默认关闭**，仅在文件数超阈值时提示用户开启，且每周强制全量一次。

---

## 六、SQLite 存储结构

```sql
PRAGMA journal_mode = WAL;
PRAGMA synchronous  = NORMAL;
PRAGMA foreign_keys = ON;

-- 工作区（配置正文存 JSON，表只留索引字段）
CREATE TABLE workspaces (
    id          TEXT PRIMARY KEY,
    name        TEXT NOT NULL,
    ssh_host    TEXT NOT NULL,
    local_path  TEXT NOT NULL,
    remote_path TEXT NOT NULL,
    config_json TEXT NOT NULL,
    created_at  INTEGER NOT NULL,   -- epoch ms
    updated_at  INTEGER NOT NULL
);

-- 每次同步成功后的基线快照
CREATE TABLE snapshots (
    id           INTEGER PRIMARY KEY AUTOINCREMENT,
    workspace_id TEXT    NOT NULL REFERENCES workspaces(id) ON DELETE CASCADE,
    created_at   INTEGER NOT NULL,
    mode         TEXT    NOT NULL,  -- mirror | merge
    direction    TEXT    NOT NULL,  -- push | pull | merge
    engine       TEXT    NOT NULL,  -- builtin | rsync | wsl
    status       TEXT    NOT NULL,  -- success | partial
    purpose      TEXT    NOT NULL DEFAULT 'sync',  -- ★ v3: sync | baseline（实时模式定期基线，供回滚）
    file_count   INTEGER NOT NULL,
    total_bytes  INTEGER NOT NULL,
    note         TEXT
);
CREATE INDEX idx_snapshots_ws ON snapshots(workspace_id, created_at DESC);

-- 快照条目（WITHOUT ROWID 省一层索引，10 万条约 8-15MB）
CREATE TABLE snapshot_entries (
    snapshot_id INTEGER NOT NULL REFERENCES snapshots(id) ON DELETE CASCADE,
    path        TEXT    NOT NULL,          -- 相对路径，统一 '/'
    is_dir      INTEGER NOT NULL DEFAULT 0,-- 目录条目，只比存在性不比 size/mtime
    size        INTEGER NOT NULL,
    mtime_ms    INTEGER NOT NULL,          -- UTC epoch ms
    mode        INTEGER,                   -- Unix 权限位，如 0644
    is_symlink  INTEGER NOT NULL DEFAULT 0,
    link_target TEXT,                      -- is_symlink=1 时的目标
    hash        BLOB,                      -- 可空，仅 checksum 策略下填
    PRIMARY KEY (snapshot_id, path)
) WITHOUT ROWID;
CREATE INDEX idx_entries_path ON snapshot_entries(path);

-- 两端已读取内容的持久化指纹；元数据变化时必须重新计算
CREATE TABLE endpoint_fingerprints (
    workspace_id TEXT    NOT NULL REFERENCES workspaces(id) ON DELETE CASCADE,
    endpoint     TEXT    NOT NULL,       -- local | remote
    path         TEXT    NOT NULL,
    is_dir       INTEGER NOT NULL DEFAULT 0,
    size         INTEGER NOT NULL,
    mtime_ms     INTEGER NOT NULL,
    mode         INTEGER,
    is_symlink   INTEGER NOT NULL DEFAULT 0,
    link_target  TEXT,
    hash         BLOB    NOT NULL,
    verified_at  INTEGER NOT NULL,
    PRIMARY KEY (workspace_id, endpoint, path)
) WITHOUT ROWID;
CREATE INDEX idx_fingerprints_ws ON endpoint_fingerprints(workspace_id, endpoint);

-- 回收站
-- ⚠ P1-3：batch 必须含秒与 syncId 前缀，否则同一分钟内两次同步会写进同一批次目录，同名文件互相覆盖
CREATE TABLE trash (
    id            INTEGER PRIMARY KEY AUTOINCREMENT,
    workspace_id  TEXT    NOT NULL REFERENCES workspaces(id) ON DELETE CASCADE,
    batch         TEXT    NOT NULL,   -- yyyyMMdd-HHmmss-<syncId 前 8 位>
    side          TEXT    NOT NULL,   -- local | remote
    original_path TEXT    NOT NULL,   -- 相对路径，用于还原时重建原始目录结构
    trash_path    TEXT    NOT NULL,   -- 回收站内保留原始目录层级，非平铺
    is_dir        INTEGER NOT NULL DEFAULT 0,
    size          INTEGER NOT NULL,
    deleted_at    INTEGER NOT NULL,
    expires_at    INTEGER NOT NULL
);
CREATE INDEX idx_trash_expiry ON trash(expires_at);
CREATE INDEX idx_trash_batch  ON trash(workspace_id, batch);

-- 失败清单（供 UI 重试）
CREATE TABLE failures (
    id            INTEGER PRIMARY KEY AUTOINCREMENT,
    workspace_id  TEXT    NOT NULL REFERENCES workspaces(id) ON DELETE CASCADE,
    sync_id       TEXT    NOT NULL,   -- 本次操作的 GUID
    path          TEXT    NOT NULL,
    kind          TEXT    NOT NULL,   -- add | modify | delete
    error_code    TEXT    NOT NULL,
    error_message TEXT,
    retry_count   INTEGER NOT NULL DEFAULT 0,
    occurred_at   INTEGER NOT NULL
);
CREATE INDEX idx_failures_sync ON failures(sync_id);

-- ★ v3 新增：同步活动流（实时模式的可观测性来源，服务器无 GUI 时的核心价值）
-- 注意：Mutagen 不提供"本次同步了哪些文件"的逐项清单，本表是从统计量变化推断的【采样近似】，
--       不是完整审计日志。需要完整清单时用手动模式的事前预览，或比对两次基线快照。
CREATE TABLE sync_activity (
    id             INTEGER PRIMARY KEY AUTOINCREMENT,
    workspace_id   TEXT    NOT NULL REFERENCES workspaces(id) ON DELETE CASCADE,
    session_id     TEXT    NOT NULL,          -- Mutagen session identifier
    observed_at    INTEGER NOT NULL,
    cycle_count    INTEGER NOT NULL,          -- successfulCycles 快照值
    alpha_files    INTEGER,                   -- EndpointState.files
    beta_files     INTEGER,
    alpha_bytes    INTEGER,                   -- EndpointState.totalFileSize
    beta_bytes     INTEGER,
    current_file   TEXT,                      -- stagingProgress 采样到的文件名，可空
    status         TEXT    NOT NULL           -- Mutagen Status 字符串
);
CREATE INDEX idx_activity_ws ON sync_activity(workspace_id, observed_at DESC);

-- ★ v3 新增：Mutagen 报告的非致命问题（scanProblems / transitionProblems）
CREATE TABLE sync_problems (
    id           INTEGER PRIMARY KEY AUTOINCREMENT,
    workspace_id TEXT    NOT NULL REFERENCES workspaces(id) ON DELETE CASCADE,
    session_id   TEXT    NOT NULL,
    endpoint     TEXT    NOT NULL,   -- alpha | beta
    kind         TEXT    NOT NULL,   -- scan | transition
    path         TEXT,
    error        TEXT    NOT NULL,
    observed_at  INTEGER NOT NULL,
    resolved     INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX idx_problems_ws ON sync_problems(workspace_id, observed_at DESC);

-- 操作历史（对应原版 app.log，JSONL 仍保留一份便于人工查看）
CREATE TABLE history (
    id           INTEGER PRIMARY KEY AUTOINCREMENT,
    workspace_id TEXT REFERENCES workspaces(id) ON DELETE SET NULL,
    action       TEXT    NOT NULL,
    result       TEXT    NOT NULL,
    details      TEXT,
    occurred_at  INTEGER NOT NULL
);
CREATE INDEX idx_history_time ON history(occurred_at DESC);
```

**快照保留策略**：每个工作区只保留最近 3 次 `status='success'` 的快照，其余在下次写快照时用一条 `DELETE ... WHERE id NOT IN (...)` 清理。

**回滚实现**：`history` 页选择某次快照 → 反向构造 `SyncPlan`（以该快照为"源状态"，当前为"目标状态"）→ 走正常的删除保护与回收站流程。回滚本身也是一次同步，同样写新快照。

---

## 七、ttmux IPC 协议规范

### 7.1 传输层

```
通道   Named Pipe：\\.\pipe\ttmux
编码   UTF-8
成帧   每条消息一行 JSON，以 '\n' 结尾（socket.ts 已实现按行切分）
```

**请求**
```json
{"id": 1700000000, "method": "run_workspace", "params": {"name": "serversync/demo"}}
```

**响应**
```json
{"id": 1700000000, "result": {"workspaceId": "w-3", "paneId": "p-7", "created": false}}
```
```json
{"id": 1700000000, "error": {"code": -32003, "message": "workspace not found"}}
```

### 7.2 现有方法（`D:\example-tool\src\main\socket.ts` 已实现）

| method | params | result |
|--------|--------|--------|
| `ping` | — | `"pong"` |
| `info` | — | `{version, platform, pid, windowCount}` |
| `list_workspaces` | — | `[{id, name, paneCount}]` |
| `new_workspace` | `{name}` | `{id, name}` |
| `split` | `{direction}` | `{paneId}` |
| `send_keys` | `{keys}` | — |
| `open_browser` | `{url}` | — |
| `notify` | `{title, body}` | `"ok"` |
| `capture` | `{paneId}` | 终端文本 |

现有错误码：`-32700` 解析失败、`-32601` 方法不存在

### 7.3 建议新增（ttmux 侧改造）

**`run_workspace`** —— 核心，绕开按键模拟

```jsonc
// 请求
{
  "id": 1,
  "method": "run_workspace",
  "params": {
    "name":  "serversync/demo",                     // 必填
    "cmd":   "ssh -t example-host 'cd /opt/ws && exec tmux new-session -A -s demo claude'",  // 可选
    "cwd":   "D:\\code\\demo",                      // 可选，新建 pane 的工作目录
    "reuse": true                                    // 可选，默认 false；true = 已存在则复用
  }
}

// 响应
{"id":1,"result":{"workspaceId":"w-3","paneId":"p-7","created":false}}

// 错误
-32001  ttmux not ready（渲染进程未就绪）
-32002  workspace limit reached
-32004  command rejected（cmd 含危险字符，可选的安全校验）
```

**`select_workspace`** —— 复用已存在的 workspace

```jsonc
{"id":2,"method":"select_workspace","params":{"name":"serversync/demo"}}
{"id":2,"result":{"workspaceId":"w-3","activated":true}}
-32003  workspace not found
```

**`send_keys` 增强** —— 增加目标参数

```jsonc
{"id":3,"method":"send_keys","params":{"keys":"ls\n","workspaceId":"w-3","paneId":"p-7"}}
// workspaceId / paneId 可选，缺省时沿用现有"发到 active pane"行为
```

**建议的错误码分段**

| 区间 | 用途 |
|------|------|
| `-32700` | 解析失败 |
| `-32601` | 方法不存在 |
| `-32602` | 参数无效 |
| `-32000 ~ -32099` | 应用层业务错误（ttmux 自定义） |

**`askRenderer` 的静默失败修复**（当前 `win == null` 时 `resolve(null)`）：
```ts
if (!win) {
  respond(undefined, { code: -32001, message: 'renderer not ready' })   // 而非 resolve(null)
  return
}
// 超时同理
setTimeout(() => {
  if (pendingRequests.has(id)) {
    pendingRequests.delete(id)
    resolve({ error: { code: -32098, message: 'renderer timeout after 5000ms' } })
  }
}, 5000)
```

### 7.4 ServerSync 侧调用时序

```
1. TtmuxLocator 定位 exe
     %LOCALAPPDATA%\Programs\ttmux\ttmux.exe
   → PATH 中的 ttmux
   → 设置项里用户手填的路径
   找不到 → 提示"未检测到 ttmux"，可回退系统终端（默认不回退）

2. 连接 pipe 并 ping（超时 2s）
   成功 → 第 4 步
   失败 → 第 3 步

3. 启动 ttmux.exe（Process.Start，UseShellExecute=true）
   轮询 ping，间隔 300ms，最多 15s
   超时 → 报错，提供"手动启动后重试"

4. run_workspace
   {
     name:  $"serversync/{workspace.Name}",
     cmd:   $"ssh -t {Q(sshHost)} {Q(remoteCommand)}",
     cwd:   workspace.LocalPath,
     reuse: true
   }

5. select_workspace { name: $"serversync/{workspace.Name}" }

6. 关闭 pipe 连接（每次调用开一个新连接，用完即关，不长期持有）
```

`remoteCommand` 的构造（远端执行）：
```bash
mkdir -p '/opt/ws/demo' && cd '/opt/ws/demo' && exec tmux new-session -A -s 'demo' 'claude'
```

**双层 tmux 的作用**：本地 ttmux 管窗口布局，远端 tmux 管会话持久化。SSH 断线重连后 `tmux new-session -A` 会 **attach 回原来的 Claude 会话**，上下文不丢——这正是原版 macOS 上 cmux 承担的角色。

### 7.5 转义规则（`terminalShellQuote`）

```csharp
// 远端 shell 单引号转义：' → '\''
static string Q(string s) => "'" + s.Replace("'", @"'\''") + "'";
```
Windows 侧 `Process.Start` 传参时**不要**再额外加引号（.NET 会处理），只用 `Arguments` 属性按数组传。

---

## 八、首包同步规格

### 8.1 远端能力探测

一条 SSH 命令搞定，结果解析成字典：

```bash
for c in tar gzip zstd zip 7z 7za pigz tmux; do
  command -v "$c" >/dev/null 2>&1 && echo "$c=1" || echo "$c=0"
done; echo "---"; df -Pk . | awk 'NR==2{print $4}'   # 可用磁盘 KB
```
> 最后一行很重要：zip 路线需要远端额外一份磁盘，得先确认放得下。

解析后按 `FirstSyncFormat` 决定实际格式：

| 设置值 | 选择逻辑 |
|--------|---------|
| `Auto` | 远端有 tar 就用 `tar.gz`（几乎总是成立） |
| `TarGz` | 强制；远端无 tar 则报错 |
| `TarZst` | 需远端有 zstd；本地解压走 `ZstdSharp.Porter`（本机 bsdtar 不支持 zstd） |
| `Zip` | 远端优先 `7z`/`7za`，其次 `zip`；都没有则**回退 tar.gz 并告知用户** |
| `SevenZip` | 需远端有 7z；本地用 `7z.exe` 解压 |

### 8.2 打包 / 传输 / 解压命令

**tar.gz（默认，流式）**

```bash
# 远端（源端）
cd '/opt/ws/demo' && tar -czf - --exclude='node_modules' .
```
```csharp
// 本地：ssh 的 stdout 直接接到 tar 的 stdin
var ssh = Process.Start("ssh", new[]{ host, remoteTarCmd });
var tar = Process.Start("tar",  new[]{ "-xzf", "-", "-C", tmpDir });
ssh.StandardOutput.BaseStream.CopyToAsync(tar.StandardInput.BaseStream);
```
- 本地 `tar` 优先 `System32\tar.exe`（bsdtar 3.8.4），回退 `C:\Program Files\Git\usr\bin\tar.exe`
- 实测两者 `-czf`/`-xzf` 均可用

**zip（需落盘）**

```bash
# 远端：先打成临时文件（zip 中央目录在文件尾，无法可靠流式输出到 stdout）
cd '/opt/ws/demo' && 7z a -tzip -mx=1 -bso0 -bsp0 '/tmp/ss-<guid>.zip' . \
  && echo "SIZE=$(stat -c %s '/tmp/ss-<guid>.zip')"
```
```csharp
// 本地：SFTP 下载整包（有确定大小 → 进度精确）
using var sftp = new SftpClient(ci); sftp.Connect();
using var fs = File.Create(Path.Combine(Path.GetTempPath(), $"ss-{guid}.zip"));
sftp.DownloadFile(remoteTmpZip, fs, new Progress<ulong>(p =>
    ReportProgress(p, totalBytes)));   // ← 精确分母
```
```csharp
// 解压：优先 7z.exe，回退 System.IO.Compression.ZipFile
ZipFile.ExtractToDirectory(localZip, tmpDir);
```

**压缩级别**：首包用 `-mx=1`（最快）即可——瓶颈是网络不是 CPU，能省一半打包时间。

### 8.3 manifest 格式

放在压缩包**内部**根目录，文件名 `.serversync-manifest.jsonl`。用 **JSONL**（一行一条）而非单个 JSON：
- 10 万文件时不占内存，流式写、流式读
- 解析中途失败也能拿到已解析部分

```
{"v":1,"gen":"ServerSync/1.0","createdAt":"2026-08-31T11:51:10Z","srcRoot":"/opt/ws/demo","format":"zip","tool":"7z"}
{"p":"src/index.tsx","s":4293,"m":1788146627000,"mode":420,"sym":0}
{"p":"scripts/build.sh","s":812,"m":1788146627000,"mode":493,"sym":0}
{"p":"link-to-x","s":0,"m":0,"mode":511,"sym":1,"t":"../x"}
```

| 字段 | 含义 |
|------|------|
| `p` | 相对路径，POSIX 分隔符，NFC 归一化 |
| `s` | 字节数 |
| `m` | mtime，**UTC epoch 毫秒**（避免任何时区/精度歧义） |
| `mode` | Unix 权限位十进制（420=`0644`，493=`0755`） |
| `sym` | 1=符号链接 |
| `t` | 符号链接目标（`sym=1` 时必填） |

首行 header 的 `format` 字段用于解压端决定是否需要还原 pass。

### 8.4 原子落盘流程

```csharp
public async Task BootstrapAsync(Workspace ws, CancellationToken ct)
{
    var target = ws.LocalPath;
    var tmp    = Path.Combine(target, $".serversync-tmp-{Guid.NewGuid():N}");

    // 首包前先把源端没有的普通条目移入回收站；.git 不在此处逐文件删除，
    // 它由 GitHistoryBridge 负责历史交接。
    await MoveTargetExtrasToTrashAsync(target, sourceEntries, ct);

    try
    {
        await strategy.ExtractToAsync(target /*源*/, tmp /*临时落点*/, ct);

        var manifest = Manifest.ReadFrom(Path.Combine(tmp, ".serversync-manifest.jsonl"));

        // 1. 还原 mtime / 权限 / 符号链接（zip 必需；tar.gz 也跑一遍做交叉校验）
        await RestoreAttributesAsync(tmp, manifest, ct);

        // 2. 校验普通文件路径/类型/大小，并用 Git 命令校验 .git 的 HEAD/分支
        var actual = Directory.EnumerateFiles(tmp, "*", Recurse | IgnoreInaccessible).Count();
        if (actual != manifest.EntryCount)
            throw new SyncException("COUNT_MISMATCH", $"期望 {manifest.EntryCount} 个文件，实际 {actual} 个");
        await VerifySampleAsync(tmp, manifest, sampleRatio: 0.01, ct);

        // 3. 原子落位（同盘 rename，NTFS 上是原子的）
        Directory.Move(tmp, target);

        // 4. 删掉随包带出来的 manifest（不进入用户目录）
        File.Delete(Path.Combine(target, ".serversync-manifest.jsonl"));

        // 5. 落位并复核成功后，使用与普通扫描相同的规则写基线（不含 .git）
        await snapshots.WriteAsync(ws.Id, Scan(target, includeGitMetadata: false), SnapshotStatus.Success, ct);
    }
    catch
    {
        if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        throw;   // 不写快照，下次仍是"首次"
    }
}
```

**为什么临时目录放在 `target` 下**：保证与 `target` 同一卷，`Directory.Move` 走 NTFS rename（原子、瞬间）。放 `%TEMP%` 可能跨卷，退化成复制+删除，不满足原子性。

### 8.5 进度上报

| 格式 | 打包 | 传输 | 解压 |
|------|------|------|------|
| tar.gz | 不确定动画（无法预知） | 仅已传输字节，分母靠远端 `du -sk` 估算 | 精确（`已解压 N / M`） |
| zip | 不确定动画 | **精确**（`stat` 拿到包大小） | 精确 |

三阶段加权：打包 15% / 传输 60% / 解压 25%。`SyncProgress.BootstrapPhase` 用 `Packing | Transferring | Extracting` 三态。

### 8.6 后续增量的触发

首包成功并写入快照后，"是否首次"的三个判定条件（目录不存在 / 目录为空 / 无快照）全部为假，自动切到增量路径。

---

## 九、错误分类与处理

```csharp
public enum SyncErrorCode
{
    // 环境
    SshNotFound, SshConnectFailed, SshAuthFailed, SshAgentNotRunning,
    RemotePathMissing, LocalPathMissing, RemoteToolMissing,

    // 路径
    PathTooLong, InvalidFilename, ReservedName, CaseConflict,

    // IO
    FileLocked, PermissionDenied, DiskFull, TransferInterrupted, ChecksumMismatch,

    // 业务
    NonEmptyTarget, SensitiveBlocked, ConflictUnresolved, SnapshotMissing,
}
```

| 错误码 | UI 处置 | 可否重试 |
|--------|---------|---------|
| `SshAgentNotRunning` | 引导：`Set-Service ssh-agent -StartupType Automatic; Start-Service ssh-agent; ssh-add` | 是 |
| `SshAuthFailed` | 引导检查 `~/.ssh/config` 与 `ssh-add -l` | 是 |
| `RemotePathMissing` | 提供「创建远端目录」按钮 | 是 |
| `PathTooLong` | 引导开启 `LongPathsEnabled`（附注册表命令） | 否 |
| `FileLocked` | 列出占用进程（可用 `handle.exe` 或 `RestartManager` API），提供重试/排除 | 是 |
| `InvalidFilename` / `ReservedName` | 列出违规文件，建议加排除规则 | 否 |
| `CaseConflict` | 告警"本地大小写不敏感，会导致反复同步"，默认跳过 | 否 |
| `DiskFull` | 提示清理并给出回收站占用 | 是 |
| `TransferInterrupted` | 单文件断点续传（SFTP 支持 Range） | 是 |
| `SensitiveBlocked` | 列出敏感文件，可逐项放行并加入白名单 | 是（放行后） |
| `ConflictUnresolved` | 强制进入裁决 UI | 是 |

**原则**：单文件错误**绝不中断整体**，一律进 `failures` 表，最后统一呈现。只有环境级错误（SSH 连不上、目录不存在）才中止。

---

## 十、测试策略

### 10.1 纯函数单测（无需任何环境，CI 可跑）

| 被测 | 用例数（建议） | 重点 |
|------|--------------|------|
| `WinPath` | 20+ | 见 §1.4 用例表 |
| `ItemizeParser` | 15+ | rsync itemize 各组合：`>f+++++++++`、`>f.st......`、`.d..t......`、`*deleting`、`cL+++++++++`（符号链接）、`h` 硬链接、含空格与中文的路径、`%i\|%n\|%l` 三字段拆分 |
| `MergePlanner` | 25+ | 三方比较 9 种组合 × 边界（两端都删、两端改成一样、Base 缺失、路径大小写） |
| `DeleteGuard` | 8+ | 阈值(20)、比例(10%)、根级配置文件白名单、合并模式下永不自动删除 |
| `Manifest` | 10+ | JSONL 流式读写、NFC 归一化、路径含换行/引号、超大条目数（10 万条） |
| `MutagenJsonParser` | 12+ | 字段提升、omitempty 缺键、枚举字符串、冲突/问题数组、版本不匹配 |
| `DeleteGuardPolicy` | 8+ | 文件数骤降判定、比例、根级保护文件、基线失效阈值 |
| `SensitiveGuard` | 12+ | 通配匹配 `.env.*`、`*.pem`、`id_rsa`、大小写、路径中间匹配 vs 文件名匹配 |
| `terminalShellQuote` | 6+ | 单引号、空格、连续单引号、`$(...)` 注入串 |
| `SafeTmuxId` | 5+ | 空值、非法字符、超长、纯数字 |

### 10.1b Mutagen 契约测试（★ v3 新增，必须有）

官方声明 JSON 输出格式"尚未 100% 稳定"，因此**必须锁定版本 + 契约测试**，否则升级 Mutagen 会静默破坏观测层。

| 用例 | 断言 |
|------|------|
| `sync list --template='{{ json . }}'` 输出可反序列化为 `MutagenSession[]` | 不抛异常，且无未映射的必需字段 |
| 未暂停会话 | `SessionState` 的字段（`successfulCycles` 等）**提升到顶层**而非嵌套 |
| 已连接端点 | `EndpointState` 的字段（`files`/`totalFileSize` 等）提升到 endpoint 层 |
| 暂停会话 | `paused=true`，且 `SessionState` 相关字段全部缺失（`omitempty`） |
| 未连接端点 | `connected=false`，`EndpointState` 字段全部缺失 |
| 无冲突时 | `conflicts` 键**不存在**（不是空数组） |
| 制造冲突（两端改同一文件） | `conflicts` 数组非空，字段可解析 |
| 制造 scan problem（远端建一个无权限目录） | `scanProblems` 非空 |
| **制造根删除触发安全机制** | 抓取此时的 `status` 与 `lastError` **原文**，固化为常量 |
| `mutagen version` | 与我们锁定的版本一致，不一致则测试失败并提示需重跑契约测试 |

> ⚠ **最后两条是 P0 的硬性验收项**。`Status` 枚举的 JSON 字符串取值必须实测抓取，
> 不能凭人类可读输出（`Watching for changes` 等）猜测。

### 10.2 集成测试（需真实 SSH 端点）

**抽象层**：`ISftpClient` 接口包装 `SSH.NET`，单测与冒烟用 `FakeSftpClient`（内存文件系统）。

**真实端点方案**（三选一，按推荐度）：
1. **复用你已有的 `managed-example`** —— 在上面建 `~/serversync-itest/` 沙箱目录，跑真实 SFTP 往返。**推荐**，零额外部署
2. 启用 Windows 自带的 OpenSSH Server（`Add-WindowsCapability -Online -Name OpenSSH.Server~~~~0.0.1.0`），本机对本机测
3. Docker 起 `linuxserver/openssh-server`（服务器上已有 Docker 环境时用）

**集成测试用例**
| # | 场景 | 断言 |
|---|------|------|
| 1 | 首包 tar.gz：远端 500 个文件（含中文名、空格名、子目录） | 本地文件数/内容/mtime 全部一致 |
| 2 | 首包 zip：同上 | 经 manifest 还原后 mtime 误差 < 1s |
| 3 | 增量推送：改 3 个文件 + 新增 2 个 + 删 1 个 | 远端状态正确，删除项进入回收站 |
| 4 | 增量拉取：反向同上 | 本地状态正确 |
| 5 | 合并模式无冲突：本地改 A、远端改 B（不同文件） | 双向各自生效 |
| 6 | 合并模式有冲突：两边改同一文件 | 生成 `ConflictItem`，执行按钮置灰 |
| 7 | 文件占用：本地 `FileShare.None` 锁住一个待删文件 | 进 failures 表，其余文件照常同步 |
| 8 | 传输中断：中途 kill 连接 | 可断点续传，不产生半截文件 |
| 9 | 排除规则：`node_modules`、自定义规则 | 正确排除 |
| 10 | 敏感文件：`.env.local` 在变更列表里 | 被标记且阻断，放行后可同步 |
| 11 | ttmux 未启动 | 自动拉起并成功执行 `run_workspace` |
| 12 | ttmux 已启动 + workspace 已存在 | `reuse=true` 复用而非新建 |

### 10.3 端到端验收清单（人工）

- [ ] 全新工作区 → 首包 → 增量推送 → 增量拉取，全链路无手工干预
- [ ] 断网重连后 `tmux new-session -A` 能接回原 Claude 会话
- [ ] 托盘 Flyout 在深色/浅色主题下均正常（Mica 适配）
- [ ] 同步中关闭主窗口，任务在后台继续，托盘角标更新
- [ ] 同步中休眠再唤醒，任务优雅暂停并可恢复
- [ ] 删除 100 个文件触发二次确认（需手输目录名）
- [ ] 回收站内的文件 14 天后被清理，可手动提前清空
- [ ] 从 `~/.ssh/config` 一键导入 6 个已有 host
- [ ] 安装包在干净虚拟机上装完即可用（无 .NET Runtime 环境亦可用 self-contained 版）

---

## 十一、依赖清单与许可

**许可信息均已逐项核实（2026-08-31 查证），不凭记忆填写。**

| 包 | 建议版本 | 许可 | 核实结论与注意事项 |
|---|---------|------|------|
| .NET | 8.0 LTS | MIT | |
| CommunityToolkit.Mvvm | 8.4.x | MIT | |
| WPF-UI (lepoco) | 3.x | MIT | Fluent 控件 / NavigationView / Mica |
| **Hardcodet.NotifyIcon.Wpf** | **2.0.1** | **MIT** | ⚠ **必须用 ≥2.0.0**：v2.0.0（2024-10）才将许可迁移为 MIT，v1.1.0 及更早是旧许可（CPOL 系），商用前需确认。<br>v2.0.1 支持 `net8.0-windows`，且**修复了 `LeftClickCommand` 双击触发**——我们用左键单击开 Flyout，**必须 ≥2.0.1** |
| SSH.NET | 2025.x | MIT | 现为 MIT（历史上曾为 LGPL）。NuGet 上的 `SSH.NET 2023.0.0` 等元数据明确标注 MIT |
| Microsoft.Data.Sqlite | 8.0.x | MIT | 随 .NET 分发 |
| ZstdSharp.Porter | 0.8.x | MIT | 仅 `TarZst` 格式需要 |
| Velopack | 0.0.x | MIT | 自动更新（Squirrel.Windows 继任者） |
| xunit | 2.x | Apache-2.0 | |
| **FluentAssertions** | **7.x** | **Apache-2.0** | ⚠ **绝不能升到 8.x**：v8.0.0（2025-01）改为 Xceed 社区许可，商业使用需付费（约 US$129.95/人/年）。<br>v7.x 官方承诺永久保持 Apache-2.0 并持续提供关键修复。<br>替代方案：Shouldly（BSD-2）/ AwesomeAssertions（v8 预发布代码的 Apache-2.0 分支） |
| Microsoft.Toolkit.Uwp.Notifications | 7.1.x | MIT | Toast 通知；或直接调 Win32 toast API 免去依赖 |

**版本锁定写法**（防止 NuGet 自动升到付费/受限版本）：
```xml
<!-- FluentAssertions：锁死 7.x，绝不进 8.x -->
<PackageReference Include="FluentAssertions" Version="[7.0.0,8.0.0)" />

<!-- NotifyIcon：锁死 2.0.1+（MIT 且修了左键双触发） -->
<PackageReference Include="Hardcodet.NotifyIcon.Wpf" Version="[2.0.1,3.0.0)" />
```

**明确不引入**：任何 rsync 二进制（GPLv3）；任何 GPL/LGPL 系压缩或 SSH 库。

**关于页必须展示**：
- 本工具使用的第三方库及其许可（上表）
- 声明：本工具**不分发** rsync；若用户自备 rsync，其使用受 GPLv3 约束，与本工具无关
- ttmux 版本与许可信息（运行时从 `ttmux info` 读取并展示）

---

## 十二、附：关键命令速查

```powershell
# 启用 ssh-agent（首跑引导里一键执行）
Set-Service ssh-agent -StartupType Automatic
Start-Service ssh-agent
ssh-add $env:USERPROFILE\.ssh\id_rsa

# 开启长路径支持
New-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Control\FileSystem" `
  -Name "LongPathsEnabled" -Value 1 -PropertyType DWORD -Force

# 把工作目录加入 Defender 排除（性能，需管理员）
Add-MpPreference -ExclusionPath "D:\code"

# 远端能力探测（ServerSync 内部使用）
ssh <host> 'for c in tar gzip zstd zip 7z 7za tmux; do command -v "$c" >/dev/null 2>&1 && echo "$c=1" || echo "$c=0"; done; df -Pk . | awk "NR==2{print \$4}"'

# 定位 ttmux
$env:LOCALAPPDATA\Programs\ttmux\ttmux.exe

# 定位 tar
C:\Windows\System32\tar.exe                      # bsdtar 3.8.4，不支持 --zstd
C:\Program Files\Git\usr\bin\tar.exe             # GNU tar，同样不支持 --zstd（无 zstd 程序）
```
