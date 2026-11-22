import XCTest
@testable import BommenkopCore
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

final class RealmAPITests: XCTestCase {
    private let key = "ptlc_TEST_ONLY_NOT_A_REAL_CLIENT_API_KEY"

    func testResourcesDecodeAndKeyOnlyGoesToHostingOrigin() async throws {
        let transport = StubTransport(body: resources)
        let result = try await RealmAPI(transport: transport).resources(key: key)
        XCTAssertEqual(result.currentState, "offline")
        XCTAssertEqual(result.resources.memoryBytes, 123)
        let request = try XCTUnwrap(transport.requests.first)
        XCTAssertEqual(request.url?.absoluteString, "https://game.koopjeserver.nl/api/client/servers/51fbd4e3/resources")
        XCTAssertEqual(request.value(forHTTPHeaderField: "Authorization"), "Bearer \(key)")
        XCTAssertNil(request.value(forHTTPHeaderField: "Cookie"))
    }

    func testPackFeedNeverReceivesHostingCredentials() async throws {
        let transport = StubTransport(body: validPack)
        let value = try await RealmAPI(transport: transport).publishedPack()
        XCTAssertEqual(value.release.mods.count, 1)
        XCTAssertEqual(value.release.version, "1.0.10")
        XCTAssertNil(transport.requests.first?.value(forHTTPHeaderField: "Authorization"))
        XCTAssertEqual(transport.requests.first?.url, Realm.releases)
    }

    func testCatalogueFacetsAndSearchEscaping() throws {
        let url = try RealmAPI.catalogueURL(query: "Create & magic/#?", sort: .newest, offset: 20)
        let parts = try XCTUnwrap(URLComponents(url: url, resolvingAgainstBaseURL: false))
        let values = Dictionary(uniqueKeysWithValues: (parts.queryItems ?? []).map { ($0.name, $0.value ?? "") })
        XCTAssertEqual(values["query"], "Create & magic/#?")
        XCTAssertEqual(values["index"], "newest")
        XCTAssertEqual(values["offset"], "20")
        let facets = try JSONDecoder().decode([[String]].self, from: Data(try XCTUnwrap(values["facets"]).utf8))
        XCTAssertEqual(facets, [["project_type:mod"], ["categories:neoforge"], ["versions:1.21.1"]])
        XCTAssertEqual(url.host, "api.modrinth.com")
    }

    func testInvalidOffsetsRejectedBeforeNetworking() {
        XCTAssertThrowsError(try RealmAPI.catalogueURL(query: "", sort: .updated, offset: -1))
        XCTAssertThrowsError(try RealmAPI.catalogueURL(query: "", sort: .updated, offset: 1_000_001))
    }

    func testCatalogueCannotMislabelFabricOrWrongGameAsNeoForge() async throws {
        let transport = StubTransport(body: catalogue(categories: ["fabric"]))
        do { _ = try await RealmAPI(transport: transport).catalogue(query: "", sort: .updated, offset: 0); XCTFail("Wrong loader accepted") }
        catch { XCTAssertEqual(error as? ControlError, .invalidResponse) }
        XCTAssertNil(transport.requests.first?.value(forHTTPHeaderField: "Authorization"))
    }

    func testCatalogueAcceptsMatchingTarget() async throws {
        let result = try await RealmAPI(transport: StubTransport(body: catalogue(categories: ["neoforge"])))
            .catalogue(query: "", sort: .newest, offset: 0)
        XCTAssertEqual(result.hits.first?.title, "Test Mod")
        XCTAssertTrue(result.hits.first?.matchesTarget == true)
    }

    func testUnauthorizedIsNotDisplayedAsOffline() async {
        await expect(.unauthorized, body: "{}", status: 401)
        await expect(.forbidden, body: "{}", status: 403)
        await expect(.rateLimited, body: "{}", status: 429)
    }

    func testHTMLLoginPageRejected() async {
        await expect(.invalidResponse, body: "<html>Sign in</html>", mime: "text/html")
    }

    func testRedirectRejectedWithoutFollowingIt() async {
        await expect(.response(302), body: "", status: 302)
    }

    func testResponseSizeBound() async {
        await expect(.tooLarge, body: String(repeating: " ", count: 2 * 1024 * 1024 + 1))
    }

