import Foundation
import Combine
import BommenkopCore

struct ConsoleLine: Identifiable {
    let id = UUID()
    let text: String
}

@MainActor
final class ConsoleSession: ObservableObject {
    @Published private(set) var lines: [ConsoleLine] = []
    @Published private(set) var state = "Not connected"
    @Published private(set) var error: String?
    @Published private(set) var authenticated = false
    private var socket: URLSessionWebSocketTask?
    private var network: URLSession?
    private var generation = UUID()
    private var renewing = false
    private let api = RealmAPI()

    func run(key: String) async {
        stop()
        let current = generation
        state = "Connecting…"
        error = nil
        do {
            let credentials = try await api.socket(key: key)
            try Task.checkCancellation()
            guard current == generation else { return }
            let config = URLSessionConfiguration.ephemeral
            config.httpCookieStorage = nil
            config.httpShouldSetCookies = false
            let session = URLSession(configuration: config, delegate: ConsoleRedirectPolicy(), delegateQueue: nil)
            network = session
            var request = URLRequest(url: credentials.socket)
            request.setValue(Realm.panelOrigin.absoluteString, forHTTPHeaderField: "Origin")
            let task = session.webSocketTask(with: request)
            task.maximumMessageSize = 256 * 1024
            socket = task
            task.resume()
            try await send(event: "auth", args: [credentials.token])
            while !Task.isCancelled, current == generation {
                let incoming = try await task.receive()
                try Task.checkCancellation()
                guard current == generation else { return }
                let data: Data
                switch incoming {
                case .string(let string): data = Data(string.utf8)
                case .data(let bytes): data = bytes
                @unknown default: continue
                }
                let envelope = try JSONDecoder().decode(SocketEvent.self, from: data)
                switch envelope.event {
                case "auth success":
                    authenticated = true
                    state = "Connected"
                    try await send(event: "send logs", args: [nil])
                case "console output", "install output":
                    for line in envelope.args ?? [] { if let line { append(line) } }
                case "status":
                    if let first = envelope.args?.first, let value = first { state = "Connected · \(value)" }
                case "token expiring", "token expired":
                    if !renewing {
                        renewing = true
                        defer { renewing = false }
                        let credentials = try await api.socket(key: key)
                        guard current == generation else { return }
                        try await send(event: "auth", args: [credentials.token])
                    }
                case "jwt error", "daemon error":
                    throw ControlError.unauthorized
                default: break
                }
            }
        } catch {
            if current == generation, !Task.isCancelled {
                self.error = "Console connection ended. \(error.localizedDescription)"
                state = "Disconnected"
                authenticated = false
                socket?.cancel(with: .goingAway, reason: nil)
                network?.invalidateAndCancel()
                socket = nil
                network = nil
            }
        }
    }

    func stop() {
        generation = UUID()
        socket?.cancel(with: .goingAway, reason: nil)
        network?.invalidateAndCancel()
        socket = nil
        network = nil
        authenticated = false
        state = "Not connected"
    }

    func clear() { lines.removeAll() }

    private func append(_ raw: String) {
        // Strip terminal escapes; retain only a bounded in-memory tail, never disk logs.
        let plain = raw.replacingOccurrences(of: #"\x1B\[[0-?]*[ -/]*[@-~]"#, with: "", options: .regularExpression)
        lines.append(ConsoleLine(text: String(plain.prefix(8_000))))
        if lines.count > 500 { lines.removeFirst(lines.count - 500) }
    }

    private func send(event: String, args: [String?]) async throws {
        guard let socket else { throw ControlError.invalidResponse }
        let data = try JSONEncoder().encode(OutgoingEvent(event: event, args: args))
        guard let text = String(data: data, encoding: .utf8) else { throw ControlError.invalidResponse }
        try await socket.send(.string(text))
    }
}

private struct SocketEvent: Decodable { let event: String; let args: [String?]? }
private struct OutgoingEvent: Encodable { let event: String; let args: [String?] }

private final class ConsoleRedirectPolicy: NSObject, URLSessionTaskDelegate {
    func urlSession(_ session: URLSession, task: URLSessionTask,
                    willPerformHTTPRedirection response: HTTPURLResponse,
                    newRequest request: URLRequest,
                    completionHandler: @escaping (URLRequest?) -> Void) {
        completionHandler(nil)
    }
}
