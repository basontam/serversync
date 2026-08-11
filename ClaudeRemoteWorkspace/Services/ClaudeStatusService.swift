import Foundation

struct ClaudeStatus: Equatable {
    var sshOK: Bool
    var authOutput: String
    var ukExitIP: String
    var remoteDirectoryExists: Bool
    var health: ConnectionHealth
}

final class ClaudeStatusService {
    private let shell = ShellCommand()
    private let sshService = SSHService()

    func check(workspace: Workspace) async -> ClaudeStatus {
        let sshResult = try? await sshService.checkConnectivity(workspace: workspace)
        guard sshResult?.output == "ok" else {
            return ClaudeStatus(
                sshOK: false,
                authOutput: "SSH unavailable",
                ukExitIP: "",
                remoteDirectoryExists: false,
                health: .unavailable
            )
        }

        let remoteDirectoryResult = try? await shell.run(
            "/usr/bin/ssh",
            sshArguments(
                host: workspace.sshHost,
                remoteCommand: "test -d \(terminalShellQuote(workspace.remotePath))"
            ),
            timeout: 10
        )
        let authResult = try? await shell.run(
            "/usr/bin/ssh",
            sshArguments(
                host: workspace.sshHost,
                remoteCommand: "\(terminalShellQuote(workspace.claudeCommand)) auth status"
            ),
            timeout: 20
        )
        let exitResult = try? await shell.run(
            "/usr/bin/ssh",
            sshArguments(
                host: workspace.sshHost,
                remoteCommand: "sudo run-managed-claude curl -4 -fsS --max-time 15 https://ifconfig.me"
            ),
            timeout: 25
        )
        let authText = authResult?.combinedOutput ?? "Unable to read Claude auth status"
        let ipText = exitResult?.combinedOutput ?? ""
        let remoteDirectoryExists = remoteDirectoryResult?.exitCode == 0
        let authLooksOK = isLoggedIn(authText)
        let ipLooksOK = exitResult?.exitCode == 0 && !ipText.isEmpty

        return ClaudeStatus(
            sshOK: true,
            authOutput: authText,
            ukExitIP: ipText,
            remoteDirectoryExists: remoteDirectoryExists,
            health: authLooksOK && ipLooksOK && remoteDirectoryExists ? .healthy : .warning
        )
    }

    private func isLoggedIn(_ output: String) -> Bool {
        guard let data = output.data(using: .utf8),
              let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else {
            return false
        }
        return json["loggedIn"] as? Bool == true
    }

    func authStatus(workspace: Workspace) async throws -> CommandResult {
        try await shell.run(
            "/usr/bin/ssh",
            sshArguments(
                host: workspace.sshHost,
                remoteCommand: "\(terminalShellQuote(workspace.claudeCommand)) auth status"
            ),
            timeout: 20
        )
    }

    func ukExitIP(workspace: Workspace) async throws -> CommandResult {
        try await shell.run(
            "/usr/bin/ssh",
            sshArguments(
                host: workspace.sshHost,
                remoteCommand: "sudo run-managed-claude curl -4 -fsS --max-time 15 https://ifconfig.me"
            ),
            timeout: 25
        )
    }
}
