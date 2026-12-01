// Taku65KeyDisplayPlugin (macOS) - 仿 Taku 65 屏幕的桌面按键显示小应用
// 只在屏幕上显示当前按下的键，不记录、不保存、不联网。
// 编译：在本文件夹运行 ./build.sh（需要 Xcode Command Line Tools）

import Cocoa
import ApplicationServices
import ImageIO
import QuartzCore

// MARK: - 常量

let kAppName = "Taku65KeyDisplayPlugin"
let kDisplaySize: CGFloat = 128          // 窗口固定 128×128（点）
let kEdgeMargin: CGFloat = 24            // 默认位置离屏幕右下角的距离
let kAllowedSpeeds: [Double] = [0.5, 0.75, 1.0, 1.5]
let kDefaultSpeed: Double = 0.75
let kBackground = NSColor(srgbRed: 18.0 / 255, green: 18.0 / 255, blue: 18.0 / 255, alpha: 1)
let kOrange = NSColor(srgbRed: 232.0 / 255, green: 110.0 / 255, blue: 20.0 / 255, alpha: 1)
let kLaunchAgentLabel = "com.taku65.keydisplayplugin"

// MARK: - 键码映射（macOS 虚拟键码 -> 固件里的 KC_ 名称）

enum KeyMap {
    static let keyDown: [UInt16: String] = [
        // 字母
        0: "KC_A", 11: "KC_B", 8: "KC_C", 2: "KC_D", 14: "KC_E", 3: "KC_F", 5: "KC_G",
        4: "KC_H", 34: "KC_I", 38: "KC_J", 40: "KC_K", 37: "KC_L", 46: "KC_M", 45: "KC_N",
        31: "KC_O", 35: "KC_P", 12: "KC_Q", 15: "KC_R", 1: "KC_S", 17: "KC_T", 32: "KC_U",
        9: "KC_V", 13: "KC_W", 7: "KC_X", 16: "KC_Y", 6: "KC_Z",
        // 数字
        29: "KC_0", 18: "KC_1", 19: "KC_2", 20: "KC_3", 21: "KC_4",
        23: "KC_5", 22: "KC_6", 26: "KC_7", 28: "KC_8", 25: "KC_9",
        // 符号
        27: "KC_MINS", 24: "KC_EQL", 33: "KC_LBRC", 30: "KC_RBRC", 42: "KC_BSLS",
        41: "KC_SCLN", 39: "KC_QUOT", 50: "KC_GRV", 10: "KC_GRV", 43: "KC_COMM",
        47: "KC_DOT", 44: "KC_SLSH",
        // 编辑与控制
        36: "KC_ENT", 48: "KC_TAB", 49: "KC_SPC", 51: "KC_BSPC", 53: "KC_ESC",
        117: "KC_DEL", 115: "KC_HOME", 119: "KC_END", 116: "KC_PGUP", 121: "KC_PGDN",
        114: "KC_INS",                                       // Help 键（老式键盘上的 Insert 位置）
        123: "KC_LEFT", 124: "KC_RGHT", 125: "KC_DOWN", 126: "KC_UP",
        // 功能键
        122: "KC_F1", 120: "KC_F2", 99: "KC_F3", 118: "KC_F4", 96: "KC_F5", 97: "KC_F6",
        98: "KC_F7", 100: "KC_F8", 101: "KC_F9", 109: "KC_F10", 103: "KC_F11", 111: "KC_F12",
        105: "KC_PSCR", 107: "KC_SLCK", 113: "KC_PAUS",      // F13 / F14 / F15
        // 小键盘
        82: "KC_P0", 83: "KC_P1", 84: "KC_P2", 85: "KC_P3", 86: "KC_P4",
        87: "KC_P5", 88: "KC_P6", 89: "KC_P7", 91: "KC_P8", 92: "KC_P9",
        65: "KC_PDOT", 67: "KC_PAST", 69: "KC_PPLS", 75: "KC_PSLS", 78: "KC_PMNS",
        76: "KC_PENT", 81: "KC_EQL", 71: "KC_NLCK",          // 小键盘 = / Clear
        // 部分外接键盘的音量键
        72: "KC_VOLU", 73: "KC_VOLD", 74: "KC_MUTE",
    ]

