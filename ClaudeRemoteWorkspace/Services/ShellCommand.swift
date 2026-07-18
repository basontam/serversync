import Foundation

struct CommandResult: Equatable {
    let executable: String
    let arguments: [String]
    let output: String
    let errorOutput: String
    let exitCode: Int32

    var combinedOutput: String {
        [output, errorOutput]
            .filter { !$0.isEmpty }
            .joined(separator: "\n")
    }

    var displayCommand: String {
        ([executable] + arguments).map(Self.shellQuote).joined(separator: " ")
    }

    private static func shellQuote(_ value: String) -> String {
        if value.range(of: #"^[A-Za-z0-9_@%+=:,./~-]+$"#, options: .regularExpression) != nil {
            return value
        }
        return "'" + value.replacingOccurrences(of: "'", with: "'\\''") + "'"
    }
}

enum ShellCommandError: LocalizedError {
    case timedOut(String)
    case launchFailed(String)

    var errorDescription: String? {
        switch self {
        case .timedOut(let command):
            return "Command timed out: \(command)"
        case .launchFailed(let message):
            return message
        }
    }
}

final class ShellCommand {
    func run(_ executable: String, _ arguments: [String], timeout: TimeInterval = 30) async throws -> CommandResult {
        try await runStreaming(executable, arguments, timeout: timeout, onOutput: nil)
    }

    func runStreaming(
        _ executable: String,
        _ arguments: [String],
        timeout: TimeInterval = 30,
        onOutput: ((String) -> Void)?
    ) async throws -> CommandResult {
        try await withCheckedThrowingContinuation { continuation in
            let process = Process()
            let outputPipe = Pipe()
            let errorPipe = Pipe()
            let lock = NSLock()
            let outputLock = NSLock()
            var outputData = Data()
            var errorData = Data()
            var didResume = false

            process.executableURL = URL(fileURLWithPath: executable)
            process.arguments = arguments
            process.standardOutput = outputPipe
            process.standardError = errorPipe

            outputPipe.fileHandleForReading.readabilityHandler = { handle in
                let data = handle.availableData
                guard !data.isEmpty else { return }
                outputLock.lock()
                outputData.append(data)
                outputLock.unlock()
                if let chunk = String(data: data, encoding: .utf8) {
                    onOutput?(chunk)
                }
            }

            errorPipe.fileHandleForReading.readabilityHandler = { handle in
                let data = handle.availableData
                guard !data.isEmpty else { return }
                outputLock.lock()
                errorData.append(data)
                outputLock.unlock()
                if let chunk = String(data: data, encoding: .utf8) {
                    onOutput?(chunk)
                }
            }

            let resume: (Result<CommandResult, Error>) -> Void = { result in
                lock.lock()
                defer { lock.unlock() }
                guard !didResume else { return }
                didResume = true
                continuation.resume(with: result)
            }

            process.terminationHandler = { finishedProcess in
                outputPipe.fileHandleForReading.readabilityHandler = nil
                errorPipe.fileHandleForReading.readabilityHandler = nil

                let remainingOutput = outputPipe.fileHandleForReading.availableData
                let remainingError = errorPipe.fileHandleForReading.availableData

                outputLock.lock()
                outputData.append(remainingOutput)
                errorData.append(remainingError)
                let output = String(data: outputData, encoding: .utf8) ?? ""
                let errorOutput = String(data: errorData, encoding: .utf8) ?? ""
                outputLock.unlock()

                let result = CommandResult(
                    executable: executable,
                    arguments: arguments,
                    output: output.trimmingCharacters(in: .whitespacesAndNewlines),
                    errorOutput: errorOutput.trimmingCharacters(in: .whitespacesAndNewlines),
                    exitCode: finishedProcess.terminationStatus
                )
                resume(.success(result))
            }

            do {
                try process.run()
                DispatchQueue.global().asyncAfter(deadline: .now() + timeout) {
                    guard process.isRunning else { return }
                    process.terminate()
                    let command = ([executable] + arguments).joined(separator: " ")
                    resume(.failure(ShellCommandError.timedOut(command)))
                }
            } catch {
                resume(.failure(ShellCommandError.launchFailed(error.localizedDescription)))
            }
        }
    }
}

func expandedPath(_ path: String) -> String {
    (path as NSString).expandingTildeInPath
}

func terminalShellQuote(_ value: String) -> String {
    "'" + value.replacingOccurrences(of: "'", with: "'\\''") + "'"
}

func sshKeepAliveArguments() -> [String] {
    [
        "-o", "ServerAliveInterval=30",
        "-o", "ServerAliveCountMax=12",
        "-o", "TCPKeepAlive=yes"
    ]
}

func sshArguments(
    host: String,
    remoteCommand: String,
    batchMode: Bool = false,
    connectTimeout: Int? = nil
) -> [String] {
    var args: [String] = []
    if batchMode {
        args.append(contentsOf: ["-o", "BatchMode=yes"])
    }
    if let connectTimeout {
        args.append(contentsOf: ["-o", "ConnectTimeout=\(connectTimeout)"])
    }
    args.append(contentsOf: sshKeepAliveArguments())
    args.append(contentsOf: [host, remoteCommand])
    return args
}

func sshCommandPrefix(host: String, forceTTY: Bool = false) -> String {
    let tty = forceTTY ? ["-t"] : []
    return (["ssh"] + tty + sshKeepAliveArguments() + [terminalShellQuote(host)])
        .joined(separator: " ")
}

func rsyncSSHCommand() -> String {
    (["ssh"] + sshKeepAliveArguments()).joined(separator: " ")
}

func terminalResetAfterInteractiveCommand(_ command: String) -> String {
    let reset = "printf '\\033[?1000l\\033[?1002l\\033[?1003l\\033[?1006l\\033[?1015l\\033[?2004l'; stty sane 2>/dev/null; printf '\\n'"
    return "(\(command)); status=$?; \(reset); exit $status"
}

func appleScriptStringLiteral(_ value: String) -> String {
    "\"" + value
        .replacingOccurrences(of: "\\", with: "\\\\")
        .replacingOccurrences(of: "\"", with: "\\\"") + "\""
}
