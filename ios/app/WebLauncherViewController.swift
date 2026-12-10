import UIKit
import UniformTypeIdentifiers
import WebKit

private weak var gActiveWebLauncher: WebLauncherViewController?

private let webLogCallback: TmlIosLogCallback = { priority, msgPtr in
    guard let msgPtr = msgPtr else { return }
    let text = String(cString: msgPtr)
    let prefix = priority >= 6 ? "[ERR] " : ""
    IosLauncherState.shared.appendLog(prefix + text)
}

private let webStatusCallback: TmlIosStatusCallback = { titlePtr, detailPtr, progress in
    let title = titlePtr.map { String(cString: $0) } ?? ""
    let detail = detailPtr.map { String(cString: $0) } ?? ""
    let update: () -> Void = {
        gActiveWebLauncher?.updateStartupOverlay(title: title, detail: detail, progress: Int(progress))
    }
    if Thread.isMainThread {
        update()
    } else {
        DispatchQueue.main.async(execute: update)
    }
}

private let webHideStatusCallback: TmlIosHideStatusCallback = {
    let hide: () -> Void = {
        gActiveWebLauncher?.hideStartupOverlay()
    }
    if Thread.isMainThread {
        hide()
    } else {
        DispatchQueue.main.async(execute: hide)
    }
}

private let webToastCallback: TmlIosToastCallback = { msgPtr, _ in
    guard let msgPtr = msgPtr else { return }
    let text = String(cString: msgPtr)
    IosLauncherState.shared.appendLog("[Toast] " + text)
}

/// Serves bundled React launcher assets (`tMLPocket.app/ui/`) over `tmlpocket://app/...`
/// so ES modules, root-relative `/assets/*` paths, and `localStorage` work natively in WKWebView.
private final class BundleUiSchemeHandler: NSObject, WKURLSchemeHandler {
    private let rootURL: URL

    init(rootURL: URL) {
        self.rootURL = rootURL.standardizedFileURL
        super.init()
    }

    func webView(_ webView: WKWebView, start urlSchemeTask: WKURLSchemeTask) {
        guard let url = urlSchemeTask.request.url else {
            urlSchemeTask.didFailWithError(NSError(domain: NSURLErrorDomain, code: NSURLErrorBadURL))
            return
        }

        var relPath = url.path
        while relPath.hasPrefix("/") {
            relPath.removeFirst()
        }
        if relPath.isEmpty {
            relPath = "index.html"
        }

        let candidate = rootURL.appendingPathComponent(relPath).standardizedFileURL
        guard candidate.path.hasPrefix(rootURL.path + "/") || candidate.path == rootURL.path else {
            sendStatus(403, url: url, task: urlSchemeTask)
            return
        }

        let targetURL: URL
        if FileManager.default.fileExists(atPath: candidate.path) {
            targetURL = candidate
        } else {
            targetURL = rootURL.appendingPathComponent("index.html")
        }

        guard let data = try? Data(contentsOf: targetURL) else {
            sendStatus(404, url: url, task: urlSchemeTask)
            return
        }

        let mime = mimeType(for: targetURL.pathExtension.lowercased())
        let headers: [String: String] = [
            "Content-Type": mime,
            "Content-Length": String(data.count),
            "Access-Control-Allow-Origin": "*",
            "Cache-Control": "no-cache"
        ]
        if let response = HTTPURLResponse(url: url, statusCode: 200, httpVersion: "HTTP/1.1", headerFields: headers) {
            urlSchemeTask.didReceive(response)
            urlSchemeTask.didReceive(data)
            urlSchemeTask.didFinish()
        } else {
            urlSchemeTask.didFailWithError(NSError(domain: NSURLErrorDomain, code: NSURLErrorUnknown))
        }
    }

    func webView(_ webView: WKWebView, stop urlSchemeTask: WKURLSchemeTask) {
        // Local reads complete synchronously; nothing to cancel.
    }

    private func sendStatus(_ code: Int, url: URL, task: WKURLSchemeTask) {
        if let response = HTTPURLResponse(url: url, statusCode: code, httpVersion: "HTTP/1.1", headerFields: [:]) {
            task.didReceive(response)
            task.didFinish()
        } else {
            task.didFailWithError(NSError(domain: NSURLErrorDomain, code: NSURLErrorFileDoesNotExist))
        }
    }

