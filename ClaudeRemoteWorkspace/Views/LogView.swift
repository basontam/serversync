import SwiftUI

struct LogView: View {
    @EnvironmentObject private var logStore: LogStore

    private let dateFormatter: DateFormatter = {
        let formatter = DateFormatter()
        formatter.dateStyle = .short
        formatter.timeStyle = .medium
        return formatter
    }()

    var body: some View {
        Table(logStore.entries) {
            TableColumn("Time") { entry in
                Text(dateFormatter.string(from: entry.date))
            }
            TableColumn("Action", value: \.action)
            TableColumn("Workspace", value: \.workspace)
            TableColumn("Result", value: \.result)
            TableColumn("Details") { entry in
                Text(entry.details)
                    .lineLimit(2)
                    .textSelection(.enabled)
            }
        }
        .padding()
    }
}
