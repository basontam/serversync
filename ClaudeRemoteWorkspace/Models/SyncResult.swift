import Foundation

enum SyncDirection: String, Codable, CaseIterable, Identifiable {
    case upload
    case download

    var id: String { rawValue }

    var title: String {
        switch self {
        case .upload:
            return "Upload"
        case .download:
            return "Download"
        }
    }
}

struct SyncResult: Identifiable, Equatable {
    var id = UUID()
    var direction: SyncDirection
    var workspaceName: String
    var localPath: String
    var remotePath: String
    var command: String
    var output: String
    var exitCode: Int32
    var addedCount: Int
    var changedCount: Int
    var deletedCount: Int
    var skippedCount: Int
    var sensitiveMatches: [String]

    var isSuccess: Bool {
        exitCode == 0
    }

    func fillingEmptyExecutionOutput(from preview: SyncResult) -> SyncResult {
        guard isSuccess, output.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
            return self
        }
        var result = self
        result.output = preview.output
        result.addedCount = preview.addedCount
        result.changedCount = preview.changedCount
        result.deletedCount = preview.deletedCount
        result.skippedCount = preview.skippedCount
        result.sensitiveMatches = preview.sensitiveMatches
        return result
    }
}

struct SyncProgress: Equatable {
    var direction: SyncDirection
    var workspaceName: String
    var currentFile: String
    var completedCount: Int
    var totalCount: Int
    var outputTail: String
    var isRunning: Bool
    var isSuccess: Bool?

    var fraction: Double {
        guard totalCount > 0 else {
            return isRunning ? 0 : 1
        }
        return min(1, max(0, Double(completedCount) / Double(totalCount)))
    }

    var percentText: String {
        "\(Int((fraction * 100).rounded()))%"
    }

    var reachedEndOfItems: Bool {
        totalCount > 0 && completedCount >= totalCount
    }

    var statusText: String {
        if isSuccess == true {
            return "Completed"
        }
        if isSuccess == false {
            return "Failed"
        }
        if isRunning {
            return reachedEndOfItems ? "Finalizing" : "Syncing"
        }
        return "Ready"
    }
}

struct SyncProgressUpdate {
    var currentFile: String
    var completedCount: Int
    var output: String
}

enum ConnectionHealth: String {
    case unknown
    case healthy
    case warning
    case unavailable

    var label: String {
        switch self {
        case .unknown:
            return "Not checked"
        case .healthy:
            return "Ready"
        case .warning:
            return "Needs attention"
        case .unavailable:
            return "Unavailable"
        }
    }

    var symbolName: String {
        switch self {
        case .unknown:
            return "circle"
        case .healthy:
            return "checkmark.circle.fill"
        case .warning:
            return "exclamationmark.circle.fill"
        case .unavailable:
            return "xmark.circle.fill"
        }
    }
}