    private func mimeType(for ext: String) -> String {
        switch ext {
        case "html", "htm": return "text/html; charset=utf-8"
        case "js", "mjs": return "application/javascript; charset=utf-8"
        case "css": return "text/css; charset=utf-8"
        case "json": return "application/json; charset=utf-8"
        case "svg": return "image/svg+xml"
        case "png": return "image/png"
        case "jpg", "jpeg": return "image/jpeg"
        case "webp": return "image/webp"
        case "woff2": return "font/woff2"
        case "woff": return "font/woff"
        case "ttf": return "font/ttf"
        case "txt": return "text/plain; charset=utf-8"
        default: return "application/octet-stream"
        }
    }
}

/// Milestone 2 iOS Launcher hosting the full React `ui/launcher` bundle inside `WKWebView`,
/// bridged 1:1 to `window.LauncherNative` with a floating JIT/Diagnostics sheet pill.
final class WebLauncherViewController: UIViewController, WKScriptMessageHandler, WKNavigationDelegate, UIDocumentPickerDelegate, UIAdaptivePresentationControllerDelegate {
    private static let scheme = "tmlpocket"

    private let state = IosLauncherState.shared
    private var webView: WKWebView!
    private let toolsPill = UIButton(type: .system)

    private var startupOverlay: UIView?
    private var startupCancelButton: UIButton?
    private var startupTitleLabel: UILabel?
    private var startupDetailLabel: UILabel?
    private var webReady = false
    private var launching = false
    private var pendingPickRequestId: String?
    private var pendingPickKind: String?
    private var lastProgressSnapshotTime: CFAbsoluteTime = 0

    override func viewDidLoad() {
        super.viewDidLoad()
        view.backgroundColor = .systemBackground

        gActiveWebLauncher = self
        installNativeCallbacks()

        state.onSnapshotChanged = { [weak self] in
            self?.pushSnapshot()
        }

        setupWebView()
        setupToolsPill()
        loadLauncherUI()

        NotificationCenter.default.addObserver(
            self,
            selector: #selector(handleDidBecomeActive),
            name: UIApplication.didBecomeActiveNotification,
            object: nil
        )
    }

    deinit {
        webView?.configuration.userContentController.removeScriptMessageHandler(forName: "launcherNative")
    }

    private func installNativeCallbacks() {
        tml_ios_set_callbacks(webLogCallback, webStatusCallback, webHideStatusCallback, webToastCallback)
    }

    private func setupWebView() {
        let config = WKWebViewConfiguration()
        config.allowsInlineMediaPlayback = true

        if let uiRoot = Bundle.main.resourceURL?.appendingPathComponent("ui", isDirectory: true) {
            config.setURLSchemeHandler(BundleUiSchemeHandler(rootURL: uiRoot), forURLScheme: Self.scheme)
        }

        let bridgeScript = """
        (function() {
          window.LauncherNative = {
            platform: 'ios',
            onmessage: null,
            postMessage: function(msg) {
              window.webkit.messageHandlers.launcherNative.postMessage(String(msg));
            }
          };
          window.__tmlDeliverBase64 = function(b64) {
            if (!window.LauncherNative || typeof window.LauncherNative.onmessage !== 'function') return;
            var bin = atob(b64);
            var bytes = new Uint8Array(bin.length);
            for (var i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
            var raw = new TextDecoder('utf-8').decode(bytes);
            window.LauncherNative.onmessage({ data: raw });
          };
        })();
        """
        let userScript = WKUserScript(source: bridgeScript, injectionTime: .atDocumentStart, forMainFrameOnly: true)
        config.userContentController.addUserScript(userScript)
        config.userContentController.add(self, name: "launcherNative")

        let wv = WKWebView(frame: .zero, configuration: config)
        wv.navigationDelegate = self
        wv.translatesAutoresizingMaskIntoConstraints = false
        wv.isOpaque = false
        wv.backgroundColor = .clear
        wv.scrollView.contentInsetAdjustmentBehavior = .never
        view.addSubview(wv)
        NSLayoutConstraint.activate([
            wv.topAnchor.constraint(equalTo: view.topAnchor),
            wv.leadingAnchor.constraint(equalTo: view.leadingAnchor),
            wv.trailingAnchor.constraint(equalTo: view.trailingAnchor),
            wv.bottomAnchor.constraint(equalTo: view.bottomAnchor)
        ])
        self.webView = wv
    }