    // 修饰键：键码 -> (对应的修饰标志, 图标)
    static let modifiers: [UInt16: (NSEvent.ModifierFlags, String)] = [
        56: (.shift, "KC_LSFT"), 60: (.shift, "KC_RSFT"),
        59: (.control, "KC_LCTL"), 62: (.control, "KC_LCTL"),   // 固件里没有 RCTL 图标
        58: (.option, "KC_LALT"), 61: (.option, "KC_RALT"),
        55: (.command, "KC_LGUI"), 54: (.command, "KC_LGUI"),   // Command 键使用 GUI 图标
        57: (.capsLock, "KC_CLCK"),
        63: (.function, "KC_FN"),
    ]

    // 媒体键（NSEvent.systemDefined，subtype 8）：NX_KEYTYPE_* -> 图标
    static let media: [Int: String] = [
        0: "KC_VOLU", 1: "KC_VOLD", 7: "KC_MUTE",
        16: "KC_MPLY", 17: "KC_MNXT", 18: "KC_MPRV", 19: "KC_MNXT", 20: "KC_MPRV",
    ]
}

// MARK: - 菜单项（用闭包处理点击）

final class ActionItem: NSMenuItem {
    private let handler: () -> Void

    init(_ title: String, enabled: Bool = true, checked: Bool = false, _ handler: @escaping () -> Void) {
        self.handler = handler
        super.init(title: title, action: #selector(fire), keyEquivalent: "")
        self.target = self
        self.isEnabled = enabled
        self.state = checked ? .on : .off
    }

    required init(coder: NSCoder) {
        fatalError("init(coder:) has not been implemented")
    }

    @objc private func fire() { handler() }
}

// MARK: - 窗口与视图

final class KeyPanel: NSPanel {
    override var canBecomeKey: Bool { return false }
    override var canBecomeMain: Bool { return false }
}

final class KeyDisplayView: NSView {
    weak var controller: AppController?

    override func draw(_ dirtyRect: NSRect) {
        controller?.drawContent(in: bounds)
    }

    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { return true }

    // 左键拖动窗口
    override func mouseDown(with event: NSEvent) {
        window?.performDrag(with: event)
    }

    // 右键弹出菜单
    override func rightMouseDown(with event: NSEvent) {
        guard let controller = controller else { return }
        let m = controller.buildMenu()
        NSMenu.popUpContextMenu(m, with: event, for: self)
    }
}

// MARK: - 主控制器

final class AppController: NSObject, NSApplicationDelegate, NSWindowDelegate, NSMenuDelegate {
    private var panel: KeyPanel!
    private var view: KeyDisplayView!
    private var statusItem: NSStatusItem?

    private let defaults = UserDefaults.standard
    private var iconCache: [String: NSImage] = [:]
    private var missingIcons = Set<String>()
    private var logo: NSImage?

    private var current: NSImage?
    private var showingIdle = true

    // 待机动画：预先合成并缩放好的帧 + 每帧结束时刻（毫秒，累计）
    private var gifFrames: [NSImage] = []
    private var gifFrameEnds: [Double] = []
    private var gifTotalMs: Double = 0
    private var gifFrameIndex = -1
    private var animTimer: Timer?
    private var animStart: CFTimeInterval = 0
    private var animBaseMs: Double = 0

    private var idleTimer: Timer?
    private var monitors: [Any] = []
    private var trustTimer: Timer?

    // 键值静默
    private var silent = false
    private var silentUntil = Date()
    private var silentTimer: Timer?

    // 设置
    private var idleSeconds: Int {
        get { return defaults.object(forKey: "idleSeconds") as? Int ?? 5 }
        set { defaults.set(newValue, forKey: "idleSeconds") }
    }
    private var idleAnimation: Bool {
        get { return defaults.object(forKey: "idleAnimation") as? Bool ?? true }
        set { defaults.set(newValue, forKey: "idleAnimation") }
    }
    private var topMost: Bool {
        get { return defaults.object(forKey: "topMost") as? Bool ?? true }
        set { defaults.set(newValue, forKey: "topMost") }
    }
    private var animSpeed: Double {
        get {
            let v = defaults.object(forKey: "animSpeed") as? Double ?? kDefaultSpeed
            return kAllowedSpeeds.min(by: { abs($0 - v) < abs($1 - v) }) ?? kDefaultSpeed
        }
        set { defaults.set(newValue, forKey: "animSpeed") }
    }

