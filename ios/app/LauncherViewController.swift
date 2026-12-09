import UIKit
import UniformTypeIdentifiers

private weak var gActiveLauncher: LauncherViewController?

private let cLogCallback: TmlIosLogCallback = { priority, msgPtr in
    guard let msgPtr = msgPtr else { return }
    let text = String(cString: msgPtr)
    let prefix = priority >= 6 ? "[ERR] " : ""
    IosLauncherState.shared.appendLog(prefix + text)
    DispatchQueue.main.async {
        gActiveLauncher?.refreshLogView()
    }
}

private let cStatusCallback: TmlIosStatusCallback = { titlePtr, detailPtr, progress in
    let title = titlePtr.map { String(cString: $0) } ?? ""
    let detail = detailPtr.map { String(cString: $0) } ?? ""
    let update: () -> Void = {
        gActiveLauncher?.updateStartupOverlay(title: title, detail: detail, progress: Int(progress))
    }
    if Thread.isMainThread {
        update()
    } else {
        DispatchQueue.main.async(execute: update)
    }
}

private let cHideStatusCallback: TmlIosHideStatusCallback = {
    let hide: () -> Void = {
        gActiveLauncher?.hideStartupOverlay()
    }
    if Thread.isMainThread {
        hide()
    } else {
        DispatchQueue.main.async(execute: hide)
    }
}

private let cToastCallback: TmlIosToastCallback = { msgPtr, _ in
    guard let msgPtr = msgPtr else { return }
    let text = String(cString: msgPtr)
    IosLauncherState.shared.appendLog("[Toast] " + text)
    DispatchQueue.main.async {
        gActiveLauncher?.refreshLogView()
    }
}

final class LauncherViewController: UIViewController, UIDocumentPickerDelegate {
    var onDismiss: (() -> Void)?

    private enum ImportKind {
        case tmodloader
        case terrariaContent
        case mods
    }

    private let scrollView = UIScrollView()
    private let stackView = UIStackView()

    private let jitBadge = UILabel()
    private let infoLabel = UILabel()
    private let modeControl = UISegmentedControl(items: ["Auto (JIT)", "RyuJIT", "No-JIT"])
    private let runtimeLockHint = UILabel()
    private let perfControl = UISegmentedControl(items: ["Perf: Auto", "Perf: Low-RAM", "Perf: Off"])
    private let scaleControl = UISegmentedControl(items: ["Scale: 100%", "Scale: 80%", "Scale: 65%"])
    private let filesStatusLabel = UILabel()

    private let selfTestButton = UIButton(type: .system)
    private let importTmlButton = UIButton(type: .system)
    private let importContentButton = UIButton(type: .system)
    private let importModsButton = UIButton(type: .system)
    private let launchButton = UIButton(type: .system)
    private let logTextView = UITextView()

    private var startupOverlay: UIView?
    private var startupTitleLabel: UILabel?
    private var startupDetailLabel: UILabel?

    private var activeImport: ImportKind?
    private var busy = false
    private let sharedState = IosLauncherState.shared

    private var docsDir: URL { sharedState.docsDir }
    private var cacheDir: URL { sharedState.cacheDir }
    private var tmlDir: URL { sharedState.tmlDir }
    private var terrariaDir: URL { sharedState.terrariaDir }
    private var modsDir: URL { sharedState.modsDir }

