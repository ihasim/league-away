import AudioToolbox
import UIKit
import WebKit

let port = 8777

@main
final class AppDelegate: UIResponder, UIApplicationDelegate {
    var window: UIWindow?
    func application(_ app: UIApplication, didFinishLaunchingWithOptions o: [UIApplication.LaunchOptionsKey: Any]?) -> Bool {
        app.isIdleTimerDisabled = true // maç beklerken ekran kapanmasın
        let w = UIWindow(frame: UIScreen.main.bounds)
        w.rootViewController = MainController()
        w.makeKeyAndVisible()
        window = w
        return true
    }
}

/// Bilgisayarı ağda bulur, kodla eşleşir ve arayüzünü tam ekran açar.
final class MainController: UIViewController, WKScriptMessageHandler, WKNavigationDelegate {
    private var web: WKWebView!
    private let store = UserDefaults.standard
    private var job: Task<Void, Never>?
    private var allowed = ""      // açılmasına izin verilen tek adres
    private var skipSaved = false
    private lazy var session: URLSession = {
        let c = URLSessionConfiguration.ephemeral
        c.connectionProxyDictionary = [:]
        c.waitsForConnectivity = false
        return URLSession(configuration: c)
    }()

    override var preferredStatusBarStyle: UIStatusBarStyle { .lightContent }
    override var supportedInterfaceOrientations: UIInterfaceOrientationMask { .portrait }

    override func viewDidLoad() {
        super.viewDidLoad()
        let dark = UIColor(red: 9 / 255, green: 14 / 255, blue: 23 / 255, alpha: 1)
        view.backgroundColor = dark
        let config = WKWebViewConfiguration()
        config.userContentController.add(self, name: "lot")
        web = WKWebView(frame: view.bounds, configuration: config)
        web.autoresizingMask = [.flexibleWidth, .flexibleHeight]
        web.isOpaque = false
        web.backgroundColor = dark
        web.scrollView.backgroundColor = dark
        web.scrollView.contentInsetAdjustmentBehavior = .never
        web.scrollView.bounces = false
        web.navigationDelegate = self
        view.addSubview(web)
        loadConnect()
    }

    private func loadConnect() {
        let url = Bundle.main.url(forResource: "connect", withExtension: "html")!
        web.loadFileURL(url, allowingReadAccessTo: url)
    }

    private func showConnect(skip: Bool) { job?.cancel(); skipSaved = skip; loadConnect() }

    private func event(_ state: String, saved: Bool = false) {
        web.evaluateJavaScript("lotEvent('\(state)',\(saved))", completionHandler: nil)
    }

    func userContentController(_ c: WKUserContentController, didReceive message: WKScriptMessage) {
        guard let m = message.body as? [String: Any], let cmd = m["cmd"] as? String else { return }
        switch cmd {
        case "ready":
            if let code = store.string(forKey: "testcode") { withCode(code, manual: "") } // yalnızca otomatik deneme (-testcode)
            else if skipSaved || (store.string(forKey: "token") ?? "").isEmpty { event("code") } else { resume() }
        case "code": withCode(m["code"] as? String ?? "", manual: m["host"] as? String ?? "")
        case "start": showConnect(skip: false)
        case "reset": store.removeObject(forKey: "token"); showConnect(skip: true)
        case "buzz":
            if m["strong"] as? Bool == true { AudioServicesPlaySystemSound(kSystemSoundID_Vibrate) }
            UINotificationFeedbackGenerator().notificationOccurred(.success)
        default: break
        }
    }

    // Sayfa yalnızca eşleştiğimiz bilgisayara gidebilir.
    func webView(_ w: WKWebView, decidePolicyFor a: WKNavigationAction, decisionHandler done: @escaping (WKNavigationActionPolicy) -> Void) {
        guard let u = a.request.url else { return done(.cancel) }
        let ok = u.isFileURL || (u.scheme == "http" && "\(u.host ?? ""):\(u.port ?? 80)" == allowed)
        done(ok ? .allow : .cancel)
    }
    func webView(_ w: WKWebView, didFailProvisionalNavigation n: WKNavigation!, withError e: Error) {
        if (e as NSError).code != NSURLErrorCancelled { showConnect(skip: true) }
    }
    func webViewWebContentProcessDidTerminate(_ w: WKWebView) { showConnect(skip: false) }

    // MARK: bağlanma

