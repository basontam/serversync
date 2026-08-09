import AppKit
import SwiftUI

struct SyncPreviewView: View {
    @EnvironmentObject private var configStore: ConfigStore
    @EnvironmentObject private var logStore: LogStore
    @Environment(\.dismiss) private var dismiss

    @State private var isRunning = false
    @State private var detailsExpanded = false

    private let rsyncService = RsyncService()

    var body: some View {
        VStack(spacing: 0) {
            if let progress = configStore.currentSyncProgress {
                progressContent(progress)
            } else if let result = configStore.lastSyncPreview {
                resultContent(result)
            } else {
                ContentUnavailableView("No Preview", systemImage: "doc.text.magnifyingglass")
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
            }

            Divider()
            footer
        }
        .frame(minWidth: 720, minHeight: 520)
    }

    private func progressContent(_ progress: SyncProgress) -> some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 20) {
                header(
                    direction: progress.direction,
                    workspaceName: progress.workspaceName,
                    status: progress.statusText,
                    symbol: progress.isSuccess == false ? "xmark.circle.fill" : "arrow.triangle.2.circlepath",
                    statusColor: progress.isSuccess == false ? .red : .secondary
                )

                VStack(alignment: .leading, spacing: 10) {
                    ProgressView(value: progress.fraction)
                        .progressViewStyle(.linear)
                        .tint(progress.isSuccess == false ? .red : .green)

                    HStack {
                        Text("\(progress.completedCount) of \(progress.totalCount) items")
                            .foregroundStyle(.secondary)
                        Spacer()
                        Text(progress.percentText)
                            .font(.headline)
                            .foregroundStyle(progress.isSuccess == false ? .red : .green)
                    }

                    Label(progress.currentFile, systemImage: progress.isRunning ? "doc" : completionSymbol(progress))
                        .font(.system(.body, design: progress.isRunning ? .monospaced : .default))
                        .lineLimit(1)
                        .truncationMode(.middle)
                }

                if !progress.isRunning, let result = configStore.lastSyncPreview {
                    summary(result)
                    changeList(result)
                    technicalDetails(result)
                }
            }
            .padding(24)
        }
    }

    private func resultContent(_ result: SyncResult) -> some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 20) {
                header(
                    direction: result.direction,
                    workspaceName: result.workspaceName,
                    status: resultStatus(result),
                    symbol: result.isSuccess ? "checkmark.circle.fill" : "xmark.circle.fill",
                    statusColor: result.isSuccess ? .green : .red
                )
                summary(result)
                changeList(result)
                technicalDetails(result)
            }
            .padding(24)
        }
    }

    private func header(
        direction: SyncDirection,
        workspaceName: String,
        status: String,
        symbol: String,
        statusColor: Color
    ) -> some View {
        HStack(alignment: .center, spacing: 12) {
            Image(systemName: direction == .download ? "arrow.down.circle.fill" : "arrow.up.circle.fill")
                .font(.title)
                .foregroundStyle(.tint)

            VStack(alignment: .leading, spacing: 2) {
                Text(direction.title)
                    .font(.title2.weight(.semibold))
                Text(workspaceName)
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
            }

            Spacer()

            Label(status, systemImage: symbol)
                .font(.headline)
                .foregroundStyle(statusColor)
        }
    }

    private func summary(_ result: SyncResult) -> some View {
        HStack(spacing: 28) {
            metric("Added", count: result.addedCount, symbol: "plus")
            metric("Changed", count: result.changedCount, symbol: "pencil")
            metric("Deleted", count: result.deletedCount, symbol: "trash")
            metric("Other", count: result.skippedCount, symbol: "ellipsis")
            Spacer()

            if !result.sensitiveMatches.isEmpty {
                Label("Review required", systemImage: "exclamationmark.triangle.fill")
                    .foregroundStyle(.orange)
            }
        }
    }

    private func metric(_ title: String, count: Int, symbol: String) -> some View {
        VStack(alignment: .leading, spacing: 2) {
            Label(title, systemImage: symbol)
                .font(.caption)
                .foregroundStyle(.secondary)
            Text("\(count)")
                .font(.title3.monospacedDigit().weight(.medium))
        }
        .frame(minWidth: 62, alignment: .leading)
    }

    @ViewBuilder
    private func changeList(_ result: SyncResult) -> some View {
        let lines = changeLines(result.output)
        if lines.isEmpty {
            ContentUnavailableView(
                "Already Up to Date",
                systemImage: "checkmark.circle",
                description: Text("There are no files to synchronize.")
            )
            .frame(maxWidth: .infinity, minHeight: 160)
        } else {
            VStack(alignment: .leading, spacing: 0) {
                Text("Files")
                    .font(.headline)
                    .padding(.bottom, 6)

                ForEach(Array(lines.prefix(10).enumerated()), id: \.offset) { _, line in
                    HStack(spacing: 10) {
                        Image(systemName: changeSymbol(line))
                            .foregroundStyle(.secondary)
                            .frame(width: 16)
                        Text(changePath(line))
                            .lineLimit(1)
                            .truncationMode(.middle)
                            .textSelection(.enabled)
                        Spacer()
                    }
                    .padding(.vertical, 5)
                }

                if lines.count > 10 {
                    Text("\(lines.count - 10) more in Technical Details")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                        .padding(.top, 6)
                }
            }
        }
    }

    private func technicalDetails(_ result: SyncResult) -> some View {
        DisclosureGroup(isExpanded: $detailsExpanded) {
            VStack(alignment: .leading, spacing: 10) {
                Text(result.command)
                    .font(.system(.caption, design: .monospaced))
                    .textSelection(.enabled)
                    .foregroundStyle(.secondary)

                ScrollView {
                    Text(result.output.isEmpty ? "No changes." : result.output)
                        .font(.system(.caption, design: .monospaced))
                        .textSelection(.enabled)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .padding(10)
                }
                .frame(minHeight: 100, maxHeight: 180)
                .background(Color(nsColor: .textBackgroundColor), in: RoundedRectangle(cornerRadius: 6))
            }
            .padding(.top, 10)
        } label: {
            Label("Technical Details", systemImage: "terminal")
                .font(.headline)
        }
    }

    private var footer: some View {
        HStack {
            Button {
                NSPasteboard.general.clearContents()
                NSPasteboard.general.setString(currentLog, forType: .string)
            } label: {
                Label("Copy Log", systemImage: "doc.on.doc")
            }
            .disabled(currentLog.isEmpty)

            Spacer()

            if let result = configStore.lastSyncPreview,
               configStore.currentSyncProgress?.isRunning != true {
                Button {
                    Task { await execute(result) }
                } label: {
                    Label("Execute Sync", systemImage: "arrow.triangle.2.circlepath")
                }
                .buttonStyle(.borderedProminent)
                .disabled(
                    isRunning
                    || !result.isSuccess
                    || !result.sensitiveMatches.isEmpty
                    || progressTotal(for: result) == 0
                )
                .keyboardShortcut(.defaultAction)
            }

            Button("Close") {
                dismiss()
            }
            .disabled(configStore.currentSyncProgress?.isRunning == true)
            .keyboardShortcut(.cancelAction)
        }
        .padding(12)
    }

    private var currentLog: String {
        if let progress = configStore.currentSyncProgress, !progress.outputTail.isEmpty {
            return progress.outputTail
        }
        return configStore.lastSyncPreview?.output ?? ""
    }

    private func resultStatus(_ result: SyncResult) -> String {
        guard result.isSuccess else { return "Failed" }
        return progressTotal(for: result) == 0 ? "Up to Date" : "Ready"
    }

    private func completionSymbol(_ progress: SyncProgress) -> String {
        progress.isSuccess == false ? "xmark.circle.fill" : "checkmark.circle.fill"
    }

    private func changeLines(_ output: String) -> [String] {
        output
            .split(separator: "\n")
            .map(String.init)
            .filter { line in
                let trimmed = line.trimmingCharacters(in: .whitespacesAndNewlines)
                guard !trimmed.isEmpty else { return false }
                return !trimmed.hasPrefix("sending incremental file list")
                    && !trimmed.hasPrefix("receiving incremental file list")
                    && !trimmed.hasPrefix("sent ")
                    && !trimmed.hasPrefix("total size is ")
                    && !trimmed.hasPrefix("created directory ")
            }
    }

    private func changePath(_ line: String) -> String {
        if line.hasPrefix("*deleting ") {
            return String(line.dropFirst("*deleting ".count))
        }
        guard let separator = line.firstIndex(of: " ") else { return line }
        return String(line[line.index(after: separator)...])
            .trimmingCharacters(in: .whitespaces)
    }

    private func changeSymbol(_ line: String) -> String {
        if line.hasPrefix("*deleting ") { return "trash" }
        if line.contains("+++++++++") { return "plus.circle" }
        if line.hasPrefix(".d") { return "folder" }
        return "doc"
    }

    private func execute(_ preview: SyncResult) async {
        guard let workspace = configStore.currentWorkspace else { return }
        isRunning = true
        let totalCount = max(progressTotal(for: preview), 1)
        configStore.currentSyncProgress = SyncProgress(
            direction: preview.direction,
            workspaceName: preview.workspaceName,
            currentFile: "Preparing sync...",
            completedCount: 0,
            totalCount: totalCount,
            outputTail: preview.output,
            isRunning: true,
            isSuccess: nil
        )
        do {
            let executionResult = try await rsyncService.execute(
                direction: preview.direction,
                workspace: workspace,
                localPath: preview.localPath,
                remotePath: preview.remotePath,
                workspaceName: preview.workspaceName,
                expectedCount: totalCount
            ) { update in
                Task { @MainActor in
                    updateSyncProgress(update, totalCount: totalCount)
                }
            }
            let result = executionResult.fillingEmptyExecutionOutput(from: preview)
            configStore.lastSyncPreview = result
            finishSyncProgress(result, totalCount: totalCount)
            if preview.direction == .download, result.isSuccess {
                configStore.setRemoteChangeBadgeCount(0)
            }
            logStore.append(action: preview.direction.title, workspace: preview.workspaceName, result: result.isSuccess ? "OK" : "Failed", details: result.output)
        } catch {
            failSyncProgress(preview: preview, error: error)
            logStore.append(action: preview.direction.title, workspace: preview.workspaceName, result: "Failed", details: error.localizedDescription)
        }
        isRunning = false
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
    private func failSyncProgress(preview: SyncResult, error: Error) {
        let existing = configStore.currentSyncProgress
        configStore.currentSyncProgress = SyncProgress(
            direction: preview.direction,
            workspaceName: preview.workspaceName,
            currentFile: "Failed",
            completedCount: existing?.completedCount ?? 0,
            totalCount: max(existing?.totalCount ?? 1, 1),
            outputTail: error.localizedDescription,
            isRunning: false,
            isSuccess: false
        )
    }
}