    private var iconDir: URL {
        if let res = Bundle.main.resourceURL {
            let u = res.appendingPathComponent("icons", isDirectory: true)
            if FileManager.default.fileExists(atPath: u.path) { return u }
        }
        // 未打包成 .app 直接运行时，使用可执行文件旁边的 icons 文件夹
        return URL(fileURLWithPath: CommandLine.arguments[0])
            .deletingLastPathComponent().appendingPathComponent("icons", isDirectory: true)
    }

    // MARK: 启动

    func applicationDidFinishLaunching(_ notification: Notification) {
        // 只允许运行一个实例
        if let bid = Bundle.main.bundleIdentifier {
            let others = NSRunningApplication.runningApplications(withBundleIdentifier: bid)
                .filter { $0 != NSRunningApplication.current }
            if !others.isEmpty { NSApp.terminate(nil); return }
        }

        loadImages()
        createWindow()
        createStatusItem()

        NotificationCenter.default.addObserver(self, selector: #selector(screensChanged),
            name: NSApplication.didChangeScreenParametersNotification, object: nil)

        startKeyMonitoring(prompt: true)
        enterIdle()
    }

    func applicationWillTerminate(_ notification: Notification) {
        removeMonitors()
        stopAnimation()
        savePosition()
    }

    private func createWindow() {
        let rect = NSRect(x: 0, y: 0, width: kDisplaySize, height: kDisplaySize)
        panel = KeyPanel(contentRect: rect, styleMask: [.borderless, .nonactivatingPanel],
                         backing: .buffered, defer: false)
        panel.isFloatingPanel = true
        panel.hidesOnDeactivate = false
        panel.hasShadow = false
        panel.isOpaque = true
        panel.backgroundColor = kBackground
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary, .ignoresCycle]
        panel.level = topMost ? .floating : .normal
        panel.delegate = self

        view = KeyDisplayView(frame: rect)
        view.controller = self
        panel.contentView = view

        panel.setFrameOrigin(initialOrigin())
        panel.orderFrontRegardless()
    }

    private func createStatusItem() {
        let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        if let button = item.button {
            if let l = logo {
                let img = NSImage(size: NSSize(width: 18, height: 18))
                img.lockFocus()
                l.draw(in: NSRect(x: 0, y: 0, width: 18, height: 18))
                img.unlockFocus()
                button.image = img
            } else {
                button.title = "T"
            }
            button.toolTip = kAppName
        }
        let m = NSMenu()
        m.delegate = self
        item.menu = m
        statusItem = item
    }

    // 菜单栏菜单每次打开前重新生成，保证勾选状态和显示器列表是最新的
    func menuNeedsUpdate(_ menu: NSMenu) {
        menu.removeAllItems()
        let fresh = buildMenu()
        let items = fresh.items
        fresh.removeAllItems()
        for it in items { menu.addItem(it) }
    }

    // MARK: 图片

    private func loadImages() {
        logo = NSImage(contentsOf: iconDir.appendingPathComponent("logo.png"))
        loadGifFrames(iconDir.appendingPathComponent("bkg.gif"))
        if !FileManager.default.fileExists(atPath: iconDir.path) {
            let a = NSAlert()
            a.messageText = "找不到 icons 文件夹"
            a.informativeText = iconDir.path + "\n\n请用 build.sh 重新构建应用。"
            a.runModal()
        }
    }

    private func icon(_ name: String) -> NSImage? {
        if let img = iconCache[name] { return img }
        if missingIcons.contains(name) { return nil }
        guard let img = NSImage(contentsOf: iconDir.appendingPathComponent(name + ".png")) else {
            missingIcons.insert(name)
            return nil
        }
        iconCache[name] = img
        return img
    }

