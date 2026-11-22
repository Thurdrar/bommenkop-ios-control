import SwiftUI

enum Palette {
    static let background = Color(red: 0.035, green: 0.050, blue: 0.10)
    static let surface = Color(red: 0.075, green: 0.095, blue: 0.16)
    static let border = Color(red: 0.19, green: 0.23, blue: 0.34)
    static let cyan = Color(red: 0.43, green: 0.91, blue: 0.93)
    static let amethyst = Color(red: 0.68, green: 0.54, blue: 0.96)
    static let muted = Color(red: 0.64, green: 0.71, blue: 0.82)
    static let gold = Color(red: 1, green: 0.76, blue: 0.45)
}

struct RealmBackground: View {
    var body: some View {
        ZStack {
            Palette.background
            LinearGradient(colors: [Palette.amethyst.opacity(0.10), .clear, Palette.cyan.opacity(0.05)],
                           startPoint: .topLeading, endPoint: .bottomTrailing)
        }.ignoresSafeArea()
    }
}

struct RealmCard<Content: View>: View {
    let content: Content
    init(@ViewBuilder content: () -> Content) { self.content = content() }
    var body: some View {
        VStack(alignment: .leading, spacing: 4) { content }
            .padding(18).frame(maxWidth: .infinity, alignment: .leading)
            .background(Palette.surface, in: RoundedRectangle(cornerRadius: 22, style: .continuous))
            .overlay(RoundedRectangle(cornerRadius: 22).stroke(Palette.border, lineWidth: 1))
    }
}

struct SectionEyebrow: View {
    let text: String
    var body: some View {
        Text(text.uppercased()).font(.caption.weight(.bold)).tracking(1.7).foregroundStyle(Palette.cyan)
    }
}

struct CrystalMark: View {
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Environment(\.scenePhase) private var scenePhase
    @State private var illuminated = false
    var animated = true

    var body: some View {
        ZStack {
            Hexagon().stroke(Palette.amethyst.opacity(0.65), lineWidth: 1.4).padding(3)
            Hexagon().stroke(Palette.cyan.opacity(0.2), lineWidth: 1).padding(11).rotationEffect(.degrees(30))
            Crystal().fill(LinearGradient(colors: [Palette.cyan, Palette.amethyst], startPoint: .topLeading, endPoint: .bottomTrailing))
                .padding(17).shadow(color: Palette.cyan.opacity(illuminated ? 0.55 : 0.15), radius: illuminated ? 13 : 3)
            Crystal().stroke(.white.opacity(0.6), lineWidth: 1).padding(17)
        }
        .aspectRatio(1, contentMode: .fit)
        .accessibilityHidden(true)
        .task(id: "\(reduceMotion)-\(scenePhase == .active)") {
            illuminated = false
            guard animated, !reduceMotion, scenePhase == .active else { return }
            withAnimation(.easeInOut(duration: 2.5).repeatForever(autoreverses: true)) { illuminated = true }
        }
    }
}

private struct Hexagon: Shape {
    func path(in rect: CGRect) -> Path {
        Path { path in
            let points = (0..<6).map { index -> CGPoint in
                let angle = Double(index) * .pi / 3 - .pi / 2
                return CGPoint(x: rect.midX + CGFloat(cos(angle)) * rect.width * 0.47,
                               y: rect.midY + CGFloat(sin(angle)) * rect.height * 0.47)
            }
            path.addLines(points)
            path.closeSubpath()
        }
    }
}

private struct Crystal: Shape {
    func path(in rect: CGRect) -> Path {
        Path { path in
            path.move(to: CGPoint(x: rect.width * 0.62, y: 0))
            path.addLine(to: CGPoint(x: rect.width, y: rect.height * 0.31))
            path.addLine(to: CGPoint(x: rect.width * 0.35, y: rect.height))
            path.addLine(to: CGPoint(x: 0, y: rect.height * 0.66))
            path.closeSubpath()
            path.move(to: CGPoint(x: rect.width * 0.62, y: 0))
            path.addLine(to: CGPoint(x: rect.width * 0.43, y: rect.height * 0.61))
            path.addLine(to: CGPoint(x: rect.width * 0.35, y: rect.height))
        }
    }
}

struct MessageCard: View {
    let title, message: String
    var symbol = "info.circle"
    var body: some View {
        RealmCard {
            Label(title, systemImage: symbol).font(.headline).foregroundStyle(Palette.gold)
            Text(message).font(.subheadline).foregroundStyle(Palette.muted).padding(.top, 3)
        }
    }
}

struct AccentButton: ButtonStyle {
    @Environment(\.isEnabled) private var enabled
    func makeBody(configuration: Configuration) -> some View {
        configuration.label.font(.subheadline.weight(.bold)).frame(maxWidth: .infinity, minHeight: 48)
            .foregroundStyle(Palette.background)
            .background(Palette.cyan.opacity(enabled ? (configuration.isPressed ? 0.75 : 1) : 0.3),
                        in: RoundedRectangle(cornerRadius: 13))
    }
}
