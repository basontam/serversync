# ServerSync

[中文文档](README.zh-CN.md)

ServerSync is a native macOS menu bar utility for managing local projects, a remote SSH workspace, and Claude Code on the remote host.

## MVP

- Menu bar app built with SwiftUI and `MenuBarExtra`.
- Workspace create, edit, delete, and selection.
- `rsync` upload/download preview and execution.
- SSH connectivity checks.
- Remote terminal and remote Claude launch actions.
- Claude auth status and UK exit IP checks.
- JSON config persistence and operation logs.

## Defaults

- SSH host: `example-ssh-host`
- Local root: `~/Claude`
- Remote root: `/srv/example`
- Claude command: `claude`
- Config: `~/Library/Application Support/Claude Remote Workspace/config.json`
- Log: `~/Library/Logs/Claude Remote Workspace/app.log`

## Build

Open `ClaudeRemoteWorkspace.xcodeproj` in Xcode, or run:

```bash
xcodebuild -project ClaudeRemoteWorkspace.xcodeproj -scheme ClaudeRemoteWorkspace -configuration Debug build
```
