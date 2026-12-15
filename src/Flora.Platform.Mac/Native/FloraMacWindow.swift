import AppKit
import ObjectiveC

// Windows that float over the meeting app without taking it over: the live panel and the floating
// subtitles. Avalonia makes every top-level window an NSWindow (AvnWindow), and AppKit only treats a
// window as a panel that never activates its app when the panel is created as one. So once the
// window exists its class is swapped for a subclass of AvnPanel (Avalonia's own NSPanel, same
// layout), and the window server is told it prevents activation.

private var allowKeyTag: UInt8 = 0
private var originalClassTag: UInt8 = 0

/// AvnPanel, plus: key only while allowed (a text box in use), never main. A click on a button then
/// leaves the keyboard with the meeting app.
private func panelClass(_ base: AnyClass) -> AnyClass {
    let name = "FloraPanel"
    if let existing = NSClassFromString(name) { return existing }
    guard let cls = objc_allocateClassPair(base, name, 0) else { return base }
    let canKey: @convention(block) (AnyObject) -> Bool = { me in
        (objc_getAssociatedObject(me, &allowKeyTag) as? Bool) ?? false
    }
    class_addMethod(cls, NSSelectorFromString("canBecomeKeyWindow"), imp_implementationWithBlock(canKey), "c@:")
    let never: @convention(block) (AnyObject) -> Bool = { _ in false }
    class_addMethod(cls, NSSelectorFromString("canBecomeMainWindow"), imp_implementationWithBlock(never), "c@:")
    objc_registerClassPair(cls)
    return cls
}

private func window(_ p: UnsafeMutableRawPointer) -> NSWindow {
    Unmanaged<NSWindow>.fromOpaque(p).takeUnretainedValue()
}

/// Turns an Avalonia window (its NSWindow handle) into a floating panel that never activates the
/// app, on every Space and over full-screen apps. 1: done, 0: not possible (the window stays a
/// normal floating window).
@_cdecl("hy_window_make_panel")
public func hy_window_make_panel(_ p: UnsafeMutableRawPointer) -> Int32 {
    let w = window(p)
    w.level = .floating
    w.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .ignoresCycle]
    w.hidesOnDeactivate = false
    if !w.isKind(of: NSPanel.self) {
        guard let base = NSClassFromString("AvnPanel"),
              class_getInstanceSize(base) == class_getInstanceSize(object_getClass(w)) else { return 0 }
        let original: AnyClass = object_getClass(w)!
        objc_setAssociatedObject(w, &originalClassTag, original, .OBJC_ASSOCIATION_RETAIN_NONATOMIC)
        NSLog("Flora: panel from %@", NSStringFromClass(original))
        object_setClass(w, panelClass(base))
    }
    // A runtime subclass is invisible to Swift's `as?`; it is an NSPanel by construction.
    let panel = unsafeDowncast(w, to: NSPanel.self)
    panel.styleMask.insert(.nonactivatingPanel)
    panel.becomesKeyOnlyIfNeeded = true
    panel.isFloatingPanel = true
    // Changing the style after creation does not reach the window server: without this a click
    // still activates the app (tested on macOS 27).
    let sel = NSSelectorFromString("_setPreventsActivation:")
    if panel.responds(to: sel) {
        typealias Setter = @convention(c) (AnyObject, Selector, Bool) -> Void
        unsafeBitCast(panel.method(for: sel), to: Setter.self)(panel, sel, true)
    }
    return 1
}

/// Gives the window its own class back before it closes: AppKit releases a window as the class it
/// was made with (the observers it registered then are removed on dealloc), and a quit that closes
/// a swapped window crashed in -[NSWindow dealloc].
@_cdecl("hy_window_unmake_panel")
public func hy_window_unmake_panel(_ p: UnsafeMutableRawPointer) {
    let w = window(p)
    guard let original = objc_getAssociatedObject(w, &originalClassTag) as? AnyClass else { return }
    objc_setAssociatedObject(w, &originalClassTag, nil, .OBJC_ASSOCIATION_RETAIN_NONATOMIC)
    w.styleMask.remove(.nonactivatingPanel)
    object_setClass(w, original)
}

/// Lets the panel take the keyboard (1) while the user types in it, or gives it back (0).
@_cdecl("hy_window_allow_key")
public func hy_window_allow_key(_ p: UnsafeMutableRawPointer, _ on: Int32) {
    let w = window(p)
    objc_setAssociatedObject(w, &allowKeyTag, on != 0, .OBJC_ASSOCIATION_RETAIN_NONATOMIC)
    if on != 0 { w.makeKey() } else if w.isKeyWindow { w.resignKey() }
}

/// Kept out of screenshots, recordings and screen sharing (0), or shown in them (1).
@_cdecl("hy_window_set_capturable")
public func hy_window_set_capturable(_ p: UnsafeMutableRawPointer, _ on: Int32) {
    window(p).sharingType = on != 0 ? .readOnly : .none
}

/// Shows the panel without activating the app.
@_cdecl("hy_window_show_inactive")
public func hy_window_show_inactive(_ p: UnsafeMutableRawPointer) {
    window(p).orderFrontRegardless()
}

/// Brings the app forward: a normal window (records, settings, setup) opened from the menu bar.
/// A menu-bar app is not active by itself, so its new window would open behind the others.
@_cdecl("hy_app_activate")
public func hy_app_activate() {
    NSApp.activate(ignoringOtherApps: true)
}

/// In the Dock (1), or the menu bar only (0).
@_cdecl("hy_app_set_dock")
public func hy_app_set_dock(_ on: Int32) {
    _ = NSApp.setActivationPolicy(on != 0 ? .regular : .accessory)
}

/// The user's languages in order (System Settings › General › Language & Region), as BCP 47 tags
/// ("zh-Hans-CN", "en-US"), joined by newlines. Freed with hy_free.
@_cdecl("hy_preferred_languages")
public func hy_preferred_languages() -> UnsafeMutablePointer<CChar>? {
    strdup(Locale.preferredLanguages.joined(separator: "\n"))
}
