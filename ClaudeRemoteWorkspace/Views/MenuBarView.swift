import AppKit
import SwiftUI

struct MenuBarView: View {
    @EnvironmentObject private var configStore: ConfigStore
    @EnvironmentObject private var logStore: LogStore
    @Environment(\.openWindow) private var openWindow

    @State private var health: ConnectionHealth = .unknown
    @State private var statusLine = "Not checked"
    @State private var activityLine: String?
    @State private var isBusy = false
    @State private var remoteWatchTask: Task<Void, Never>?
    @State private var lastRemoteChangeSignature = ""
    @State private var pendingRemoteChangeSignature = ""
    @State private var pendingRemoteChangeFirstSeen: Date?
    @State private var lastRemoteNotificationDate: Date?

    private let sshService = SSHService()
    private let rsyncService = RsyncService()
    private let claudeService = ClaudeStatusService()
    private let remoteChangeStableSeconds: TimeInterval = 120
    private let remoteNotificationCooldownSeconds: TimeInterval = 600

    var body: some View {
        Group {
            workspacePicker
            statusSection
            Divider()
            claudeLauncher
            syncSection
            Divider()
            fileSection
            claudeTools
            Divider()
            settingsSection
            Divider()
            Button("Quit ServerSync") {
                NSApplication.shared.terminate(nil)
            }
            .keyboardShortcut("q")
        }
        .task {
            await NotificationService.shared.configure()
            await checkStatus(showResult: false)
            restartRemoteWatch()
        }
        .onReceive(NotificationCenter.default.publisher(for: .remoteChangeReviewRequested)) { _ in
            configStore.setRemoteChangeBadgeCount(0)
            showWindow(id: "sync-preview")
        }
        .onReceive(NotificationCenter.default.publisher(for: .remoteChangeDownloadRequested)) { _ in
            Task { await executePreparedDownloadFromNotification() }
        }
    }

    private var workspacePicker: some View {
        Menu {
            ForEach(configStore.config.workspaces) { workspace in
                Button {
                    configStore.select(workspace)
                    statusLine = "Not checked"
                    health = .unknown
                    activityLine = nil
                } label: {
                    if workspace.id == configStore.currentWorkspace?.id {
                        Label(workspace.name, systemImage: "checkmark")
                    } else {
                        Text(workspace.name)
                    }
                }
            }
        } label: {
            Label(configStore.currentWorkspace?.name ?? "No Workspace", systemImage: "folder.fill")
        }
    }