    override func viewDidLoad() {
        super.viewDidLoad()
        title = "iOS JIT & Diagnostics"
        view.backgroundColor = .systemGroupedBackground

        if presentingViewController != nil {
            navigationItem.leftBarButtonItem = UIBarButtonItem(
                barButtonSystemItem: .done,
                target: self,
                action: #selector(dismissSheet)
            )
        }

        navigationItem.rightBarButtonItems = [
            UIBarButtonItem(barButtonSystemItem: .action, target: self, action: #selector(shareLogs)),
            UIBarButtonItem(barButtonSystemItem: .refresh, target: self, action: #selector(refreshDiagnostics))
        ]

        gActiveLauncher = self
        tml_ios_set_callbacks(cLogCallback, cStatusCallback, cHideStatusCallback, cToastCallback)

        buildUI()
        syncControlsFromState()
        refreshLogView()
        refreshDiagnostics()

        NotificationCenter.default.addObserver(
            self,
            selector: #selector(refreshDiagnostics),
            name: UIApplication.didBecomeActiveNotification,
            object: nil
        )
    }

    private func buildUI() {
        scrollView.translatesAutoresizingMaskIntoConstraints = false
        view.addSubview(scrollView)
        NSLayoutConstraint.activate([
            scrollView.topAnchor.constraint(equalTo: view.safeAreaLayoutGuide.topAnchor),
            scrollView.leadingAnchor.constraint(equalTo: view.leadingAnchor),
            scrollView.trailingAnchor.constraint(equalTo: view.trailingAnchor),
            scrollView.bottomAnchor.constraint(equalTo: view.bottomAnchor)
        ])

        stackView.axis = .vertical
        stackView.spacing = 12
        stackView.translatesAutoresizingMaskIntoConstraints = false
        scrollView.addSubview(stackView)
        NSLayoutConstraint.activate([
            stackView.topAnchor.constraint(equalTo: scrollView.topAnchor, constant: 16),
            stackView.leadingAnchor.constraint(equalTo: scrollView.leadingAnchor, constant: 16),
            stackView.trailingAnchor.constraint(equalTo: scrollView.trailingAnchor, constant: -16),
            stackView.bottomAnchor.constraint(equalTo: scrollView.bottomAnchor, constant: -24),
            stackView.widthAnchor.constraint(equalTo: scrollView.widthAnchor, constant: -32)
        ])

        // 1. Diagnostics Card
        jitBadge.font = .boldSystemFont(ofSize: 15)
        jitBadge.textAlignment = .center
        jitBadge.layer.cornerRadius = 8
        jitBadge.layer.masksToBounds = true
        jitBadge.heightAnchor.constraint(equalToConstant: 36).isActive = true

        infoLabel.font = .monospacedSystemFont(ofSize: 12, weight: .regular)
        infoLabel.numberOfLines = 0
        infoLabel.textColor = .secondaryLabel

        modeControl.selectedSegmentIndex = 0

        let availBytes = tml_ios_available_memory_bytes()
        let constrainedRam = availBytes > 0 && availBytes < UInt64(2500) * 1024 * 1024
        perfControl.selectedSegmentIndex = constrainedRam ? 1 : 0
        scaleControl.selectedSegmentIndex = constrainedRam ? 1 : 0

        runtimeLockHint.font = .systemFont(ofSize: 11)
        runtimeLockHint.textColor = .secondaryLabel
        runtimeLockHint.numberOfLines = 0
        runtimeLockHint.isHidden = true

        stackView.addArrangedSubview(makeCard(title: "1. Device & Runtime Diagnostics", views: [
            jitBadge,
            infoLabel,
            modeControl,
            runtimeLockHint,
            perfControl,
            scaleControl
        ]))

        // 2. Self-Test Card
        configureButton(selfTestButton, title: "Run All Tests", color: .systemBlue)
        selfTestButton.addTarget(self, action: #selector(runSelfTest), for: .touchUpInside)

        let selfTestHint = UILabel()
        selfTestHint.text = "Tests CoreCLR 11, JIT, C bridge, MonoMod ARM64 hooks, SDL3/SDL2-compat, FNA3D Metal, and FAudio. No Terraria files required."
        selfTestHint.font = .systemFont(ofSize: 12)
        selfTestHint.textColor = .secondaryLabel
        selfTestHint.numberOfLines = 0

        stackView.addArrangedSubview(makeCard(title: "Run All Tests", views: [
            selfTestHint,
            selfTestButton
        ]))

        // 3. Game Files & Launch Card
        filesStatusLabel.font = .monospacedSystemFont(ofSize: 12, weight: .regular)
        filesStatusLabel.numberOfLines = 0

        let filesHint = UILabel()
        filesHint.text = "Import ZIPs below or drop files via Apple Files app -> On My iPhone -> tML Pocket -> games/."
        filesHint.font = .systemFont(ofSize: 12)
        filesHint.textColor = .secondaryLabel
        filesHint.numberOfLines = 0

        configureButton(importTmlButton, title: "Import tModLoader .zip", color: .secondarySystemFill, titleColor: .label)
        importTmlButton.addTarget(self, action: #selector(importTmlTapped), for: .touchUpInside)

        configureButton(importContentButton, title: "Import Terraria (.zip / .sh / .exe / .ipa)", color: .secondarySystemFill, titleColor: .label)
        importContentButton.addTarget(self, action: #selector(importContentTapped), for: .touchUpInside)

        configureButton(importModsButton, title: "Import Mods (.tmod)", color: .secondarySystemFill, titleColor: .label)
        importModsButton.addTarget(self, action: #selector(importModsTapped), for: .touchUpInside)

        configureButton(launchButton, title: "Launch tModLoader", color: .systemGreen)
        launchButton.addTarget(self, action: #selector(launchGameTapped), for: .touchUpInside)

        let importRow = UIStackView(arrangedSubviews: [importTmlButton, importContentButton])
        importRow.axis = .horizontal
        importRow.distribution = .fillEqually
        importRow.spacing = 8

        stackView.addArrangedSubview(makeCard(title: "3. Game Packages & Launch", views: [
            filesStatusLabel,
            filesHint,
            importRow,
            importModsButton,
            launchButton
        ]))

        // 4. Live Log Panel
        logTextView.font = .monospacedSystemFont(ofSize: 11, weight: .regular)
        logTextView.isEditable = false
        logTextView.backgroundColor = .black
        logTextView.textColor = .systemGreen
        logTextView.layer.cornerRadius = 8
        logTextView.heightAnchor.constraint(equalToConstant: 240).isActive = true

        let copyBtn = UIButton(type: .system)
        configureButton(copyBtn, title: "Copy Logs to Clipboard", color: .secondarySystemFill, titleColor: .label)
        copyBtn.addTarget(self, action: #selector(copyLogs), for: .touchUpInside)

        stackView.addArrangedSubview(makeCard(title: "4. Live Diagnostics Log", views: [
            logTextView,
            copyBtn
        ]))
    }

    private func makeCard(title: String, views: [UIView]) -> UIView {
        let card = UIView()
        card.backgroundColor = .secondarySystemGroupedBackground
        card.layer.cornerRadius = 12

        let inner = UIStackView()
        inner.axis = .vertical
        inner.spacing = 10
        inner.translatesAutoresizingMaskIntoConstraints = false

        let header = UILabel()
        header.text = title
        header.font = .boldSystemFont(ofSize: 15)
        inner.addArrangedSubview(header)
        views.forEach { inner.addArrangedSubview($0) }

        card.addSubview(inner)
        NSLayoutConstraint.activate([
            inner.topAnchor.constraint(equalTo: card.topAnchor, constant: 12),
            inner.leadingAnchor.constraint(equalTo: card.leadingAnchor, constant: 12),
            inner.trailingAnchor.constraint(equalTo: card.trailingAnchor, constant: -12),
            inner.bottomAnchor.constraint(equalTo: card.bottomAnchor, constant: -12)
        ])
        return card
    }

    private func configureButton(_ button: UIButton, title: String, color: UIColor, titleColor: UIColor = .white) {
        button.setTitle(title, for: .normal)
        button.setTitleColor(titleColor, for: .normal)
        button.titleLabel?.font = .boldSystemFont(ofSize: 14)
        button.backgroundColor = color
        button.layer.cornerRadius = 8
        button.heightAnchor.constraint(equalToConstant: 42).isActive = true
    }

    @objc private func refreshDiagnostics() {
        let jit = tml_ios_is_jit_enabled() != 0
        let coreClrReady = tml_ios_is_coreclr_initialized() != 0
        if jit {
            jitBadge.text = "Debugger attached (CS_DEBUGGED)"
            jitBadge.backgroundColor = UIColor.systemGreen.withAlphaComponent(0.2)
            jitBadge.textColor = .systemGreen
        } else {
            jitBadge.text = "Process debug flag is clear"
            jitBadge.backgroundColor = UIColor.systemOrange.withAlphaComponent(0.2)
            jitBadge.textColor = .systemOrange
        }

        let operationBusy = busy || sharedState.busy
        modeControl.isEnabled = !coreClrReady && !operationBusy
        perfControl.isEnabled = !operationBusy
        scaleControl.isEnabled = !operationBusy
        importTmlButton.isEnabled = !operationBusy
        importContentButton.isEnabled = !operationBusy
        importModsButton.isEnabled = !operationBusy
        selfTestButton.isEnabled = !operationBusy
        navigationItem.leftBarButtonItem?.isEnabled = !operationBusy
        isModalInPresentation = operationBusy
        navigationController?.isModalInPresentation = operationBusy
        runtimeLockHint.isHidden = !coreClrReady
        runtimeLockHint.text = "CoreCLR is already initialized for this session; restart app to change runtime mode."

        let availBytes = tml_ios_available_memory_bytes()
        let physBytes = tml_ios_physical_memory_bytes()
        let pssKiB = tml_pocket_bridge_recent_process_pss_kib()
        let availGB = Double(availBytes) / (1024.0 * 1024.0 * 1024.0)
        let physGB = Double(physBytes) / (1024.0 * 1024.0 * 1024.0)
        let usedMB = Double(pssKiB) / 1024.0
        let screen = UIScreen.main.nativeBounds.size

        infoLabel.text = String(
            format: "Device: %@ (iOS %@)\nDisplay: %.0fx%.0f px\nRAM Budget: %.2f GB avail / %.2f GB phys (App: %.0f MB)\nBundle: %@",
            UIDevice.current.model,
            UIDevice.current.systemVersion,
            max(screen.width, screen.height),
            min(screen.width, screen.height),
            availGB,
            physGB,
            usedMB,
            Bundle.main.bundleURL.lastPathComponent
        )

        let tmlDll = findTmlAssembly()
        let contentDir = findTerrariaContent()
        let modCount = countInstalledMods()
        let tag = sharedState.installedTmlVersion()
        let versionIssue = tag.flatMap(TmlReleaseProfile.incompatibility(for:))
        let tmlState = tag ?? "Missing. Download \(TmlReleaseProfile.baselineTag) in Games."
        let contentState = contentDir != nil ? "Baseline resources detected" : "Import the complete desktop Terraria \(TmlReleaseProfile.baselineTerraria) Content folder or ZIP."
        filesStatusLabel.text = "tModLoader: \(tmlState)\nTerraria Content: \(contentState)\nMods: \(modCount) .tmod file(s) in userdata/Mods"
        if let issue = versionIssue { filesStatusLabel.text?.append("\n\n" + issue) }

        launchButton.isEnabled = !operationBusy && tmlDll != nil && contentDir != nil && versionIssue == nil
        launchButton.alpha = launchButton.isEnabled ? 1.0 : 0.45
    }

    private func findTmlAssembly() -> URL? {
        return sharedState.findTmlAssembly()
    }

    private func findTerrariaContent() -> URL? {
        return sharedState.findTerrariaContent()
    }

    @objc private func dismissSheet() {
        guard !busy, !sharedState.busy else { return }
        _ = applyRuntimeToggles()
        dismiss(animated: true) { [weak self] in
            self?.onDismiss?()
        }
    }

    private func syncControlsFromState() {
        let prefs = sharedState.readPreferences()
        let runtimeMode = (prefs["iosRuntimeMode"] as? String) ?? "auto"
        let scale = (prefs["renderResolutionPercent"] as? Int) ?? 100
        let perfPreset = (prefs["iosPerfPreset"] as? String) ?? "recommended"
        let patches = sharedState.enabledPatchIds()

        switch runtimeMode {
        case "jit": modeControl.selectedSegmentIndex = 1
        case "interpreter": modeControl.selectedSegmentIndex = 2
        default: modeControl.selectedSegmentIndex = 0
        }
        if !patches.contains("mobile-perf") {
            perfControl.selectedSegmentIndex = 2
        } else if perfPreset == "low-end" {
            perfControl.selectedSegmentIndex = 1
        } else {
            perfControl.selectedSegmentIndex = 0
        }
        if scale <= 65 {
            scaleControl.selectedSegmentIndex = 2
        } else if scale <= 80 {
            scaleControl.selectedSegmentIndex = 1
        } else {
            scaleControl.selectedSegmentIndex = 0
        }
    }

    private func countInstalledMods() -> Int {
        return sharedState.countInstalledMods()
    }

    private func applyRuntimeToggles() -> Int32 {
        let runtimeMode: String
        switch modeControl.selectedSegmentIndex {
        case 1: runtimeMode = "jit"
        case 2: runtimeMode = "interpreter"
        default: runtimeMode = "auto"
        }
        let scalePercents = [100, 80, 65]
        let scalePct = scalePercents[min(max(0, scaleControl.selectedSegmentIndex), scalePercents.count - 1)]

        var patchIds = sharedState.enabledPatchIds()
        let perfPreset: String
        let memMode: String
        switch perfControl.selectedSegmentIndex {
        case 0:
            patchIds.insert("mobile-perf")
            perfPreset = "recommended"
            memMode = "balanced"
        case 1:
            patchIds.insert("mobile-perf")
            perfPreset = "low-end"
            memMode = "aggressive"
        default:
            patchIds.remove("mobile-perf")
            perfPreset = "recommended"
            memMode = "balanced"
        }

        sharedState.updatePreferences([
            "iosRuntimeMode": runtimeMode,
            "renderResolutionPercent": scalePct,
            "iosPerfPreset": perfPreset,
            "managedMemoryMode": memMode,
            "enabledPatches": Array(patchIds).sorted()
        ])
        return sharedState.applyRuntimeEnvironment()
    }

    @objc private func runSelfTest() {
        guard !busy, !sharedState.busy else { return }
        busy = true
        selfTestButton.isEnabled = false
        launchButton.isEnabled = false

        let interpMode = applyRuntimeToggles()
        appendLog("[Launcher] Running complete system test...")
        sharedState.busy = true
        isModalInPresentation = true
        refreshDiagnostics()
        SystemQualification.run(state: sharedState, mode: interpMode, progress: { [weak self] phase in
            self?.appendLog("[Test] " + phase)
        }) { [weak self, state = sharedState] result in
            state.busy = false
            guard let self = self else { return }
            self.busy = false
            self.isModalInPresentation = false
            self.selfTestButton.isEnabled = true
            self.refreshDiagnostics()
            switch result {
            case .success((let url, let summary)):
                self.appendLog(summary)
                let share = UIActivityViewController(activityItems: [url], applicationActivities: nil)
                share.popoverPresentationController?.sourceView = self.selfTestButton
                share.popoverPresentationController?.sourceRect = self.selfTestButton.bounds
                self.present(share, animated: true)
            case .failure(let error):
                self.appendLog("System test report failed: " + error.localizedDescription)
            }
        }
    }

    @objc private func launchGameTapped() {
        guard !busy, !sharedState.busy, let tmlDll = findTmlAssembly(), let contentDir = findTerrariaContent() else { return }
        if let tag = sharedState.installedTmlVersion(), let issue = TmlReleaseProfile.incompatibility(for: tag) {
            appendLog(issue)
            return
        }
        busy = true
        sharedState.busy = true
        sharedState.logTerrariaSelection(content: contentDir)
        refreshDiagnostics()

        updateStartupOverlay(title: "Checking resources", detail: ContentInventory.profile, progress: -1)
        ContentInventory.beforeLaunch(contentDir, checkMods: sharedState.checkEnabledModDependencies) { [weak self, state = sharedState] error in
            guard let self = self else { state.busy = false; return }
            if let error = error {
                self.hideStartupOverlay()
                self.appendLog(error.localizedDescription)
                self.busy = false
                self.sharedState.busy = false
                self.selfTestButton.isEnabled = true
                self.refreshDiagnostics()
                return
            }
            self.launchValidatedGame(tmlDll, contentDir)
        }
    }

    private func launchValidatedGame(_ tmlDll: URL, _ contentDir: URL) {
        let interpMode = applyRuntimeToggles()
        let bundlePath = Bundle.main.bundlePath
        let docsPath = docsDir.path
        let cachePath = cacheDir.path

        updateStartupOverlay(title: "Launching tModLoader", detail: "Initializing CoreCLR…", progress: -1)
        appendLog("[Launcher] Launching \(tmlDll.path) with Content=\(contentDir.path)")

        sharedState.prepareGame(assembly: tmlDll, content: contentDir, mode: interpMode,
            progress: { [weak self] title, detail, percent in
                self?.updateStartupOverlay(title: title, detail: detail, progress: percent)
            }) { [weak self, state = sharedState] failure in
            guard let self = self else { state.busy = false; return }
            if let failure = failure {
                self.hideStartupOverlay()
                self.appendLog(failure)
                self.busy = false
                state.busy = false
                self.selfTestButton.isEnabled = true
                self.refreshDiagnostics()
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
            self.hideStartupOverlay()
            let err = String(cString: tml_ios_last_error())
            self.appendLog("[Launcher] Game process exited with code \(rc). \(err)")
            self.busy = false
            state.busy = false
            self.selfTestButton.isEnabled = true
            self.refreshDiagnostics()
        }
    }

    @objc private func importTmlTapped() {
        presentDocumentPicker(for: .tmodloader, types: [UTType.data], multiSelect: false)
    }

    @objc private func importContentTapped() {
        presentDocumentPicker(for: .terrariaContent, types: [UTType.data, UTType.folder], multiSelect: true)
    }

    @objc private func importModsTapped() {
        presentDocumentPicker(for: .mods, types: [UTType.data], multiSelect: true)
    }

    private func presentDocumentPicker(for kind: ImportKind, types: [UTType], multiSelect: Bool) {
        activeImport = kind
        let picker = UIDocumentPickerViewController(forOpeningContentTypes: types, asCopy: !types.contains(.folder))
        picker.delegate = self
        picker.allowsMultipleSelection = multiSelect
        present(picker, animated: true)
    }

    func documentPickerWasCancelled(_ controller: UIDocumentPickerViewController) {
        activeImport = nil
    }

    func documentPicker(_ controller: UIDocumentPickerViewController, didPickDocumentsAt urls: [URL]) {
        guard !urls.isEmpty, let kind = activeImport else { return }
        activeImport = nil
        guard !busy, !sharedState.busy else { return }
        if kind == .mods {
            importModFiles(urls)
            return
        }

        let url = urls[0]
        let importKind = (kind == .tmodloader) ? "tml" : "terraria-gog"
        let label = (kind == .tmodloader) ? "tModLoader" : "Terraria Content"

        busy = true
        sharedState.busy = true
        refreshDiagnostics()
        let external = IosLauncherState.isExternalTerrariaImport(kind: importKind, urls: urls)
        appendLog("[Import] \(external ? "Receiving" : "Extracting") \(url.lastPathComponent)...")
        updateStartupOverlay(title: "Importing \(label)", detail: "Reading archive...", progress: 0)

        DispatchQueue.global(qos: .userInitiated).async { [weak self, state = sharedState] in
            guard let self = self else {
                if kind != .terrariaContent { state.cleanupTempFiles(urls) }
                DispatchQueue.main.async {
                    state.busy = false
                    state.notifySnapshotChanged()
                }
                return
            }
            defer { if kind != .terrariaContent { self.sharedState.cleanupTempFiles(urls) } }
            do {
                try self.sharedState.importLocalFiles(kind: importKind, urls: urls) { msg, pct in
                    DispatchQueue.main.async {
                        self.updateStartupOverlay(title: "Importing \(label)", detail: msg, progress: pct)
                    }
                }
                DispatchQueue.main.async {
                    self.hideStartupOverlay()
                    self.appendLog(external
                        ? "[Import] External source saved; game resources not installed."
                        : "[Import] \(label) extraction complete.")
                    self.busy = false
                    self.sharedState.busy = false
                    self.sharedState.notifySnapshotChanged()
                    self.refreshDiagnostics()
                }
            } catch {
                DispatchQueue.main.async {
                    self.hideStartupOverlay()
                    self.appendLog("[ERR] Import failed: \(error.localizedDescription)")
                    self.busy = false
                    self.sharedState.busy = false
                    self.sharedState.notifySnapshotChanged()
                    self.refreshDiagnostics()
                }
            }
        }
    }

    private func importModFiles(_ urls: [URL]) {
        defer { sharedState.cleanupTempFiles(urls) }
        do {
            try sharedState.importLocalFiles(kind: "mod", urls: urls) { _, _ in }
            appendLog("[Import] Imported \(urls.count) mod file(s) into userdata/Mods.")
        } catch {
            appendLog("[ERR] Failed to import mod(s): \(error.localizedDescription)")
        }
        refreshDiagnostics()
    }

    func appendLog(_ line: String) {
        sharedState.appendLog(line)
        refreshLogView()
    }

    func refreshLogView() {
        logTextView.text = sharedState.currentLogLines().joined(separator: "\n")
        if !logTextView.text.isEmpty {
            let range = NSRange(location: max(0, logTextView.text.count - 1), length: 1)
            logTextView.scrollRangeToVisible(range)
        }
    }

    func updateStartupOverlay(title: String, detail: String, progress: Int) {
        if startupOverlay == nil {
            let overlay = UIView(frame: view.bounds)
            overlay.autoresizingMask = [.flexibleWidth, .flexibleHeight]
            overlay.backgroundColor = UIColor.black.withAlphaComponent(0.82)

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

            let box = UIStackView(arrangedSubviews: [spinner, tLabel, dLabel])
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
        }

        startupTitleLabel?.text = title
        startupDetailLabel?.text = progress >= 0 ? "\(detail) (\(progress)%)" : detail
    }

    func hideStartupOverlay() {
        startupOverlay?.removeFromSuperview()
        startupOverlay = nil
        startupTitleLabel = nil
        startupDetailLabel = nil
    }

    @objc private func copyLogs() {
        UIPasteboard.general.string = fullLogReport()
        appendLog("[Launcher] Copied diagnostic log to clipboard.")
    }

    @objc private func shareLogs() {
        let report = fullLogReport()
        let diagnostics = docsDir.appendingPathComponent("Diagnostics", isDirectory: true)
        let files = (try? FileManager.default.contentsOfDirectory(at: diagnostics,
            includingPropertiesForKeys: [.contentModificationDateKey], options: [.skipsHiddenFiles])) ?? []
        let latestReport = files.filter {
            $0.pathExtension == "json" &&
                ($0.lastPathComponent.hasPrefix("system-") || $0.lastPathComponent.hasPrefix("watchdog-"))
        }.compactMap { url -> (URL, Date)? in
            guard let date = try? url.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate
                else { return nil }
            return (url, date)
        }.max { $0.1 < $1.1 }?.0
        var items: [Any] = [report]
        if let latestReport = latestReport {
            items.append(latestReport)
        }
        if let crashReport = sharedState.latestRuntimeCrashReport() {
            items.append(crashReport)
        }
        let ac = UIActivityViewController(activityItems: items, applicationActivities: nil)
        ac.popoverPresentationController?.barButtonItem = navigationItem.rightBarButtonItems?.first
        present(ac, animated: true)
    }

    private func fullLogReport() -> String {
        return sharedState.fullDiagnosticReport()
    }
}
