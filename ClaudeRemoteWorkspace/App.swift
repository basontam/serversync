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
                HStack(spacing: 4) {
                    Image("MenuBarIcon")
                        .renderingMode(.template)
                    Text("CRW")
                }

                if configStore.remoteChangeBadgeCount > 0 {
                    Text(badgeText(configStore.remoteChangeBadgeCount))
                        .font(.system(size: 9, weight: .bold, design: .rounded))
                        .foregroundStyle(.white)
                        .padding(.horizontal, 4)
                        .frame(minWidth: 15, minHeight: 15)
                        .background(Capsule().fill(Color.red))
                        .offset(x: 12, y: -8)
                }
            }
        }
        .menuBarExtraStyle(.menu)

        Window("Workspace Management", id: "workspace-settings") {
            WorkspaceSettingsView()
                .environmentObject(configStore)
                .environmentObject(logStore)
                .frame(minWidth: 640, minHeight: 520)
        }
        .defaultSize(width: 720, height: 560)

        Window("Sync Preview", id: "sync-preview") {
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