    // 把 GIF 的每一帧解码、按顺序合成，并预先缩放到窗口大小；同时读取每帧真实延迟。
    private func loadGifFrames(_ url: URL) {
        guard let src = CGImageSourceCreateWithURL(url as CFURL, nil) else { return }
        let count = CGImageSourceGetCount(src)
        guard count > 0, let first = CGImageSourceCreateImageAtIndex(src, 0, nil) else { return }

        let w = first.width, h = first.height
        let cs = CGColorSpace(name: CGColorSpace.sRGB)!
        let bitmapInfo = CGImageAlphaInfo.premultipliedLast.rawValue
        guard let canvas = CGContext(data: nil, width: w, height: h, bitsPerComponent: 8, bytesPerRow: 0,
                                     space: cs, bitmapInfo: bitmapInfo) else { return }

        let scale: CGFloat = 2                      // 按 Retina 分辨率预渲染
        let outPx = Int(kDisplaySize * scale)
        var acc: Double = 0

        for i in 0..<count {
            guard let frame = CGImageSourceCreateImageAtIndex(src, i, nil) else { continue }
            var delay = 0.02
            if let props = CGImageSourceCopyPropertiesAtIndex(src, i, nil) as? [String: Any],
               let gif = props[kCGImagePropertyGIFDictionary as String] as? [String: Any] {
                if let d = gif[kCGImagePropertyGIFUnclampedDelayTime as String] as? Double, d > 0 { delay = d }
                else if let d = gif[kCGImagePropertyGIFDelayTime as String] as? Double, d > 0 { delay = d }
            }
            if delay < 0.011 { delay = 0.02 }

            canvas.draw(frame, in: CGRect(x: 0, y: 0, width: w, height: h))
            guard let composed = canvas.makeImage(),
                  let out = CGContext(data: nil, width: outPx, height: outPx, bitsPerComponent: 8, bytesPerRow: 0,
                                      space: cs, bitmapInfo: bitmapInfo) else { continue }
            out.setFillColor(kBackground.cgColor)
            out.fill(CGRect(x: 0, y: 0, width: outPx, height: outPx))
            out.interpolationQuality = .high
            out.draw(composed, in: CGRect(x: 0, y: 0, width: outPx, height: outPx))
            guard let scaled = out.makeImage() else { continue }

            gifFrames.append(NSImage(cgImage: scaled, size: NSSize(width: kDisplaySize, height: kDisplaySize)))
            acc += delay * 1000
            gifFrameEnds.append(acc)
        }
        gifTotalMs = acc
    }

    // MARK: 按键监听

    // 需要「辅助功能」权限。没有权限时弹出系统提示，并每 2 秒检查一次，授权后自动开始监听。
    private func startKeyMonitoring(prompt: Bool) {
        if isTrusted(prompt: prompt) {
            trustTimer?.invalidate()
            trustTimer = nil
            if !silent { installMonitors() }
        } else if trustTimer == nil {
            let t = Timer(timeInterval: 2, repeats: true) { [weak self] _ in
                self?.startKeyMonitoring(prompt: false)
            }
            RunLoop.main.add(t, forMode: .common)
            trustTimer = t
        }
        view?.needsDisplay = true
    }

    private func isTrusted(prompt: Bool) -> Bool {
        let key = kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String
        return AXIsProcessTrustedWithOptions([key: prompt] as CFDictionary)
    }

    private func installMonitors() {
        guard monitors.isEmpty else { return }
        if let m = NSEvent.addGlobalMonitorForEvents(matching: .keyDown, handler: { [weak self] e in
            self?.handleKeyDown(e)
        }) { monitors.append(m) }
        if let m = NSEvent.addGlobalMonitorForEvents(matching: .flagsChanged, handler: { [weak self] e in
            self?.handleFlagsChanged(e)
        }) { monitors.append(m) }
        if let m = NSEvent.addGlobalMonitorForEvents(matching: .systemDefined, handler: { [weak self] e in
            self?.handleSystemDefined(e)
        }) { monitors.append(m) }
    }

    private func removeMonitors() {
        for m in monitors { NSEvent.removeMonitor(m) }
        monitors.removeAll()
    }

    private func handleKeyDown(_ e: NSEvent) {
        if let name = KeyMap.keyDown[e.keyCode] { showKey(name) }
    }

