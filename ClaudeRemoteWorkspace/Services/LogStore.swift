import Foundation

struct LogEntry: Identifiable, Codable, Equatable {
    var id = UUID()
    var date = Date()
    var action: String
    var workspace: String
    var result: String
    var details: String
}

@MainActor
final class LogStore: ObservableObject {
    @Published var entries: [LogEntry] = []

    private let logURL: URL

    init() {
        let logDirectory = FileManager.default.urls(for: .libraryDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("Logs/Claude Remote Workspace", isDirectory: true)
        self.logURL = logDirectory.appendingPathComponent("app.log")
        load()
    }

    func append(action: String, workspace: String, result: String, details: String = "") {
        let entry = LogEntry(action: action, workspace: workspace, result: result, details: details)
        entries.insert(entry, at: 0)
        write(entry)
    }

    private func load() {
        guard let text = try? String(contentsOf: logURL, encoding: .utf8) else { return }
        entries = Array(text
            .split(separator: "\n")
            .suffix(200)
            .compactMap { line in
                guard let data = String(line).data(using: .utf8) else { return nil }
                return try? JSONDecoder().decode(LogEntry.self, from: data)
            }
            .reversed())
    }

    private func write(_ entry: LogEntry) {
        do {
            try FileManager.default.createDirectory(
                at: logURL.deletingLastPathComponent(),
                withIntermediateDirectories: true
            )
            let data = try JSONEncoder().encode(entry)
            let line = String(data: data, encoding: .utf8)! + "\n"
            if FileManager.default.fileExists(atPath: logURL.path) {
                let handle = try FileHandle(forWritingTo: logURL)
                try handle.seekToEnd()
                try handle.write(contentsOf: Data(line.utf8))
                try handle.close()
            } else {
                try line.write(to: logURL, atomically: true, encoding: .utf8)
            }
        } catch {
            assertionFailure("Failed to write log: \(error)")
        }
    }
}
