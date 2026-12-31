import AVFoundation
import UIKit
import UserNotifications

/// Uygulama arka plandayken bilgisayarı dinler; maç bulununca düğmeli bildirim gösterir.
/// iPhone arka plandaki uygulamayı saniyeler içinde uyutur. Uyanık kalmak için sessiz bir ses çalınır; müziği kesmez.
final class Watcher: NSObject, UNUserNotificationCenterDelegate {
    static let shared = Watcher()
    private let store = UserDefaults.standard, center = UNUserNotificationCenter.current()
    private var loop: Task<Void, Never>?
    private var player: AVAudioPlayer?
    private lazy var session: URLSession = {
        let c = URLSessionConfiguration.ephemeral
        c.connectionProxyDictionary = [:]
        c.httpShouldSetCookies = false
        return URLSession(configuration: c)
    }()
    private var testing: Bool { store.string(forKey: "testcode") != nil } // yalnızca otomatik deneme

    func setUp() {
        center.delegate = self
        let yes = UNNotificationAction(identifier: "accept", title: "Kabul et"), no = UNNotificationAction(identifier: "decline", title: "Reddet", options: .destructive)
        center.setNotificationCategories([UNNotificationCategory(identifier: "mac", actions: [yes, no], intentIdentifiers: [])])
        let n = NotificationCenter.default
        n.addObserver(self, selector: #selector(start), name: UIApplication.willResignActiveNotification, object: nil)
        n.addObserver(self, selector: #selector(stop), name: UIApplication.didBecomeActiveNotification, object: nil)
        n.addObserver(self, selector: #selector(interrupted), name: AVAudioSession.interruptionNotification, object: nil)
    }

    func askPermission() {
        center.getNotificationSettings { s in
            guard s.authorizationStatus == .notDetermined else { return }
            self.center.requestAuthorization(options: self.testing ? [.alert, .sound, .provisional] : [.alert, .sound]) { _, _ in }
        }
    }

    @objc private func start() {
        guard loop == nil, !(store.string(forKey: "token") ?? "").isEmpty, !(store.string(forKey: "host") ?? "").isEmpty else { return }
        stayAwake()
        loop = Task { @MainActor in
            var state = "", seen = Date()
            while !Task.isCancelled {
                let r = await call("/api/alert?known=\(state)", post: false, 32)
                if Task.isCancelled { return }
                if r.code == 401 { break }
                let now = ((try? JSONSerialization.jsonObject(with: r.data)) as? [String: Any])?["state"] as? String ?? ""
                if ["GameStart", "InProgress"].contains(now) { break } // oyun başladı, pil harcama
                if !["", "off", "None"].contains(now) { seen = Date() } else if Date().timeIntervalSince(seen) > 600 { break }
                if now.isEmpty { try? await Task.sleep(nanoseconds: 3_000_000_000); continue }
                if now != state { state = now; show(now == "ask") }
            }
            sleep()
            loop = nil
        }
    }

    @objc private func stop() { loop?.cancel(); loop = nil; show(false); sleep() }

    private func show(_ on: Bool) {
        guard on else { return center.removeDeliveredNotifications(withIdentifiers: ["mac"]) }
        let c = UNMutableNotificationContent()
        c.title = "Maç bulundu"; c.body = "Kabul ediyor musun?"; c.categoryIdentifier = "mac"; c.sound = .default
        center.add(UNNotificationRequest(identifier: "mac", content: c, trigger: nil))
        if testing { Task { _ = await call("/api/do/accept", post: true, 6) } }
    }

    // Düğmeye basılınca uygulama açılmadan yanıt gider; bildirimin kendisine basılınca uygulama açılır.
    // Ana iş parçacığında bitmeli; yoksa UIKit uygulamayı kapatır ve sonraki maçın bildirimi gelmez.
    @MainActor func userNotificationCenter(_ c: UNUserNotificationCenter, didReceive r: UNNotificationResponse) async {
        let id = r.actionIdentifier
        guard id == "accept" || id == "decline" else { return }
        if await call("/api/do/\(id)", post: true, 6).code != 200 {
            let e = UNMutableNotificationContent()
            e.title = "Yanıt gönderilemedi"; e.body = "Uygulamayı aç"
            try? await center.add(UNNotificationRequest(identifier: "mac", content: e, trigger: nil))
        }
    }

    private func call(_ path: String, post: Bool, _ timeout: TimeInterval) async -> (code: Int, data: Data) {
        guard let u = URL(string: "http://\(store.string(forKey: "host") ?? "")\(path)") else { return (0, Data()) }
        var r = URLRequest(url: u, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: timeout)
        r.setValue("lot=\(store.string(forKey: "token") ?? "")", forHTTPHeaderField: "Cookie")
        if post { r.httpMethod = "POST"; r.httpBody = Data("{}".utf8) }
        guard let (d, res) = try? await session.data(for: r) else { return (0, Data()) }
        return ((res as? HTTPURLResponse)?.statusCode ?? 0, d)
    }

    // MARK: uyanık kalma

    private func stayAwake() {
        let s = AVAudioSession.sharedInstance()
        try? s.setCategory(.playback, options: .mixWithOthers)
        try? s.setActive(true)
        if player == nil { player = try? AVAudioPlayer(data: Self.silence); player?.numberOfLoops = -1 }
        player?.play()
    }
    private func sleep() { player?.stop(); try? AVAudioSession.sharedInstance().setActive(false, options: .notifyOthersOnDeactivation) }
    @objc private func interrupted(_ n: Notification) {
        guard loop != nil, n.userInfo?[AVAudioSessionInterruptionTypeKey] as? UInt == AVAudioSession.InterruptionType.ended.rawValue else { return }
        stayAwake()
    }

    /// Bir saniyelik boş ses (8 kHz, 16 bit, tek kanal WAV).
    private static let silence: Data = {
        func le<T: FixedWidthInteger>(_ v: T) -> Data { withUnsafeBytes(of: v.littleEndian) { Data($0) } }
        let n: UInt32 = 16000
        var d = Data("RIFF".utf8); d += le(36 + n); d += Data("WAVEfmt ".utf8); d += le(UInt32(16)); d += le(UInt16(1)); d += le(UInt16(1))
        d += le(UInt32(8000)); d += le(UInt32(16000)); d += le(UInt16(2)); d += le(UInt16(16)); d += Data("data".utf8); d += le(n)
        return d + Data(count: Int(n))
    }()
}
