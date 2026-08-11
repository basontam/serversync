import Foundation

final class RsyncService {
    private let shell = ShellCommand()
    private let syncTimeout: TimeInterval = 1800

    func preview(direction: SyncDirection, workspace: Workspace) async throws -> SyncResult {
        try await run(
            direction: direction,
            workspace: workspace,
            localPath: expandedPath(workspace.localPath),
            remotePath: workspace.remotePath,
            workspaceName: workspace.name,
            dryRun: true
        )
    }

    func execute(direction: SyncDirection, workspace: Workspace) async throws -> SyncResult {
        try await run(
            direction: direction,
            workspace: workspace,
            localPath: expandedPath(workspace.localPath),
            remotePath: workspace.remotePath,
            workspaceName: workspace.name,
            dryRun: false,
            expectedCount: 0,
            progress: nil
        )
    }

    func preview(
        direction: SyncDirection,
        workspace: Workspace,
        localPath: String,
        remotePath: String,
        workspaceName: String
    ) async throws -> SyncResult {
        try await run(
            direction: direction,
            workspace: workspace,
            localPath: localPath,
            remotePath: remotePath,
            workspaceName: workspaceName,
            dryRun: true
        )
    }

    func execute(
        direction: SyncDirection,
        workspace: Workspace,
        localPath: String,
        remotePath: String,
        workspaceName: String,
        expectedCount: Int = 0,
        progress: ((SyncProgressUpdate) -> Void)? = nil
    ) async throws -> SyncResult {
        try await run(
            direction: direction,
            workspace: workspace,
            localPath: localPath,
            remotePath: remotePath,
            workspaceName: workspaceName,
            dryRun: false,
            expectedCount: expectedCount,
            progress: progress
        )
    }

    private func run(
        direction: SyncDirection,
        workspace: Workspace,
        localPath: String,
        remotePath: String,
        workspaceName: String,
        dryRun: Bool,
        expectedCount: Int = 0,
        progress: ((SyncProgressUpdate) -> Void)? = nil
    ) async throws -> SyncResult {
        var args = ["-az", "--delete", "--itemize-changes", "-e", rsyncSSHCommand()]
        if dryRun {
            args.append("-n")
        }

        for rule in workspace.excludeRules where !rule.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            args.append(contentsOf: ["--exclude", rule])
        }

        let local = expandedPath(localPath).withTrailingSlash
        let remote = "\(workspace.sshHost):\(remotePath.withTrailingSlash)"

        if direction == .upload {
            let mkdirResult = try await shell.run(
                "/usr/bin/ssh",
                sshArguments(
                    host: workspace.sshHost,
                    remoteCommand: "mkdir -p \(terminalShellQuote(remotePath))"
                ),
                timeout: 20
            )
            guard mkdirResult.exitCode == 0 else {
                return SyncResult(
                    direction: direction,
                    workspaceName: workspaceName,
                    localPath: localPath,
                    remotePath: remotePath,
                    command: mkdirResult.displayCommand,
                    output: mkdirResult.combinedOutput,
                    exitCode: mkdirResult.exitCode,
                    addedCount: 0,
                    changedCount: 0,
                    deletedCount: 0,
                    skippedCount: 0,
                    sensitiveMatches: []
                )
            }
        } else {
            try FileManager.default.createDirectory(
                atPath: local,
                withIntermediateDirectories: true
            )
            if try isEmptyDownloadTarget(localPath: localPath) {
                if dryRun {
                    return emptyTargetDownloadPreview(
                        direction: direction,
                        workspace: workspace,
                        localPath: localPath,
                        remotePath: remotePath,
                        workspaceName: workspaceName
                    )
                }
                return try await downloadArchive(
                    direction: direction,
                    workspace: workspace,
                    localPath: localPath,
                    remotePath: remotePath,
                    workspaceName: workspaceName,
                    expectedCount: expectedCount,
                    progress: progress
                )
            }
        }

        switch direction {
        case .upload:
            args.append(contentsOf: [local, remote])
        case .download:
            args.append(contentsOf: [remote, local])
        }