    func testMalformedResourcesRejected() async {
        await expect(.invalidResponse, body: #"{"attributes":{"current_state":"running"}}"#)
    }

    func testPowerOnlySendsRequestedAction() async throws {
        let transport = StubTransport(body: "", status: 204)
        try await RealmAPI(transport: transport).power(.restart, key: key)
        let request = try XCTUnwrap(transport.requests.first)
        XCTAssertEqual(request.httpMethod, "POST")
        XCTAssertEqual(request.url?.lastPathComponent, "power")
        let payload = try JSONDecoder().decode([String: String].self, from: try XCTUnwrap(request.httpBody))
        XCTAssertEqual(payload, ["signal": "restart"])
        XCTAssertEqual(transport.requests.count, 1)
    }

    func testCommandRejectsMultipleLinesWithoutSending() async throws {
        let transport = StubTransport(body: "", status: 204)
        do { try await RealmAPI(transport: transport).command("say hello\nstop", key: key); XCTFail("Multiline command accepted") }
        catch { XCTAssertEqual(error as? ControlError, .invalidCommand) }
        XCTAssertTrue(transport.requests.isEmpty)
    }

    func testCommandOfflineErrorIsExplicit() async throws {
        do { try await RealmAPI(transport: StubTransport(body: "{}", status: 502)).command("list", key: key); XCTFail("Offline command accepted") }
        catch { XCTAssertEqual(error as? ControlError, .serverOffline) }
    }

    func testMissingOrHeaderInjectedKeyRejectedBeforeNetworking() async throws {
        let transport = StubTransport(body: resources)
        for invalid in ["", "short", "ptlc_long_fake_key\r\nCookie: bad"] {
            do { _ = try await RealmAPI(transport: transport).resources(key: invalid); XCTFail("Invalid key accepted") }
            catch { XCTAssertTrue([ControlError.missingKey, .invalidKey].contains(error as? ControlError ?? .invalidResponse)) }
        }
        XCTAssertTrue(transport.requests.isEmpty)
    }

    func testWebSocketCredentialsStayOnTrustedTLSHostingNodes() async throws {
        let body = #"{"data":{"token":"temporary-test-token","socket":"wss://nl-node.koopjeserver.nl:8080/api/servers/a-b-c/ws"}}"#
        let value = try await RealmAPI(transport: StubTransport(body: body)).socket(key: key)
        XCTAssertEqual(value.socket.port, 8080)
        for url in ["ws://node.koopjeserver.nl/api/servers/a/ws", "wss://koopjeserver.nl.evil.test/api/servers/a/ws", "wss://evil.test/api/servers/a/ws", "wss://x@node.koopjeserver.nl/api/servers/a/ws"] {
            XCTAssertFalse(Realm.isConsoleSocket(try XCTUnwrap(URL(string: url))))
        }
    }

    func testUntrustedWebSocketFromServerRejected() async throws {
        let body = #"{"data":{"token":"temporary-test-token","socket":"wss://evil.test/api/servers/a/ws"}}"#
        do { _ = try await RealmAPI(transport: StubTransport(body: body)).socket(key: key); XCTFail("Untrusted socket accepted") }
        catch { XCTAssertEqual(error as? ControlError, .unsafeAddress) }
    }

    func testPackRejectsDuplicateFilesAndWrongRuntime() throws {
        let decoder = JSONDecoder()
        var json = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(validPack.utf8)) as? [String: Any])
        var release = try XCTUnwrap(json["release"] as? [String: Any])
        let mods = try XCTUnwrap(release["mods"] as? [[String: Any]])
        release["mods"] = mods + mods
        json["release"] = release
        XCTAssertThrowsError(try decoder.decode(PublishedPack.self, from: JSONSerialization.data(withJSONObject: json)).validate())
        release["mods"] = mods
        release["minecraft"] = "1.21.2"
        json["release"] = release
        XCTAssertThrowsError(try decoder.decode(PublishedPack.self, from: JSONSerialization.data(withJSONObject: json)).validate())
    }

    func testPackRejectsTamperedModrinthDownloadURL() throws {
        let value = validPack.replacingOccurrences(of: "https://cdn.modrinth.com/data/AbCd1234/versions/EfGh5678/test.jar",
                                                  with: "https://cdn.modrinth.com/data/Other123/versions/EfGh5678/test.jar")
        XCTAssertThrowsError(try JSONDecoder().decode(PublishedPack.self, from: Data(value.utf8)).validate())
    }

    func testHostingNavigationCannotLeakSessionToLookalikeDomain() throws {
        XCTAssertTrue(Realm.isHostingPage(Realm.panelURL(section: "files")))
        for raw in ["http://game.koopjeserver.nl", "https://game.koopjeserver.nl.evil.test", "https://game.koopjeserver.nl:8080", "https://user@game.koopjeserver.nl"] {
            XCTAssertFalse(Realm.isHostingPage(try XCTUnwrap(URL(string: raw))))
        }
    }

    private func expect(_ expected: ControlError, body: String, status: Int = 200, mime: String = "application/json") async {
        do { _ = try await RealmAPI(transport: StubTransport(body: body, status: status, mime: mime)).resources(key: key); XCTFail("Expected an error") }
        catch { XCTAssertEqual(error as? ControlError, expected) }
    }

    private var resources: String {
        #"{"attributes":{"current_state":"offline","is_suspended":false,"resources":{"memory_bytes":123,"disk_bytes":456,"cpu_absolute":0.5,"uptime":0}}}"#
    }

    private var validPack: String {
        """
        {"id":10,"release":{"schema":2,"version":"1.0.10","minecraft":"1.21.1","neoforge":"21.1.265","server":"kjsmc02.koopjeserver.nl:28820","notes":"Test release","mods":[{"name":"test.jar","sha256":"\(String(repeating: "a", count: 64))","size":123,"url":"https://cdn.modrinth.com/data/AbCd1234/versions/EfGh5678/test.jar","projectId":0,"fileId":0,"provider":"modrinth","sourceProject":"AbCd1234","sourceVersion":"EfGh5678"}]}}
        """
    }

    private func catalogue(categories: [String]) -> String {
        """
        {"offset":0,"limit":20,"total_hits":1,"hits":[{"project_id":"AbCd1234","slug":"test","title":"Test Mod","description":"Fixture","author":"Test","downloads":20,"project_type":"mod","versions":["1.21.1"],"categories":\(String(data: try! JSONEncoder().encode(categories), encoding: .utf8)!),"date_created":"2026-11-22T00:00:00Z","date_modified":"2026-11-22T00:00:00Z","icon_url":null}]}
        """
    }
}

private final class StubTransport: HTTPTransport {
    private let body: Data
    private let status: Int
    private let mime: String
    var requests: [URLRequest] = []
    init(body: String, status: Int = 200, mime: String = "application/json") {
        self.body = Data(body.utf8); self.status = status; self.mime = mime
    }
    func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
        requests.append(request)
        return (body, HTTPURLResponse(url: request.url!, statusCode: status, httpVersion: "HTTP/1.1", headerFields: ["Content-Type": mime])!)
    }
}
