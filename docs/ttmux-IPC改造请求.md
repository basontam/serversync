# ttmux IPC 改造请求：`run_workspace` / `select_workspace`

> 提出方：ServerSync（Windows 版）
> 目标版本：ttmux ≥ v0.7.6
> 现状核实：**v0.7.5 的 asar 中仅含 9 个 IPC 方法**，与 v0.4.1 完全相同，无 `run_workspace` / `select_workspace`
> 日期：2026-08-31

---

## 一、为什么需要

ServerSync 要做的事：点一下"启动 Claude"，在 ttmux 里开（或复用）一个工作区，执行：

```bash
ssh -t 'example-host' 'mkdir -p '\''/opt/ws/my project'\'' && cd '\''/opt/ws/my project'\'' && exec tmux new-session -A -s '\''demo'\'' '\''claude'\'''
```

现有 9 个方法只能这样凑：

```
new_workspace {name}   →  等 shell 就绪（无接口可查，只能盲等）  →  send_keys {keys}
```

三个问题：

| # | 问题 | 后果 |
|---|------|------|
| 1 | **`new_workspace` 总是新建** | 无法复用。用户点 5 次"启动 Claude"就开 5 个窗口 |
| 2 | **无法查询 shell 是否就绪** | 只能固定延迟（我们用了 600ms）。机器慢时按键打空，命令丢失 |
| 3 | **`send_keys` 只发给 active pane** | 多工作区时有竞态，可能把 ssh 命令发到别的窗口 |

第 2 点最难受——它是**不可靠**，不是慢。命令丢了用户不知道，只看到一个空终端。

---

## 二、请求新增：`run_workspace`

### 请求

```jsonc
{
  "id": 1,
  "method": "run_workspace",
  "params": {
    "name":  "serversync/my project",   // 必填。工作区名，用于复用
    "cmd":   "ssh -t 'example-host' '...'", // 可选。要在 shell 中执行的完整命令行
    "cwd":   "D:\\code\\my project",    // 可选。新建 pane 的工作目录
    "reuse": true                        // 可选，默认 false。true=已存在则复用
  }
}
```

### 响应

```jsonc
{ "id": 1, "result": { "workspaceId": "w-3", "paneId": "p-7", "created": false } }
```

`created` 字段让调用方知道是新建还是复用，便于 UI 反馈。

### 语义要求

1. **`reuse: true` 时**：若同名工作区存在，切到它并在其 active pane 执行 `cmd`；否则新建
2. **`cmd` 直接交给 shell**，不要经过按键模拟——这是本请求的核心价值。`cmd` 已由调用方完成 POSIX 引用，原样执行即可
3. **等 shell 就绪后再执行**，由 ttmux 内部保证（它知道 pty 何时 ready，我们不知道）
4. `cmd` 为空时只创建/切换工作区，不执行任何命令

### 错误码建议

| 码 | 含义 |
|---|------|
| `-32001` | 渲染进程未就绪 |
| `-32002` | 工作区数量已达上限 |
| `-32602` | 参数无效（如 name 为空） |

---

## 三、请求新增：`select_workspace`

```jsonc
{ "id": 2, "method": "select_workspace", "params": { "name": "serversync/my project" } }
{ "id": 2, "result": { "workspaceId": "w-3", "activated": true } }
```

用于"切到已存在的工作区并置顶窗口"。错误码 `-32003` 表示工作区不存在。

---

## 四、建议顺带修的两处

### 4.1 `askRenderer` 的静默失败（`src/main/socket.ts`）

现在窗口未创建时直接 `resolve(null)`，调用方**无法区分「成功但无返回」与「失败」**：

```ts
function askRenderer(win, action, params) {
  return new Promise((resolve) => {
    if (!win) {
      resolve(null)        // ← 调用方以为成功了
      return
    }
    ...
    setTimeout(() => {
      if (pendingRequests.has(id)) {
        pendingRequests.delete(id)
        resolve(null)      // ← 超时也是 null
      }
    }, 5000)
  })
}
```

建议改为返回结构化错误：

```ts
if (!win) {
  respond(undefined, { code: -32001, message: 'renderer not ready' })
  return
}
// 超时
resolve({ error: { code: -32098, message: 'renderer timeout after 5000ms' } })
```

### 4.2 `send_keys` 增加目标参数（向后兼容）

```jsonc
{ "method": "send_keys",
  "params": { "keys": "ls\n", "workspaceId": "w-3", "paneId": "p-7" } }
```

`workspaceId` / `paneId` 缺省时沿用现有"发到 active pane"行为，不破坏现有调用方。

---

## 五、ServerSync 侧的现状

改造前我们已实现降级路径（`src/ServerSync.Core/Terminal/TtmuxLauncher.cs`）：

```csharp
try {
    await CallAsync("run_workspace", new { name, cmd, cwd, reuse = true });
    await TrySelectWorkspaceAsync(name);
} catch (TtmuxException ex) when (IsMethodMissing(ex)) {
    // 降级：list_workspaces 查重 → new_workspace → 延迟 600ms → send_keys
    return await FallbackViaSendKeysAsync(name, command, ct);
}
```

降级路径已做了力所能及的加固：
- 先 `list_workspaces` 查重，避免重复新建（递归解析 JSON 中的 `name` 字段，兼容多种返回结构）
- 新建后固定延迟 600ms 等 shell 就绪
- 命令在发送前已完成 POSIX 引用，空格/中文/单引号都安全

**但延迟兜底本质上不可靠**——这是 `run_workspace` 唯一能真正解决的问题。

ttmux 侧实现后，ServerSync **无需改动**即会自动走优选路径（`IsMethodMissing` 捕获不到异常就不降级）。

---

## 六、验证方式

改造后可用 ServerSync 的 CLI 直接验证：

```bash
sscli ttmux                                   # 检查管道连通与方法可用性
sscli ttmux demo example-host /opt/ws/demo        # 预览将要执行的远端命令
```

预期：`run_workspace` 可用后，重复调用同一工作区名不会新开窗口，且命令 100% 送达（不再依赖延迟）。
