import SwiftUI

struct WorkspaceSettingsView: View {
    @EnvironmentObject private var configStore: ConfigStore
    @EnvironmentObject private var logStore: LogStore

    @State private var selectedID: Workspace.ID?
    @State private var draft = Workspace.sample
    @State private var excludeText = Workspace.defaultExcludes.joined(separator: "\n")
    @State private var messageTitle = ""
    @State private var messageText = ""
    @State private var isShowingMessage = false
    @State private var inlineStatus = ""

    private let sshService = SSHService()

    var body: some View {
        NavigationSplitView {
            List(selection: $selectedID) {
                ForEach(configStore.config.workspaces) { workspace in
                    Label(workspace.name, systemImage: "terminal")
                        .tag(workspace.id)
                }
            }
            .safeAreaInset(edge: .bottom) {
                HStack {
                    Button {
                        startNewWorkspace()
                    } label: {
                        Image(systemName: "plus")
                    }
                    .help("Add workspace")

                    Button {
                        deleteSelected()
                    } label: {
                        Image(systemName: "minus")
                    }
                    .help("Delete workspace")
                    .disabled(selectedID == nil)
                }
                .padding(8)
            }
        } detail: {
            VStack(spacing: 0) {
                Form {
                    Section("Connection") {
                        TextField("Name", text: $draft.name)
                        TextField("SSH Host", text: $draft.sshHost)
                    }

                    Section("Folders") {
                        TextField("Local Path", text: $draft.localPath)
                        TextField("Remote Path", text: $draft.remotePath)
                    }

                    Section("Claude Code") {
                        TextField("Command", text: $draft.claudeCommand)
                        TextField("cmux Workspace", text: $draft.cmuxWorkspaceName)
                        TextField("Remote Session ID", text: $draft.remoteSessionID)
                    }

                    Section("Exclude Rules") {
                        TextEditor(text: $excludeText)
                            .font(.system(.body, design: .monospaced))
                            .frame(minHeight: 120)
                    }
                }
                .formStyle(.grouped)

                Divider()
                HStack {
                    if !inlineStatus.isEmpty {
                        Label(inlineStatus, systemImage: "checkmark.circle.fill")
                            .foregroundStyle(.secondary)
                            .lineLimit(1)
                    }

                    Spacer()

                    Button {
                        save()
                    } label: {
                        Label("Save", systemImage: "checkmark")
                    }
                    .keyboardShortcut("s")
                    .buttonStyle(.borderedProminent)

                    Button {
                        Task { await testConnection() }
                    } label: {
                        Label("Test Connection", systemImage: "arrow.clockwise")
                    }

                    Button {
                        createLocalDirectory()
                    } label: {
                        Label("Create Local Directory", systemImage: "folder.badge.plus")
                    }

                    Button {
                        Task { await createRemoteDirectory() }
                    } label: {
                        Label("Create Remote Directory", systemImage: "externaldrive.badge.plus")
                    }
                }
                .padding(12)
            }
        }
        .onAppear {
            selectedID = configStore.currentWorkspace?.id
            loadSelection()
        }
        .onChange(of: selectedID) { _, _ in
            loadSelection()
        }
        .alert(messageTitle, isPresented: $isShowingMessage) {
            Button("OK", role: .cancel) {}
        } message: {
            Text(messageText)
        }
    }

    private func loadSelection() {
        if selectedID == nil {
            selectedID = configStore.currentWorkspace?.id
        }

        guard let selectedID,
              let workspace = configStore.config.workspaces.first(where: { $0.id == selectedID }) else {
            if let first = configStore.config.workspaces.first {
                self.selectedID = first.id
                draft = first
                excludeText = first.excludeRules.joined(separator: "\n")
            }
            return
        }
        draft = workspace
        excludeText = workspace.excludeRules.joined(separator: "\n")
    }