    private func setupToolsPill() {
        toolsPill.translatesAutoresizingMaskIntoConstraints = false
        var config = UIButton.Configuration.plain()
        config.contentInsets = NSDirectionalEdgeInsets(top: 6, leading: 10, bottom: 6, trailing: 10)
        toolsPill.configuration = config
        toolsPill.titleLabel?.font = .monospacedSystemFont(ofSize: 11, weight: .semibold)
        toolsPill.layer.cornerRadius = 14
        toolsPill.layer.borderWidth = 1
        toolsPill.addTarget(self, action: #selector(openNativeTools), for: .touchUpInside)

        view.addSubview(toolsPill)
        NSLayoutConstraint.activate([
            toolsPill.topAnchor.constraint(equalTo: view.safeAreaLayoutGuide.topAnchor, constant: 6),
            toolsPill.trailingAnchor.constraint(equalTo: view.safeAreaLayoutGuide.trailingAnchor, constant: -10)
        ])
        refreshToolsPill()
    }

    private func refreshToolsPill() {
        let jit = tml_ios_is_jit_enabled() != 0
        if jit {
            toolsPill.setTitle("iOS JIT ●", for: .normal)
            toolsPill.setTitleColor(.systemGreen, for: .normal)
            toolsPill.backgroundColor = UIColor.black.withAlphaComponent(0.68)
            toolsPill.layer.borderColor = UIColor.systemGreen.withAlphaComponent(0.6).cgColor
        } else {
            toolsPill.setTitle("iOS JIT ○", for: .normal)
            toolsPill.setTitleColor(.systemOrange, for: .normal)
            toolsPill.backgroundColor = UIColor.black.withAlphaComponent(0.68)
            toolsPill.layer.borderColor = UIColor.systemOrange.withAlphaComponent(0.6).cgColor
        }
    }

    private func loadLauncherUI() {
        let dark = traitCollection.userInterfaceStyle == .dark
        let theme = dark ? "dark" : "light"
        let noticeRequired = state.noticeAccepted ? "false" : "true"
        if let url = URL(string: "\(Self.scheme)://app/index.html?system-theme=\(theme)&notice-required=\(noticeRequired)") {
            webView.load(URLRequest(url: url))
        }
    }

    @objc private func handleDidBecomeActive() {
        refreshToolsPill()
        pushSnapshot()
    }

    override func traitCollectionDidChange(_ previousTraitCollection: UITraitCollection?) {
        super.traitCollectionDidChange(previousTraitCollection)
        guard webReady else { return }
        let dark = traitCollection.userInterfaceStyle == .dark
        let js = "window.dispatchEvent(new CustomEvent('launcher:system-theme', { detail: { dark: \(dark ? "true" : "false") } }));"
        webView.evaluateJavaScript(js, completionHandler: nil)
    }

    @objc private func openNativeTools() {
        guard !launching, !state.busy else { return }
        let vc = LauncherViewController()
        vc.onDismiss = { [weak self] in
            gActiveWebLauncher = self
            self?.installNativeCallbacks()
            self?.refreshToolsPill()
            self?.pushSnapshot()
        }
        let nav = UINavigationController(rootViewController: vc)
        nav.modalPresentationStyle = .pageSheet
        present(nav, animated: true)
    }

    // MARK: - WKNavigationDelegate

    func webView(_ webView: WKWebView, decidePolicyFor navigationAction: WKNavigationAction,
                 decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
        let url = navigationAction.request.url
        decisionHandler(url?.scheme == Self.scheme && url?.host == "app" ? .allow : .cancel)
    }

    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) {
        webReady = true
        pushSnapshot()
    }

    // MARK: - WKScriptMessageHandler (JS -> Swift)

    func userContentController(_ userContentController: WKUserContentController, didReceive message: WKScriptMessage) {
        guard message.name == "launcherNative", message.frameInfo.isMainFrame,
              message.frameInfo.request.url?.scheme == Self.scheme,
              message.frameInfo.request.url?.host == "app",
              let raw = message.body as? String,
              let data = raw.data(using: .utf8),
              let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let id = json["id"] as? String,
              let method = json["method"] as? String else {
            return
        }
        let params = (json["params"] as? [String: Any]) ?? [:]
        dispatchRpc(id: id, method: method, params: params)
    }

