import XCTest
@testable import Airglide

/// Which control a click on a name means, from the labels Accessibility gives. Safari's toolbar labels here are its
/// own: Back is described "Go back" with the identifier BackButton, reload is "Reload this page" with ReloadButton,
/// and the address field is a "smart search field" with the identifier WEB_BROWSER_ADDRESS_AND_SEARCH_FIELD and the
/// hint "Search or enter website name". Every other label is a made-up fixture for a control a window can hold beside
/// them, and says so.
final class NamedControlMatchTests: XCTestCase {
    private let back = ControlLabels(description: "Go back", identifier: "BackButton", role: "AXButton")
    private let reload = ControlLabels(description: "Reload this page", identifier: "ReloadButton", role: "AXButton")
    private let address = ControlLabels(placeholder: "Search or enter website name",
                                        identifier: "WEB_BROWSER_ADDRESS_AND_SEARCH_FIELD",
                                        roleDescription: "smart search field", role: "AXTextField")

    private func chosen(_ spoken: String, _ candidates: [ControlLabels]) -> Int? {
        NamedControlMatch.rank(spoken, candidates).chosen
    }

    func testSafarisToolbarIsFoundByItsOwnWords() throws {
        let toolbar = [back, reload, address]
        XCTAssertEqual(chosen("back", toolbar), 0)
        XCTAssertEqual(chosen("reload", toolbar), 1)
        XCTAssertEqual(chosen("address bar", toolbar), 2)
        // How each was found: Back and reload by their identifiers word for word, the address field by a synonym.
        XCTAssertEqual(NamedControlMatch.match("back", back),
                       LabelMatch(kind: .exact, source: .identifier, text: "BackButton"))
        XCTAssertEqual(NamedControlMatch.match("reload", reload),
                       LabelMatch(kind: .exact, source: .identifier, text: "ReloadButton"))
        XCTAssertEqual(NamedControlMatch.match("address bar", address),
                       LabelMatch(kind: .synonym, source: .roleDescription, text: "smart search field"))
        // "Click the back button" asks for "back"; the label's own last "button" goes the same way.
        XCTAssertEqual(NamedClick("Click the back button.")?.label, "back")
        XCTAssertEqual(NamedClick("Click reload.")?.label, "reload")
        XCTAssertEqual(NamedClick("Click the address bar.")?.label, "address bar")
    }

    func testDescriptionsAloneFindTheSameControls() {
        // Without their identifiers, the descriptions still fit as whole words with only small words around them.
        let described = [ControlLabels(description: "Go back", role: "AXButton"),
                         ControlLabels(description: "Reload this page", role: "AXButton")]
        XCTAssertEqual(chosen("back", described), 0)
        XCTAssertEqual(chosen("reload", described), 1)
        XCTAssertEqual(NamedControlMatch.match("back", described[0])?.kind, .words)
        XCTAssertEqual(NamedControlMatch.match("go back", described[0])?.kind, .exact)
        XCTAssertEqual(NamedControlMatch.match("reload page", described[1])?.kind, .words)
    }

    func testSynonymsNameTheSameControlForItsRole() {
        let toolbar = [back, reload, address]
        XCTAssertEqual(chosen("refresh", toolbar), 1)
        XCTAssertEqual(chosen("previous page", toolbar), 0)
        for words in ["url bar", "location bar", "address field", "URL field", "smart search field"] {
            XCTAssertEqual(chosen(words, toolbar), 2, words)
        }
        XCTAssertEqual(NamedControlMatch.match("refresh", reload)?.kind, .synonym)
        // A synonym holds only for the role it names: a made-up page link called Reload is no reload button.
        XCTAssertNil(NamedControlMatch.match("refresh", ControlLabels(title: "Reload", role: "AXLink")))
        XCTAssertNil(NamedControlMatch.match("address bar", ControlLabels(title: "URL bar", role: "AXButton")))
    }

    func testNoSynonymLetsTwoDifferentControlsFitTheSameWords() {
        // Each phrase belongs to one group, so no words can lead to two kinds of control.
        var seen: [[String]: Int] = [:]
        for (group, entry) in NamedControlMatch.synonymCores.enumerated() {
            for core in Set(entry.cores) {
                XCTAssertNil(seen[core], "“\(core.joined(separator: " "))” is in two synonym groups")
                seen[core] = group
            }
        }
        // "Search field" is not the address field: a page's own search box fits those words too. A made-up page
        // search box, described Search with the role description "search text field", stays apart from Safari's.
        let pageSearch = ControlLabels(description: "Search", roleDescription: "search text field", role: "AXTextField")
        XCTAssertNil(chosen("search field", [address, pageSearch]))
        XCTAssertNotEqual(NamedControlMatch.match("search field", address)?.kind, .synonym)
    }

