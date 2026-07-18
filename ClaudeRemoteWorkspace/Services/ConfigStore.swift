import Foundation

@MainActor
final class ConfigStore: ObservableObject {
    @Published var config: AppConfig = .default
    @Published var lastSyncPreview: SyncResult?
    @Published var currentSyncProgress: SyncProgress?

    private let configURL: URL

    init() {
        let support = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("Claude Remote Workspace", isDirectory: true)
        self.configURL = support.appendingPathComponent("config.json")
        load()
    }

    var currentWorkspace: Workspace? {
        if let currentID = config.currentWorkspaceID,
           let workspace = config.workspaces.first(where: { $0.id == currentID }) {
            return workspace
        }
        return config.workspaces.first
    }

    func select(_ workspace: Workspace) {
        config.currentWorkspaceID = workspace.id
        save()
    }

    func upsert(_ workspace: Workspace) {
        if let index = config.workspaces.firstIndex(where: { $0.id == workspace.id }) {
            config.workspaces[index] = workspace
        } else {
            config.workspaces.append(workspace)
        }
        config.currentWorkspaceID = workspace.id
        save()
    }

    func delete(_ workspace: Workspace) {
        config.workspaces.removeAll { $0.id == workspace.id }
        if config.currentWorkspaceID == workspace.id {
            config.currentWorkspaceID = config.workspaces.first?.id
        }
        save()
    }

    func load() {
        do {
            let data = try Data(contentsOf: configURL)
            config = try JSONDecoder().decode(AppConfig.self, from: data)
        } catch {
            config = .default
            save()
        }
    }

    func save() {
        do {
            try FileManager.default.createDirectory(
                at: configURL.deletingLastPathComponent(),
                withIntermediateDirectories: true
            )
            let encoder = JSONEncoder()
            encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
            let data = try encoder.encode(config)
            try data.write(to: configURL, options: .atomic)
        } catch {
            assertionFailure("Failed to save config: \(error)")
        }
    }
}