    private func deliverToWeb(_ payload: [String: Any]) {
        guard webView != nil,
              let data = try? JSONSerialization.data(withJSONObject: payload, options: []) else {
            return
        }
        let b64 = data.base64EncodedString()
        let exec: () -> Void = { [weak self] in
            self?.webView?.evaluateJavaScript("window.__tmlDeliverBase64('\(b64)');", completionHandler: nil)
        }
        if Thread.isMainThread {
            exec()
        } else {
            DispatchQueue.main.async(execute: exec)
        }
    }

    private func replyOk(_ id: String, data: Any = true) {
        deliverToWeb(["id": id, "ok": true, "data": data])
    }

    private func replyErr(_ id: String, message: String) {
        deliverToWeb(["id": id, "ok": false, "error": message])
    }

    private func pushSnapshot() {
        guard webReady else { return }
        deliverToWeb(["event": "snapshot", "data": state.buildSnapshot()])
    }

    private func pushThrottledProgressSnapshot() {
        let now = CFAbsoluteTimeGetCurrent()
        guard now - lastProgressSnapshotTime >= 0.25 else { return }
        lastProgressSnapshotTime = now
        pushSnapshot()
    }

    // MARK: - RPC Dispatcher

    private func dispatchRpc(id: String, method: String, params: [String: Any]) {
        switch method {
        case "state", "refresh":
            replyOk(id, data: state.buildSnapshot())

        case "notice.accept":
            state.noticeAccepted = true
            replyOk(id, data: true)

        case "appearance.system":
            let dark = traitCollection.userInterfaceStyle == .dark
            replyOk(id, data: ["dark": dark])

        case "settings.save":
            guard !state.busy else { replyErr(id, message: "Wait for the current operation to finish."); return }
            if let prefs = params["preferences"] as? [String: Any] {
                state.updatePreferences(prefs)
            }
            replyOk(id, data: true)

        case "logs":
            replyOk(id, data: ["text": state.fullDiagnosticReport()])

        case "share", "gameDiagnostics.share", "crashReport.share", "crashReport.shareLatest", "crashReport.shareLauncher":
            let text = (params["text"] as? String) ?? state.fullDiagnosticReport()
            var items: [Any] = [text]
            if method != "share", let crashReport = state.latestRuntimeCrashReport() {
                items.append(crashReport)
            }
            let ac = UIActivityViewController(activityItems: items, applicationActivities: nil)
            ac.popoverPresentationController?.sourceView = view
            ac.popoverPresentationController?.sourceRect = toolsPill.frame
            present(ac, animated: true)
            replyOk(id, data: true)

        case "openExternal":
            guard let urlStr = params["url"] as? String, let url = URL(string: urlStr),
                  url.scheme?.lowercased() == "https", url.host != nil else {
                replyErr(id, message: "Expected an HTTPS link")
                return
            }
            UIApplication.shared.open(url, options: [:]) { opened in
                if opened { self.replyOk(id) } else { self.replyErr(id, message: "Could not open link") }
            }

        case "mods.enable":
            guard !state.busy else { replyErr(id, message: "Wait for the current operation to finish."); return }
            let ids = (params["ids"] as? [String]) ?? []
            let enabled = (params["enabled"] as? Bool) ?? true
            do {
                try state.setModsEnabled(ids: ids, enabled: enabled)
                replyOk(id, data: true)
            } catch {
                replyErr(id, message: error.localizedDescription)
            }

        case "mods.delete":
            guard !state.busy else { replyErr(id, message: "Wait for the current operation to finish."); return }
            let modId = (params["id"] as? String) ?? ""
            do {
                try state.deleteMod(id: modId)
                replyOk(id, data: true)
            } catch {
                replyErr(id, message: error.localizedDescription)
            }

        case "mods.icons":
            replyOk(id, data: [String: String]())

        case "packs.save":
            let name = (params["name"] as? String) ?? ""
            do {
                let pack = try state.saveModPack(name: name)
                replyOk(id, data: pack)
            } catch {
                replyErr(id, message: error.localizedDescription)
            }

        case "packs.apply":
            let name = (params["name"] as? String) ?? ""
            do {
                try state.applyModPack(name: name)
                replyOk(id, data: true)
            } catch {
                replyErr(id, message: error.localizedDescription)
            }

        case "packs.delete":
            let name = (params["name"] as? String) ?? ""
            do {
                try state.deleteModPack(name: name)
                replyOk(id, data: true)
            } catch {
                replyErr(id, message: error.localizedDescription)
            }

        case "packs.export":
            replyOk(id, data: state.listModPacks())

        case "patches.toggle":
            let patchId = (params["id"] as? String) ?? ""
            let enabled = (params["enabled"] as? Bool) ?? false
            state.togglePatch(id: patchId, enabled: enabled)
            replyOk(id, data: true)

        case "releases":
            let page = (params["page"] as? Int) ?? 1
            state.fetchGitHubReleases(page: page) { [weak self] result in
                DispatchQueue.main.async {
                    switch result {
                    case .success(let payload): self?.replyOk(id, data: payload)
                    case .failure(let err): self?.replyErr(id, message: err.localizedDescription)
                    }
                }
            }

        case "download":
            let releaseId = (params["id"] as? String) ?? ""
            state.downloadRelease(id: releaseId) { [weak self] result in
                DispatchQueue.main.async {
                    switch result {
                    case .success: self?.replyOk(id, data: true)
                    case .failure(let err): self?.replyErr(id, message: err.localizedDescription)
                    }
                }
            }

        case "cancel":
            state.cancelActiveOperation()
            replyOk(id, data: true)

        case "files.roots":
            replyOk(id, data: state.fileRoots())

        case "files.list":
            let rootId = (params["root"] as? String) ?? "storage"
            let path = (params["path"] as? String) ?? ""
            let query = (params["query"] as? String) ?? ""
            let sort = (params["sort"] as? String) ?? "name"
            let offset = (params["offset"] as? Int) ?? 0
            let limit = (params["limit"] as? Int) ?? 200
            DispatchQueue.global(qos: .userInitiated).async { [weak self] in
                guard let self = self else { return }
                let listing = self.state.listFiles(
                    rootId: rootId,
                    relativePath: path,
                    query: query,
                    sort: sort,
                    offset: offset,
                    limit: limit
                )
                self.replyOk(id, data: listing)
            }

        case "files.export":
            let rootId = (params["root"] as? String) ?? "storage"
            let relPath = (params["path"] as? String) ?? ""
            let name = (params["name"] as? String) ?? "export.json"
            let text = (params["text"] as? String) ?? ""
            guard let dir = state.resolveFileURL(rootId: rootId, relativePath: relPath) else {
                replyErr(id, message: "Invalid export destination")
                return
            }
            let safeName = (name as NSString).lastPathComponent
            let dest = dir.appendingPathComponent(safeName)
            do {
                try text.write(to: dest, atomically: true, encoding: .utf8)
                replyOk(id, data: true)
            } catch {
                replyErr(id, message: error.localizedDescription)
            }

        case "terraria.mobile.artwork":
            runImport(kind: "terraria-mobile-resume", urls: [], requestId: id)

        case "terraria.resources.remove":
            if pendingPickRequestId != nil && presentedViewController == nil {
                cancelPendingPick()
            }
            guard !launching, !state.busy, pendingPickRequestId == nil,
                  presentedViewController == nil else {
                replyErr(id, message: "Close the current sheet and wait for the current operation to finish.")
                return
            }
            guard params["confirmed"] as? Bool == true,
                  let kind = params["kind"] as? String, ["desktop", "mobile"].contains(kind) else {
                replyErr(id, message: "Choose desktop or mobile IPA resources and confirm removal in Games.")
                return
            }
            let target: TerrariaResourceStore.Target = kind == "desktop" ? .desktop : .mobileIPA
            state.removeTerrariaResources(target) { [weak self] result in
                guard let self = self else { return }
                self.pushSnapshot()
                switch result {
                case .success(let removal):
                    self.replyOk(id, data: ["removed": removal.removed])
                case .failure(let error):
                    self.replyErr(id, message: error.localizedDescription)
                }
            }

        case "import.pick":
            // A picker that has disappeared without a delegate callback must not lock future imports.
            if pendingPickRequestId != nil && presentedViewController == nil {
                cancelPendingPick()
            }
            guard !state.busy, pendingPickRequestId == nil else {
                replyErr(id, message: "Another import is already in progress")
                return
            }
            guard presentedViewController == nil, view.window != nil else {
                replyErr(id, message: "Close the current iOS sheet and try again.")
                return
            }
            let kind = (params["kind"] as? String) ?? ""
            pendingPickRequestId = id
            pendingPickKind = kind
            let content = kind.hasPrefix("terraria")
            let mobileIpa = kind == "terraria-mobile-ipa"
            let picker = UIDocumentPickerViewController(forOpeningContentTypes: content && !mobileIpa ? [.data, .folder] : [.data], asCopy: !content)
            picker.delegate = self
            picker.presentationController?.delegate = self
            picker.allowsMultipleSelection = kind == "mod" || (content && !mobileIpa)
            present(picker, animated: true)

        case "import":
            let kind = (params["kind"] as? String) ?? ""
            let files = (params["files"] as? [[String: Any]]) ?? []
            let resolvedURLs: [URL] = files.compactMap { entry in
                let root = (entry["root"] as? String) ?? "storage"
                let path = (entry["path"] as? String) ?? ""
                return state.resolveFileURL(rootId: root, relativePath: path)
            }
            guard !resolvedURLs.isEmpty else {
                replyErr(id, message: "No valid files selected.")
                return
            }
            runImport(kind: kind, urls: resolvedURLs, requestId: id)

        case "launch":
            handleLaunchRequest(id: id)

        case "files.permission":
            replyOk(id, data: true)
        case "storage.openFolder":
            replyErr(id, message: "Open Files and select the tML Pocket guest Documents folder.")

        case "controls.read":
            replyOk(id, data: state.readMobileControls())

        case "controls.save":
            do {
                let updated = try state.saveMobileControls(params: params)
                replyOk(id, data: updated)
            } catch {
                replyErr(id, message: error.localizedDescription)
            }

        case "controls.packs.list":
            replyOk(id, data: ["packs": [[String: Any]]()])

        case "terraria.mobile.inspect":
            replyOk(id, data: ["status": "unsupported", "packages": [[String: Any]](), "targetTml": NSNull(), "reason": "Choose Import IPA to prepare the Terraria mobile resources from Files."])

        case "terraria.mobile.convert":
            replyErr(
                id,
                message: "iOS apps cannot read the App Store Terraria app due to Apple sandboxing. Please import PC Terraria Content (.zip) or a GOG installer (.sh / .zip) instead."
            )

        case "terraria.mobile.openStore":
            if let url = URL(string: "https://apps.apple.com/app/terraria/id640364616") {
                UIApplication.shared.open(url, options: [:], completionHandler: nil)
            }
            replyOk(id, data: true)

        case "backups.list":
            replyErr(id, message: "Save backup management is unavailable in this build. Copy Players and Worlds in Files.")
        case "textures.list":
            replyErr(id, message: "Resource pack listing is unavailable in this build.")

        case "system.childProcessLimit":
            replyOk(id, data: "unsupported")

        case "system.memoryInfo":
            replyOk(id, data: state.systemMemoryInfo())

        case "crashReport.copy":
            UIPasteboard.general.string = state.fullDiagnosticReport()
            replyOk(id, data: true)
        case "crashReport.ready", "crashReport.dismiss":
            replyOk(id, data: true)

        default:
            replyErr(id, message: "Not yet available on iOS: \(method)")
        }
    }