    func testBackNeverPressesANearMiss() {
        // Made-up near misses: a word that only holds "back", and a label with more in it than Back.
        let background = ControlLabels(title: "Background", role: "AXButton")
        let feedback = ControlLabels(title: "Feedback", role: "AXButton")
        let both = ControlLabels(description: "Go back and forward", role: "AXButton")
        XCTAssertNil(NamedControlMatch.match("back", background))
        XCTAssertNil(NamedControlMatch.match("back", feedback))
        XCTAssertEqual(NamedControlMatch.match("back", both)?.kind, .contains)
        XCTAssertEqual(chosen("back", [background, feedback, both, back]), 3)
        XCTAssertEqual(chosen("back", [background, feedback, both, ControlLabels(description: "Go back", role: "AXButton")]), 3)
        // Without the real Back, nothing is pressed: a partial match is never acted on.
        let alone = NamedControlMatch.rank("back", [background, feedback, both])
        XCTAssertNil(alone.chosen)
        XCTAssertEqual(alone.tied, [2])
    }

    func testCloseNeverClosesTheWrongThing() {
        // Made-up controls: a sheet's Close button, tab buttons, and a window's close button described "close button".
        let sheetClose = ControlLabels(title: "Close", role: "AXButton")
        let closeTab = ControlLabels(description: "Close Tab", role: "AXButton")
        let closeOthers = ControlLabels(description: "Close Other Tabs", role: "AXButton")
        let windowClose = ControlLabels(description: "close button", role: "AXButton", subrole: "AXCloseButton")
        XCTAssertEqual(chosen("close", [closeTab, sheetClose, closeOthers]), 1)
        XCTAssertEqual(chosen("close button", [closeTab, sheetClose]), 1)
        // Two that are both exactly "close" are named back, and neither is pressed.
        let two = NamedControlMatch.rank("close", [sheetClose, windowClose])
        XCTAssertNil(two.chosen)
        XCTAssertEqual(two.tied, [0, 1])
        // Only partial fits: nothing closes.
        XCTAssertNil(chosen("close", [closeTab, closeOthers]))
        XCTAssertNil(chosen("close", [closeOthers]))
        // Asked for outright, a tab's close button is found.
        XCTAssertEqual(chosen("close tab", [closeOthers, closeTab, sheetClose]), 1)
    }

    func testCopiesOfOneControlAreNeverGuessedBetween() {
        // A scan reads the front app's focused window only, so another window's copy of Back never reaches the rule.
        // Should copies ever reach it, as three restored windows would give, the rule asks instead of pressing one.
        let copies = NamedControlMatch.rank("back", [back, back, back])
        XCTAssertNil(copies.chosen)
        XCTAssertEqual(copies.tied, [0, 1, 2])
        XCTAssertEqual(NamedControlMatch.question("back", names: ["Go back", "Go back", "Go back"], app: "Safari"),
                       "Safari shows 3 “Go back” controls. Couldn’t tell which one you mean.")
    }

    func testTheQuestionNamesTheControlsThatFit() {
        XCTAssertEqual(NamedControlMatch.question("close", names: ["Close", "close button"], app: "Safari"),
                       "Which “close” in Safari: Close or close button?")
        XCTAssertEqual(NamedControlMatch.question("save", names: ["Save", "Save As", "Save All"], app: "TextEdit"),
                       "Which “save” in TextEdit: Save, Save As or Save All?")
        XCTAssertEqual(NamedControlMatch.question("save", names: ["Save", "Save As", "Save All", "Save PDF"], app: "Preview"),
                       "Which “save” in Preview: Save, Save As, Save All or another one?")
    }