        let result: CommandResult
        if let progress, !dryRun {
            result = try await runRsyncWithProgress(args: args, expectedCount: expectedCount, progress: progress)
        } else {
            result = try await shell.run("/usr/bin/rsync", args, timeout: syncTimeout)
        }
        let summary = parse(output: result.combinedOutput)

        return SyncResult(
            direction: direction,
            workspaceName: workspaceName,
            localPath: localPath,
            remotePath: remotePath,
            command: result.displayCommand,
            output: result.combinedOutput,
            exitCode: result.exitCode,
            addedCount: summary.added,
            changedCount: summary.changed,
            deletedCount: summary.deleted,
            skippedCount: summary.skipped,
            sensitiveMatches: sensitiveMatches(in: result.combinedOutput)
        )
    }

    private func parse(output: String) -> (added: Int, changed: Int, deleted: Int, skipped: Int) {
        var added = 0
        var changed = 0
        var deleted = 0
        var skipped = 0

        for line in output.split(separator: "\n").map(String.init) {
            guard !line.isEmpty else { continue }
            if line.hasPrefix("*deleting") {
                deleted += 1
            } else if line.contains("++++++") {
                added += 1
            } else if [">", "<", "c", "."].contains(where: { line.hasPrefix($0) }) {
                changed += 1
            } else {
                skipped += 1
            }
        }

        return (added, changed, deleted, skipped)
    }

    private func runRsyncWithProgress(
        args: [String],
        expectedCount: Int,
        progress: @escaping (SyncProgressUpdate) -> Void
    ) async throws -> CommandResult {
        let lock = NSLock()
        var buffer = ""
        var completed = 0
        var outputTail = ""

        let result = try await shell.runStreaming("/usr/bin/rsync", args, timeout: syncTimeout) { chunk in
            lock.lock()
            defer { lock.unlock() }

            buffer += chunk.replacingOccurrences(of: "\r", with: "\n")
            let parts = buffer.components(separatedBy: "\n")
            buffer = parts.last ?? ""

            for line in parts.dropLast() {
                guard let currentFile = self.progressFileName(from: line) else { continue }
                completed += 1
                outputTail = self.appendTail(line, to: outputTail)
                progress(
                    SyncProgressUpdate(
                        currentFile: currentFile,
                        completedCount: expectedCount > 0 ? min(completed, expectedCount) : completed,
                        output: outputTail
                    )
                )
            }
        }

        lock.lock()
        let remainingLine = buffer.trimmingCharacters(in: .whitespacesAndNewlines)
        if !remainingLine.isEmpty, let currentFile = progressFileName(from: remainingLine) {
            completed += 1
            outputTail = appendTail(remainingLine, to: outputTail)
            progress(
                SyncProgressUpdate(
                    currentFile: currentFile,
                    completedCount: expectedCount > 0 ? min(completed, expectedCount) : completed,
                    output: outputTail
                )
            )
        }
        lock.unlock()

        return result
    }

    private func progressFileName(from line: String) -> String? {
        let trimmed = line.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return nil }

        if trimmed.hasPrefix("*deleting") {
            return trimmed.replacingOccurrences(of: "*deleting ", with: "")
        }

        guard [">", "<", "c", "."].contains(where: { trimmed.hasPrefix($0) }) else {
            return nil
        }
        return trimmed.split(separator: " ", maxSplits: 1).last.map(String.init)
    }

    private func appendTail(_ line: String, to output: String) -> String {
        let lines = (output.split(separator: "\n").map(String.init) + [line]).suffix(80)
        return lines.joined(separator: "\n")
    }

    private func sensitiveMatches(in output: String) -> [String] {
        let filenames = output
            .split(separator: "\n")
            .map(String.init)
            .compactMap { line in line.split(separator: " ").last.map(String.init) }

        return filenames.filter { name in
            Workspace.sensitivePatterns.contains { pattern in
                wildcard(pattern, matches: name)
            }
        }
    }

    private func wildcard(_ pattern: String, matches value: String) -> Bool {
        let escaped = NSRegularExpression.escapedPattern(for: pattern)
            .replacingOccurrences(of: "\\*", with: ".*")
        return value.range(of: "^\(escaped)$", options: .regularExpression) != nil
    }

    private func isEmptyDownloadTarget(localPath: String) throws -> Bool {
        let path = expandedPath(localPath)
        var isDirectory: ObjCBool = false
        guard FileManager.default.fileExists(atPath: path, isDirectory: &isDirectory), isDirectory.boolValue else {
            throw RsyncServiceError.localTargetIsNotDirectory(path)
        }

        do {
            return try FileManager.default.contentsOfDirectory(atPath: path).isEmpty
        } catch {
            throw RsyncServiceError.localTargetIsUnreadable(path, error.localizedDescription)
        }
    }

    private func emptyTargetDownloadPreview(
        direction: SyncDirection,
        workspace: Workspace,
        localPath: String,
        remotePath: String,
        workspaceName: String
    ) -> SyncResult {
        let output = """
        Empty local destination detected.

        ServerSync will use a compressed archive stream because the selected local target folder is empty.

        Remote:
        \(workspace.sshHost):\(remotePath.withTrailingSlash)

        Local:
        \(expandedPath(localPath).withTrailingSlash)

        Once the folder contains files, future downloads will use rsync and transfer only changes.
        """

        return SyncResult(
            direction: direction,
            workspaceName: workspaceName,
            localPath: localPath,
            remotePath: remotePath,
            command: "Empty-target download via remote tar archive",
            output: output,
            exitCode: 0,
            addedCount: 0,
            changedCount: 0,
            deletedCount: 0,
            skippedCount: 0,
            sensitiveMatches: []
        )
    }

    private func downloadArchive(
        direction: SyncDirection,
        workspace: Workspace,
        localPath: String,
        remotePath: String,
        workspaceName: String,
        expectedCount: Int,
        progress: ((SyncProgressUpdate) -> Void)?
    ) async throws -> SyncResult {
        let local = expandedPath(localPath)
        try FileManager.default.createDirectory(
            atPath: local,
            withIntermediateDirectories: true
        )

        let excludes = workspace.excludeRules
            .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }
            .map { "--exclude=\(terminalShellQuote($0))" }
            .joined(separator: " ")
        let remoteCommand = "cd \(terminalShellQuote(remotePath)) && tar -czf - \(excludes) ."
        let sshCommand = (["ssh"] + sshKeepAliveArguments() + [
            terminalShellQuote(workspace.sshHost),
            terminalShellQuote(remoteCommand)
        ]).joined(separator: " ")
        let pipeline = "mkdir -p \(terminalShellQuote(local)) && \(sshCommand) | tar -xzf - -C \(terminalShellQuote(local))"
        progress?(
            SyncProgressUpdate(
                currentFile: "Creating compressed archive...",
                completedCount: 0,
                output: "Creating compressed archive..."
            )
        )
        let result = try await shell.runStreaming("/bin/sh", ["-lc", pipeline], timeout: syncTimeout) { chunk in
            progress?(
                SyncProgressUpdate(
                    currentFile: "Transferring archive...",
                    completedCount: 0,
                    output: chunk
                )
            )
        }
        let output = result.exitCode == 0
            ? "Compressed download to the empty local target completed.\n\nFuture downloads will use rsync and only transfer changed files."
            : result.combinedOutput

        return SyncResult(
            direction: direction,
            workspaceName: workspaceName,
            localPath: localPath,
            remotePath: remotePath,
            command: pipeline,
            output: output,
            exitCode: result.exitCode,
            addedCount: 0,
            changedCount: 0,
            deletedCount: 0,
            skippedCount: 0,
            sensitiveMatches: []
        )
    }
}

private enum RsyncServiceError: LocalizedError, Sendable {
    case localTargetIsNotDirectory(String)
    case localTargetIsUnreadable(String, String)

    var errorDescription: String? {
        switch self {
        case .localTargetIsNotDirectory(let path):
            return "The local sync target is not a directory: \(path)"
        case .localTargetIsUnreadable(let path, let reason):
            return "The local sync target cannot be read: \(path)\n\(reason)"
        }
    }
}
private extension String {
    var withTrailingSlash: String {
        hasSuffix("/") ? self : self + "/"
    }
}
