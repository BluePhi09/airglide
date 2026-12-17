import XCTest
@testable import Airglide

/// Work that runs while nothing happens: the loop that keeps coaching on its controls.
final class IdleWorkTests: XCTestCase {
    @MainActor
    func testCoachingIsFollowedOnlyWhileSomeIsOnScreen() async {
        let store = AnnotationStore()
        var waits: [Duration] = []
        var checks = 0
        await store.follow(sleep: { waits.append($0) }, check: { checks += 1 })
        XCTAssertEqual(waits, [])
        XCTAssertEqual(checks, 0)

        let coaching = store.showCoaching(text: "Click Save.")
        await store.follow(sleep: { waits.append($0) }, check: {
            checks += 1
            if checks == 3 { store.dismiss(id: coaching.id) }
        })
        XCTAssertEqual(waits, Array(repeating: AnnotationStore.followInterval, count: 3))
        XCTAssertEqual(checks, 3)
    }
}
