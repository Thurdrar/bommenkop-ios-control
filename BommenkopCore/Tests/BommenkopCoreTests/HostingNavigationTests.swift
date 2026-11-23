import XCTest
@testable import BommenkopCore

final class HostingNavigationTests: XCTestCase {
    func testCaptchaChildFramesCanLoadOnHostingLogin() throws {
        let login = try XCTUnwrap(URL(string: "https://game.koopjeserver.nl/auth/login"))
        for host in ["www.google.com", "recaptcha.google.com", "www.recaptcha.net", "recaptcha.net"] {
            for path in ["/recaptcha/api2/anchor", "/recaptcha/api2/bframe", "/recaptcha/enterprise/anchor"] {
                let url = try XCTUnwrap(URL(string: "https://\(host)\(path)?hl=nl"))
                XCTAssertTrue(Realm.allowsHostingNavigation(to: url, isMainFrame: false, currentPage: login), url.absoluteString)
            }
        }
    }

    func testCaptchaExceptionNeverAllowsTopLevelNavigation() throws {
        let url = try XCTUnwrap(URL(string: "https://www.google.com/recaptcha/api2/anchor"))
        XCTAssertFalse(Realm.allowsHostingNavigation(to: url, isMainFrame: true, currentPage: Realm.panel))
    }

    func testCaptchaFramesRequireTrustedHostingParent() throws {
        let url = try XCTUnwrap(URL(string: "https://www.google.com/recaptcha/api2/anchor"))
        for currentPage in [nil, URL(string: "https://example.com"), URL(string: "http://game.koopjeserver.nl")] {
            XCTAssertFalse(Realm.allowsHostingNavigation(to: url, isMainFrame: false, currentPage: currentPage))
        }
    }

    func testCaptchaExceptionRejectsLookalikesAndUnrelatedPages() throws {
        for raw in [
            "http://www.google.com/recaptcha/api2/anchor",
            "https://www.google.com.evil.test/recaptcha/api2/anchor",
            "https://evil.test/recaptcha/api2/anchor",
            "https://www.google.com:8080/recaptcha/api2/anchor",
            "https://user@www.google.com/recaptcha/api2/anchor",
            "https://www.google.com/search",
            "https://www.google.com/recaptcha-evil/anchor",
            "file:///recaptcha/api2/anchor"
        ] {
            let url = try XCTUnwrap(URL(string: raw))
            XCTAssertFalse(Realm.allowsHostingNavigation(to: url, isMainFrame: false, currentPage: Realm.panel), raw)
        }
    }

    func testHostingPagesAndBlankFramesStillWork() throws {
        for raw in [Realm.panel.absoluteString, Realm.apiCredentials.absoluteString, "about:blank"] {
            let url = try XCTUnwrap(URL(string: raw))
            for mainFrame in [false, true] {
                XCTAssertTrue(Realm.allowsHostingNavigation(to: url, isMainFrame: mainFrame, currentPage: Realm.panel))
            }
        }
    }
}
