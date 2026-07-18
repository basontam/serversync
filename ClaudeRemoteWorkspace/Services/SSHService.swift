import Foundation
import AppKit

final class SSHService {
    private let shell = ShellCommand()

    func checkConnectivity(workspace: Workspace) async throws -> CommandResult {
        try await shell.run(
            "/usr/bin/ssh",
            sshArguments(
                host: workspace.sshHost,
                remoteCommand: "echo ok",
                batchMode: true,
                connectTimeout: 5
            ),
            timeout: 8
        )
    }

    func openRemoteTerminal(workspace: Workspace) async throws -> CommandResult {
        try await openTerminal(script: terminalResetAfterInteractiveCommand(sshCommandPrefix(host: workspace.sshHost)))
    }

    func openWorkspaceTerminal(workspace: Workspace) async throws -> CommandResult {
        let remoteCommand = "mkdir -p \(terminalShellQuote(workspace.remotePath)) && cd \(terminalShellQuote(workspace.remotePath)) && exec bash"
        let script = "\(sshCommandPrefix(host: workspace.sshHost, forceTTY: true)) \(terminalShellQuote(remoteCommand))"
        return try await openTerminal(script: terminalResetAfterInteractiveCommand(script))
    }

    func openClaude(workspace: Workspace) async throws -> CommandResult {
        let sessionID = workspace.remoteSessionID.trimmingCharacters(in: .whitespacesAndNewlines)
        let runCommand: String
        if sessionID.isEmpty {
            runCommand = "cd \(terminalShellQuote(workspace.remotePath)) && exec \(workspace.claudeCommand)"
        } else {
            let safeSessionID = safeTmuxSessionID(sessionID)
            let launchCommand = "tmux set-option status off 2>/dev/null; exec \(workspace.claudeCommand)"
            runCommand = [
                "tmux set-option -t \(terminalShellQuote(safeSessionID)) status off 2>/dev/null || true;",
                "exec tmux new-session -A",
                "-s \(terminalShellQuote(safeSessionID))",
                "-c \(terminalShellQuote(workspace.remotePath))",
                terminalShellQuote(launchCommand)
            ].joined(separator: " ")
        }
        let remoteCommand = "mkdir -p \(terminalShellQuote(workspace.remotePath)) && \(runCommand)"
        let script = "\(sshCommandPrefix(host: workspace.sshHost, forceTTY: true)) \(terminalShellQuote(remoteCommand))"
        return try await openCmux(script: terminalResetAfterInteractiveCommand(script), workspaceName: workspace.cmuxWorkspaceName)
    }

    func openClaudeUpdate(workspace: Workspace) async throws -> CommandResult {
        let buildCommand = "sudo docker build --no-cache -t claude-code-uk:latest /srv/example-runtime/docker"
        let remoteCommand = """
        cd /srv/example-runtime/docker && \(buildCommand); status=$?; echo; if [ $status -eq 0 ]; then echo 'Claude Update finished successfully.'; else echo "Claude Update failed with exit code $status."; fi; exec bash
        """
        let script = "\(sshCommandPrefix(host: workspace.sshHost, forceTTY: true)) \(terminalShellQuote(remoteCommand))"
        return try await openTerminal(script: terminalResetAfterInteractiveCommand(script))
    }

    func openLocalDirectory(workspace: Workspace) {
        NSWorkspace.shared.open(URL(fileURLWithPath: expandedPath(workspace.localPath)))
    }

    private func openTerminal(script: String) async throws -> CommandResult {
        let appleScript = """
        tell application "Terminal"
            activate
            do script \(appleScriptStringLiteral(script))
        end tell
        """
        return try await shell.run("/usr/bin/osascript", ["-e", appleScript], timeout: 10)
    }

    private func openCmux(script: String, workspaceName: String) async throws -> CommandResult {
        let trimmedWorkspaceName = workspaceName.trimmingCharacters(in: .whitespacesAndNewlines)
        let appleScript = """
        tell application "cmux"
            activate
            set preferredWorkspaceName to \(appleScriptStringLiteral(trimmedWorkspaceName))
            if (count windows) is 0 then
                set targetWindow to new window
            else
                set targetWindow to front window
            end if

            set targetTab to missing value
            if preferredWorkspaceName is not "" then
                repeat with candidateTab in tabs of targetWindow
                    if (name of candidateTab as text) is preferredWorkspaceName then
                        set targetTab to candidateTab
                        exit repeat
                    end if
                end repeat
            end if

            if targetTab is missing value then
                try
                    set targetTab to selected tab of targetWindow
                on error
                    set targetTab to new tab in targetWindow
                end try
            end if

            select tab targetTab

            repeat 30 times
                try
                    set targetTerminal to focused terminal of targetTab
                    input text \(appleScriptStringLiteral(script + "\n")) to targetTerminal
                    return true
                end try
                delay 0.2
            end repeat

            error "cmux terminal was not ready."
        end tell
        """
        return try await shell.run("/usr/bin/osascript", ["-e", appleScript], timeout: 12)
    }

    private func safeTmuxSessionID(_ value: String) -> String {
        let allowed = CharacterSet.alphanumerics.union(CharacterSet(charactersIn: "-_"))
        let cleaned = String(value.lowercased().unicodeScalars.map { allowed.contains($0) ? Character($0) : "-" })
            .split(separator: "-")
            .joined(separator: "-")
        return cleaned.isEmpty ? "claude" : cleaned
    }

}