    private func runImport(kind: String, urls: [URL], requestId: String, cleanupTempCopies: Bool = false) {
        guard !state.busy && !launching else { replyErr(requestId, message: "An operation is already running"); return }
        let mobileIpa = IosLauncherState.isMobileTerrariaIpaImport(kind: kind, urls: urls)
        let resumeMobile = kind == "terraria-mobile-resume"
        let preparingMobile = mobileIpa || resumeMobile
        let title = preparingMobile ? "Preparing Terraria IPA" : "Importing"
        state.busy = true
        state.operation = "import"
        state.statusMessage = title
        state.progressPercent = 0
        state.lastError = nil
        lastProgressSnapshotTime = 0
        pushSnapshot()
        let detail = resumeMobile ? "Reading stored mobile resources…" : "Reading \(urls.first?.lastPathComponent ?? kind)…"
        updateStartupOverlay(title: title, detail: detail, progress: 0, allowsCancellation: preparingMobile)

        DispatchQueue.global(qos: .userInitiated).async { [weak self, state] in
            guard let self = self else {
                if cleanupTempCopies { state.cleanupTempFiles(urls) }
                DispatchQueue.main.async {
                    state.busy = false
                    state.notifySnapshotChanged()
                }
                return
            }
            defer {
                if cleanupTempCopies {
                    self.state.cleanupTempFiles(urls)
                }
            }
            do {
                try self.state.importLocalFiles(kind: kind, urls: urls) { msg, pct in
                    DispatchQueue.main.async {
                        self.state.statusMessage = msg
                        self.state.progressPercent = pct
                        self.updateStartupOverlay(title: title, detail: msg, progress: pct,
                                                  allowsCancellation: preparingMobile)
                        self.pushThrottledProgressSnapshot()
                    }
                }
                DispatchQueue.main.async {
                    self.hideStartupOverlay()
                    self.state.busy = false
                    self.state.operation = "state"
                    self.state.progressPercent = -1
                    self.state.statusMessage = "Ready"
                    self.pushSnapshot()
                    if mobileIpa {
                        self.replyOk(requestId, data: ["mobilePrepared": true])
                    } else if IosLauncherState.isExternalTerrariaImport(kind: kind, urls: urls) {
                        self.replyOk(requestId, data: ["external": true])
                    } else {
                        self.replyOk(requestId, data: true)
                    }
                }
            } catch {
                self.state.appendLog("[Import] \(error.localizedDescription)")
                DispatchQueue.main.async {
                    self.hideStartupOverlay()
                    self.state.busy = false
                    self.state.operation = "state"
                    self.state.progressPercent = -1
                    self.state.statusMessage = "Ready"
                    self.state.lastError = error.localizedDescription
                    self.pushSnapshot()
                    self.replyErr(requestId, message: error.localizedDescription)
                }
            }
        }
    }

