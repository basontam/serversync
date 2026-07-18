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

        async let auth = shell.run(
            "/usr/bin/ssh",
            sshArguments(
                host: workspace.sshHost,
                remoteCommand: "\(terminalShellQuote(workspace.claudeCommand)) auth status"
            ),
            timeout: 20
        )
        async let exitIP = shell.run(
            "/usr/bin/ssh",
            sshArguments(
                host: workspace.sshHost,
                remoteCommand: "sudo run-managed-claude curl -4 -fsS --max-time 15 https://ifconfig.me"
            ),
            timeout: 25
        )
        async let remoteDirectory = shell.run(
            "/usr/bin/ssh",
            sshArguments(
                host: workspace.sshHost,
                remoteCommand: "test -d \(terminalShellQuote(workspace.remotePath))"
            ),
            timeout: 10
        )

        let authResult = try? await auth
        let exitResult = try? await exitIP
        let remoteDirectoryResult = try? await remoteDirectory
        let authText = authResult?.combinedOutput ?? "Unable to read Claude auth status"
        let ipText = exitResult?.combinedOutput ?? ""
        let remoteDirectoryExists = remoteDirectoryResult?.exitCode == 0
        let authLooksOK = authText.contains(#""loggedIn": true"#)
        let ipLooksOK = exitResult?.exitCode == 0 && !ipText.isEmpty

        return ClaudeStatus(
            sshOK: true,
            authOutput: authText,
            ukExitIP: ipText,
            remoteDirectoryExists: remoteDirectoryExists,
            health: authLooksOK && ipLooksOK && remoteDirectoryExists ? .healthy : .warning
        )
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
