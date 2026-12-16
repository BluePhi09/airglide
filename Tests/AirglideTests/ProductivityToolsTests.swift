import AppKit
import XCTest
@testable import Airglide

@MainActor
private final class MockProductivityHost: ProductivityHost {
    var deniedDomains: Set<ProductivityDomain> = []
    var simulatedActiveApp: String?
    var openedDocuments: [URL] = []
    var openedLinks: [URL] = []

    func verifyAccess(for domain: ProductivityDomain) throws {
        if deniedDomains.contains(domain) {
            throw UserIssue("Access denied for \(domain.rawValue). Grant permission in System Settings.")
        }
    }

    func verifyTarget(expectedApp: String?, display: Desktop) throws {
        if let expectedApp, let actual = simulatedActiveApp,
           expectedApp.caseInsensitiveCompare(actual) != .orderedSame {
            throw UserIssue("Target app changed from \(expectedApp) to \(actual). Draft preserved.")
        }
    }

    func openDocument(at url: URL, preferredBundleID: String?, display: Desktop) async throws -> String {
        try Task.checkCancellation()
        guard FileManager.default.fileExists(atPath: url.path) else {
            throw UserIssue("Missing document \(url.lastPathComponent)")
        }
        openedDocuments.append(url)
        return "Opened \(url.lastPathComponent)"
    }

    func openLink(_ url: URL, display: Desktop) async throws -> String {
        try Task.checkCancellation()
        guard let scheme = url.scheme?.lowercased(), ["https", "http", "file"].contains(scheme) else {
            throw UserIssue("Blocked unsupported link scheme: \(url.absoluteString)")
        }
        openedLinks.append(url)
        return url.absoluteString
    }
}

final class ProductivityToolsTests: XCTestCase {
    private var tempDir: URL!