    private func startNewWorkspace() {
        let base = configStore.currentWorkspace ?? Workspace.sample
        let name = uniqueWorkspaceName(base.name)
        let folderName = name
            .lowercased()
            .replacingOccurrences(of: " ", with: "-")
        let workspace = Workspace(
            name: name,
            sshHost: base.sshHost,
            localPath: "~/Claude/\(folderName)",
            remotePath: "/srv/example/\(folderName)",
            claudeCommand: base.claudeCommand,
            cmuxWorkspaceName: "",
            remoteSessionID: "crw-\(folderName)",
            excludeRules: base.excludeRules
        )
        configStore.upsert(workspace)
        selectedID = workspace.id
        draft = workspace
        excludeText = workspace.excludeRules.joined(separator: "\n")
        logStore.append(action: "Add Workspace", workspace: workspace.name, result: "OK")
    }

    private func save() {
        draft.excludeRules = excludeText
            .split(separator: "\n")
            .map { String($0).trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }
        configStore.upsert(draft)
        selectedID = draft.id
        logStore.append(action: "Save Workspace", workspace: draft.name, result: "OK")
        inlineStatus = "Saved"
    }

    private func deleteSelected() {
        guard let selectedID,
              let workspace = configStore.config.workspaces.first(where: { $0.id == selectedID }) else {
            return
        }
        guard configStore.config.workspaces.count > 1 else {
            showMessage(title: "Cannot Delete Workspace", text: "Keep at least one workspace.")
            return
        }
        configStore.delete(workspace)
        self.selectedID = configStore.currentWorkspace?.id
        loadSelection()
        logStore.append(action: "Delete Workspace", workspace: workspace.name, result: "OK")
        inlineStatus = "Deleted \(workspace.name)"
    }

    private func createLocalDirectory() {
        do {
            try FileManager.default.createDirectory(
                at: URL(fileURLWithPath: expandedPath(draft.localPath)),
                withIntermediateDirectories: true
            )
            logStore.append(action: "Create Local Directory", workspace: draft.name, result: "OK")
            inlineStatus = "Local folder is ready"
        } catch {
            logStore.append(action: "Create Local Directory", workspace: draft.name, result: "Failed", details: error.localizedDescription)
            showMessage(title: "Create Local Directory Failed", text: error.localizedDescription)
        }
    }

    private func testConnection() async {
        do {
            let result = try await sshService.checkConnectivity(workspace: draft)
            let ok = result.output == "ok"
            logStore.append(action: "Test Connection", workspace: draft.name, result: ok ? "OK" : "Failed", details: result.combinedOutput)
            inlineStatus = ok ? "Connection ready" : "Connection failed"
            showMessage(title: ok ? "Connection Ready" : "Connection Failed", text: ok ? "\(draft.name) is reachable." : result.combinedOutput)
        } catch {
            logStore.append(action: "Test Connection", workspace: draft.name, result: "Failed", details: error.localizedDescription)
            showMessage(title: "Connection Failed", text: error.localizedDescription)
        }
    }

    private func createRemoteDirectory() async {
        save()
        let shell = ShellCommand()
        do {
            let result = try await shell.run(
                "/usr/bin/ssh",
                sshArguments(
                    host: draft.sshHost,
                    remoteCommand: "mkdir -p \(terminalShellQuote(draft.remotePath))"
                ),
                timeout: 20
            )
            logStore.append(action: "Create Remote Directory", workspace: draft.name, result: result.exitCode == 0 ? "OK" : "Failed", details: result.combinedOutput)
            if result.exitCode == 0 {
                inlineStatus = "Remote folder is ready"
            } else {
                showMessage(title: "Create Remote Directory Failed", text: result.combinedOutput)
            }
        } catch {
            logStore.append(action: "Create Remote Directory", workspace: draft.name, result: "Failed", details: error.localizedDescription)
            showMessage(title: "Create Remote Directory Failed", text: error.localizedDescription)
        }
    }

    private func showMessage(title: String, text: String) {
        messageTitle = title
        messageText = compactMessage(text)
        isShowingMessage = true
    }

    private func compactMessage(_ text: String) -> String {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard trimmed.count > 280 else { return trimmed }
        return String(trimmed.prefix(277)) + "...\n\nFull details are available in Logs."
    }

    private func uniqueWorkspaceName(_ baseName: String) -> String {
        let existingNames = Set(configStore.config.workspaces.map(\.name))
        if !existingNames.contains(baseName) {
            return baseName
        }

        var index = 2
        while existingNames.contains("\(baseName) \(index)") {
            index += 1
        }
        return "\(baseName) \(index)"
    }
}
