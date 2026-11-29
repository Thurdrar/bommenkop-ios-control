import AppKit
import Foundation

// Original opaque vector artwork; no secrets or external image dependencies.
let bitmap = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: 1024, pixelsHigh: 1024,
    bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
    colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
NSGraphicsContext.saveGraphicsState()
guard let drawingContext = NSGraphicsContext(bitmapImageRep: bitmap) else { fatalError("Icon drawing context unavailable") }
NSGraphicsContext.current = drawingContext
NSGraphicsContext.current?.imageInterpolation = .high
func color(_ hex: UInt32, _ alpha: CGFloat = 1) -> NSColor {
    NSColor(srgbRed: CGFloat((hex >> 16) & 255) / 255,
        green: CGFloat((hex >> 8) & 255) / 255, blue: CGFloat(hex & 255) / 255, alpha: alpha)
}
func path(_ vertices: [(CGFloat, CGFloat)]) -> NSBezierPath {
    let shape = NSBezierPath()
    for (index, vertex) in vertices.enumerated() {
        let point = NSPoint(x: vertex.0, y: 1024 - vertex.1)
        if index == 0 { shape.move(to: point) } else { shape.line(to: point) }
    }
    shape.close(); shape.lineJoinStyle = .round
    return shape
}
func fill(_ shape: NSBezierPath, _ hex: UInt32, _ alpha: CGFloat = 1) { color(hex, alpha).setFill(); shape.fill() }
func gradient(_ shape: NSBezierPath, _ colors: [UInt32], _ angle: CGFloat = -65) {
    NSGradient(colors: colors.map { color($0) })!.draw(in: shape, angle: angle)
}
func line(_ shape: NSBezierPath, _ hex: UInt32, _ width: CGFloat, _ alpha: CGFloat = 1) {
    color(hex, alpha).setStroke(); shape.lineWidth = width; shape.stroke()
}
func hexagon(_ radius: CGFloat) -> NSBezierPath {
    path((0..<6).map { index in
        let angle = CGFloat(index) * .pi / 3 - .pi / 2
        return (512 + cos(angle) * radius, 512 + sin(angle) * radius)
    })
}
NSGradient(starting: color(0x17152F), ending: color(0x050914))!
    .draw(in: NSRect(x: 0, y: 0, width: 1024, height: 1024), angle: -70)
let outer = path([(178,76),(846,76),(948,178),(948,846),(846,948),(178,948),(76,846),(76,178)])
let shadow = NSShadow(); shadow.shadowColor = color(0x000000, 0.85)
shadow.shadowBlurRadius = 32; shadow.shadowOffset = NSSize(width: 0, height: -18)
NSGraphicsContext.saveGraphicsState(); shadow.set()
gradient(outer, [0x5C478D,0x141F39,0x38295A]); NSGraphicsContext.restoreGraphicsState()
let inner = path([(186,104),(838,104),(920,186),(920,838),(838,920),(186,920),(104,838),(104,186)])
gradient(inner, [0x222845,0x0B1426,0x111327]); line(inner, 0x8077AC, 2, 0.6)
let core = hexagon(354)
gradient(core, [0x182A42,0x12152E,0x08121E]); line(core, 0x7161A4, 14)
line(hexagon(337), 0xA7F3F2, 2, 0.5); line(hexagon(311), 0x3E416B, 2, 0.7)
for index in 0..<6 {
    let angle = CGFloat(index) * .pi / 3 - .pi / 2
    let x = 512 + cos(angle) * 354, y = 512 + sin(angle) * 354
    gradient(path([(x,y-18),(x+13,y),(x,y+18),(x-13,y)]),
        index.isMultiple(of: 2) ? [0xE5FCFF,0x54E1E8] : [0xE8C9FF,0x9D62F4])
}
let emblem = path([(330,244),(553,244),(659,300),(695,396),(645,477),(709,547),(696,677),(583,776),(330,776)])
let upper = path([(444,344),(540,344),(582,370),(582,417),(539,448),(444,448)])
let lower = path([(444,550),(553,550),(596,582),(581,645),(539,676),(444,676)])
emblem.append(upper); emblem.append(lower); emblem.windingRule = .evenOdd
let extrusion = emblem.copy() as! NSBezierPath
extrusion.transform(using: AffineTransform(translationByX: 18, byY: -22))
fill(extrusion, 0x11435C); line(extrusion, 0x050E1B, 10)
let glow = NSShadow(); glow.shadowColor = color(0x20BCE0, 0.35)
glow.shadowBlurRadius = 26; glow.shadowOffset = .zero
NSGraphicsContext.saveGraphicsState(); glow.set()
gradient(emblem, [0xE0FFFF,0x6EF2F0,0x1693BA]); NSGraphicsContext.restoreGraphicsState()
line(emblem, 0xC1FFFF, 5)
gradient(path([(330,244),(380,279),(380,740),(330,776)]), [0xD2BAFF,0x8250D8,0x3C3582])
gradient(path([(380,279),(553,279),(627,317),(659,300),(553,244),(330,244)]), [0xE1FFFF,0x61CADD])
fill(path([(380,475),(539,475),(581,448),(613,480),(568,513),(380,513)]), 0xE1FFFF, 0.52)
fill(path([(380,740),(567,740),(658,663),(696,677),(583,776),(330,776)]), 0x12647F, 0.9)
line(upper, 0x072C42, 9); line(lower, 0x072C42, 9)
let traces: [[(CGFloat,CGFloat)]] = [
    [(156,274),(156,190),(190,156),(274,156)],
    [(750,868),(834,868),(868,834),(868,750)]
]
for points in traces {
    let trace = NSBezierPath()
    for (index, point) in points.enumerated() {
        let p = NSPoint(x: point.0, y: 1024-point.1)
        if index == 0 { trace.move(to:p) } else { trace.line(to:p) }
    }
    trace.lineCapStyle = .round; line(trace, 0xB096EF, 7, 0.65)
}
fill(path([(722,210),(731,235),(756,244),(731,253),(722,278),(713,253),(688,244),(713,235)]), 0xEDFAFF, 0.95)
NSGraphicsContext.restoreGraphicsState()
let destination = URL(fileURLWithPath: "BommenkopControl/Assets.xcassets/AppIcon.appiconset/AppIcon.png")
guard let center = bitmap.colorAt(x: 512, y: 512), center.redComponent + center.greenComponent + center.blueComponent > 0.5 else {
    fatalError("Icon rendering produced an empty image")
}
let rgb = CGContext(data: nil, width: 1024, height: 1024, bitsPerComponent: 8, bytesPerRow: 4096,
    space: CGColorSpaceCreateDeviceRGB(), bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue)!
rgb.draw(bitmap.cgImage!, in: CGRect(x: 0, y: 0, width: 1024, height: 1024))
let opaque = NSBitmapImageRep(cgImage: rgb.makeImage()!)
try opaque.representation(using: .png, properties: [:])!.write(to: destination)
print("Bommenkop crystal B icon generated - opaque 1024 x 1024")

