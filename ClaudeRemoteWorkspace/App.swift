import SwiftUI

@main
struct ClaudeRemoteWorkspaceApp: App {
    @StateObject private var configStore = ConfigStore()
    @StateObject private var logStore = LogStore()

    var body: some Scene {
        MenuBarExtra {
            MenuBarView()
                .environmentObject(configStore)
                .environmentObject(logStore)
        } label: {
            ZStack(alignment: .topTrailing) {
                Image(systemName: "rectangle.2.swap")
                    .font(.system(size: 15, weight: .medium))
                    .symbolRenderingMode(.monochrome)

                if configStore.remoteChangeBadgeCount > 0 {
                    Text(badgeText(configStore.remoteChangeBadgeCount))
                        .font(.system(size: 9, weight: .bold, design: .rounded))
                        .foregroundStyle(.white)
                        .padding(.horizontal, 4)
                        .frame(minWidth: 15, minHeight: 15)
                        .background(Capsule().fill(Color.red))
                        .offset(x: 9, y: -7)
                }
            }
            .accessibilityLabel("Claude Remote Workspace")
            .accessibilityValue(
                configStore.remoteChangeBadgeCount > 0
                    ? "\(configStore.remoteChangeBadgeCount) remote changes"
                    : "No pending remote changes"
            )
        }
        .menuBarExtraStyle(.menu)

        Window("Workspace Management", id: "workspace-settings") {
            WorkspaceSettingsView()
                .environmentObject(configStore)
                .environmentObject(logStore)
                .frame(minWidth: 880, minHeight: 600)
        }
        .defaultSize(width: 900, height: 660)

        Window("File Sync", id: "sync-preview") {
            SyncPreviewView()
                .environmentObject(configStore)
                .environmentObject(logStore)
                .frame(minWidth: 720, minHeight: 520)
        }
        .defaultSize(width: 800, height: 560)

        Window("Logs", id: "logs") {
            LogView()
                .environmentObject(logStore)
                .frame(minWidth: 720, minHeight: 440)
        }
        .defaultSize(width: 900, height: 520)
    }

    private func badgeText(_ count: Int) -> String {
        count > 99 ? "99+" : "\(count)"
    }
}
