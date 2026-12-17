import XCTest
@testable import Airglide

final class BenchTests: XCTestCase {
    func testBenchModeIsOffWithoutItsOptions() {
        XCTAssertNil(BenchOptions(arguments: ["Airglide"]))
        XCTAssertNil(BenchOptions(arguments: ["Airglide", "--local", "--bench-out", "results"]))
        let options = BenchOptions(arguments: ["Airglide", "--bench", "list.json", "--bench-out", "results",
                                               "--bench-provider", "chat", "--bench-passes", "5", "--bench-speech"])
        XCTAssertEqual(options?.list?.lastPathComponent, "list.json")
        XCTAssertEqual(options?.out.lastPathComponent, "results")
        XCTAssertEqual(options?.passes, 5)
        XCTAssertEqual(options?.speech, true)
        XCTAssertEqual(options?.settings.provider, .chat)
        XCTAssertEqual(options?.settings.allowActions, true)
        XCTAssertEqual(options?.settings.usesScreen, true)
        XCTAssertEqual(BenchOptions(arguments: ["Airglide", "--bench-probe"])?.settings, Settings())
    }

    func testFollowUpsRunRightAfterTheRequestTheyFollow() throws {
        let json = """
        {"version": 1, "requests": [
          {"id": "pie", "say": "make it a pie chart", "setup": {"after": "bars"}},
          {"id": "hear", "say": "can you hear me", "variants": ["Can you hear me?"]},
          {"id": "bars", "say": "make a bar chart of 4 and 8", "setup": {"open": "Preview", "needs": ["screen"]}},
          {"id": "lost", "say": "show my files", "setup": {"after": "missing"}}
        ]}
        """
        let list = try JSONDecoder().decode(BenchRequestList.self, from: Data(json.utf8))
        XCTAssertEqual(list.ordered.map(\.id), ["hear", "bars", "pie", "lost"])
        let bars = try XCTUnwrap(list.requests.first { $0.id == "bars" }?.setup)
        XCTAssertEqual(bars.open, ["Preview"])
        XCTAssertEqual(bars.needs, ["screen"])
    }

    func testPartialTranscriptsGrowOneWordAtATime() {
        XCTAssertEqual(Bench.partials("Open  Calculator."), ["Open", "Open Calculator."])
        XCTAssertEqual(Bench.partials(""), [])
    }

    func testRouteNamesFollowTheOrderRunRequestUses() {
        func route(tool: Any? = nil, click: Bool = false, open: Bool = false, direct: String? = nil,
                   local: Bool = true) -> String {
            Bench.routeName(secondary: false, tool: tool, edit: false, click: click, open: open, locate: false,
                            direct: direct, local: local, native: true, movie: false)
        }
        XCTAssertEqual(route(click: true, open: true), "named_click")
        XCTAssertEqual(route(open: true), "open_app")
        XCTAssertEqual(route(direct: "calculate", local: false), "calculator")
        XCTAssertEqual(route(direct: "donut"), "mac_command")
        XCTAssertEqual(route(local: false), "model")
        XCTAssertEqual(Bench.shortcut("W", [.command, .shift]), "shift+cmd+w")
    }
}
