import AppKit
import SwiftUI

struct MenuBarView: View {
    @EnvironmentObject private var configStore: ConfigStore
    @EnvironmentObject private var logStore: LogStore
    @Environment(\.openWindow) private var openWindow

    @State private var health: ConnectionHealth = .unknown
    @State private var statusLine = "Not checked"
    @State private var isBusy = false

    private let sshService = SSHService()
    private let rsyncService = RsyncService()
    private let claudeService = ClaudeStatusService()

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            workspacePicker
            Divider()
            statusSection
            Divider()
            syncSection
            Divider()
            claudeSection
            Divider()
            fileSection
            Divider()
            settingsSection
            Divider()
            Button("Quit") {
                NSApplication.shared.terminate(nil)
            }
            .keyboardShortcut("q")
        }
        .frame(width: 300)
        .task {
            await checkStatus()
        }
    }

    private var workspacePicker: some View {
        Menu {
            ForEach(configStore.config.workspaces) { workspace in
                Button(workspace.name) {
                    configStore.select(workspace)
                    statusLine = "Not checked"
                    health = .unknown
                }
            }
        } label: {
            Label(configStore.currentWorkspace?.name ?? "No Workspace", systemImage: "folder")
        }
    }

    private var statusSection: some View {
        Group {
            Label(statusLine, systemImage: health.symbolName)
            Button {
                Task { await checkStatus() }
            } label: {
                Label("Check Connection", systemImage: "arrow.clockwise")
            }
            .disabled(isBusy || configStore.currentWorkspace == nil)
        }
    }

    private var syncSection: some View {
        Group {
            Button {
                Task { await preview(.upload) }
            } label: {
                Label("Preview Upload", systemImage: "arrow.up.doc")
            }
            .disabled(isBusy)

            Button {
                Task { await execute(.upload) }
            } label: {
                Label("Upload to Server", systemImage: "arrow.up.circle")
            }
            .disabled(isBusy)

            Button {
                Task { await preview(.download) }
            } label: {
                Label("Preview Download", systemImage: "arrow.down.doc")
            }
            .disabled(isBusy)

            Button {
                Task { await execute(.download) }
            } label: {
                Label("Download to Local", systemImage: "arrow.down.circle")
            }
            .disabled(isBusy)
        }
    }

    private var claudeSection: some View {
        Group {
            Menu {
                ForEach(configStore.config.workspaces) { workspace in
                    Button(claudeSessionTitle(for: workspace)) {
                        Task { await runClaude(workspace) }
                    }
                    .disabled(isBusy)
                }
            } label: {
                Label("Run Claude Code", systemImage: "terminal")
            }
            .disabled(isBusy || configStore.config.workspaces.isEmpty)

            Button {
                Task { await runClaudeUpdate() }
            } label: {
                Label("Claude Update", systemImage: "arrow.triangle.2.circlepath")
            }
            .disabled(isBusy || configStore.currentWorkspace == nil)

            Button {
                Task { await commandAction("Claude Auth Status", action: { try await claudeService.authStatus(workspace: $0) }) }
            } label: {
                Label("Claude Auth Status", systemImage: "person.crop.circle.badge.checkmark")
            }
            .disabled(isBusy)

            Button {
                Task { await commandAction("Check UK Exit", action: { try await claudeService.ukExitIP(workspace: $0) }) }
            } label: {
                Label("Check UK Exit", systemImage: "network")
            }
            .disabled(isBusy)

            Button {
                Task { await runTerminalAction("Open Remote Terminal", action: { try await sshService.openRemoteTerminal(workspace: $0) }) }
            } label: {
                Label("Open Remote Terminal", systemImage: "rectangle.connected.to.line.below")
            }
            .disabled(isBusy)
        }
    }

    private var fileSection: some View {
        Group {
            Button {
                guard let workspace = configStore.currentWorkspace else { return }
                sshService.openLocalDirectory(workspace: workspace)
                logStore.append(action: "Open Local Directory", workspace: workspace.name, result: "OK")
                showMessage(title: "Open Local Directory Success", text: expandedPath(workspace.localPath))
            } label: {
                Label("Open Local Directory", systemImage: "folder")
            }
            .disabled(configStore.currentWorkspace == nil)

            Button {
                Task { await runTerminalAction("Open Remote Workspace", action: { try await sshService.openWorkspaceTerminal(workspace: $0) }) }
            } label: {
                Label("Open Remote Workspace", systemImage: "terminal")
            }
            .disabled(isBusy)

            Button {
                createLocalDirectory()
            } label: {
                Label("Create Local Directory", systemImage: "folder.badge.plus")
            }
            .disabled(configStore.currentWorkspace == nil)

            Button {
                Task { await createRemoteDirectory() }
            } label: {
                Label("Create Remote Directory", systemImage: "externaldrive.badge.plus")
            }
            .disabled(isBusy || configStore.currentWorkspace == nil)
        }
    }

    private var settingsSection: some View {
        Group {
            Button {
                showWindow(id: "workspace-settings")
            } label: {
                Label("Workspace Management", systemImage: "slider.horizontal.3")
            }

            Button {
                showWindow(id: "logs")
            } label: {
                Label("View Logs", systemImage: "list.bullet.rectangle")
            }
        }
    }

    private func checkStatus() async {
        guard let workspace = configStore.currentWorkspace else { return }
        isBusy = true
        statusLine = "Checking..."
        let status = await claudeService.check(workspace: workspace)
        health = status.health
        statusLine = status.health.label
        logStore.append(
            action: "Check Status",
            workspace: workspace.name,
            result: status.sshOK ? "Success" : "Failed",
            details: statusDetails(status)
        )
        showMessage(
            title: status.health == .healthy ? "Connection Ready" : "Connection Needs Attention",
            text: statusDetails(status)
        )
        isBusy = false
    }

    private func statusDetails(_ status: ClaudeStatus) -> String {
        [
            "SSH Connection: \(status.sshOK ? "Connected" : "Unavailable")",
            "Remote Folder: \(status.remoteDirectoryExists ? "Ready" : "Missing")",
            "Claude Account: \(claudeAuthSummary(status.authOutput))",
            "UK Exit IP: \(status.ukExitIP.isEmpty ? "Unavailable" : status.ukExitIP)"
        ].joined(separator: "\n")
    }

    private func claudeAuthSummary(_ output: String) -> String {
        guard output.contains(#""loggedIn": true"#) else {
            if output.contains(#""loggedIn": false"#) {
                return "Not logged in"
            }
            return "Unavailable"
        }

        guard let data = output.data(using: .utf8),
              let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else {
            return "Logged in"
        }

        if let subscription = json["subscriptionType"] as? String, !subscription.isEmpty {
            return "Logged in (\(subscription.capitalized))"
        }

        return "Logged in"
    }

    private func preview(_ direction: SyncDirection) async {
        guard let workspace = configStore.currentWorkspace else { return }
        guard let selection = await selectSyncTarget(direction, workspace: workspace) else { return }
        isBusy = true
        do {
            let result = try await rsyncService.preview(
                direction: direction,
                workspace: workspace,
                localPath: selection.localPath,
                remotePath: selection.remotePath,
                workspaceName: selection.label
            )
            configStore.lastSyncPreview = result
            logStore.append(action: "Preview \(direction.title)", workspace: selection.label, result: result.isSuccess ? "OK" : "Failed", details: selection.details(result.output))
            showWindow(id: "sync-preview")
            if !result.isSuccess {
                showMessage(title: "Preview \(direction.title) Failed", text: result.output)
            }
        } catch {
            logStore.append(action: "Preview \(direction.title)", workspace: selection.label, result: "Failed", details: error.localizedDescription)
            showMessage(title: "Preview \(direction.title) Failed", text: error.localizedDescription)
        }
        isBusy = false
    }

    private func execute(_ direction: SyncDirection) async {
        guard let workspace = configStore.currentWorkspace else { return }
        guard let selection = await selectSyncTarget(direction, workspace: workspace) else { return }
        guard confirmSync(direction, selection: selection, workspace: workspace) else { return }
        isBusy = true
        do {
            let previewResult = try await rsyncService.preview(
                direction: direction,
                workspace: workspace,
                localPath: selection.localPath,
                remotePath: selection.remotePath,
                workspaceName: selection.label
            )
            if !previewResult.sensitiveMatches.isEmpty {
                configStore.lastSyncPreview = previewResult
                logStore.append(action: direction.title, workspace: selection.label, result: "Blocked", details: selection.details("Sensitive files require manual review.\n\(previewResult.output)"))
                showWindow(id: "sync-preview")
                showMessage(title: "\(direction.title) Blocked", text: "Sensitive files require manual review.")
                isBusy = false
                return
            }

            let totalCount = max(progressTotal(for: previewResult), 1)
            configStore.currentSyncProgress = SyncProgress(
                direction: direction,
                workspaceName: selection.label,
                currentFile: "Preparing sync...",
                completedCount: 0,
                totalCount: totalCount,
                outputTail: previewResult.output,
                isRunning: true,
                isSuccess: nil
            )
            showWindow(id: "sync-preview")

            let result = try await rsyncService.execute(
                direction: direction,
                workspace: workspace,
                localPath: selection.localPath,
                remotePath: selection.remotePath,
                workspaceName: selection.label,
                expectedCount: totalCount
            ) { update in
                Task { @MainActor in
                    updateSyncProgress(update, totalCount: totalCount)
                }
            }
            configStore.lastSyncPreview = result
            finishSyncProgress(result, totalCount: totalCount)
            logStore.append(action: direction.title, workspace: selection.label, result: result.isSuccess ? "OK" : "Failed", details: selection.details(result.output))
            showWindow(id: "sync-preview")
            if !result.isSuccess {
                showMessage(title: "\(direction.title) Failed", text: result.output)
            }
        } catch {
            failSyncProgress(direction: direction, workspaceName: selection.label, error: error)
            logStore.append(action: direction.title, workspace: selection.label, result: "Failed", details: error.localizedDescription)
            showMessage(title: "\(direction.title) Failed", text: error.localizedDescription)
        }
        isBusy = false
    }

    private func commandAction(_ title: String, action: @escaping (Workspace) async throws -> CommandResult) async {
        guard let workspace = configStore.currentWorkspace else { return }
        isBusy = true
        do {
            let result = try await action(workspace)
            let displayResult = commandResultLabel(title: title, result: result)
            logStore.append(action: title, workspace: workspace.name, result: displayResult, details: result.combinedOutput)
            statusLine = result.combinedOutput.isEmpty ? "Done" : result.combinedOutput
            showMessage(
                title: commandMessageTitle(title: title, result: result),
                text: result.combinedOutput.isEmpty ? workspace.name : result.combinedOutput
            )
        } catch {
            logStore.append(action: title, workspace: workspace.name, result: "Failed", details: error.localizedDescription)
            showMessage(title: "\(title) Failed", text: error.localizedDescription)
        }
        isBusy = false
    }

    private func runTerminalAction(_ title: String, action: @escaping (Workspace) async throws -> CommandResult) async {
        guard let workspace = configStore.currentWorkspace else { return }
        isBusy = true
        do {
            let result = try await action(workspace)
            logStore.append(action: title, workspace: workspace.name, result: result.exitCode == 0 ? "OK" : "Failed", details: result.combinedOutput)
            if result.exitCode == 0 {
                showMessage(title: "\(title) Success", text: title == "Run Claude Code" ? "cmux opened." : "Terminal opened.")
            } else {
                showMessage(title: "\(title) Failed", text: result.combinedOutput)
            }
        } catch {
            logStore.append(action: title, workspace: workspace.name, result: "Failed", details: error.localizedDescription)
            showMessage(title: "\(title) Failed", text: error.localizedDescription)
        }
        isBusy = false
    }

    private func commandResultLabel(title: String, result: CommandResult) -> String {
        if title == "Claude Auth Status", result.combinedOutput.contains(#""loggedIn": false"#) {
            return "Not logged in"
        }
        return result.exitCode == 0 ? "OK" : "Failed"
    }

    private func commandMessageTitle(title: String, result: CommandResult) -> String {
        if title == "Claude Auth Status", result.combinedOutput.contains(#""loggedIn": false"#) {
            return "Claude Not Logged In"
        }
        return result.exitCode == 0 ? "\(title) Success" : "\(title) Failed"
    }

    private func runClaude(_ workspace: Workspace) async {
        configStore.select(workspace)
        isBusy = true
        do {
            let result = try await sshService.openClaude(workspace: workspace)
            logStore.append(action: "Run Claude Code", workspace: workspace.name, result: result.exitCode == 0 ? "OK" : "Failed", details: result.combinedOutput)
            if result.exitCode == 0 {
                showMessage(title: "Run Claude Code Success", text: "cmux opened:\n\(claudeSessionTitle(for: workspace))")
            } else {
                showMessage(title: "Run Claude Code Failed", text: result.combinedOutput)
            }
        } catch {
            logStore.append(action: "Run Claude Code", workspace: workspace.name, result: "Failed", details: error.localizedDescription)
            showMessage(title: "Run Claude Code Failed", text: error.localizedDescription)
        }
        isBusy = false
    }

    private func runClaudeUpdate() async {
        guard let workspace = configStore.currentWorkspace else { return }
        guard confirmClaudeUpdate(workspace: workspace) else { return }

        isBusy = true
        do {
            let result = try await sshService.openClaudeUpdate(workspace: workspace)
            logStore.append(action: "Claude Update", workspace: workspace.name, result: result.exitCode == 0 ? "OK" : "Failed", details: result.combinedOutput)
            if result.exitCode == 0 {
                showMessage(title: "Claude Update Started", text: "Terminal opened. Watch the Docker build output there.")
            } else {
                showMessage(title: "Claude Update Failed", text: result.combinedOutput)
            }
        } catch {
            logStore.append(action: "Claude Update", workspace: workspace.name, result: "Failed", details: error.localizedDescription)
            showMessage(title: "Claude Update Failed", text: error.localizedDescription)
        }
        isBusy = false
    }

    private func confirmClaudeUpdate(workspace: Workspace) -> Bool {
        NSApp.activate(ignoringOtherApps: true)
        let alert = NSAlert()
        alert.messageText = "Claude Update"
        alert.informativeText = """
        This will rebuild the remote Claude Code Docker image on:
        \(workspace.sshHost)

        Command:
        sudo docker build --no-cache -t claude-code-uk:latest /srv/example-runtime/docker
        """
        alert.addButton(withTitle: "Start Update")
        alert.addButton(withTitle: "Cancel")
        return alert.runModal() == .alertFirstButtonReturn
    }

    private func claudeSessionTitle(for workspace: Workspace) -> String {
        let cmuxName = workspace.cmuxWorkspaceName.trimmingCharacters(in: .whitespacesAndNewlines)
        let sessionID = workspace.remoteSessionID.trimmingCharacters(in: .whitespacesAndNewlines)
        let title = cmuxName.isEmpty ? workspace.name : cmuxName

        if sessionID.isEmpty {
            return title
        }
        return "\(title)  [\(sessionID)]"
    }

    private func createLocalDirectory() {
        guard let workspace = configStore.currentWorkspace else { return }
        do {
            try FileManager.default.createDirectory(
                at: URL(fileURLWithPath: expandedPath(workspace.localPath)),
                withIntermediateDirectories: true
            )
            logStore.append(action: "Create Local Directory", workspace: workspace.name, result: "OK")
            showMessage(title: "Create Local Directory Success", text: expandedPath(workspace.localPath))
        } catch {
            logStore.append(action: "Create Local Directory", workspace: workspace.name, result: "Failed", details: error.localizedDescription)
            showMessage(title: "Create Local Directory Failed", text: error.localizedDescription)
        }
    }

    private func createRemoteDirectory() async {
        guard let workspace = configStore.currentWorkspace else { return }
        isBusy = true
        let shell = ShellCommand()
        do {
            let result = try await shell.run(
                "/usr/bin/ssh",
                sshArguments(
                    host: workspace.sshHost,
                    remoteCommand: "mkdir -p \(terminalShellQuote(workspace.remotePath))"
                ),
                timeout: 20
            )
            logStore.append(action: "Create Remote Directory", workspace: workspace.name, result: result.exitCode == 0 ? "OK" : "Failed", details: result.combinedOutput)
            showMessage(
                title: result.exitCode == 0 ? "Create Remote Directory Success" : "Create Remote Directory Failed",
                text: result.combinedOutput.isEmpty ? workspace.remotePath : result.combinedOutput
            )
        } catch {
            logStore.append(action: "Create Remote Directory", workspace: workspace.name, result: "Failed", details: error.localizedDescription)
            showMessage(title: "Create Remote Directory Failed", text: error.localizedDescription)
        }
        isBusy = false
    }

    private func selectSyncTarget(_ direction: SyncDirection, workspace: Workspace) async -> SyncSelection? {
        switch direction {
        case .upload:
            guard let localURL = pickLocalFolder(
                title: "Select Local Folder to Upload",
                initialDirectory: URL(fileURLWithPath: expandedPath(workspace.localPath))
            ) else {
                return nil
            }
            let folderName = localURL.lastPathComponent
            return SyncSelection(
                label: "\(workspace.name)/\(folderName)",
                localPath: localURL.path,
                remotePath: workspace.remotePath.appendingPathComponent(folderName),
                remoteDisplayPath: "\(workspace.sshHost):\(workspace.remotePath.appendingPathComponent(folderName))"
            )
        case .download:
            do {
                isBusy = true
                let directories = try await remoteProjectDirectories(workspace: workspace)
                isBusy = false
                guard !directories.isEmpty else {
                    showMessage(title: "No Remote Project Folders", text: "No folders were found under:\n\(workspace.sshHost):\(workspace.remotePath)")
                    return nil
                }
                guard let remoteFolderName = chooseRemoteDirectory(directories, workspace: workspace) else {
                    return nil
                }
                guard let localParentURL = pickLocalFolder(
                    title: "Select Local Destination Folder",
                    initialDirectory: URL(fileURLWithPath: expandedPath(workspace.localPath))
                ) else {
                    return nil
                }
                let localURL = localParentURL.appendingPathComponent(remoteFolderName, isDirectory: true)
                let remotePath = workspace.remotePath.appendingPathComponent(remoteFolderName)
                return SyncSelection(
                    label: "\(workspace.name)/\(remoteFolderName)",
                    localPath: localURL.path,
                    remotePath: remotePath,
                    remoteDisplayPath: "\(workspace.sshHost):\(remotePath)"
                )
            } catch {
                isBusy = false
                showMessage(title: "Load Remote Folders Failed", text: error.localizedDescription)
                return nil
            }
        }
    }

    private func pickLocalFolder(title: String, initialDirectory: URL?) -> URL? {
        NSApp.activate(ignoringOtherApps: true)
        let panel = NSOpenPanel()
        panel.title = title
        panel.prompt = "Choose"
        panel.canChooseFiles = false
        panel.canChooseDirectories = true
        panel.allowsMultipleSelection = false
        panel.canCreateDirectories = true
        if let initialDirectory, FileManager.default.fileExists(atPath: initialDirectory.path) {
            panel.directoryURL = initialDirectory
        }
        return panel.runModal() == .OK ? panel.url : nil
    }

    private func remoteProjectDirectories(workspace: Workspace) async throws -> [String] {
        let shell = ShellCommand()
        let command = "find \(terminalShellQuote(workspace.remotePath)) -mindepth 1 -maxdepth 1 -type d -exec basename {} \\; | sort"
        let result = try await shell.run(
            "/usr/bin/ssh",
            sshArguments(host: workspace.sshHost, remoteCommand: command),
            timeout: 20
        )
        guard result.exitCode == 0 else {
            throw ShellCommandError.launchFailed(result.combinedOutput.isEmpty ? result.displayCommand : result.combinedOutput)
        }
        return result.output
            .split(separator: "\n")
            .map(String.init)
            .filter { !$0.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }
    }

    private func chooseRemoteDirectory(_ directories: [String], workspace: Workspace) -> String? {
        NSApp.activate(ignoringOtherApps: true)
        let popup = NSPopUpButton(frame: NSRect(x: 0, y: 0, width: 420, height: 26), pullsDown: false)
        popup.addItems(withTitles: directories)

        let alert = NSAlert()
        alert.messageText = "Select Remote Folder to Download"
        alert.informativeText = "\(workspace.sshHost):\(workspace.remotePath)"
        alert.accessoryView = popup
        alert.addButton(withTitle: "Choose")
        alert.addButton(withTitle: "Cancel")

        guard alert.runModal() == .alertFirstButtonReturn else { return nil }
        return popup.titleOfSelectedItem
    }

    private func showMessage(title: String, text: String) {
        NSApp.activate(ignoringOtherApps: true)
        let alert = NSAlert()
        alert.messageText = title
        if needsScrollableMessage(text) {
            alert.informativeText = "The details are long. Review them in the scrollable box below, or open Logs later."
            alert.accessoryView = scrollableMessageView(text)
        } else {
            alert.informativeText = text
        }
        alert.addButton(withTitle: "OK")
        alert.runModal()
    }

    private func needsScrollableMessage(_ text: String) -> Bool {
        text.count > 700 || text.filter { $0 == "\n" }.count > 10
    }

    private func scrollableMessageView(_ text: String) -> NSView {
        let scrollView = NSScrollView(frame: NSRect(x: 0, y: 0, width: 640, height: 260))
        scrollView.borderType = .bezelBorder
        scrollView.hasVerticalScroller = true
        scrollView.hasHorizontalScroller = false
        scrollView.autohidesScrollers = false

        let textView = NSTextView(frame: scrollView.bounds)
        textView.isEditable = false
        textView.isSelectable = true
        textView.drawsBackground = false
        textView.font = .monospacedSystemFont(ofSize: 12, weight: .regular)
        textView.textContainerInset = NSSize(width: 8, height: 8)
        textView.textContainer?.widthTracksTextView = true
        textView.autoresizingMask = [.width]
        textView.string = text

        scrollView.documentView = textView
        return scrollView
    }

    private func syncSuccessMessage(_ selection: SyncSelection) -> String {
        """
        Sync completed.

        \(selection.summary)

        Detailed changes are available in Sync Preview and Logs.
        """
    }

    private func progressTotal(for result: SyncResult) -> Int {
        result.addedCount + result.changedCount + result.deletedCount + result.skippedCount
    }

    @MainActor
    private func updateSyncProgress(_ update: SyncProgressUpdate, totalCount: Int) {
        guard var progress = configStore.currentSyncProgress else { return }
        guard progress.isRunning, progress.isSuccess == nil else { return }
        progress.currentFile = update.currentFile
        progress.completedCount = min(max(update.completedCount, progress.completedCount), totalCount)
        progress.outputTail = update.output
        progress.isRunning = true
        progress.isSuccess = nil
        configStore.currentSyncProgress = progress
    }

    @MainActor
    private func finishSyncProgress(_ result: SyncResult, totalCount: Int) {
        guard var progress = configStore.currentSyncProgress else { return }
        progress.currentFile = result.isSuccess ? "Completed" : "Failed"
        progress.completedCount = result.isSuccess ? totalCount : progress.completedCount
        progress.outputTail = result.output
        progress.isRunning = false
        progress.isSuccess = result.isSuccess
        configStore.currentSyncProgress = progress
    }

    @MainActor
    private func failSyncProgress(direction: SyncDirection, workspaceName: String, error: Error) {
        let existing = configStore.currentSyncProgress
        configStore.currentSyncProgress = SyncProgress(
            direction: direction,
            workspaceName: workspaceName,
            currentFile: "Failed",
            completedCount: existing?.completedCount ?? 0,
            totalCount: max(existing?.totalCount ?? 1, 1),
            outputTail: error.localizedDescription,
            isRunning: false,
            isSuccess: false
        )
    }

    private func showWindow(id: String) {
        NSApp.activate(ignoringOtherApps: true)
        openWindow(id: id)
    }

    private func confirmSync(_ direction: SyncDirection, selection: SyncSelection, workspace: Workspace) -> Bool {
        NSApp.activate(ignoringOtherApps: true)
        let alert = NSAlert()
        alert.messageText = "\(direction.title) Selected Folder?"
        switch direction {
        case .upload:
            alert.informativeText = """
            This will upload:
            \(selection.localPath.withTrailingSlash)

            To:
            \(selection.remoteDisplayPath.withTrailingSlash)
            """
        case .download:
            alert.informativeText = """
            This will download:
            \(selection.remoteDisplayPath.withTrailingSlash)

            To:
            \(selection.localPath.withTrailingSlash)
            """
        }
        alert.addButton(withTitle: "Continue")
        alert.addButton(withTitle: "Cancel")
        return alert.runModal() == .alertFirstButtonReturn
    }
}

private struct SyncSelection {
    let label: String
    let localPath: String
    let remotePath: String
    let remoteDisplayPath: String

    var summary: String {
        """
        Local:
        \(localPath.withTrailingSlash)

        Remote:
        \(remoteDisplayPath.withTrailingSlash)
        """
    }

    func details(_ output: String) -> String {
        [summary, output]
            .filter { !$0.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }
            .joined(separator: "\n\n")
    }
}

private extension String {
    var withTrailingSlash: String {
        hasSuffix("/") ? self : self + "/"
    }

    func appendingPathComponent(_ component: String) -> String {
        (self as NSString).appendingPathComponent(component)
    }
}
