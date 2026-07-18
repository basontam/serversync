import Foundation

struct AppConfig: Codable, Equatable {
    var currentWorkspaceID: UUID?
    var workspaces: [Workspace]

    static let `default` = AppConfig(
        currentWorkspaceID: Workspace.sample.id,
        workspaces: [Workspace.sample]
    )
}