    private func handleFlagsChanged(_ e: NSEvent) {
        guard let entry = KeyMap.modifiers[e.keyCode] else { return }
        let flag = entry.0, name = entry.1
        // Caps Lock 每次切换都显示；其他修饰键只在按下时显示
        if flag == .capsLock || e.modifierFlags.contains(flag) { showKey(name) }
    }

    private func handleSystemDefined(_ e: NSEvent) {
        guard e.subtype.rawValue == 8 else { return }
        let data1 = e.data1
        let keyType = (data1 & 0xFFFF0000) >> 16
        let keyState = (data1 & 0x0000FF00) >> 8
        guard keyState == 0x0A, let name = KeyMap.media[keyType] else { return }
        showKey(name)
    }

    // MARK: 显示

    private func showKey(_ name: String) {
        if silent { return }
        guard let img = icon(name) else { return }
        stopAnimation()
        showingIdle = false
        current = img
        view.needsDisplay = true
        idleTimer?.invalidate()
        idleTimer = nil
        if idleSeconds > 0 {
            let t = Timer(timeInterval: TimeInterval(idleSeconds), repeats: false) { [weak self] _ in
                self?.enterIdle()
            }
            RunLoop.main.add(t, forMode: .common)
            idleTimer = t
        }
    }

    private func enterIdle() {
        showingIdle = true
        current = nil
        if idleAnimation && !silent && !gifFrames.isEmpty { startAnimation() } else { stopAnimation() }
        view.needsDisplay = true
    }

    // MARK: 动画（按真实经过的时间选帧，乘以速度倍率）

    private func startAnimation() {
        if animTimer != nil { return }
        gifFrameIndex = -1
        animBaseMs = 0
        animStart = CACurrentMediaTime()
        let t = Timer(timeInterval: 1.0 / 120.0, repeats: true) { [weak self] _ in self?.animTick() }
        RunLoop.main.add(t, forMode: .common)
        animTimer = t
        animTick()
    }

    private func stopAnimation() {
        animTimer?.invalidate()
        animTimer = nil
    }

    private func currentAnimPos() -> Double {
        guard gifTotalMs > 0 else { return 0 }
        let elapsed = (CACurrentMediaTime() - animStart) * 1000
        return (animBaseMs + elapsed * animSpeed).truncatingRemainder(dividingBy: gifTotalMs)
    }

    private func animTick() {
        guard !gifFrames.isEmpty else { return }
        let t = currentAnimPos()
        var lo = 0, hi = gifFrameEnds.count - 1
        while lo < hi {                                // 找到第一个结束时刻 > t 的帧
            let mid = (lo + hi) / 2
            if gifFrameEnds[mid] > t { hi = mid } else { lo = mid + 1 }
        }
        if lo != gifFrameIndex {
            gifFrameIndex = lo
            view.needsDisplay = true
        }
    }

    private func setSpeed(_ sp: Double) {
        animBaseMs = currentAnimPos()                  // 保留当前播放进度，避免跳帧
        animStart = CACurrentMediaTime()
        animSpeed = sp
    }

    func drawContent(in rect: NSRect) {
        kBackground.setFill()
        rect.fill()

        if silent {
            drawSilent(in: rect)
        } else if !isTrusted(prompt: false) {
            drawNeedPermission(in: rect)
        } else if !showingIdle, let img = current {
            NSGraphicsContext.current?.imageInterpolation = .high
            img.draw(in: rect)
        } else if idleAnimation, gifFrameIndex >= 0, gifFrameIndex < gifFrames.count {
            gifFrames[gifFrameIndex].draw(in: rect)
        } else if let l = logo {
            l.draw(in: rect.insetBy(dx: kDisplaySize / 8, dy: kDisplaySize / 8))
        }
    }

    private func drawCentered(_ text: String, size: CGFloat, color: NSColor, y: CGFloat, height: CGFloat, in rect: NSRect) {
        let p = NSMutableParagraphStyle()
        p.alignment = .center
        let attrs: [NSAttributedString.Key: Any] = [
            .font: NSFont.systemFont(ofSize: size, weight: .bold),
            .foregroundColor: color,
            .paragraphStyle: p,
        ]
        (text as NSString).draw(in: NSRect(x: rect.minX, y: y, width: rect.width, height: height), withAttributes: attrs)
    }

