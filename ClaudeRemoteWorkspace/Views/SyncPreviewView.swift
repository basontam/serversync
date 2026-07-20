import AppKit
import SwiftUI

struct SyncPreviewView: View {
    @EnvironmentObject private var configStore: ConfigStore
    @EnvironmentObject private var logStore: LogStore
    @Environment(\.dismiss) private var dismiss

    @State private var isRunning = false

    private let rsyncService = RsyncService()

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            if let progress = configStore.currentSyncProgress {
                progressView(progress)
                if !progress.isRunning, let result = configStore.lastSyncPreview {
                    Divider()
                    summary(result)
                    output(result)
                    controls(result)
                } else {
                    progressControls(progress)
                }
            } else if let result = configStore.lastSyncPreview {
                header(result)
                summary(result)
                output(result)
                controls(result)
            } else {
                ContentUnavailableView("No Preview", systemImage: "doc.text.magnifyingglass")
            }
        }
        .padding()
    }

    private func progressView(_ progress: SyncProgress) -> some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack(alignment: .firstTextBaseline) {
                VStack(alignment: .leading, spacing: 4) {
                    Text("\(progress.direction.title) Progress")
                        .font(.title2)
                    Text(progress.workspaceName)
                        .foregroundStyle(.secondary)
                }
                Spacer()
                Text(progress.statusText)
                    .font(.headline)
                    .foregroundStyle(progress.isSuccess == false ? .red : .secondary)
                Text(progress.percentText)
                    .font(.system(.title3, design: .rounded).weight(.semibold))
                    .foregroundStyle(progress.isSuccess == false ? .red : .green)
            }

            ProgressView(value: progress.fraction)
                .progressViewStyle(.linear)
                .tint(progress.isSuccess == false ? .red : .green)

            HStack {
                Text("\(progress.completedCount) / \(progress.totalCount) items")
                    .foregroundStyle(.secondary)
                Spacer()
                Text(progress.currentFile)
                    .lineLimit(1)
                    .truncationMode(.middle)
                    .font(.system(.body, design: .monospaced))
            }

            ScrollView {
                Text(progress.outputTail.isEmpty ? "Waiting for file changes..." : progress.outputTail)
                    .font(.system(.caption, design: .monospaced))
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .textSelection(.enabled)
            }
            .frame(minHeight: 120, maxHeight: 180)
            .border(Color.secondary.opacity(0.25))
        }
    }

    private func progressControls(_ progress: SyncProgress) -> some View {
        HStack {
            Button("Copy Log") {
                NSPasteboard.general.clearContents()
                NSPasteboard.general.setString(progress.outputTail, forType: .string)
            }

            Spacer()

            Button("Close") {
                dismiss()
            }
            .disabled(progress.isRunning && !progress.reachedEndOfItems)
            .keyboardShortcut(.cancelAction)
        }
    }

    private func header(_ result: SyncResult) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            Text(result.direction.title)
                .font(.title2)
            Text(result.workspaceName)
                .foregroundStyle(.secondary)
        }
    }

    private func summary(_ result: SyncResult) -> some View {
        Grid(alignment: .leading, horizontalSpacing: 24, verticalSpacing: 8) {
            GridRow {
                Text("Added")
                Text("\(result.addedCount)")
                Text("Changed")
                Text("\(result.changedCount)")
                Text("Deleted")
                Text("\(result.deletedCount)")
            }
            GridRow {
                Text("Other")
                Text("\(result.skippedCount)")
            }
            if !result.sensitiveMatches.isEmpty {
                GridRow {
                    Text("Sensitive")
                    Text(result.sensitiveMatches.joined(separator: ", "))
                        .foregroundStyle(.yellow)
                        .gridCellColumns(5)
                }
            }
        }
    }

    private func output(_ result: SyncResult) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            Text(result.command)
                .font(.system(.caption, design: .monospaced))
                .textSelection(.enabled)
                .foregroundStyle(.secondary)

            ScrollView {
                Text(result.output.isEmpty ? "No changes." : result.output)
                    .font(.system(.body, design: .monospaced))
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .textSelection(.enabled)
            }
            .border(Color.secondary.opacity(0.25))
        }
    }

    private func controls(_ result: SyncResult) -> some View {
        HStack {
            Button("Execute Sync") {
                Task { await execute(result) }
            }
            .disabled(isRunning || !result.isSuccess || !result.sensitiveMatches.isEmpty)

            Button("Copy Log") {
                NSPasteboard.general.clearContents()
                NSPasteboard.general.setString(result.output, forType: .string)
            }

            Spacer()

            if !result.sensitiveMatches.isEmpty {
                Text("Sensitive files require manual review.")
                    .foregroundStyle(.secondary)
            }

            Button("Close") {
                dismiss()
            }
            .keyboardShortcut(.cancelAction)
        }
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
