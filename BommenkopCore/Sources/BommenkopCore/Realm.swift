import Foundation

public enum Realm {
    public static let name = "Bommenkop"
    public static let minecraft = "1.21.1"
    public static let neoForge = "21.1.265"
    public static let serverID = "51fbd4e3"
    public static let address = "kjsmc02.koopjeserver.nl:28820"
    public static let panelOrigin = URL(string: "https://game.koopjeserver.nl")!
    public static let panel = URL(string: "https://game.koopjeserver.nl/server/51fbd4e3")!
    public static let releases = URL(string: "https://arcanoxis.com/bommenkop/api-v2.php")!
    public static let downloads = URL(string: "https://arcanoxis.com/bommenkop/")!
    public static let apiCredentials = URL(string: "https://game.koopjeserver.nl/account/api")!
    public static let control = URL(string: "https://arcanoxis.com/bommenkop/control.php")!

    public static func panelURL(section: String) -> URL {
        switch section {
        case "files", "backups", "schedules", "settings":
            return panel.appendingPathComponent(section)
        default: return panel
        }
    }

    public static func isHostingPage(_ url: URL) -> Bool {
        url.scheme == "https" && url.host?.lowercased() == panelOrigin.host
            && url.user == nil && url.password == nil && (url.port == nil || url.port == 443)
    }

    public static func allowsHostingNavigation(to url: URL, isMainFrame: Bool, currentPage: URL?) -> Bool {
        if isHostingPage(url) || url.absoluteString == "about:blank" { return true }
        // reCAPTCHA runs in Google-owned child frames, not the panel's origin.
        // Only those frames may leave the hosting origin; the main page stays restricted.
        guard !isMainFrame, let currentPage, isHostingPage(currentPage),
              url.scheme == "https", url.user == nil, url.password == nil,
              url.port == nil || url.port == 443,
              let host = url.host?.lowercased(),
              ["www.google.com", "recaptcha.google.com", "www.recaptcha.net", "recaptcha.net"].contains(host)
        else { return false }
        return url.path.hasPrefix("/recaptcha/")
    }

    public static func isConsoleSocket(_ url: URL) -> Bool {
        guard url.scheme == "wss", let host = url.host?.lowercased(),
              url.user == nil, url.password == nil,
              host == "koopjeserver.nl" || host.hasSuffix(".koopjeserver.nl") else { return false }
        // Wings may use a TLS port other than 443. The trusted panel issues this URL.
        return url.path.hasPrefix("/api/servers/") && url.path.hasSuffix("/ws")
    }

    public static func isModrinthIcon(_ url: URL) -> Bool {
        url.scheme == "https" && url.host == "cdn.modrinth.com"
            && url.user == nil && url.password == nil && (url.port == nil || url.port == 443)
    }
}

public enum ControlError: Error, LocalizedError, Equatable {
    case missingKey, invalidKey, unauthorized, forbidden, rateLimited, serverOffline
    case response(Int), invalidResponse, tooLarge, unsafeAddress, invalidCommand, invalidRelease

    public var errorDescription: String? {
        switch self {
        case .missingKey: return "Add your hosting Client API key in Settings, or use the hosting panel."
        case .invalidKey: return "Enter a complete Client API key without spaces."
        case .unauthorized: return "The hosting key was rejected. Check your connection in Settings."
        case .forbidden: return "This hosting key does not have permission for that action. Use the hosting panel or change its permissions."
        case .rateLimited: return "Too many requests. Wait a moment, then try again."
        case .serverOffline: return "The server must be running to send a console command."
        case .response(let status): return "The service returned HTTP \(status). Try again shortly."
        case .invalidResponse: return "The service returned an unexpected response."
        case .tooLarge: return "The response is larger than the app can safely display."
        case .unsafeAddress: return "The connection returned an untrusted address."
        case .invalidCommand: return "Enter one command, up to 1,000 characters."
        case .invalidRelease: return "The published pack does not match Bommenkop or contains invalid mod records."
        }
    }
}

public enum PowerAction: String, CaseIterable, Identifiable {
    case start, restart, stop
    public var id: String { rawValue }
    public var title: String { rawValue.capitalized }
}