    private func drawSilent(in rect: NSRect) {
        logo?.draw(in: rect.insetBy(dx: 20, dy: 20), from: .zero, operation: .sourceOver, fraction: 0.25)
        let remain = max(0, Int(ceil(silentUntil.timeIntervalSinceNow)))
        let big = remain >= 60 ? String(format: "%d:%02d", remain / 60, remain % 60) : "\(remain)s"
        let gray = NSColor(white: 0.8, alpha: 1)
        // 非翻转坐标：y 从下往上
        drawCentered("静默中", size: 14, color: gray, y: rect.maxY - 42, height: 20, in: rect)
        drawCentered(big, size: 26, color: kOrange, y: rect.midY - 18, height: 34, in: rect)
        drawCentered("按键不显示", size: 14, color: gray, y: rect.minY + 20, height: 20, in: rect)
    }

    private func drawNeedPermission(in rect: NSRect) {
        logo?.draw(in: rect.insetBy(dx: 20, dy: 20), from: .zero, operation: .sourceOver, fraction: 0.25)
        let gray = NSColor(white: 0.85, alpha: 1)
        drawCentered("需要", size: 13, color: gray, y: rect.midY + 14, height: 18, in: rect)
        drawCentered("辅助功能权限", size: 13, color: kOrange, y: rect.midY - 6, height: 18, in: rect)
        drawCentered("右键查看说明", size: 11, color: gray, y: rect.midY - 30, height: 16, in: rect)
    }

    // MARK: 键值静默（静默期间直接移除按键监听，程序完全收不到按键）

    private func startSilent(_ seconds: Int) {
        silent = true
        silentUntil = Date().addingTimeInterval(TimeInterval(seconds))
        removeMonitors()
        idleTimer?.invalidate()
        idleTimer = nil
        stopAnimation()
        current = nil
        showingIdle = true
        silentTimer?.invalidate()
        let t = Timer(timeInterval: 0.25, repeats: true) { [weak self] _ in self?.silentTick() }
        RunLoop.main.add(t, forMode: .common)
        silentTimer = t
        view.needsDisplay = true
    }

    private func endSilent() {
        silentTimer?.invalidate()
        silentTimer = nil
        silent = false
        startKeyMonitoring(prompt: false)
        enterIdle()
    }

    private func silentTick() {
        if Date() >= silentUntil { endSilent() } else { view.needsDisplay = true }
    }

    // MARK: 位置与多显示器

    private func screenID(_ s: NSScreen) -> UInt32 {
        let n = s.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? NSNumber
        return n?.uint32Value ?? 0
    }

    private func defaultOrigin(on s: NSScreen) -> NSPoint {
        let v = s.visibleFrame                           // 不含菜单栏和程序坞
        return NSPoint(x: v.maxX - kDisplaySize - kEdgeMargin, y: v.minY + kEdgeMargin)
    }

    private func isFullyVisible(_ origin: NSPoint) -> Bool {
        let r = NSRect(origin: origin, size: NSSize(width: kDisplaySize, height: kDisplaySize))
        return NSScreen.screens.contains { $0.visibleFrame.contains(r) }
    }

    private func savedScreen() -> NSScreen? {
        guard let id = defaults.object(forKey: "monitor") as? Int else { return nil }
        return NSScreen.screens.first { Int(screenID($0)) == id }
    }

    private func initialOrigin() -> NSPoint {
        if let x = defaults.object(forKey: "x") as? Double, let y = defaults.object(forKey: "y") as? Double {
            let p = NSPoint(x: x, y: y)
            if isFullyVisible(p) { return p }
        }
        if let s = savedScreen() { return defaultOrigin(on: s) }
        if let s = NSScreen.screens.first { return defaultOrigin(on: s) }
        return .zero
    }

    private func currentScreen() -> NSScreen? {
        return panel.screen ?? NSScreen.main ?? NSScreen.screens.first
    }

    private func moveTo(_ s: NSScreen) {
        panel.setFrameOrigin(defaultOrigin(on: s))
        savePosition()
    }