    // MARK: - UIDocumentPickerDelegate & UIAdaptivePresentationControllerDelegate

    func documentPickerWasCancelled(_ controller: UIDocumentPickerViewController) {
        cancelPendingPick()
    }

    func presentationControllerDidDismiss(_ presentationController: UIPresentationController) {
        cancelPendingPick()
    }

    private func cancelPendingPick() {
        guard let reqId = pendingPickRequestId else { return }
        pendingPickRequestId = nil
        pendingPickKind = nil
        replyOk(reqId, data: false)
    }

    func documentPicker(_ controller: UIDocumentPickerViewController, didPickDocumentsAt urls: [URL]) {
        guard let reqId = pendingPickRequestId, let kind = pendingPickKind else { return }
        pendingPickRequestId = nil
        pendingPickKind = nil
        guard !urls.isEmpty else {
            replyOk(reqId, data: false)
            return
        }
        runImport(kind: kind, urls: urls, requestId: reqId, cleanupTempCopies: !kind.hasPrefix("terraria"))
    }

    private func handleLaunchRequest(id: String) {
        guard !launching, !state.busy else {
            replyErr(id, message: "Launch already in progress")
            return
        }
        guard let tmlDll = state.findTmlAssembly() else {
            replyErr(id, message: "tModLoader is not installed. Download a release or import tModLoader.zip first.")
            return
        }
        if let tag = state.installedTmlVersion(), let issue = TmlReleaseProfile.incompatibility(for: tag) {
            replyErr(id, message: issue)
            return
        }
        guard let contentDir = state.findTerrariaContent() else {
            replyErr(id, message: "Terraria Content is missing. In Games, choose the complete owned desktop Terraria \(TmlReleaseProfile.baselineTerraria) Content folder or resource ZIP.")
            return
        }

        launching = true
        state.busy = true
        state.logTerrariaSelection(content: contentDir)
        updateStartupOverlay(title: "Checking resources", detail: ContentInventory.profile, progress: -1)
        ContentInventory.beforeLaunch(contentDir, checkMods: state.checkEnabledModDependencies) { [weak self, state] error in
            guard let self = self else { state.busy = false; return }
            if let error = error {
                self.launching = false
                self.state.busy = false
                self.state.lastError = error.localizedDescription
                self.state.appendLog("[Resources] Preflight failed: \(error.localizedDescription)")
                self.hideStartupOverlay()
                self.pushSnapshot()
                self.replyErr(id, message: error.localizedDescription)
                return
            }
            self.launchValidatedGame(id, tmlDll, contentDir)
        }
    }

