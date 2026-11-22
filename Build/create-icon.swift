import AppKit
import Foundation

// Generate the app icon from our vector emblem; no external image dependency.
let size: CGFloat = 1024
let image = NSImage(size: NSSize(width: size, height: size))
image.lockFocus()
NSColor(srgbRed: 0.035, green: 0.050, blue: 0.10, alpha: 1).setFill()
NSRect(x: 0, y: 0, width: size, height: size).fill()
let hexagon = NSBezierPath()
for i in 0..<6 {
    let angle = CGFloat(i) * .pi / 3 + .pi / 2
    let point = NSPoint(x: 512 + cos(angle) * 390, y: 512 + sin(angle) * 390)
    if i == 0 { hexagon.move(to: point) } else { hexagon.line(to: point) }
}
hexagon.close()
hexagon.lineWidth = 12
NSColor(srgbRed: 0.68, green: 0.54, blue: 0.96, alpha: 0.85).setStroke()
hexagon.stroke()
let crystal = NSBezierPath()
crystal.move(to: NSPoint(x: 559, y: 776))
crystal.line(to: NSPoint(x: 679, y: 629))
crystal.line(to: NSPoint(x: 459, y: 245))
crystal.line(to: NSPoint(x: 346, y: 406))
crystal.close()
let cyan = NSColor(srgbRed: 0.43, green: 0.91, blue: 0.93, alpha: 1)
let violet = NSColor(srgbRed: 0.68, green: 0.54, blue: 0.96, alpha: 1)
NSGradient(starting: violet, ending: cyan)!.draw(in: crystal, angle: 70)
NSColor(srgbRed: 0.80, green: 0.98, blue: 0.98, alpha: 1).setStroke()
crystal.lineWidth = 7
crystal.stroke()
let facet = NSBezierPath()
facet.move(to: NSPoint(x: 559, y: 776))
facet.line(to: NSPoint(x: 494, y: 456))
facet.line(to: NSPoint(x: 459, y: 245))
facet.lineWidth = 4
facet.stroke()
image.unlockFocus()
guard let tiff = image.tiffRepresentation,
      let bitmap = NSBitmapImageRep(data: tiff),
      let png = bitmap.representation(using: .png, properties: [:]) else { fatalError("Icon render failed") }
let destination = URL(fileURLWithPath: "BommenkopControl/Assets.xcassets/AppIcon.appiconset/AppIcon.png")
try png.write(to: destination)
print("Native crystal icon generated")
