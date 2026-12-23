// Nur fuer .github/test-mac.py: Fenster auflisten, Maus und Tastatur, Farbe eines Bildpunkts.
import AppKit

let a = CommandLine.arguments
func number(_ i: Int) -> Double { Double(a[i])! }
func key(_ code: CGKeyCode, _ flags: CGEventFlags) {
    for down in [true, false] {
        let e = CGEvent(keyboardEventSource: nil, virtualKey: code, keyDown: down)!
        e.flags = flags
        e.post(tap: .cghidEventTap)
        usleep(30_000)
    }
}
switch a[1] {
case "windows": // sichtbare Fenster eines Programms: Ebene x y Breite Hoehe
    let all = CGWindowListCopyWindowInfo([.optionOnScreenOnly], kCGNullWindowID) as! [[String: Any]]
    for w in all where w[kCGWindowOwnerName as String] as? String == a[2] {
        let b = w[kCGWindowBounds as String] as! [String: Double]
        print(w[kCGWindowLayer as String] as! Int, Int(b["X"]!), Int(b["Y"]!), Int(b["Width"]!), Int(b["Height"]!))
    }
case "click":
    let p = CGPoint(x: number(2), y: number(3))
    for t in [CGEventType.mouseMoved, .leftMouseDown, .leftMouseUp] {
        CGEvent(mouseEventSource: nil, mouseType: t, mouseCursorPosition: p, mouseButton: .left)!.post(tap: .cghidEventTap)
        usleep(80_000)
    }
case "key": // Tastencode, dann ctrl alt cmd shift
    var f = CGEventFlags()
    if a.contains("ctrl") { f.insert(.maskControl) }
    if a.contains("alt") { f.insert(.maskAlternate) }
    if a.contains("cmd") { f.insert(.maskCommand) }
    if a.contains("shift") { f.insert(.maskShift) }
    key(CGKeyCode(number(2)), f)
case "pixel": // Bild, Anteil x, Anteil y
    let i = NSBitmapImageRep(data: try! Data(contentsOf: URL(fileURLWithPath: a[2])))!
    let x = min(i.pixelsWide - 1, Int(number(3) * Double(i.pixelsWide))), y = min(i.pixelsHigh - 1, Int(number(4) * Double(i.pixelsHigh)))
    let c = i.colorAt(x: x, y: y)!.usingColorSpace(.sRGB)!
    print(Int(c.redComponent * 255), Int(c.greenComponent * 255), Int(c.blueComponent * 255))
case "screens": print(NSScreen.screens.count, NSScreen.screens[0].frame, NSScreen.screens[0].backingScaleFactor)
default: exit(2)
}