    private func launchValidatedGame(_ id: String, _ tmlDll: URL, _ contentDir: URL) {
        let interpMode = state.applyRuntimeEnvironment()
        let bundlePath = Bundle.main.bundlePath
        let docsPath = state.docsDir.path
        let cachePath = state.cacheDir.path

        replyOk(id, data: ["handedOff": true])
        updateStartupOverlay(title: "Launching tModLoader", detail: "Initializing CoreCLR…", progress: -1)
        state.appendLog("[WebLauncher] Launching \(tmlDll.path) with Content=\(contentDir.path)")

        state.prepareGame(assembly: tmlDll, content: contentDir, mode: interpMode,
            progress: { [weak self] title, detail, percent in
                self?.updateStartupOverlay(title: title, detail: detail, progress: percent)
            }) { [weak self, state] failure in
            guard let self = self else { state.busy = false; return }
            if let failure = failure {
                self.finishGameLaunch(rc: -1, error: failure)
                return
            }
            tml_pocket_bridge_set_orientation(1)
            let rc = tml_ios_launch_game(
                bundlePath,
                docsPath,
                cachePath,
                tmlDll.path,
                contentDir.path,
                interpMode
            )
            tml_pocket_bridge_set_orientation(0)
            self.view.window?.makeKeyAndVisible()
            self.finishGameLaunch(rc: rc, error: String(cString: tml_ios_last_error()))
        }
    }

