import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

public struct OwnerConnection: Codable, Equatable, Sendable {
    public let schema: Int
    public let endpoint: URL
    public let hostingKey: String
    public let publishingKey: String
    public init(schema: Int = 1, endpoint: URL = Realm.control, hostingKey: String, publishingKey: String) {
        self.schema = schema; self.endpoint = endpoint; self.hostingKey = hostingKey; self.publishingKey = publishingKey
    }
    public func validate() throws {
        guard schema == 1, endpoint == Realm.control else { throw ControlError.unsafeAddress }
        _ = try RealmAPI.validateKey(hostingKey)
        try CloudAPI.validateKey(publishingKey)
    }
    public static func decode(_ data: Data) throws -> OwnerConnection {
        guard data.count <= 8192 else { throw ControlError.tooLarge }
        let value = try JSONDecoder().decode(Self.self, from: data)
        try value.validate(); return value
    }
}
public struct CloudMod: Codable, Identifiable, Sendable {
    public let id: String, name: String, file: String, installed: String, latest: String, state: String, detail: String
    public let available: Bool
    public let iconUrl: String?
    public var icon: URL? { iconUrl.flatMap(URL.init(string:)).flatMap { Realm.isModrinthIcon($0) ? $0 : nil } }
}
public struct CloudScan: Codable, Sendable {
    public let releaseId: Int64
    public let releaseVersion: String
    public let checkedAt: String
    public let mods: [CloudMod]
    public let notices: [String]
}
public struct CloudChange: Codable, Identifiable, Sendable {
    public let name: String, before: String?, after: String
    public let client: Bool, server: Bool
    public var id: String { after }
}
public struct CloudPlan: Codable, Sendable {
    public let planId: String, digest: String, releaseVersion: String
    public let wasRunning: Bool
    public let serverChanges: Int
    public let changes: [CloudChange]
    public let expiresAt: String, summary: String
}
public struct CloudJob: Codable, Identifiable, Sendable {
    public let id: String, state: String, phase: String, updatedAt: String
    public let error: String?
    public let result: CloudResult?
    public var finished: Bool { ["complete", "failed"].contains(state) }
}
public struct CloudResult: Codable, Sendable {
    public let releaseId: Int64?, releaseVersion: String?, checkedAt: String?
    public let mods: [CloudMod]?, notices: [String]?
    public let planId: String?, digest: String?, expiresAt: String?, summary: String?
    public let wasRunning: Bool?, serverChanges: Int?, changes: [CloudChange]?
    public let message: String?
    public func scan() -> CloudScan? {
        guard let releaseId, let releaseVersion, let checkedAt, let mods else { return nil }
        return CloudScan(releaseId: releaseId, releaseVersion: releaseVersion, checkedAt: checkedAt, mods: mods, notices: notices ?? [])
    }
    public func plan() -> CloudPlan? {
        guard let planId, let digest, let releaseVersion, let wasRunning, let serverChanges, let changes, let expiresAt, let summary else { return nil }
        return CloudPlan(planId: planId, digest: digest, releaseVersion: releaseVersion, wasRunning: wasRunning,
            serverChanges: serverChanges, changes: changes, expiresAt: expiresAt, summary: summary)
    }
}
public struct CloudHealth: Codable, Sendable {
    public let ready: Bool
    public let version: String
    public let activeJob: CloudJob?
    public let lastScan: CloudScan?
    public let recoveryNeeded: Bool
}
public enum CloudFailure: Error, LocalizedError {
    case service(String)
    public var errorDescription: String? { if case .service(let message) = self { return message }; return nil }
}
public final class CloudAPI: @unchecked Sendable {
    private struct Failure: Decodable { let error: String }
    private let transport: HTTPTransport
    public init(transport: HTTPTransport = SecureTransport.shared) { self.transport = transport }
    public static func validateKey(_ key: String) throws {
        guard key.count == 64, key.unicodeScalars.allSatisfy({ (48...57).contains($0.value) || (65...70).contains($0.value) || (97...102).contains($0.value) }) else { throw ControlError.invalidKey }
    }
    public func health(key: String) async throws -> CloudHealth { try await send(key: key) }
    public func job(_ id: String, key: String) async throws -> CloudJob {
        guard Self.validID(id) else { throw ControlError.invalidResponse }
        var url = URLComponents(url: Realm.control, resolvingAgainstBaseURL: false)!
        url.queryItems = [URLQueryItem(name: "job", value: id)]
        return try await send(key: key, url: url.url!)
    }
    public func start(_ action: String, key: String, selections: [String] = [], plan: CloudPlan? = nil) async throws -> String {
        guard ["scan", "prepare", "deploy", "recover"].contains(action) else { throw ControlError.invalidResponse }
        var body: [String: Any] = ["action": action]
        if action == "prepare" {
            guard (1...20).contains(selections.count), Set(selections).count == selections.count,
                selections.allSatisfy({ $0.range(of: "^[a-zA-Z0-9]{8}:[a-zA-Z0-9]{8}$", options: .regularExpression) != nil }) else { throw ControlError.invalidResponse }
            body["selections"] = selections
        }
        if action == "deploy" {
            let formatter = ISO8601DateFormatter()
            formatter.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
            let expiry = plan.flatMap { formatter.date(from: $0.expiresAt) ?? ISO8601DateFormatter().date(from: $0.expiresAt) }
            guard let plan, Self.validID(plan.planId), plan.digest.range(of: "^[0-9a-f]{64}$", options: .regularExpression) != nil,
                let expiry, expiry > Date() else { throw ControlError.invalidResponse }
            body["planId"] = plan.planId; body["planDigest"] = plan.digest
        }
        struct Receipt: Decodable { let id: String }
        let receipt: Receipt = try await send(key: key, body: JSONSerialization.data(withJSONObject: body))
        guard Self.validID(receipt.id) else { throw ControlError.invalidResponse }
        return receipt.id
    }
    private static func validID(_ value: String) -> Bool { value.range(of: "^[0-9a-f]{32}$", options: .regularExpression) != nil }
    private func send<T: Decodable>(key: String, url: URL = Realm.control, body: Data? = nil) async throws -> T {
        try Self.validateKey(key)
        guard url.scheme == "https", url.host == Realm.control.host, url.path == Realm.control.path,
            url.user == nil, url.password == nil, url.port == nil || url.port == 443 else { throw ControlError.unsafeAddress }
        var request = URLRequest(url: url)
        request.httpMethod = body == nil ? "GET" : "POST"
        request.setValue(key, forHTTPHeaderField: "X-Bommenkop-Publish-Key")
        request.setValue("application/json", forHTTPHeaderField: "Accept")
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.httpBody = body; request.timeoutInterval = 40
        if body != nil { request.setValue(UUID().uuidString.replacingOccurrences(of: "-", with: "").lowercased(), forHTTPHeaderField: "Idempotency-Key") }
        let (data, response) = try await transport.send(request)
        guard data.count <= 16 * 1024 * 1024 else { throw ControlError.tooLarge }
        guard response.mimeType == "application/json" else { throw ControlError.invalidResponse }
        guard (200...299).contains(response.statusCode) else {
            if response.statusCode == 401 { throw ControlError.unauthorized }
            if let value = try? JSONDecoder().decode(Failure.self, from: data) { throw CloudFailure.service(value.error) }
            throw ControlError.response(response.statusCode)
        }
        return try JSONDecoder().decode(T.self, from: data)
    }
}
