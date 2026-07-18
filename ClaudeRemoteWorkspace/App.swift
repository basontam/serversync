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
            HStack(spacing: 4) {
                Image("MenuBarIcon")
                    .renderingMode(.template)
                Text("CRW")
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
}