    /// Kayıtlı bilgisayara dön; adresi değişmişse ağda yeniden ara.
    private func resume() {
        let token = store.string(forKey: "token") ?? "", host = store.string(forKey: "host") ?? ""
        event("searching", saved: true)
        job?.cancel()
        job = Task { @MainActor in
            var refused = false
            for round in 0..<4 where !refused {
                var hosts: [String] = []
                if round == 0, await isPc(host, 2.5) { hosts = [host] } else { hosts = await scan() }
                for h in hosts {
                    let r = await request(h, "/api/pair", ["token": token], 4)
                    if Task.isCancelled { return }
                    if r.code == 204 { return open(h, token) }
                    if r.code == 401 { refused = true }
                }
                if Task.isCancelled { return }
            }
            event(refused ? "code" : "notfound")
        }
    }

    private func withCode(_ code: String, manual: String) {
        guard code.count == 6, code.allSatisfy({ $0.isASCII && $0.isNumber }) else { return }
        event("searching")
        job?.cancel()
        job = Task { @MainActor in
            var hosts: [String] = []
            if !manual.isEmpty {
                let h = manual.contains(":") ? manual : "\(manual):\(port)"
                if h.allSatisfy({ "0123456789.:".contains($0) }), await isPc(h, 3) { hosts = [h] }
            } else {
                // İlk seferde iOS "yerel ağ" izni sorar; kullanıcı yanıtlayana kadar birkaç kez dene.
                for _ in 0..<5 where hosts.isEmpty && !Task.isCancelled {
                    hosts = await scan()
                    if hosts.isEmpty { try? await Task.sleep(nanoseconds: 900_000_000) }
                }
            }
            var wrong = false
            for h in hosts {
                let r = await request(h, "/api/code", ["code": code], 6)
                if Task.isCancelled { return }
                if r.code == 200, let j = try? JSONSerialization.jsonObject(with: r.data) as? [String: Any], let t = j["token"] as? String { return open(h, t) }
                if r.code == 401 { wrong = true }
            }
            if !Task.isCancelled { event(wrong ? "wrong" : "notfound") }
        }
    }

    private func open(_ host: String, _ token: String) {
        guard token.allSatisfy({ $0.isASCII && ($0.isLetter || $0.isNumber) }), let url = URL(string: "http://\(host)/#\(token)") else { return }
        store.set(host, forKey: "host"); store.set(token, forKey: "token")
        allowed = host; skipSaved = false
        web.load(URLRequest(url: url))
    }

    // MARK: ağ

    private func request(_ host: String, _ path: String, _ body: [String: String]?, _ timeout: TimeInterval) async -> (code: Int, data: Data) {
        guard let url = URL(string: "http://\(host)\(path)") else { return (0, Data()) }
        var r = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: timeout)
        if let body { r.httpMethod = "POST"; r.httpBody = try? JSONSerialization.data(withJSONObject: body) }
        guard let (d, res) = try? await session.data(for: r) else { return (0, Data()) }
        return ((res as? HTTPURLResponse)?.statusCode ?? 0, d)
    }

    private func isPc(_ host: String, _ timeout: TimeInterval) async -> Bool {
        if host.isEmpty { return false }
        let r = await request(host, "/api/hello", nil, timeout)
        return r.code == 200 && String(decoding: r.data.prefix(200), as: UTF8.self).contains("lol-on-toilet")
    }

    /// Telefonun bulunduğu yerel ağdaki 254 adresi yoklar.
    private func scan() async -> [String] {
        let all = Self.networks().flatMap { net in (1..<255).map { "\(net)\($0):\(port)" } }
        return await withTaskGroup(of: String?.self) { group in
            var next = all.makeIterator(), found: [String] = []
            for _ in 0..<64 { if let h = next.next() { group.addTask { await self.isPc(h, 1) ? h : nil } } }
            while let r = await group.next() {
                if let r { found.append(r) }
                if let h = next.next(), !Task.isCancelled { group.addTask { await self.isPc(h, 1) ? h : nil } }
            }
            return found
        }
    }

    private static func networks() -> [String] {
        var out = Set<String>(), list: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&list) == 0 else { return [] }
        defer { freeifaddrs(list) }
        var p = list
        while let i = p {
            defer { p = i.pointee.ifa_next }
            let name = String(cString: i.pointee.ifa_name)
            guard let a = i.pointee.ifa_addr, a.pointee.sa_family == UInt8(AF_INET), name.hasPrefix("en") || name.hasPrefix("bridge") else { continue }
            var host = [CChar](repeating: 0, count: Int(NI_MAXHOST))
            guard getnameinfo(a, socklen_t(a.pointee.sa_len), &host, socklen_t(host.count), nil, 0, NI_NUMERICHOST) == 0 else { continue }
            let parts = String(cString: host).split(separator: ".")
            guard parts.count == 4, let x = Int(parts[0]), let y = Int(parts[1]) else { continue }
            if x == 10 || (x == 192 && y == 168) || (x == 172 && (16...31).contains(y)) { out.insert(parts.prefix(3).joined(separator: ".") + ".") }
        }
        return Array(out)
    }
}