    private var statusSection: some View {
        Group {
            Label("Connection: \(isBusy ? "Working..." : statusLine)", systemImage: health.symbolName)
                .disabled(true)

            if let activityLine {
                Label(activityLine, systemImage: "checkmark")
                    .disabled(true)
            }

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
                Task { await execute(.download) }
            } label: {
                Label("Download to Local", systemImage: "arrow.down.circle")
            }
            .disabled(isBusy)

            Button {
                Task { await execute(.upload) }
            } label: {
                Label("Upload to Server", systemImage: "arrow.up.circle")
            }
            .disabled(isBusy)

            Menu {
                Button {
                    Task { await preview(.download) }
                } label: {
                    Label("Preview Download", systemImage: "arrow.down.doc")
                }
                .disabled(isBusy)

                Button {
                    Task { await preview(.upload) }
                } label: {
                    Label("Preview Upload", systemImage: "arrow.up.doc")
                }
                .disabled(isBusy)

                Divider()

                Button {
                    Task { await checkRemoteChanges(showNoChanges: true) }
                } label: {
                    Label("Check Remote Changes", systemImage: "bell.badge")
                }
                .disabled(isBusy || configStore.currentWorkspace == nil)

                Toggle(isOn: Binding(
                    get: { configStore.config.remoteWatchEnabled },
                    set: { enabled in
                        configStore.setRemoteWatchEnabled(enabled)
                        restartRemoteWatch()
                    }
                )) {
                    Label("Watch Remote Changes", systemImage: "bell")
                }
            } label: {
                Label("Sync Options", systemImage: "arrow.triangle.2.circlepath")
            }
        }
    }

    private var claudeLauncher: some View {
        Menu {
            ForEach(configStore.config.workspaces) { workspace in
                Button {
                    Task { await runClaude(workspace) }
                } label: {
                    if workspace.id == configStore.currentWorkspace?.id {
                        Label(claudeSessionTitle(for: workspace), systemImage: "checkmark")
                    } else {
                        Text(claudeSessionTitle(for: workspace))
                    }
                }
                .disabled(isBusy)
            }
        } label: {
            Label("Run Claude Code", systemImage: "terminal")
        }
        .disabled(isBusy || configStore.config.workspaces.isEmpty)
    }

    private var claudeTools: some View {
        Menu {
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

            Divider()

            Button {
                Task { await runClaudeUpdate() }
            } label: {
                Label("Claude Update", systemImage: "arrow.triangle.2.circlepath")
            }
            .disabled(isBusy || configStore.currentWorkspace == nil)
        } label: {
            Label("Claude Tools", systemImage: "wrench.and.screwdriver")
        }
    }

    private var fileSection: some View {
        Menu {
            Button {
                guard let workspace = configStore.currentWorkspace else { return }
                sshService.openLocalDirectory(workspace: workspace)
                logStore.append(action: "Open Local Directory", workspace: workspace.name, result: "OK")
                activityLine = "Opened local folder"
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
                Task { await runTerminalAction("Open Remote Terminal", action: { try await sshService.openRemoteTerminal(workspace: $0) }) }
            } label: {
                Label("Open Remote Terminal", systemImage: "rectangle.connected.to.line.below")
            }
            .disabled(isBusy)

            Divider()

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
        } label: {
            Label("Open & Folders", systemImage: "folder")
        }
    }

    private var settingsSection: some View {
        Group {
            Button {
                showWindow(id: "workspace-settings")
            } label: {
                Label("Workspace Management", systemImage: "gearshape")
            }

            Button {
                showWindow(id: "logs")
            } label: {
                Label("View Logs", systemImage: "list.bullet.rectangle")
            }
        }
    }

    private func checkStatus(showResult: Bool = true) async {
        guard let workspace = configStore.currentWorkspace else { return }
        isBusy = true
        activityLine = nil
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
        if showResult {
            showMessage(
                title: status.health == .healthy ? "Connection Ready" : "Connection Needs Attention",
                text: connectionMessage(status, workspace: workspace)
            )
        }
        isBusy = false
    }

    private func connectionMessage(_ status: ClaudeStatus, workspace: Workspace) -> String {
        if status.health == .healthy {
            let exit = status.ukExitIP.trimmingCharacters(in: .whitespacesAndNewlines)
            return exit.isEmpty
                ? "\(workspace.name) is ready."
                : "\(workspace.name) is ready. UK exit: \(exit)"
        }

        var issues: [String] = []
        if !status.sshOK { issues.append("SSH is unavailable.") }
        if status.sshOK, !status.remoteDirectoryExists { issues.append("The remote folder is missing.") }
        if status.sshOK, !status.authOutput.contains(#""loggedIn": true"#) { issues.append("Claude is not signed in.") }
        if status.sshOK, status.ukExitIP.isEmpty { issues.append("The UK exit could not be verified.") }
        return issues.isEmpty ? "Open Logs for connection details." : issues.joined(separator: " ")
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
        guard confirmSync(direction, selection: selection) else { return }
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

            try await runPreparedSync(
                previewResult,
                direction: direction,
                workspace: workspace,
                selection: selection,
                actionName: direction.title
            )
        } catch {
            failSyncProgress(direction: direction, workspaceName: selection.label, error: error)
            logStore.append(action: direction.title, workspace: selection.label, result: "Failed", details: error.localizedDescription)
            showMessage(title: "\(direction.title) Failed", text: error.localizedDescription)
        }
        isBusy = false
    }

    private func runPreparedSync(
        _ previewResult: SyncResult,
        direction: SyncDirection,
        workspace: Workspace,
        selection: SyncSelection,
        actionName: String
    ) async throws {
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

        let executionResult = try await rsyncService.execute(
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
        let result = executionResult.fillingEmptyExecutionOutput(from: previewResult)
        configStore.lastSyncPreview = result
        finishSyncProgress(result, totalCount: totalCount)
        if direction == .download, result.isSuccess {
            resetRemoteChangeState()
        }
        logStore.append(action: actionName, workspace: selection.label, result: result.isSuccess ? "OK" : "Failed", details: selection.details(result.output))
        showWindow(id: "sync-preview")
        if !result.isSuccess {
            showMessage(title: "\(direction.title) Failed", text: result.output)
        }
    }

    private func executePreparedDownloadFromNotification() async {
        guard let workspace = configStore.currentWorkspace else { return }
        guard let previewResult = configStore.lastSyncPreview, previewResult.direction == .download else {
            await checkRemoteChanges(showNoChanges: false)
            return
        }

        let selection = SyncSelection(
            label: previewResult.workspaceName,
            localPath: previewResult.localPath,
            remotePath: previewResult.remotePath,
            remoteDisplayPath: "\(workspace.sshHost):\(previewResult.remotePath)"
        )

        guard progressTotal(for: previewResult) > 0 else {
            resetRemoteChangeState()
            showWindow(id: "sync-preview")
            return
        }

        guard previewResult.sensitiveMatches.isEmpty else {
            showWindow(id: "sync-preview")
            showMessage(title: "Download Blocked", text: "Sensitive files require manual review.")
            return
        }

        isBusy = true
        do {
            try await runPreparedSync(
                previewResult,
                direction: .download,
                workspace: workspace,
                selection: selection,
                actionName: "Notification Download"
            )
        } catch {
            failSyncProgress(direction: .download, workspaceName: selection.label, error: error)
            logStore.append(action: "Notification Download", workspace: selection.label, result: "Failed", details: error.localizedDescription)
            showMessage(title: "Download Failed", text: error.localizedDescription)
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
            activityLine = commandActivity(title: title, result: result)
            showMessage(
                title: commandMessageTitle(title: title, result: result),
                text: commandMessageText(title: title, result: result, workspace: workspace)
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
                activityLine = title == "Run Claude Code" ? "Claude opened in cmux" : "Terminal opened"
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
        if title == "Claude Auth Status", result.exitCode == 0 {
            return "Claude Account"
        }
        if title == "Check UK Exit", result.exitCode == 0 {
            return "UK Exit Confirmed"
        }
        return result.exitCode == 0 ? "\(title) Success" : "\(title) Failed"
    }

    private func commandMessageText(title: String, result: CommandResult, workspace: Workspace) -> String {
        if title == "Claude Auth Status" {
            return claudeAuthSummary(result.combinedOutput)
        }
        if title == "Check UK Exit" {
            let exit = result.combinedOutput.trimmingCharacters(in: .whitespacesAndNewlines)
            return exit.isEmpty ? "The exit address is unavailable." : "Traffic exits through \(exit)."
        }
        return result.combinedOutput.isEmpty ? workspace.name : result.combinedOutput
    }

    private func commandActivity(title: String, result: CommandResult) -> String {
        if title == "Claude Auth Status" {
            return claudeAuthSummary(result.combinedOutput)
        }
        if title == "Check UK Exit", result.exitCode == 0 {
            return "UK exit verified"
        }
        return result.exitCode == 0 ? "\(title) completed" : "\(title) failed"
    }

    private func runClaude(_ workspace: Workspace) async {
        configStore.select(workspace)
        isBusy = true
        do {
            let result = try await sshService.openClaude(workspace: workspace)
            logStore.append(action: "Run Claude Code", workspace: workspace.name, result: result.exitCode == 0 ? "OK" : "Failed", details: result.combinedOutput)
            if result.exitCode == 0 {
                activityLine = "Claude opened in cmux"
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
                activityLine = "Claude update opened in Terminal"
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
        alert.informativeText = "Open Terminal and rebuild the Claude Code image on \(workspace.sshHost). Running sessions will not be restarted."
        alert.addButton(withTitle: "Open Terminal")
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
            activityLine = "Local folder is ready"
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
            if result.exitCode == 0 {
                activityLine = "Remote folder is ready"
            } else {
                showMessage(title: "Create Remote Directory Failed", text: result.combinedOutput)
            }
        } catch {
            logStore.append(action: "Create Remote Directory", workspace: workspace.name, result: "Failed", details: error.localizedDescription)
            showMessage(title: "Create Remote Directory Failed", text: error.localizedDescription)
        }
        isBusy = false
    }

    private func checkRemoteChanges(showNoChanges: Bool) async {
        guard let workspace = configStore.currentWorkspace else { return }
        guard let selection = rememberedSelection(.download, workspace: workspace) else {
            if showNoChanges {
                showMessage(title: "No Saved Download Target", text: "Run Download to Local once and choose the remote/local folders. ServerSync will remember that pair for future checks.")
            }
            return
        }

        do {
            let result = try await rsyncService.preview(
                direction: .download,
                workspace: workspace,
                localPath: selection.localPath,
                remotePath: selection.remotePath,
                workspaceName: selection.label
            )
            configStore.lastSyncPreview = result
            configStore.currentSyncProgress = nil
            let total = progressTotal(for: result)
            let signature = remoteChangeSignature(for: result)

            if result.isSuccess, total > 0 {
                configStore.setRemoteChangeBadgeCount(total)
                logStore.append(action: "Watch Remote Changes", workspace: selection.label, result: "Changes", details: selection.details(result.output))
                if shouldNotifyRemoteChanges(signature: signature) {
                    lastRemoteChangeSignature = signature
                    NotificationService.shared.notifyRemoteChanges(
                        workspaceName: selection.label,
                        added: result.addedCount,
                        changed: result.changedCount + result.skippedCount,
                        deleted: result.deletedCount
                    )
                }
            } else {
                if result.isSuccess {
                    resetRemoteChangeState()
                }
                if showNoChanges {
                    logStore.append(action: "Watch Remote Changes", workspace: selection.label, result: result.isSuccess ? "No changes" : "Failed", details: selection.details(result.output))
                    showWindow(id: "sync-preview")
                    if result.isSuccess {
                        activityLine = "Local copy is up to date"
                    } else {
                        showMessage(title: "Remote Check Failed", text: result.output)
                    }
                }
            }
        } catch {
            logStore.append(action: "Watch Remote Changes", workspace: selection.label, result: "Failed", details: error.localizedDescription)
            if showNoChanges {
                showMessage(title: "Remote Check Failed", text: error.localizedDescription)
            } else {
                NotificationService.shared.notifyRemoteCheckFailed(workspaceName: selection.label, message: error.localizedDescription)
            }
        }
    }

    private func shouldNotifyRemoteChanges(signature: String) -> Bool {
        let now = Date()
        if signature != pendingRemoteChangeSignature {
            pendingRemoteChangeSignature = signature
            pendingRemoteChangeFirstSeen = now
            return false
        }

        let firstSeen = pendingRemoteChangeFirstSeen ?? now
        pendingRemoteChangeFirstSeen = firstSeen
        guard now.timeIntervalSince(firstSeen) >= remoteChangeStableSeconds else {
            return false
        }

        if let lastRemoteNotificationDate,
           now.timeIntervalSince(lastRemoteNotificationDate) < remoteNotificationCooldownSeconds {
            return false
        }

        guard signature != lastRemoteChangeSignature else {
            return false
        }

        lastRemoteNotificationDate = now
        return true
    }

    private func resetRemoteChangeState() {
        configStore.setRemoteChangeBadgeCount(0)
        lastRemoteChangeSignature = ""
        pendingRemoteChangeSignature = ""
        pendingRemoteChangeFirstSeen = nil
        lastRemoteNotificationDate = nil
    }

    private func restartRemoteWatch() {
        remoteWatchTask?.cancel()
        remoteWatchTask = nil

        guard configStore.config.remoteWatchEnabled else { return }
        remoteWatchTask = Task {
            while !Task.isCancelled {
                await checkRemoteChanges(showNoChanges: false)
                let interval = max(configStore.config.remoteWatchIntervalSeconds, 30)
                try? await Task.sleep(nanoseconds: UInt64(interval) * 1_000_000_000)
            }
        }
    }

    private func remoteChangeSignature(for result: SyncResult) -> String {
        [
            result.workspaceName,
            result.localPath,
            result.remotePath,
            result.output
        ].joined(separator: "\n")
    }

    private func selectSyncTarget(_ direction: SyncDirection, workspace: Workspace) async -> SyncSelection? {
        if let remembered = rememberedSelection(direction, workspace: workspace) {
            switch chooseRememberedSelection(direction, selection: remembered) {
            case .useLast:
                return remembered
            case .chooseOther:
                break
            case .cancel:
                return nil
            }
        }

        switch direction {
        case .upload:
            guard let localURL = pickLocalFolder(
                title: "Select Local Folder to Upload",
                initialDirectory: URL(fileURLWithPath: expandedPath(workspace.localPath))
            ) else {
                return nil
            }
            let folderName = localURL.lastPathComponent
            let selection = SyncSelection(
                label: "\(workspace.name)/\(folderName)",
                localPath: localURL.path,
                remotePath: workspace.remotePath.appendingPathComponent(folderName),
                remoteDisplayPath: "\(workspace.sshHost):\(workspace.remotePath.appendingPathComponent(folderName))"
            )
            remember(selection, direction: direction, workspace: workspace)
            return selection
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
                guard let selectedLocalURL = pickLocalFolder(
                    title: "Select Local Destination or Existing Project Folder",
                    initialDirectory: URL(fileURLWithPath: expandedPath(workspace.localPath))
                ) else {
                    return nil
                }
                let localURL = downloadDestinationURL(
                    selectedURL: selectedLocalURL,
                    remoteFolderName: remoteFolderName
                )
                let remotePath = workspace.remotePath.appendingPathComponent(remoteFolderName)
                let selection = SyncSelection(
                    label: "\(workspace.name)/\(remoteFolderName)",
                    localPath: localURL.path,
                    remotePath: remotePath,
                    remoteDisplayPath: "\(workspace.sshHost):\(remotePath)"
                )
                remember(selection, direction: direction, workspace: workspace)
                return selection
            } catch {
                isBusy = false
                showMessage(title: "Load Remote Folders Failed", text: error.localizedDescription)
                return nil
            }
        }
    }

    private func remember(_ selection: SyncSelection, direction: SyncDirection, workspace: Workspace) {
        configStore.remember(
            SyncBookmark(
                workspaceID: workspace.id,
                label: selection.label,
                localPath: selection.localPath,
                remotePath: selection.remotePath,
                remoteDisplayPath: selection.remoteDisplayPath
            ),
            direction: direction
        )
    }

    private func rememberedSelection(_ direction: SyncDirection, workspace: Workspace) -> SyncSelection? {
        guard var bookmark = configStore.bookmark(for: direction, workspace: workspace) else { return nil }
        if direction == .download {
            let repaired = repairedDownloadBookmark(bookmark)
            if repaired != bookmark {
                configStore.remember(repaired, direction: direction)
                bookmark = repaired
            }
        }
        return SyncSelection(
            label: bookmark.label,
            localPath: bookmark.localPath,
            remotePath: bookmark.remotePath,
            remoteDisplayPath: bookmark.remoteDisplayPath
        )
    }

    private func downloadDestinationURL(selectedURL: URL, remoteFolderName: String) -> URL {
        let selected = selectedURL.standardizedFileURL
        if selected.lastPathComponent == remoteFolderName {
            return selected
        }
        return selected.appendingPathComponent(remoteFolderName, isDirectory: true)
    }

    private func repairedDownloadBookmark(_ bookmark: SyncBookmark) -> SyncBookmark {
        let remoteFolderName = (bookmark.remotePath as NSString).lastPathComponent
        let localURL = URL(fileURLWithPath: expandedPath(bookmark.localPath)).standardizedFileURL
        let parentURL = localURL.deletingLastPathComponent()

        guard !remoteFolderName.isEmpty,
              localURL.lastPathComponent == remoteFolderName,
              parentURL.lastPathComponent == remoteFolderName else {
            return bookmark
        }

        var isDirectory: ObjCBool = false
        guard FileManager.default.fileExists(atPath: parentURL.path, isDirectory: &isDirectory),
              isDirectory.boolValue else {
            return bookmark
        }

        var repaired = bookmark
        repaired.localPath = parentURL.path
        return repaired
    }

    private enum RememberedSelectionChoice {
        case useLast
        case chooseOther
        case cancel
    }

    private func chooseRememberedSelection(_ direction: SyncDirection, selection: SyncSelection) -> RememberedSelectionChoice {
        NSApp.activate(ignoringOtherApps: true)
        let alert = NSAlert()
        alert.messageText = "Use Last \(direction.title) Target?"
        alert.informativeText = selection.compactSummary(for: direction)
        alert.addButton(withTitle: direction.title)
        alert.addButton(withTitle: "Choose Another...")
        alert.addButton(withTitle: "Cancel")

        switch alert.runModal() {
        case .alertFirstButtonReturn:
            return .useLast
        case .alertSecondButtonReturn:
            return .chooseOther
        default:
            return .cancel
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
        let presentation = compactAlertText(text)
        alert.informativeText = presentation.text
        alert.addButton(withTitle: "OK")
        if presentation.hasMore {
            alert.addButton(withTitle: "View Logs")
        }
        let response = alert.runModal()
        if presentation.hasMore, response == .alertSecondButtonReturn {
            showWindow(id: "logs")
        }
    }

    private func compactAlertText(_ text: String) -> (text: String, hasMore: Bool) {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else {
            return ("Open Logs for details.", false)
        }

        let lines = trimmed
            .split(separator: "\n")
            .map { String($0).trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }
        guard trimmed.count > 320 || lines.count > 4 else {
            return (trimmed, false)
        }

        let summary = lines.prefix(3).joined(separator: " ")
        let shortened = summary.count > 260 ? String(summary.prefix(257)) + "..." : summary
        return (shortened + "\n\nMore details are available in Logs.", true)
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

    private func confirmSync(_ direction: SyncDirection, selection: SyncSelection) -> Bool {
        NSApp.activate(ignoringOtherApps: true)
        let alert = NSAlert()
        alert.messageText = "\(direction.title) This Folder?"
        alert.informativeText = selection.compactSummary(for: direction) + "\n\nThe destination will mirror the source, including deletions."
        alert.alertStyle = .warning
        alert.addButton(withTitle: direction.title)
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

    func compactSummary(for direction: SyncDirection) -> String {
        switch direction {
        case .upload:
            return "From: \(localPath.abbreviatedForAlert)\nTo: \(remoteDisplayPath.abbreviatedForAlert)"
        case .download:
            return "From: \(remoteDisplayPath.abbreviatedForAlert)\nTo: \(localPath.abbreviatedForAlert)"
        }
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

    var abbreviatedForAlert: String {
        guard count > 96 else { return self }
        return String(prefix(38)) + "..." + String(suffix(52))
    }
}
