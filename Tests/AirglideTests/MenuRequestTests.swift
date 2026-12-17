import XCTest
@testable import Airglide

/// "Open the History menu" opens a menu of the front app by its title, with no model. Only the menu bar's titles
/// are read. The titles here are made-up fixtures in the shape of Safari's menu bar.
final class MenuRequestTests: XCTestCase {
    private let safari = ["Safari", "File", "Edit", "View", "History", "Bookmarks", "Window", "Help"]

    func testAMenuIsNamedByItsTitle() {
        let requests = ["Open the History menu.": "History", "open the file menu": "File", "show me the History menu": "History",
                        "Show the View menu": "View", "click the Bookmarks menu": "Bookmarks", "open View": "View",
                        "open the History menu please": "History", "Can you open the Window menu?": "Window",
                        "pull down the Help menu": "Help", "open the Safari menu": "Safari"]
        for (words, title) in requests {
            XCTAssertEqual(MenuRequest(words, titles: safari)?.title, title, words)
        }
    }

    func testWordsThatNameNoMenuOfTheFrontAppAreNoMenu() {
        for words in ["open the Develop menu", "open a new tab", "open the menu", "open History in a new window",
                      "open the History menu and choose Show All History", "click the back button", "show me History"] {
            XCTAssertNil(MenuRequest(words, titles: safari), words)
        }
        XCTAssertNil(MenuRequest("open the History menu", titles: []))
    }

    func testOnlyTheWordMenuMakesTheWordsAMenuWhateverTheTitles() {
        XCTAssertEqual(MenuRequest.spokenTitle("open the History menu")?.named, true)
        XCTAssertEqual(MenuRequest.spokenTitle("show me the View menu")?.words, "View")
        XCTAssertEqual(MenuRequest.spokenTitle("open View")?.named, false)
        XCTAssertEqual(MenuRequest.spokenTitle("open View")?.words, "View")
        XCTAssertNil(MenuRequest.spokenTitle("open the link in a new window please"))
        XCTAssertNil(MenuRequest.spokenTitle("show me where the save button is"))
    }

    @MainActor
    func testTheSessionOpensTheMenuWithNoModel() async throws {
        let log = try PlannedStepLog()
        defer { log.close() }
        let titles = safari
        log.session.menuTitles = { _ in titles }
        for (words, title) in ["Open the History menu.": "History", "show me the History menu": "History",
                               "open the File menu": "File", "open View": "View"] {
            let steps = await log.run(words)
            guard steps.count == 1, case .menu(let request) = steps[0] else {
                XCTFail("\(words): \(steps)")
                continue
            }
            XCTAssertEqual(request.title, title, words)
        }
        XCTAssertTrue(log.session.recognizesCommand("open the History menu"))
    }

    @MainActor
    func testAnAppAndAClickKeepTheirOwnRoutes() async throws {
        let log = try PlannedStepLog()
        defer { log.close() }
        log.session.menuTitles = { _ in ["Calculator", "File", "Edit", "View", "Window", "Help"] }
        // "Open Calculator" names an app, so the app comes forward, even with a menu of that title.
        guard case .open(let app)? = await log.run("open Calculator").first else { return XCTFail("open Calculator") }
        XCTAssertEqual(app.name, "Calculator")
        // A title the front app's menu bar lacks is no menu; a click on a control is still a click.
        let missing = await log.run("open the History menu")
        XCTAssertFalse(missing.contains { if case .menu = $0 { return true } else { return false } })
        guard case .click(let click)? = await log.run("click the back button").first else { return XCTFail("click") }
        XCTAssertEqual(click.label, "back")
    }
}