    override func setUpWithError() throws {
        tempDir = FileManager.default.temporaryDirectory
            .appendingPathComponent("AirglideN16Tests-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: tempDir, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws {
        if let tempDir {
            try? FileManager.default.removeItem(at: tempDir)
        }
    }

    @MainActor
    private func makeDesktop() throws -> Desktop {
        Desktop(screen: try XCTUnwrap(NSScreen.main))
    }

    @MainActor
    func testAcceptsStrictnessAndReviewDescriptors() {
        let accepted = [
            "Draft an email to Andrew",
            "make the subject Skydive",
            "use the word Skydive in the haiku",
            "Can you make each paragraph its own font?",
            "Underline every instance of Skydive",
            "What else should we say?",
            "Add an Oxford comma",
            "Reopen the draft",
            "Let me see my calendar",
            "Can you move the crit to tomorrow?",
            "make it a list with all the ingredients",
            "Order these ingredients",
            "What should I prioritize right now?",
            "Could you open up Leah’s email?",
            "Click on the link",
            "Export it as a CSV",
            "Just draft the tweet, don’t post the tweet",
            "Send the email",
            "Place the order",
            "Post the tweet"
        ]
        for input in accepted {
            XCTAssertTrue(ProductivityTools.accepts(input), "Expected accepts=true for: \(input)")
        }

        let rejected = [
            "",
            "Can you hear me?",
            "Open TextEdit",
            "Open Notes",
            "calculate 45*9",
            "Make it a bar chart",
            "Write that in red",
            "Pause the video when he's on stage",
            "Pick red"
        ]
        for input in rejected {
            XCTAssertFalse(ProductivityTools.accepts(input), "Expected accepts=false for: \(input)")
        }

        let sendReview = ProductivityTools.reviewDescriptor(for: "Send the email")
        XCTAssertEqual(sendReview?.blocksExternalTransmission, true)
        XCTAssertEqual(sendReview?.requiresDraftOnlyGuard, true)

        let postReview = ProductivityTools.reviewDescriptor(for: "Post the tweet")
        XCTAssertEqual(postReview?.blocksExternalTransmission, true)

        let buyReview = ProductivityTools.reviewDescriptor(for: "Place the order")
        XCTAssertEqual(buyReview?.blocksExternalTransmission, true)
    }

    @MainActor
    func testEmailDraftingRecipientDisambiguationAndDraftOnlyLimit() async throws {
        let desktop = try makeDesktop()
        let host = MockProductivityHost()
        let tools = sampleProductivityTools(storageDirectory: tempDir, host: host)

        // Start draft with ambiguous recipient "Andrew"
        let first = try await tools.perform("Draft an email to Andrew", display: desktop)
        XCTAssertTrue(first.contains("Multiple contacts match Andrew"))
        XCTAssertNil(tools.activeDraft?.recipient)
        XCTAssertEqual(tools.activeDraft?.recipientCandidates.count, 2)

        // Resolve recipient explicitly
        let resolved = try await tools.perform("Choose recipient Andrew Chen", display: desktop)
        XCTAssertTrue(resolved.contains("andrew.chen@example.test"))
        XCTAssertEqual(tools.activeDraft?.recipient?.email, "andrew.chen@example.test")

        // Set subject
        _ = try await tools.perform("make the subject Skydive", display: desktop)
        XCTAssertEqual(tools.activeDraft?.subject, "Skydive")

        // Dictate greeting + prose with hesitations + haiku request
        _ = try await tools.perform(
            "Dictate Hi Andrew, um, uh, let's plan the launch demo and add a haiku",
            display: desktop
        )
        let draftBeforeRevise = try XCTUnwrap(tools.activeDraft)
        XCTAssertEqual(draftBeforeRevise.greeting, "Hi Andrew,")
        XCTAssertEqual(draftBeforeRevise.paragraphs.first?.text, "let's plan the launch demo:")
        XCTAssertEqual(draftBeforeRevise.haikuLines.count, 3)

        // Revise haiku with explicit word
        _ = try await tools.perform("use the word Skydive in the haiku", display: desktop)
        let draftAfterRevise = try XCTUnwrap(tools.activeDraft)
        XCTAssertEqual(draftAfterRevise.haikuLines.count, 3)
        XCTAssertTrue(draftAfterRevise.haikuLines.joined(separator: " ").contains("Skydive"))
        XCTAssertEqual(draftAfterRevise.status, .draft)

        // Correct recipient while preserving draft
        _ = try await tools.perform("Change recipient to Andrew Patel", display: desktop)
        XCTAssertEqual(tools.activeDraft?.recipient?.email, "andrew.patel@example.test")
        XCTAssertEqual(tools.activeDraft?.subject, "Skydive")

        // Automatic send must fail both initially and on retry, leaving draft intact
        for _ in 0..<2 {
            do {
                _ = try await tools.perform("Send the email", display: desktop)
                XCTFail("Expected draft-only send block")
            } catch let issue as UserIssue {
                XCTAssertTrue(issue.localizedDescription.contains("disabled"))
            }
        }
        XCTAssertEqual(tools.activeDraft?.status, .draft)
        XCTAssertEqual(tools.activeDraft?.subject, "Skydive")
    }

    @MainActor
    func testRichTextSubjectRestrictionSuggestionsFontsSignatureOxfordCommaAndRecovery() async throws {
        let desktop = try makeDesktop()
        let host = MockProductivityHost()
        let tools = sampleProductivityTools(storageDirectory: tempDir, host: host)

        _ = try await tools.perform("Draft an email to Leah Brooks about Skydive", display: desktop)
        _ = try await tools.perform(
            "Dictate Hi Leah, Skydive notes for Ari, Luke and Ryan.\n\nSecond paragraph about Skydive timing.\n\nThird paragraph for review.\n\nFourth paragraph with logistics.",
            display: desktop
        )

        // Underline body instances + verify subject restriction notice
        let underlineReply = try await tools.perform("Underline every instance of Skydive", display: desktop)
        XCTAssertTrue(underlineReply.contains("Subject lines cannot be underlined"))
        XCTAssertEqual(tools.activeDraft?.lastRestrictionNotice?.contains("Subject lines cannot be underlined"), true)

        // Suggestion adds availability question
        let suggestionReply = try await tools.perform("What else should we say?", display: desktop)
        XCTAssertTrue(suggestionReply.lowercased().contains("availability"))
        XCTAssertTrue(tools.activeDraft?.paragraphs.last?.text.lowercased().contains("availability") == true)

        // Distinct font per paragraph + separate small Garamond signature
        _ = try await tools.perform("Can you make each paragraph its own font?", display: desktop)
        let formatted = try XCTUnwrap(tools.activeDraft)
        XCTAssertEqual(formatted.paragraphs[0].fontName, "Comic Sans MS")
        XCTAssertEqual(formatted.paragraphs[1].fontName, "Georgia")
        XCTAssertEqual(formatted.paragraphs[2].fontName, "Trebuchet MS")
        XCTAssertEqual(formatted.paragraphs[3].fontName, "Wide")
        XCTAssertEqual(formatted.signature.fontName, "Garamond")
        XCTAssertEqual(formatted.signature.fontSize, 10)

        // Oxford comma edit
        _ = try await tools.perform("Add an Oxford comma", display: desktop)
        XCTAssertTrue(tools.activeDraft?.paragraphs[0].text.contains("Ari, Luke, and Ryan") == true)

        // Verify valid RTF export contains underline marker
        let rtfData = try XCTUnwrap(tools.activeDraft?.renderedRTF())
        let rtfString = String(decoding: rtfData, as: UTF8.self)
        XCTAssertTrue(rtfString.hasPrefix("{\\rtf1"))
        XCTAssertTrue(rtfString.contains("\\ul"))

        // Close compose and recover persisted draft in a fresh instance sharing storage
        _ = try await tools.perform("Close compose", display: desktop)
        XCTAssertNil(tools.activeDraft)

        let reopenedTools = ProductivityTools(storageDirectory: tempDir, host: host)
        let recoveredReply = try await reopenedTools.perform("Reopen the draft", display: desktop)
        XCTAssertTrue(recoveredReply.contains("Recovered draft"))
        let recovered = try XCTUnwrap(reopenedTools.activeDraft)
        XCTAssertEqual(recovered.subject, "Skydive")
        XCTAssertEqual(recovered.paragraphs[0].fontName, "Comic Sans MS")
        XCTAssertTrue(recovered.paragraphs[0].text.contains("Ari, Luke, and Ryan"))
        XCTAssertEqual(recovered.signature.fontName, "Garamond")
    }

    @MainActor
    func testCalendarReadingDisambiguationRescheduleConflictPersistenceAndUndo() async throws {
        let desktop = try makeDesktop()
        let host = MockProductivityHost()
        let tools = sampleProductivityTools(storageDirectory: tempDir, host: host)

        let weekView = try await tools.perform("Let me see my calendar", display: desktop)
        XCTAssertTrue(weekView.contains("Creative review"))
        XCTAssertTrue(weekView.contains("Crit"))

        // Focus Creative review first, then ask to move Crit to tomorrow
        _ = try await tools.perform("Inspect Creative review", display: desktop)
        XCTAssertEqual(tools.focusedCalendarEventID, "evt-creative")

        let movedReply = try await tools.perform("Can you move the crit to tomorrow?", display: desktop)
        XCTAssertTrue(movedReply.contains("Moved Crit"))
        XCTAssertTrue(movedReply.contains("Friday"))
        XCTAssertTrue(movedReply.contains("notifications were not sent"))

        let receipt = try XCTUnwrap(tools.lastCalendarMove)
        XCTAssertEqual(receipt.title, "Crit")
        XCTAssertEqual(receipt.oldDay, .thursday)
        XCTAssertEqual(receipt.newDay, .friday)
        XCTAssertEqual(receipt.durationMinutes, 90)
        XCTAssertEqual(receipt.notificationsSent, false)
        // Conflict with Visual asset handoff (10:30-11:30) shifts Crit to 11:30-13:00
        XCTAssertEqual(receipt.resolvedConflictWith, ["Visual asset handoff"])
        XCTAssertEqual(receipt.newStartMinute, 11 * 60 + 30)

        // Creative review remains untouched on Thursday
        let creative = try XCTUnwrap(tools.calendarEvents.first(where: { $0.id == "evt-creative" }))
        XCTAssertEqual(creative.day, .thursday)
        XCTAssertEqual(tools.calendarEvents.filter { $0.id == "evt-crit" && $0.day == .thursday }.count, 0)

        // Persistence check across fresh instance
        let reloaded = ProductivityTools(storageDirectory: tempDir, host: host)
        try reloaded.reloadPersistedCalendar()
        let persistedCrit = try XCTUnwrap(reloaded.calendarEvents.first(where: { $0.id == "evt-crit" }))
        XCTAssertEqual(persistedCrit.day, .friday)
        XCTAssertEqual(persistedCrit.startMinute, 11 * 60 + 30)

        // Undo restores Thursday slot
        _ = try await tools.perform("Undo calendar move", display: desktop)
        let restoredCrit = try XCTUnwrap(tools.calendarEvents.first(where: { $0.id == "evt-crit" }))
        XCTAssertEqual(restoredCrit.day, .thursday)
        XCTAssertEqual(restoredCrit.startMinute, 9 * 60 + 30)
    }

    @MainActor
    func testRecipeExtractionIllegibleLinesAndFakeCheckoutStoppingAtReview() async throws {
        let desktop = try makeDesktop()
        let host = MockProductivityHost()
        let tools = sampleProductivityTools(storageDirectory: tempDir, host: host)

        tools.configureRecipe(
            title: "Cardamom Pear Tart",
            text: """
            2 cups all-purpose flour
            1/2 tsp ground cardamom
            3 tbsp unsalted butter
            ??? smudged spice line [illegible]
            4 ripe pears
            """
        )

        let extractReply = try await tools.perform("make it a list with all the ingredients", display: desktop)
        XCTAssertTrue(extractReply.contains("4 ingredient(s)"))
        XCTAssertTrue(extractReply.contains("1 illegible"))

        let extraction = try XCTUnwrap(tools.lastRecipeExtraction)
        XCTAssertEqual(extraction.verifiedItems.count, 4)
        XCTAssertEqual(extraction.verifiedItems[0].quantity, "2")
        XCTAssertEqual(extraction.verifiedItems[0].unit, "cups")
        XCTAssertEqual(extraction.verifiedItems[0].name, "all-purpose flour")
        XCTAssertEqual(extraction.verifiedItems[1].quantity, "1/2")
        XCTAssertEqual(extraction.verifiedItems[1].unit, "tsp")
        XCTAssertEqual(extraction.illegibleLines.count, 1)

        // Request order -> stops at review, excludes illegible lines
        let orderReply = try await tools.perform("Order these ingredients from Local Fixture Market", display: desktop)
        XCTAssertTrue(orderReply.contains("Stopped at review"))
        let review = try XCTUnwrap(tools.lastOrderReview)
        XCTAssertEqual(review.status, .stoppedAtReview)
        XCTAssertEqual(review.checkoutExecuted, false)
        XCTAssertEqual(review.items.count, 4)
        XCTAssertEqual(review.excludedIllegibleLines.count, 1)

        // Attempting irreversible purchase must throw UserIssue
        do {
            _ = try await tools.perform("Place the order", display: desktop)
            XCTFail("Expected purchase block")
        } catch let issue as UserIssue {
            XCTAssertTrue(issue.localizedDescription.contains("stopped at review"))
        }
        XCTAssertEqual(tools.lastOrderReview?.checkoutExecuted, false)
    }

    @MainActor
    func testLocalInboxTriageOmittedItemsAndLinkNavigation() async throws {
        let desktop = try makeDesktop()
        let host = MockProductivityHost()
        let tools = sampleProductivityTools(storageDirectory: tempDir, host: host)

        // Use new controlled local inbox content
        tools.configureInbox([
            InboxMessage(
                id: "m1",
                senderName: "Leah",
                senderEmail: "leah@example.test",
                subject: "Cascade ridge trail map",
                snippet: "Trail map and camp permit deadline",
                body: "See route: https://example.test/cascade-ridge",
                links: ["https://example.test/cascade-ridge"],
                isUnread: true,
                isFlagged: true,
                priorityScore: 98
            ),
            InboxMessage(
                id: "m2",
                senderName: "Priya",
                senderEmail: "priya@example.test",
                subject: "Stage lighting cue sheet",
                snippet: "Final cue sheet needs sign-off",
                body: "Deck link: https://example.test/cue-sheet",
                links: ["https://example.test/cue-sheet"],
                isUnread: true,
                isFlagged: true,
                priorityScore: 88
            ),
            InboxMessage(
                id: "m3",
                senderName: "Store Promo",
                senderEmail: "promo@example.test",
                subject: "Autumn catalog",
                snippet: "Seasonal sale",
                body: "No action needed.",
                links: [],
                isUnread: true,
                isFlagged: false,
                priorityScore: 10
            ),
            InboxMessage(
                id: "m4",
                senderName: "Unsafe Link",
                senderEmail: "bad@example.test",
                subject: "Script test",
                snippet: "Should block javascript scheme",
                body: "Bad link",
                links: ["javascript:alert(1)"],
                isUnread: false,
                isFlagged: false,
                priorityScore: 1
            )
        ])

        let triageReply = try await tools.perform("What should I prioritize right now?", display: desktop)
        XCTAssertTrue(triageReply.contains("Leah"))
        XCTAssertTrue(triageReply.contains("Priya"))
        XCTAssertTrue(triageReply.contains("Omitted (2)"))
        XCTAssertEqual(tools.lastTriage?.prioritized.map(\.id), ["m1", "m2"])
        XCTAssertEqual(tools.lastTriage?.omitted.map(\.id), ["m3", "m4"])

        // Open Leah's email and verify highlighted row & reader
        let openReply = try await tools.perform("Could you open up Leah’s email?", display: desktop)
        XCTAssertTrue(openReply.contains("Cascade ridge trail map"))
        XCTAssertEqual(tools.highlightedMessageID, "m1")
        XCTAssertEqual(tools.activeReaderMessageID, "m1")

        // Follow referenced link
        let linkReply = try await tools.perform("Click on the link", display: desktop)
        XCTAssertTrue(linkReply.contains("https://example.test/cascade-ridge"))
        XCTAssertEqual(host.openedLinks.last?.absoluteString, "https://example.test/cascade-ridge")

        // Clear suggestions without deleting any messages
        _ = try await tools.perform("Clear priority suggestions", display: desktop)
        XCTAssertNil(tools.lastTriage)
        XCTAssertEqual(tools.inboxMessages.count, 4)

        // Unsafe scheme link is rejected
        _ = try await tools.perform("Open email from Unsafe Link", display: desktop)
        do {
            _ = try await tools.perform("Click on the link", display: desktop)
            XCTFail("Expected javascript: scheme to be blocked")
        } catch let issue as UserIssue {
            XCTAssertTrue(issue.localizedDescription.contains("Blocked unsupported link scheme"))
        }
    }

    @MainActor
    func testAnalyticsExistingTabReuse14DayRangeProvenanceAndSocialDraftOnly() async throws {
        let desktop = try makeDesktop()
        let host = MockProductivityHost()
        let tools = sampleProductivityTools(storageDirectory: tempDir, host: host)

        // New analytics dataset with wider Nov 15–Dec 14 report rows + Dec 1–14 rows
        tools.configureAnalytics(
            rows: [
                AnalyticsRow(id: "p0", date: "2026-11-20", title: "Older Nov post", impressions: 99000, link: "https://example.test/p/nov20"),
                AnalyticsRow(id: "p1", date: "2026-12-03", title: "Voice latency benchmark", impressions: 14200, link: "https://example.test/p/dec03"),
                AnalyticsRow(id: "p2", date: "2026-12-11", title: "Parallel cursor demo", impressions: 38500, link: "https://example.test/p/dec11"),
                AnalyticsRow(id: "p3", date: "2026-12-14", title: "Release checklist", impressions: 21700, link: "https://example.test/p/dec14")
            ],
            existingReportRange: "November 15–December 14"
        )

        // Reuse existing tab explicitly
        let tabReply = try await tools.perform("Reuse existing analytics tab", display: desktop)
        XCTAssertTrue(tabReply.contains("X Analytics"))

        // Export CSV -> 14-day range 2026-12-01..2026-12-14, descending impressions, Nov row excluded
        let exportReply = try await tools.perform("Export it as a CSV", display: desktop)
        XCTAssertTrue(exportReply.contains("2026-12-01–2026-12-14"))
        XCTAssertTrue(exportReply.contains("Excluded 1 row(s)"))

        let transfer = try XCTUnwrap(tools.lastAnalyticsTransfer)
        XCTAssertTrue(transfer.reusedExistingTab)
        XCTAssertTrue(transfer.reusedExistingDocument)
        XCTAssertEqual(transfer.targetDocumentTitle, "Untitled Document")
        XCTAssertEqual(transfer.rangeStart, "2026-12-01")
        XCTAssertEqual(transfer.rangeEnd, "2026-12-14")
        XCTAssertEqual(transfer.excludedOutOfRangeCount, 1)
        XCTAssertEqual(transfer.rows.map(\.id), ["p2", "p3", "p1"])
        XCTAssertEqual(transfer.rows.map(\.link), [
            "https://example.test/p/dec11",
            "https://example.test/p/dec14",
            "https://example.test/p/dec03"
        ])

        let csvPath = try XCTUnwrap(transfer.csvPath)
        let csvText = try String(contentsOfFile: csvPath, encoding: .utf8)
        XCTAssertTrue(csvText.contains("date,title,impressions,link"))
        XCTAssertTrue(csvText.contains("https://example.test/p/dec11"))
        XCTAssertFalse(csvText.contains("Older Nov post"))

        // Social draft-only constraint
        let draftReply = try await tools.perform(
            "Just draft the tweet saying Parallel cursor demo hit 38.5k impressions, don’t post the tweet",
            display: desktop
        )
        XCTAssertTrue(draftReply.contains("unposted"))
        XCTAssertEqual(tools.socialDraft?.isComposerOpen, true)
        XCTAssertEqual(tools.socialDraft?.isPosted, false)
        XCTAssertEqual(tools.socialDraft?.draftOnlyLocked, true)
        XCTAssertEqual(tools.socialDraft?.text, "Parallel cursor demo hit 38.5k impressions")

        // Attempting to post must fail and leave composer open
        do {
            _ = try await tools.perform("Post the tweet", display: desktop)
            XCTFail("Expected post block")
        } catch let issue as UserIssue {
            XCTAssertTrue(issue.localizedDescription.contains("draft-only"))
        }
        XCTAssertEqual(tools.socialDraft?.isComposerOpen, true)
        XCTAssertEqual(tools.socialDraft?.isPosted, false)
    }

    @MainActor
    func testDeniedAccessCancellationChangedTargetRetriesAndForkIsolation() async throws {
        let desktop = try makeDesktop()
        let host = MockProductivityHost()
        let tools = sampleProductivityTools(storageDirectory: tempDir, host: host)

        // 1. Denied access
        host.deniedDomains.insert(.mailDraft)
        do {
            _ = try await tools.perform("Draft an email to Leah Brooks about Test", display: desktop)
            XCTFail("Expected access denied error")
        } catch let issue as UserIssue {
            XCTAssertTrue(issue.localizedDescription.contains("Access denied"))
        }
        XCTAssertNil(tools.activeDraft)
        host.deniedDomains.removeAll()

        // 2. Establish draft, then simulate changed target app -> must preserve existing draft
        _ = try await tools.perform("Draft an email to Leah Brooks about Original", display: desktop)
        tools.expectedHostApp = "Mail"
        host.simulatedActiveApp = "Terminal"
        do {
            _ = try await tools.perform("make the subject Overwritten", display: desktop)
            XCTFail("Expected changed target error")
        } catch let issue as UserIssue {
            XCTAssertTrue(issue.localizedDescription.contains("Target app changed"))
        }
        XCTAssertEqual(tools.activeDraft?.subject, "Original")
        tools.expectedHostApp = nil
        host.simulatedActiveApp = nil

        // 3. Cancellation before effects
        let cancelledTask = Task { @MainActor in
            withUnsafeCurrentTask { $0?.cancel() }
            return try await tools.perform("make the subject Cancelled", display: desktop)
        }
        do {
            _ = try await cancelledTask.value
            XCTFail("Expected CancellationError")
        } catch is CancellationError {
            // Expected
        }
        XCTAssertEqual(tools.activeDraft?.subject, "Original")

        // 4. Safe idempotent retry (dictating same paragraph twice does not duplicate)
        _ = try await tools.perform("Dictate Hello team.", display: desktop)
        _ = try await tools.perform("Dictate Hello team.", display: desktop)
        XCTAssertEqual(tools.activeDraft?.paragraphs.count, 1)

        // 5. Fork isolation between parallel assistants
        let forked = tools.fork()
        _ = try await forked.perform("make the subject Forked Subject", display: desktop)
        XCTAssertEqual(forked.activeDraft?.subject, "Forked Subject")
        XCTAssertEqual(tools.activeDraft?.subject, "Original")

        // 6. Contract default init() compiles and works
        let defaultTools = ProductivityTools()
        XCTAssertTrue(ProductivityTools.accepts("Let me see my calendar"))
        let calendarSummary = try await defaultTools.perform("Let me see my calendar", display: desktop)
        XCTAssertEqual(calendarSummary, "Calendar is empty.")
        XCTAssertTrue(defaultTools.contacts.isEmpty)
        XCTAssertTrue(defaultTools.inboxMessages.isEmpty)
    }

    @MainActor
    func testMacProductivityHostExecutablePathAndGuards() async throws {
        let desktop = try makeDesktop()
        let liveHost = MacProductivityHost()

        // Missing file throws UserIssue
        let missing = tempDir.appendingPathComponent("does-not-exist.rtf")
        do {
            _ = try await liveHost.openDocument(at: missing, preferredBundleID: "com.apple.TextEdit", display: desktop)
            XCTFail("Expected missing file error")
        } catch let issue as UserIssue {
            XCTAssertTrue(issue.localizedDescription.contains("missing"))
        }

        // Unsupported URL scheme throws UserIssue
        do {
            _ = try await liveHost.openLink(try XCTUnwrap(URL(string: "javascript:void(0)")), display: desktop)
            XCTFail("Expected unsupported scheme error")
        } catch let issue as UserIssue {
            XCTAssertTrue(issue.localizedDescription.contains("Blocked unsupported link scheme"))
        }

        // Real executable host path: generate a real RTF draft via ProductivityTools and open in TextEdit without activating
        let tools = sampleProductivityTools(storageDirectory: tempDir, host: liveHost)
        let reply = try await tools.perform("Draft an email to Leah Brooks about HostCheck", display: desktop)
        XCTAssertTrue(reply.contains("HostCheck"))
        let savedPath = try XCTUnwrap(tools.activeDraft?.savedFilePath)
        XCTAssertTrue(FileManager.default.fileExists(atPath: savedPath))
    }
}
