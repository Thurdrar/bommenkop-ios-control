import XCTest
@testable import BommenkopCore
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

final class CloudControlTests: XCTestCase {
    private let key = String(repeating: "a", count: 64)
    private let hosting = "ptlc_TEST_ONLY_NOT_A_REAL_CLIENT_API_KEY"

    func testPrivateConnectionIsBoundToOwnerService() throws {
        let connection = OwnerConnection(hostingKey: hosting, publishingKey: key)
        XCTAssertEqual(try OwnerConnection.decode(JSONEncoder().encode(connection)), connection)
        for endpoint in ["https://arcanoxis.com.evil.test/bommenkop/control.php", "http://arcanoxis.com/bommenkop/control.php", "https://evil.test"] {
            XCTAssertThrowsError(try OwnerConnection(endpoint: URL(string: endpoint)!, hostingKey: hosting, publishingKey: key).validate())
        }
    }
    func testImportRejectsInvalidAndOversizedCredentials() throws {
        XCTAssertThrowsError(try OwnerConnection(hostingKey: hosting, publishingKey: "short").validate())
        XCTAssertThrowsError(try OwnerConnection(hostingKey: hosting, publishingKey: key + "\n").validate())
        XCTAssertThrowsError(try OwnerConnection.decode(Data(repeating: 0, count: 8193)))
    }
    func testHealthOnlySendsOwnerKeyToCloudControl() async throws {
        let transport = CloudStub(#"{"ready":true,"version":"2.0.0","activeJob":null,"lastScan":null,"recoveryNeeded":false}"#)
        let health = try await CloudAPI(transport: transport).health(key: key)
        XCTAssertTrue(health.ready)
        let request = try XCTUnwrap(transport.requests.first)
        XCTAssertEqual(request.url, Realm.control)
        XCTAssertEqual(request.value(forHTTPHeaderField: "X-Bommenkop-Publish-Key"), key)
        XCTAssertNil(request.value(forHTTPHeaderField: "Authorization"))
        XCTAssertNil(request.value(forHTTPHeaderField: "Cookie"))
        XCTAssertNil(request.httpBody)
    }
    func testPrepareSendsOnlySelectedVerifiedIdentifiers() async throws {
        let transport = CloudStub("{\"id\":\"\(String(repeating: "b", count: 32))\"}")
        _ = try await CloudAPI(transport: transport).start("prepare", key: key, selections: ["AbCd1234:EfGh5678"])
        let request = try XCTUnwrap(transport.requests.first)
        let body = try XCTUnwrap(JSONSerialization.jsonObject(with: XCTUnwrap(request.httpBody)) as? [String: Any])
        XCTAssertEqual(body["action"] as? String, "prepare")
        XCTAssertEqual(body["selections"] as? [String], ["AbCd1234:EfGh5678"])
        XCTAssertNil(body["hostingKey"])
        XCTAssertNil(body["publishingKey"])
    }
    func testInvalidJobAndSelectionsNeverLeavePhone() async {
        let transport = CloudStub("{}")
        let api = CloudAPI(transport: transport)
        do { _ = try await api.job("../connection.json", key: key); XCTFail("Invalid job accepted") } catch { }
        for ids in [[], ["../../mods"], ["AbCd1234:EfGh5678", "AbCd1234:EfGh5678"]] {
            do { _ = try await CloudAPI(transport: transport).start("prepare", key: key, selections: ids); XCTFail("Invalid selections accepted") } catch { }
        }
        XCTAssertTrue(transport.requests.isEmpty)
    }
    func testDeployRequiresPreparedUnexpiredPlan() async throws {
        let transport = CloudStub("{}")
        do { _ = try await CloudAPI(transport: transport).start("deploy", key: key); XCTFail("Missing plan accepted") } catch { }
        let expired = try JSONDecoder().decode(CloudPlan.self, from: Data("""
        {"planId":"\(String(repeating: "b", count: 32))","digest":"\(key)","releaseVersion":"1.0.11","wasRunning":false,"serverChanges":1,"changes":[],"expiresAt":"2020-01-01T00:00:00Z","summary":"fixture"}
        """.utf8))
        do { _ = try await CloudAPI(transport: transport).start("deploy", key: key, plan: expired); XCTFail("Expired plan accepted") } catch { }
        XCTAssertTrue(transport.requests.isEmpty)
    }
    func testJobResumesWithTypedScanResult() throws {
        let body = #"{"id":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","state":"complete","phase":"Finished","updatedAt":"2026-11-29T12:00:00Z","result":{"releaseId":10,"releaseVersion":"1.0.10","checkedAt":"2026-11-29T12:00:00Z","mods":[],"notices":["Unverified mods are not considered current."]}}"#
        let job = try JSONDecoder().decode(CloudJob.self, from: Data(body.utf8))
        XCTAssertTrue(job.finished)
        XCTAssertEqual(job.result?.scan()?.releaseId, 10)
        XCTAssertNil(job.result?.plan())
    }
    func testCloudRejectsRedirectAndHTMLResponse() async {
        for (body, status, mime) in [("{}", 302, "application/json"), ("<html>Sign in</html>", 200, "text/html")] {
            do { _ = try await CloudAPI(transport: CloudStub(body, status: status, mime: mime)).health(key: key); XCTFail("Invalid response accepted") } catch { }
        }
    }
}
private final class CloudStub: HTTPTransport {
    let body: String, status: Int, mime: String
    var requests: [URLRequest] = []
    init(_ body: String, status: Int = 200, mime: String = "application/json") { self.body = body; self.status = status; self.mime = mime }
    func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
        requests.append(request)
        return (Data(body.utf8), HTTPURLResponse(url: request.url!, statusCode: status, httpVersion: "HTTP/1.1", headerFields: ["Content-Type": mime])!)
    }
}