    func testExactBeatsWholeWordsBeatsSynonym() {
        // Made-up fixtures: a button titled Reload beside Safari's described one, and a Refresh button.
        let titled = ControlLabels(title: "Reload", role: "AXButton")
        let described = ControlLabels(description: "Reload this page", role: "AXButton")
        let refresh = ControlLabels(title: "Refresh", role: "AXButton")
        XCTAssertEqual(chosen("reload", [described, titled, refresh]), 1)
        XCTAssertEqual(chosen("reload", [described, refresh]), 0)
        XCTAssertEqual(chosen("refresh", [described, refresh]), 1)
        let ranked = NamedControlMatch.rank("reload", [refresh, described, titled]).ranked
        XCTAssertEqual(ranked.map(\.index), [2, 1, 0])
        XCTAssertEqual(ranked.map(\.match.kind), [.exact, .words, .synonym])
    }

    func testWordsAreComparedWholeWithoutCaseOrALastButton() {
        XCTAssertEqual(NamedControlMatch.words("BackButton", identifier: true), ["back"])
        XCTAssertEqual(NamedControlMatch.words("WEB_BROWSER_ADDRESS_AND_SEARCH_FIELD", identifier: true),
                       ["web", "browser", "address", "and", "search", "field"])
        XCTAssertEqual(NamedControlMatch.words("URLBar", identifier: true), ["url", "bar"])
        XCTAssertEqual(NamedControlMatch.words("Don’t Save"), ["dont", "save"])
        XCTAssertEqual(NamedControlMatch.words("close button"), ["close"])
        XCTAssertEqual(NamedControlMatch.words("button"), ["button"])
        // Only identifiers are split where their case changes; a title keeps its words as they are.
        XCTAssertEqual(NamedControlMatch.words("YouTube"), ["youtube"])
    }

    func testCalculatorDigitsStillMatchByName() {
        let seven = ControlLabels(identifier: "Seven", role: "AXButton", calculatorButton: true)
        XCTAssertEqual(NamedControlMatch.match("seven", seven)?.kind, .exact)
        XCTAssertEqual(NamedControlMatch.match("7", seven)?.kind, .exact)
        XCTAssertNil(NamedControlMatch.match("8", seven))
        // Away from Calculator, a digit name is a word like any other.
        XCTAssertNil(NamedControlMatch.match("seven", ControlLabels(title: "7", role: "AXButton")))
    }

    func testAControlFoundByOtherWordsIsNamedByThem() {
        XCTAssertEqual(NamedControlMatch.displayName(address), "smart search field")
        let plainField = ControlLabels(placeholder: "Search or enter website name", roleDescription: "text field",
                                       role: "AXTextField")
        XCTAssertEqual(NamedControlMatch.displayName(plainField), "Search or enter website name")
        XCTAssertEqual(NamedControlMatch.displayName(ControlLabels(identifier: "ShareButton", role: "AXButton")),
                       "ShareButton")
        XCTAssertNil(NamedControlMatch.displayName(ControlLabels(role: "AXButton")))
        // A button's role description says only "button", so it never names or matches a button.
        XCTAssertNil(NamedControlMatch.match("button", ControlLabels(title: "OK", roleDescription: "button", role: "AXButton")))
    }

    func testTheReportSaysWhatWasChosenAndWhy() {
        let toolbar = [back, reload, address]
        let names = ["Go back", "Reload this page", "smart search field"]
        let roles = toolbar.map(\.role)
        XCTAssertEqual(NamedControlMatch.summary("back", choice: NamedControlMatch.rank("back", toolbar), names: names, roles: roles),
                       "named click “back” chose Go back (AXButton) by identifier “BackButton”, exact match, of 1 candidate")
        XCTAssertEqual(NamedControlMatch.summary("address bar", choice: NamedControlMatch.rank("address bar", toolbar),
                                                 names: names, roles: roles),
                       "named click “address bar” chose smart search field (AXTextField) by role description “smart search field”, synonym, of 1 candidate")
        XCTAssertEqual(NamedControlMatch.summary("back", choice: NamedControlMatch.rank("back", [back, back]),
                                                 names: ["Go back", "Go back"], roles: ["AXButton", "AXButton"]),
                       "named click “back” chose none, 2 fit equally: Go back (AXButton) by identifier “BackButton”, exact match; Go back (AXButton) by identifier “BackButton”, exact match")
        XCTAssertEqual(NamedControlMatch.summary("history", choice: NamedControlMatch.rank("history", toolbar),
                                                 names: names, roles: roles),
                       "named click “history” chose none: no control fits")
    }
}
