import Foundation

struct Workspace: Identifiable, Codable, Equatable {
    var id: UUID
    var name: String
    var sshHost: String
    var localPath: String
    var remotePath: String
    var claudeCommand: String
    var cmuxWorkspaceName: String
    var remoteSessionID: String
    var excludeRules: [String]

    enum CodingKeys: String, CodingKey {
        case id
        case name
        case sshHost
        case localPath
        case remotePath
        case claudeCommand
        case cmuxWorkspaceName
        case remoteSessionID
        case excludeRules
    }

    init(
        id: UUID = UUID(),
        name: String,
        sshHost: String,
        localPath: String,
        remotePath: String,
        claudeCommand: String,
        cmuxWorkspaceName: String = "",
        remoteSessionID: String = "",
        excludeRules: [String]
    ) {
        self.id = id
        self.name = name
        self.sshHost = sshHost
        self.localPath = localPath
        self.remotePath = remotePath
        self.claudeCommand = claudeCommand
        self.cmuxWorkspaceName = cmuxWorkspaceName
        self.remoteSessionID = remoteSessionID
        self.excludeRules = excludeRules
    }

    init(from decoder: Decoder) throws {
        let container = try decoder.container(keyedBy: CodingKeys.self)
        id = try container.decode(UUID.self, forKey: .id)
        name = try container.decode(String.self, forKey: .name)
        sshHost = try container.decode(String.self, forKey: .sshHost)
        localPath = try container.decode(String.self, forKey: .localPath)
        remotePath = try container.decode(String.self, forKey: .remotePath)
        claudeCommand = try container.decode(String.self, forKey: .claudeCommand)
        cmuxWorkspaceName = try container.decodeIfPresent(String.self, forKey: .cmuxWorkspaceName) ?? ""
        remoteSessionID = try container.decodeIfPresent(String.self, forKey: .remoteSessionID) ?? ""
        excludeRules = try container.decode([String].self, forKey: .excludeRules)
    }

    static let defaultExcludes = [
        "node_modules",
        "dist",
        "build",
        ".next",
        ".turbo",
        ".cache",
        ".venv",
        "venv",
        "__pycache__",
        ".pytest_cache",
        ".mypy_cache",
        ".DS_Store",
        "*.pyc"
    ]

    static let sensitivePatterns = [
        ".env",
        ".env.*",
        "*.pem",
        "*.key",
        "id_rsa",
        "id_ed25519",
        "*.p12",
        "*.pfx"
    ]

    static let sample = Workspace(
        name: "Claude",
        sshHost: "example-ssh-host",
        localPath: "~/Claude/claude",
        remotePath: "/srv/example/claude",
        claudeCommand: "claude",
        excludeRules: defaultExcludes
    )
}