    private func savePosition() {
        guard let panel = panel else { return }
        defaults.set(Double(panel.frame.origin.x), forKey: "x")
        defaults.set(Double(panel.frame.origin.y), forKey: "y")
        if let s = currentScreen() { defaults.set(Int(screenID(s)), forKey: "monitor") }
    }

    func windowDidMove(_ notification: Notification) {
        savePosition()
    }

    // 显示器插拔或分辨率变化后，如果窗口跑到了屏幕外面，就放回合适的位置
    @objc private func screensChanged() {
        if isFullyVisible(panel.frame.origin) { return }
        if let s = savedScreen() ?? NSScreen.screens.first {
            panel.setFrameOrigin(defaultOrigin(on: s))
        }
    }

    // MARK: 登录时启动（写入 ~/Library/LaunchAgents，不需要管理员权限）

    private var launchAgentURL: URL {
        return FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/LaunchAgents/\(kLaunchAgentLabel).plist")
    }

    private var launchAtLogin: Bool {
        return FileManager.default.fileExists(atPath: launchAgentURL.path)
    }

    private func setLaunchAtLogin(_ on: Bool) {
        do {
            if on {
                let plist: [String: Any] = [
                    "Label": kLaunchAgentLabel,
                    "ProgramArguments": ["/usr/bin/open", "-a", Bundle.main.bundlePath],
                    "RunAtLoad": true,
                ]
                let data = try PropertyListSerialization.data(fromPropertyList: plist, format: .xml, options: 0)
                try FileManager.default.createDirectory(at: launchAgentURL.deletingLastPathComponent(),
                                                        withIntermediateDirectories: true)
                try data.write(to: launchAgentURL, options: .atomic)
            } else if launchAtLogin {
                try FileManager.default.removeItem(at: launchAgentURL)
            }
        } catch {
            let a = NSAlert()
            a.messageText = "登录时启动设置没有完成"
            a.informativeText = error.localizedDescription
            a.runModal()
        }
    }

    // MARK: 菜单