    private func finishGameLaunch(rc: Int32, error: String) {
        hideStartupOverlay()
        state.appendLog("[WebLauncher] Game exited with code \(rc). \(error)")
        launching = false
        state.busy = false
        refreshToolsPill()
        if rc != 0 {
            self.state.lastError = error.isEmpty ? "tModLoader exited with code \(rc)" : error
        }
        self.pushSnapshot()
        self.webView?.evaluateJavaScript(
            "window.dispatchEvent(new Event('launcher:game-returned'));",
            completionHandler: nil
        )
        if rc != 0 {
            let msg = error.isEmpty ? "tModLoader exited with code \(rc). Check View Logs or iOS JIT -> Share for details." : error
            let alert = UIAlertController(title: "Launch Failed", message: msg, preferredStyle: .alert)
            alert.addAction(UIAlertAction(title: "Open Logs", style: .default) { [weak self] _ in
                self?.openNativeTools()
            })
            alert.addAction(UIAlertAction(title: "OK", style: .cancel))
            self.present(alert, animated: true)
        }
    }

    // MARK: - Native Startup Overlay

    func updateStartupOverlay(title: String, detail: String, progress: Int, allowsCancellation: Bool = false) {
        if startupOverlay == nil {
            let overlay = UIView(frame: view.bounds)
            overlay.autoresizingMask = [.flexibleWidth, .flexibleHeight]
            overlay.backgroundColor = UIColor.black.withAlphaComponent(0.86)

            let spinner = UIActivityIndicatorView(style: .large)
            spinner.color = .white
            spinner.startAnimating()

            let tLabel = UILabel()
            tLabel.textColor = .white
            tLabel.font = .boldSystemFont(ofSize: 18)
            tLabel.textAlignment = .center

            let dLabel = UILabel()
            dLabel.textColor = .lightGray
            dLabel.font = .systemFont(ofSize: 14)
            dLabel.textAlignment = .center
            dLabel.numberOfLines = 0

            let cancel = UIButton(type: .system)
            cancel.setTitle("Cancel import", for: .normal)
            cancel.addTarget(self, action: #selector(cancelImportFromOverlay), for: .touchUpInside)
            let box = UIStackView(arrangedSubviews: [spinner, tLabel, dLabel, cancel])
            box.axis = .vertical
            box.spacing = 12
            box.alignment = .center
            box.translatesAutoresizingMaskIntoConstraints = false
            overlay.addSubview(box)
            NSLayoutConstraint.activate([
                box.centerXAnchor.constraint(equalTo: overlay.centerXAnchor),
                box.centerYAnchor.constraint(equalTo: overlay.centerYAnchor),
                box.leadingAnchor.constraint(greaterThanOrEqualTo: overlay.leadingAnchor, constant: 24),
                box.trailingAnchor.constraint(lessThanOrEqualTo: overlay.trailingAnchor, constant: -24)
            ])

            view.addSubview(overlay)
            startupOverlay = overlay
            startupTitleLabel = tLabel
            startupDetailLabel = dLabel
            startupCancelButton = cancel
        }

        startupCancelButton?.isHidden = !allowsCancellation
        startupTitleLabel?.text = title
        startupDetailLabel?.text = progress >= 0 ? "\(detail) (\(progress)%)" : detail
    }

    func hideStartupOverlay() {
        startupOverlay?.removeFromSuperview()
        startupOverlay = nil
        startupTitleLabel = nil
        startupDetailLabel = nil
        startupCancelButton = nil
    }

    @objc private func cancelImportFromOverlay() {
        state.cancelActiveOperation()
        startupCancelButton?.isEnabled = false
        startupDetailLabel?.text = "Cancelling import…"
    }
}
