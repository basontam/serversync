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

    private let sshService = SSHService()

    var body: some View {
        NavigationSplitView {
            List(selection: $selectedID) {
                ForEach(configStore.config.workspaces) { workspace in
                    Text(workspace.name)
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
            Form {
                TextField("Name", text: $draft.name)
                TextField("SSH Host", text: $draft.sshHost)
                TextField("Local Path", text: $draft.localPath)
                TextField("Remote Path", text: $draft.remotePath)
                TextField("Claude Command", text: $draft.claudeCommand)
                TextField("cmux Workspace Name", text: $draft.cmuxWorkspaceName)
                TextField("Remote Session ID", text: $draft.remoteSessionID)

                VStack(alignment: .leading) {
                    Text("Exclude Rules")
                        .font(.headline)
                    TextEditor(text: $excludeText)
                        .font(.system(.body, design: .monospaced))
                        .frame(minHeight: 140)
                }

                HStack {
                    Button("Save") {
                        save()
                    }
                    .keyboardShortcut("s")

                    Button("Test Connection") {
                        Task { await testConnection() }
                    }

                    Button("Create Local Directory") {
                        createLocalDirectory()
                    }

                    Button("Create Remote Directory") {
                        Task { await createRemoteDirectory() }
                    }
                }
            }
            .padding()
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
        showMessage(title: "Workspace Saved", text: draft.name)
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
        showMessage(title: "Workspace Deleted", text: workspace.name)
    }

    private func createLocalDirectory() {
        do {
            try FileManager.default.createDirectory(
                at: URL(fileURLWithPath: expandedPath(draft.localPath)),
                withIntermediateDirectories: true
            )
            logStore.append(action: "Create Local Directory", workspace: draft.name, result: "OK")
            showMessage(title: "Local Directory Created", text: expandedPath(draft.localPath))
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
            showMessage(title: ok ? "Connection OK" : "Connection Failed", text: result.combinedOutput.isEmpty ? draft.sshHost : result.combinedOutput)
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
            showMessage(
                title: result.exitCode == 0 ? "Remote Directory Created" : "Create Remote Directory Failed",
                text: result.combinedOutput.isEmpty ? draft.remotePath : result.combinedOutput
            )
        } catch {
            logStore.append(action: "Create Remote Directory", workspace: draft.name, result: "Failed", details: error.localizedDescription)
            showMessage(title: "Create Remote Directory Failed", text: error.localizedDescription)
        }
    }

    private func showMessage(title: String, text: String) {
        messageTitle = title
        messageText = text
        isShowingMessage = true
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
