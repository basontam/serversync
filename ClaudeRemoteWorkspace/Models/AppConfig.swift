import Foundation

struct AppConfig: Codable, Equatable {
    var currentWorkspaceID: UUID?
    var workspaces: [Workspace]
    var lastDownloadSelection: SyncBookmark?
    var lastUploadSelection: SyncBookmark?
    var remoteWatchEnabled: Bool
    var remoteWatchIntervalSeconds: Int

    init(
        currentWorkspaceID: UUID?,
        workspaces: [Workspace],
        lastDownloadSelection: SyncBookmark? = nil,
        lastUploadSelection: SyncBookmark? = nil,
        remoteWatchEnabled: Bool = false,
        remoteWatchIntervalSeconds: Int = 120
    ) {
        self.currentWorkspaceID = currentWorkspaceID
        self.workspaces = workspaces
        self.lastDownloadSelection = lastDownloadSelection
        self.lastUploadSelection = lastUploadSelection
        self.remoteWatchEnabled = remoteWatchEnabled
        self.remoteWatchIntervalSeconds = remoteWatchIntervalSeconds
    }

    enum CodingKeys: String, CodingKey {
        case currentWorkspaceID
        case workspaces
        case lastDownloadSelection
        case lastUploadSelection
        case remoteWatchEnabled
        case remoteWatchIntervalSeconds
    }

    init(from decoder: Decoder) throws {
        let container = try decoder.container(keyedBy: CodingKeys.self)
        currentWorkspaceID = try container.decodeIfPresent(UUID.self, forKey: .currentWorkspaceID)
        workspaces = try container.decode([Workspace].self, forKey: .workspaces)
        lastDownloadSelection = try container.decodeIfPresent(SyncBookmark.self, forKey: .lastDownloadSelection)
        lastUploadSelection = try container.decodeIfPresent(SyncBookmark.self, forKey: .lastUploadSelection)
        remoteWatchEnabled = try container.decodeIfPresent(Bool.self, forKey: .remoteWatchEnabled) ?? false
        remoteWatchIntervalSeconds = try container.decodeIfPresent(Int.self, forKey: .remoteWatchIntervalSeconds) ?? 120
    }

    static let `default` = AppConfig(
        currentWorkspaceID: Workspace.sample.id,
        workspaces: [Workspace.sample]
    )
}

struct SyncBookmark: Codable, Equatable {
    var workspaceID: UUID
    var label: String
    var localPath: String
    var remotePath: String
    var remoteDisplayPath: String
}
