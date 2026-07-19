import Foundation
import UserNotifications

extension Notification.Name {
    static let remoteChangeDownloadRequested = Notification.Name("remoteChangeDownloadRequested")
    static let remoteChangeReviewRequested = Notification.Name("remoteChangeReviewRequested")
}

final class NotificationService: NSObject, UNUserNotificationCenterDelegate {
    static let shared = NotificationService()

    private let categoryID = "remote-changes"
    private let downloadActionID = "download-now"
    private let reviewActionID = "review-changes"

    private override init() {
        super.init()
    }

    func configure() async {
        let center = UNUserNotificationCenter.current()
        center.delegate = self

        let downloadAction = UNNotificationAction(
            identifier: downloadActionID,
            title: "Download",
            options: [.foreground]
        )
        let reviewAction = UNNotificationAction(
            identifier: reviewActionID,
            title: "Review",
            options: [.foreground]
        )
        let category = UNNotificationCategory(
            identifier: categoryID,
            actions: [downloadAction, reviewAction],
            intentIdentifiers: [],
            options: []
        )
        center.setNotificationCategories([category])

        _ = try? await center.requestAuthorization(options: [.alert, .sound, .badge])
    }

    func notifyRemoteChanges(workspaceName: String, added: Int, changed: Int, deleted: Int) {
        let content = UNMutableNotificationContent()
        content.title = "Remote changes detected"
        content.body = "\(workspaceName): \(added) added, \(changed) changed, \(deleted) deleted."
        content.sound = .default
        content.categoryIdentifier = categoryID

        let request = UNNotificationRequest(
            identifier: "remote-changes-\(UUID().uuidString)",
            content: content,
            trigger: nil
        )
        UNUserNotificationCenter.current().add(request)
    }

    func notifyRemoteCheckFailed(workspaceName: String, message: String) {
        let content = UNMutableNotificationContent()
        content.title = "Remote watch failed"
        content.body = "\(workspaceName): \(message)"
        content.sound = .default

        let request = UNNotificationRequest(
            identifier: "remote-watch-failed-\(UUID().uuidString)",
            content: content,
            trigger: nil
        )
        UNUserNotificationCenter.current().add(request)
    }

    func userNotificationCenter(
        _ center: UNUserNotificationCenter,
        willPresent notification: UNNotification
    ) async -> UNNotificationPresentationOptions {
        [.banner, .list, .sound]
    }

    func userNotificationCenter(
        _ center: UNUserNotificationCenter,
        didReceive response: UNNotificationResponse
    ) async {
        switch response.actionIdentifier {
        case downloadActionID:
            NotificationCenter.default.post(name: .remoteChangeDownloadRequested, object: nil)
        default:
            NotificationCenter.default.post(name: .remoteChangeReviewRequested, object: nil)
        }
    }
}
