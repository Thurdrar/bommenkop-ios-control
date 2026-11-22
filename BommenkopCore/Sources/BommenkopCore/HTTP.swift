import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

public protocol HTTPTransport {
    func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse)
}

/// Separate from WebKit: website cookies and API credentials never mix.
public final class SecureTransport: NSObject, HTTPTransport, URLSessionTaskDelegate {
    public static let shared = SecureTransport()
    private lazy var session: URLSession = {
        let config = URLSessionConfiguration.ephemeral
        config.httpShouldSetCookies = false
        config.httpCookieStorage = nil
        config.urlCache = nil
        config.timeoutIntervalForRequest = 25
        config.timeoutIntervalForResource = 40
        return URLSession(configuration: config, delegate: self, delegateQueue: nil)
    }()

    public func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
        #if canImport(FoundationNetworking)
        let (data, response) = try await session.data(for: request)
        #else
        let (stream, response) = try await session.bytes(for: request)
        var data = Data()
        for try await byte in stream {
            if data.count >= 2 * 1024 * 1024 { throw ControlError.tooLarge }
            data.append(byte)
        }
        #endif
        guard let http = response as? HTTPURLResponse else { throw ControlError.invalidResponse }
        return (data, http)
    }

    public func urlSession(_ session: URLSession, task: URLSessionTask,
                           willPerformHTTPRedirection response: HTTPURLResponse,
                           newRequest request: URLRequest,
                           completionHandler: @escaping (URLRequest?) -> Void) {
        completionHandler(nil)
    }
}

public struct RealmAPI {
    private let transport: HTTPTransport
    public init(transport: HTTPTransport = SecureTransport.shared) { self.transport = transport }

    public func publishedPack() async throws -> PublishedPack {
        let value: PublishedPack = try await json(request(Realm.releases))
        try value.validate()
        return value
    }

    public func resources(key: String) async throws -> ServerResources {
        let value: AttributeEnvelope<ServerResources> = try await json(hosting("resources", key: key))
        return value.attributes
    }

    public func socket(key: String) async throws -> SocketCredentials {
        let value: DataEnvelope<SocketCredentials> = try await json(hosting("websocket", key: key))
        try value.data.validate()
        return value.data
    }

    public func power(_ action: PowerAction, key: String) async throws {
        var req = try hosting("power", key: key)
        req.httpMethod = "POST"
        req.httpBody = try JSONEncoder().encode(["signal": action.rawValue])
        try await empty(req)
    }

    public func command(_ value: String, key: String) async throws {
        let command = value.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !command.isEmpty, command.count <= 1_000,
              !command.contains(where: { $0.isNewline || $0.unicodeScalars.contains(where: { $0.value < 32 }) })
        else { throw ControlError.invalidCommand }
        var req = try hosting("command", key: key)
        req.httpMethod = "POST"
        req.httpBody = try JSONEncoder().encode(["command": command])
        try await empty(req)
    }

    public static func catalogueURL(query: String, sort: CatalogueSort, offset: Int) throws -> URL {
        guard offset >= 0, offset <= 1_000_000 else { throw ControlError.invalidResponse }
        let facets = [["project_type:mod"], ["categories:neoforge"], ["versions:\(Realm.minecraft)"]]
        var url = URLComponents(string: "https://api.modrinth.com/v2/search")!
        url.queryItems = [
            URLQueryItem(name: "facets", value: String(data: try JSONEncoder().encode(facets), encoding: .utf8)),
            URLQueryItem(name: "query", value: String(query.trimmingCharacters(in: .whitespacesAndNewlines).prefix(120))),
            URLQueryItem(name: "index", value: sort.rawValue),
            URLQueryItem(name: "offset", value: String(offset)), URLQueryItem(name: "limit", value: "20")
        ]
        guard let result = url.url else { throw ControlError.unsafeAddress }
        return result
    }

    public func catalogue(query: String, sort: CatalogueSort, offset: Int) async throws -> CataloguePage {
        let url = try Self.catalogueURL(query: query, sort: sort, offset: offset)
        let value: CataloguePage = try await json(request(url))
        guard value.offset == offset, value.limit > 0, value.limit <= 20,
              value.totalHits >= 0, value.hits.count <= 20, value.hits.allSatisfy(\.matchesTarget)
        else { throw ControlError.invalidResponse }
        return value
    }

    public static func validateKey(_ key: String) throws -> String {
        let value = key.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !value.isEmpty else { throw ControlError.missingKey }
        guard value.count >= 20, value.count <= 512,
              value.unicodeScalars.allSatisfy({ $0.value >= 33 && $0.value <= 126 })
        else { throw ControlError.invalidKey }
        return value
    }

    private func hosting(_ path: String, key: String) throws -> URLRequest {
        let value = try Self.validateKey(key)
        let url = Realm.panelOrigin.appendingPathComponent("api/client/servers/\(Realm.serverID)/\(path)")
        var req = request(url)
        req.setValue("Bearer \(value)", forHTTPHeaderField: "Authorization")
        return req
    }

    private func request(_ url: URL) -> URLRequest {
        var req = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData)
        req.setValue("application/json", forHTTPHeaderField: "Accept")
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        req.setValue("BommenkopControl/1.0 (arcanoxis.com/bommenkop)", forHTTPHeaderField: "User-Agent")
        return req
    }

    private func checked(_ req: URLRequest) async throws -> (Data, HTTPURLResponse) {
        let (data, response) = try await transport.send(req)
        guard data.count <= 2 * 1024 * 1024 else { throw ControlError.tooLarge }
        switch response.statusCode {
        case 200..<300: return (data, response)
        case 401, 419: throw ControlError.unauthorized
        case 403: throw ControlError.forbidden
        case 429: throw ControlError.rateLimited
        case 502 where req.url?.path.hasSuffix("/command") == true: throw ControlError.serverOffline
        default: throw ControlError.response(response.statusCode)
        }
    }

    private func json<T: Decodable>(_ req: URLRequest) async throws -> T {
        let (data, response) = try await checked(req)
        guard response.mimeType?.lowercased() == "application/json" else { throw ControlError.invalidResponse }
        do { return try JSONDecoder().decode(T.self, from: data) }
        catch { throw ControlError.invalidResponse }
    }

    private func empty(_ req: URLRequest) async throws { _ = try await checked(req) }
}
