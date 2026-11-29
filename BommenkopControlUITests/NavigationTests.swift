import XCTest

final class NavigationTests: XCTestCase {
    func testOwnerCanFindServerPanelAndKeyConnectionWithoutChangingServer() {
        let app = XCUIApplication()
        app.launch()
        XCTAssertTrue(app.staticTexts["Bommenkop"].waitForExistence(timeout: 15))
        app.tabBars.buttons["Settings"].tap()
        XCTAssertTrue(app.secureTextFields["Client API key"].waitForExistence(timeout: 5))
        XCTAssertFalse(app.buttons["Test & save connection"].isEnabled)
        capture(app, name: "Bommenkop-native-iPhone-settings")
        app.tabBars.buttons["Console"].tap()
        XCTAssertTrue(app.buttons["Open hosting console"].waitForExistence(timeout: 5))
        capture(app, name: "Bommenkop-native-iPhone-console")
        app.tabBars.buttons["Updates"].tap()
        XCTAssertTrue(app.staticTexts["Waiting for secure setup"].waitForExistence(timeout: 5))
        app.buttons["Browse mod library"].tap()
        XCTAssertTrue(app.segmentedControls.buttons["Published pack"].waitForExistence(timeout: 5))
        capture(app, name: "Bommenkop-native-iPhone-modpack")
        app.tabBars.buttons["Realm"].tap()
        XCTAssertTrue(app.buttons["Open hosting panel"].waitForExistence(timeout: 5))
        capture(app, name: "Bommenkop-native-iPhone-overview")
    }

    private func capture(_ app: XCUIApplication, name: String) {
        let shot = XCTAttachment(screenshot: app.screenshot())
        shot.name = name
        shot.lifetime = .keepAlways
        add(shot)
    }
}