    func buildMenu() -> NSMenu {
        let m = NSMenu()
        m.autoenablesItems = false

        let header = NSMenuItem(title: "键值静默（输入密码前使用）", action: nil, keyEquivalent: "")
        header.isEnabled = false
        m.addItem(header)
        m.addItem(ActionItem("    静默 10 秒") { [weak self] in self?.startSilent(10) })
        m.addItem(ActionItem("    静默 15 秒") { [weak self] in self?.startSilent(15) })
        m.addItem(ActionItem("    静默 1 分钟") { [weak self] in self?.startSilent(60) })
        m.addItem(ActionItem("    立即恢复显示", enabled: silent) { [weak self] in self?.endSilent() })
        m.addItem(.separator())

        // 空闲时间
        let idle = NSMenuItem(title: "空闲后返回待机画面", action: nil, keyEquivalent: "")
        let idleSub = NSMenu()
        for sec in [0, 2, 5, 10, 30] {
            let title = sec == 0 ? "从不（保持最后一个键）" : "\(sec) 秒"
            idleSub.addItem(ActionItem(title, checked: sec == idleSeconds) { [weak self] in self?.idleSeconds = sec })
        }
        idle.submenu = idleSub
        m.addItem(idle)

        // 动画速度
        let speed = NSMenuItem(title: "待机动画速度", action: nil, keyEquivalent: "")
        let speedSub = NSMenu()
        let labels = ["0.5×（约 5.9 秒一轮）", "0.75×（默认，约 3.9 秒一轮）",
                      "1.0×（GIF 原始 50fps，约 2.9 秒一轮）", "1.5×（约 2.0 秒一轮）"]
        for (i, sp) in kAllowedSpeeds.enumerated() {
            speedSub.addItem(ActionItem(labels[i], checked: abs(sp - animSpeed) < 0.001) { [weak self] in
                self?.setSpeed(sp)
            })
        }
        speed.submenu = speedSub
        m.addItem(speed)

        m.addItem(ActionItem("待机播放 TAKU 动画", checked: idleAnimation) { [weak self] in
            guard let self = self else { return }
            self.idleAnimation.toggle()
            if self.showingIdle { self.enterIdle() }
        })
        m.addItem(ActionItem("窗口置顶", checked: topMost) { [weak self] in
            guard let self = self else { return }
            self.topMost.toggle()
            self.panel.level = self.topMost ? .floating : .normal
        })

        // 多显示器
        let mon = NSMenuItem(title: "显示在哪个显示器", action: nil, keyEquivalent: "")
        let monSub = NSMenu()
        let cur = currentScreen()
        for (i, s) in NSScreen.screens.enumerated() {
            let px = NSSize(width: s.frame.width * s.backingScaleFactor, height: s.frame.height * s.backingScaleFactor)
            var title = "\(i + 1). \(s.localizedName)  \(Int(px.width))×\(Int(px.height))"
            if i == 0 { title += "（主显示器）" }
            let target = s
            monSub.addItem(ActionItem(title, checked: cur.map { screenID($0) == screenID(s) } ?? false) { [weak self] in
                self?.moveTo(target)
            })
        }
        mon.submenu = monSub
        m.addItem(mon)
        m.addItem(ActionItem("回到当前显示器右下角") { [weak self] in
            guard let self = self, let s = self.currentScreen() else { return }
            self.moveTo(s)
        })

        // 登录时启动
        let login = NSMenuItem(title: "登录时自动启动", action: nil, keyEquivalent: "")
        let loginSub = NSMenu()
        let on = launchAtLogin
        loginSub.addItem(ActionItem("关闭（默认）", checked: !on) { [weak self] in self?.setLaunchAtLogin(false) })
        loginSub.addItem(ActionItem("登录时启动", checked: on) { [weak self] in self?.setLaunchAtLogin(true) })
        login.submenu = loginSub
        m.addItem(login)

        m.addItem(.separator())
        if isTrusted(prompt: false) {
            m.addItem(ActionItem("辅助功能权限：已授权", enabled: false) {})
        } else {
            m.addItem(ActionItem("授予辅助功能权限…") { [weak self] in self?.openAccessibilitySettings() })
        }
        m.addItem(ActionItem("打开图标文件夹") { [weak self] in
            guard let self = self else { return }
            _ = NSWorkspace.shared.open(self.iconDir)
        })
        m.addItem(ActionItem("开发与安全声明…") { [weak self] in self?.showStatement() })
        m.addItem(ActionItem("退出") { NSApp.terminate(nil) })
        return m
    }

    private func openAccessibilitySettings() {
        _ = isTrusted(prompt: true)
        if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility") {
            _ = NSWorkspace.shared.open(url)
        }
    }

    private func showStatement() {
        let a = NSAlert()
        a.messageText = "\(kAppName) - 开发与安全声明"
        a.informativeText =
            "一、关于设计与版权\n" +
            "本项目中的键值图标、TAKU 动画与 logo 均提取自 Taku 65 键盘固件，其设计版权归原作者所有。" +
            "我们尊重原作者的设计与劳动成果。\n\n" +
            "二、关于项目性质\n" +
            "本项目完全开源、免费，不以盈利为目的，仅供键盘爱好者学习与交流使用。" +
            "如原作者认为有任何不妥，请联系我们，我们会及时处理。\n\n" +
            "三、关于安全\n" +
            "本程序只在屏幕上显示当前按下的键：不记录、不保存、不上传任何按键内容，也不进行任何网络连接，" +
            "完整源代码随项目公开，可自行审阅。\n" +
            "使用“键值静默”时，程序会在静默期间完全停止监听键盘。" +
            "此外，macOS 在密码输入框获得焦点时会自动阻止其他程序读取按键，密码不会显示在窗口上。\n" +
            "登录时自动启动默认关闭；开启后只会在 ~/Library/LaunchAgents 中写入一个启动项文件，关闭时一并删除。\n\n" +
            "四、请注意保护您的密码\n" +
            "屏幕上显示的按键可能被身边的人或录屏、直播画面看到。" +
            "输入密码等敏感信息前，请先使用“键值静默”，或暂时退出本程序。"
        NSApp.activate(ignoringOtherApps: true)
        a.runModal()
    }
}

// MARK: - 入口

let app = NSApplication.shared
let controller = AppController()
app.delegate = controller
app.setActivationPolicy(.accessory)   // 不显示在程序坞
app.run()
