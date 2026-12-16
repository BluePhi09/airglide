import AppKit
import XCTest
@testable import Airglide

final class GeneralRulesTests: XCTestCase {
    private func makeIsolatedDefaults() throws -> (UserDefaults, String) {
        let suite = "airglide.n10.\(UUID().uuidString)"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        return (defaults, suite)
    }

    func testLegacyAndV1StoredRulePreservation() throws {
        let (defaults, suite) = try makeIsolatedDefaults()
        defer { defaults.removePersistentDomain(forName: suite) }

        // 1. Legacy soundRule.* key migration
        defaults.set("Exit full screen", forKey: SoundCue.snap.legacyKey)
        let migrated = Rule.load(defaults)
        XCTAssertEqual(migrated.count, 1)
        XCTAssertEqual(migrated.first?.trigger, .sound(.snap))
        XCTAssertEqual(migrated.first?.task, "Exit full screen")
        XCTAssertEqual(migrated.first?.scope, .durable)

        // 2. Stored v1 JSON without new optional fields (scope, speechCondition, markerPlacement, revision)
        let v1JSON = """
        [
          {
            "id": "11111111-1111-1111-1111-111111111111",
            "trigger": { "instruction": {} },
            "task": "Use Apple Mail for email.",
            "enabled": true
          },
          {
            "id": "22222222-2222-2222-2222-222222222222",
            "trigger": { "phrase": { "_0": "morning" } },
            "task": "Open Calendar",
            "enabled": false
          }
        ]
        """
        defaults.set(Data(v1JSON.utf8), forKey: Rule.storageKey)
        let loaded = Rule.load(defaults)
        XCTAssertEqual(loaded.count, 2)
        XCTAssertEqual(loaded[0].task, "Use Apple Mail for email.")
        XCTAssertEqual(loaded[0].scope, .durable)
        XCTAssertEqual(loaded[0].revision, 0)
        XCTAssertNil(loaded[0].speechCondition)
        XCTAssertEqual(loaded[1].trigger, .phrase("morning"))
        XCTAssertFalse(loaded[1].enabled)
    }

    @MainActor
    func testEditablePreferencesSaveReadbackFreshSessionConflictAndRemoval() throws {
        let (defaults, suite) = try makeIsolatedDefaults()
        defer { defaults.removePersistentDomain(forName: suite) }

        // Edit & save standing preference
        let firstLaunch = RuleStore(defaults: defaults)
        let appleMail = firstLaunch.save(Rule(trigger: .instruction, task: "Use Apple Mail for email.", scope: .durable))
        XCTAssertEqual(firstLaunch.durableRules.count, 1)

        // Fresh session readback
        let freshLaunch = RuleStore(defaults: defaults)
        XCTAssertEqual(freshLaunch.durableRules.map(\.task), ["Use Apple Mail for email."])

        // Unspecified email draft resolves Apple Mail
        XCTAssertEqual(
            freshLaunch.preferredApp(for: "email", request: "Draft an email to Sam about Friday"),
            "Apple Mail"
        )
        let unspecifiedPrompt = freshLaunch.modelRequest("Draft an email to Sam about Friday")
        XCTAssertTrue(unspecifiedPrompt.contains("Use Apple Mail for email."))
        XCTAssertTrue(unspecifiedPrompt.contains("Current request: Draft an email to Sam about Friday"))

        // Single-turn explicit override respects current request without mutating stored rule
        XCTAssertEqual(
            freshLaunch.preferredApp(for: "email", request: "Draft an email to Sam in Gmail"),
            "Gmail"
        )
        XCTAssertEqual(freshLaunch.preferredApp(for: "email"), "Apple Mail")

        // Conflict trial: add contradictory preference for email
        let gmail = freshLaunch.save(Rule(trigger: .instruction, task: "Use Gmail for email.", scope: .durable))
        XCTAssertEqual(freshLaunch.conflicts.count, 1)
        XCTAssertEqual(freshLaunch.conflicts.first?.kind, .domainPreference)
        XCTAssertEqual(freshLaunch.conflicts.first?.domain, "email")
        XCTAssertEqual(freshLaunch.conflicts.first?.winner.id, gmail.id)
        XCTAssertEqual(freshLaunch.conflicts.first?.loser.id, appleMail.id)
        XCTAssertEqual(freshLaunch.preferredApp(for: "email"), "Gmail")

        // Resolved modelRequest includes only the winning preference
        let resolvedPrompt = freshLaunch.modelRequest("Draft a reply to Leah")
        XCTAssertTrue(resolvedPrompt.contains("Use Gmail for email."))
        XCTAssertFalse(resolvedPrompt.contains("Use Apple Mail for email."))

        // Pause winning rule -> conflict clears and Apple Mail resumes
        freshLaunch.pause(id: gmail.id)
        XCTAssertTrue(freshLaunch.conflicts.isEmpty)
        XCTAssertEqual(freshLaunch.preferredApp(for: "email"), "Apple Mail")

        // Resume winning rule -> Gmail wins again
        freshLaunch.resume(id: gmail.id)
        XCTAssertEqual(freshLaunch.conflicts.count, 1)
        XCTAssertEqual(freshLaunch.preferredApp(for: "email"), "Gmail")

        // Removal trial: delete both and verify fresh session has zero residual preference
        freshLaunch.remove(id: gmail.id)
        freshLaunch.remove(id: appleMail.id)
        let afterRemoval = RuleStore(defaults: defaults)
        XCTAssertTrue(afterRemoval.rules.isEmpty)
        XCTAssertNil(afterRemoval.preferredApp(for: "email"))
        XCTAssertEqual(afterRemoval.modelRequest("Draft an email to Sam"), "Draft an email to Sam")
    }

    @MainActor
    func testMemorySurfaceScoresAcrossRoundsDraftPauseResetAndFreshLaunch() throws {
        let (defaults, suite) = try makeIsolatedDefaults()
        defer { defaults.removePersistentDomain(forName: suite) }

        let store = RuleStore(defaults: defaults)
        _ = store.save(Rule(trigger: .instruction, task: "Use Apple Mail for email.", scope: .durable))
        _ = store.save(Rule(trigger: .instruction, task: "Keep answers brief for this demo", scope: .session))

        // Score trigger: "give us a score of zero"
        let zeroCmd = try XCTUnwrap(RuleDirective.parse("give us a score of zero"))
        _ = store.apply(zeroCmd)
        XCTAssertEqual(store.memory.score(for: "Player 1"), 0)
        XCTAssertEqual(store.memory.score(for: "Player 2"), 0)

        // Proceed to round 2 and update score; compare round 2 with round 1
        _ = store.apply(try XCTUnwrap(RuleDirective.parse("next round")))
        _ = store.apply(try XCTUnwrap(RuleDirective.parse("add 1 to Player 1's score")))
        let history = store.memory.scoreHistory()
        XCTAssertEqual(history.count, 2)
        XCTAssertEqual(history[0].round, 1)
        XCTAssertEqual(history[0].scores["Player 1"], 0)
        XCTAssertEqual(history[1].round, 2)
        XCTAssertEqual(history[1].scores["Player 1"], 1)
        XCTAssertEqual(history[1].scores["Player 2"], 0)

        // Draft preserved across usage pause, separated from durable standing instructions in modelRequest
        store.memory.saveDraft("Meeting agenda: Q4 roadmap", key: "email-draft")
        XCTAssertEqual(store.memory.draft(key: "email-draft"), "Meeting agenda: Q4 roadmap")
        let prompt = store.modelRequest("Continue the round")
        XCTAssertTrue(prompt.contains("Standing user instructions"))
        XCTAssertTrue(prompt.contains("Temporary session context (current task only):"))
        XCTAssertTrue(prompt.contains("Meeting agenda: Q4 roadmap"))

        // Reset memory clears retained task state but preserves durable standing preferences
        XCTAssertFalse(store.memory.isEmpty)
        _ = store.apply(try XCTUnwrap(RuleDirective.parse("Reset Airglide's memory")))
        XCTAssertTrue(store.memory.isEmpty)
        XCTAssertTrue(store.memory.scoreHistory().isEmpty)
        XCTAssertNil(store.memory.draft(key: "email-draft"))
        XCTAssertEqual(store.durableRules.map(\.task), ["Use Apple Mail for email."])

        // Fresh launch persistence check: durable rules survive, session rules and task memory do not
        let relaunched = RuleStore(defaults: defaults)
        XCTAssertEqual(relaunched.durableRules.map(\.task), ["Use Apple Mail for email."])
        XCTAssertTrue(relaunched.sessionRules.isEmpty)
        XCTAssertTrue(relaunched.memory.isEmpty)
    }

    @MainActor
    func testConditionalSpeechMarkerDuringUnrelatedTaskRepositionAndStop() throws {
        let (defaults, suite) = try makeIsolatedDefaults()
        defer { defaults.removePersistentDomain(forName: suite) }

        let store = RuleStore(defaults: defaults)

        // Speech marker trigger phrasing
        let directive = try XCTUnwrap(RuleDirective.parse(
            "Every time that I say something that sounds like a false start or a filler word, can you please mark it on top of my head?"
        ))
        guard case .savedSpeechMarker(var markerRule) = store.apply(directive) else {
            return XCTFail("Expected savedSpeechMarker result")
        }
        XCTAssertEqual(markerRule.condition, .fillerOrFalseStart)
        XCTAssertEqual(markerRule.placement, .aboveSpeaker("my head"))
        XCTAssertEqual(markerRule.scope, .session)

        // Bind speaker attribution to Alex for multi-speaker test
        markerRule.targetSpeaker = "Alex"
        store.markers.addRule(markerRule)

        // Non-matching clean utterance does not trigger
        let cleanHits = store.markers.evaluate(SpeechUtterance(text: "Let's test the drawing canvas", speaker: "Alex"))
        XCTAssertTrue(cleanHits.isEmpty)

        // Other speaker (Peter) does not trigger Alex's rule
        let otherSpeakerHits = store.markers.evaluate(SpeechUtterance(text: "Um, uh, I was— I mean", speaker: "Peter"))
        XCTAssertTrue(otherSpeakerHits.isEmpty)

        // Media playback & assistant TTS are suppressed (no false positives)
        XCTAssertTrue(store.markers.evaluate(SpeechUtterance(text: "Um, uh", speaker: "Alex", isMediaPlayback: true)).isEmpty)
        XCTAssertTrue(store.markers.evaluate(SpeechUtterance(text: "Um, uh", speaker: "Alex", isAssistantSpeech: true)).isEmpty)

        // Matching utterance from Alex updates marker with filler count + false start
        let firstHits = store.markers.evaluate(SpeechUtterance(
            text: "Um, I was— I mean, um, let's check the layout",
            speaker: "Alex",
            timestamp: 75.34
        ))
        XCTAssertEqual(firstHits.count, 1)
        XCTAssertEqual(firstHits[0].badgeText, "Um ×2 · false start")
        XCTAssertEqual(firstHits[0].placement, .aboveSpeaker("my head"))

        // Reposition above Alex, then above the left tile
        let moveAboveAlex = try XCTUnwrap(RuleDirective.parse("Move the mark above Alex"))
        XCTAssertEqual(store.apply(moveAboveAlex), .repositionedMarker(.aboveSpeaker("Alex")))
        XCTAssertEqual(store.markers.activeMarkers[markerRule.id]?.placement, .aboveSpeaker("Alex"))

        let moveAboveTile = try XCTUnwrap(RuleDirective.parse("Put the marker above the left tile"))
        XCTAssertEqual(store.apply(moveAboveTile), .repositionedMarker(.aboveTile("left tile")))
        XCTAssertEqual(store.markers.activeMarkers[markerRule.id]?.placement, .aboveTile("left tile"))

        // Unrelated drawing task runs concurrently while speech marker emits fresh updates
        store.memory.setFact(key: "drawing", value: "concentric circles", taskID: "paint-task")
        let partialID = UUID()
        let secondHits = store.markers.evaluate(SpeechUtterance(
            id: partialID,
            text: "Uh, draw concentric circles",
            speaker: "Alex",
            isFinal: false,
            timestamp: 78.52
        ))
        XCTAssertEqual(secondHits.count, 1)
        XCTAssertEqual(secondHits[0].badgeText, "UH")
        XCTAssertEqual(secondHits[0].placement, .aboveTile("left tile"))
        XCTAssertEqual(store.memory.fact(key: "drawing", taskID: "paint-task"), "concentric circles")

        // Streaming partial revision of the same utterance does not double-count
        let duplicatePartial = store.markers.evaluate(SpeechUtterance(
            id: partialID,
            text: "Uh, draw concentric circles in blue",
            speaker: "Alex",
            isFinal: true,
            timestamp: 78.60
        ))
        XCTAssertTrue(duplicatePartial.isEmpty)

        // Discourse-marker "like" matches while normal verb "I like apples" does not
        XCTAssertTrue(store.markers.evaluate(SpeechUtterance(text: "I like concentric circles", speaker: "Alex")).isEmpty)
        let likeHits = store.markers.evaluate(SpeechUtterance(text: "So, like, make it bigger", speaker: "Alex"))
        XCTAssertEqual(likeHits.first?.badgeText, "LIKE")

        // Pause -> no hits; Resume -> hits resume
        store.markers.pause(id: markerRule.id)
        XCTAssertTrue(store.markers.evaluate(SpeechUtterance(text: "Um, wait no", speaker: "Alex")).isEmpty)
        store.markers.resume(id: markerRule.id)
        XCTAssertEqual(store.markers.evaluate(SpeechUtterance(text: "Um, wait no", speaker: "Alex")).count, 1)

        // Stop / delete speech markers -> zero residual triggers afterward
        let stopCmd = try XCTUnwrap(RuleDirective.parse("Stop marking filler words"))
        XCTAssertEqual(store.apply(stopCmd), .stoppedMarkers)
        XCTAssertTrue(store.markers.rules.isEmpty)
        XCTAssertTrue(store.markers.evaluate(SpeechUtterance(text: "Um, uh, I was— I mean", speaker: "Alex")).isEmpty)
    }

    @MainActor
    func testContradictoryInstructionsScopePrecedenceAndSimultaneousTriggers() throws {
        let (defaults, suite) = try makeIsolatedDefaults()
        defer { defaults.removePersistentDomain(forName: suite) }

        let store = RuleStore(defaults: defaults)

        // Polarity contradiction: Always vs Never
        let alwaysBullets = store.save(Rule(trigger: .instruction, task: "Always use bullet points"))
        let neverBullets = store.save(Rule(trigger: .instruction, task: "Never use bullet points"))
        XCTAssertEqual(store.conflicts.count, 1)
        XCTAssertEqual(store.conflicts.first?.kind, .polarity)
        XCTAssertEqual(store.conflicts.first?.winner.id, neverBullets.id)
        XCTAssertEqual(store.conflicts.first?.loser.id, alwaysBullets.id)

        let prompt = store.modelRequest("Summarize the notes")
        XCTAssertTrue(prompt.contains("Never use bullet points"))
        XCTAssertFalse(prompt.contains("Always use bullet points"))

        // Scope precedence: session > app > durable
        _ = store.save(Rule(trigger: .instruction, task: "Use Apple Mail for email.", scope: .durable))
        _ = store.save(Rule(trigger: .instruction, task: "Use Outlook for email.", scope: .application("Safari")))
        XCTAssertEqual(store.preferredApp(for: "email", activeApp: "Notes"), "Apple Mail")
        XCTAssertEqual(store.preferredApp(for: "email", activeApp: "Safari"), "Outlook")

        _ = store.apply(try XCTUnwrap(RuleDirective.parse("For this session, use Fastmail for email.")))
        XCTAssertEqual(store.preferredApp(for: "email", activeApp: "Safari"), "Fastmail")

        // Clearing session rules restores durable & app-scoped preferences
        _ = store.apply(try XCTUnwrap(RuleDirective.parse("Clear session rules")))
        XCTAssertEqual(store.preferredApp(for: "email", activeApp: "Notes"), "Apple Mail")
        XCTAssertEqual(store.preferredApp(for: "email", activeApp: "Safari"), "Outlook")

        // Simultaneous triggers + reentrancy guard
        _ = store.save(Rule(trigger: .phrase("focus"), task: "Mute notifications", scope: .durable))
        _ = store.save(Rule(trigger: .phrase("focus"), task: "Open Notes", scope: .session))

        var firedTasks: [String] = []
        let matched = store.fireSimultaneousTriggers(for: .phrase("FOCUS!")) { rule in
            firedTasks.append(rule.task)
            // Simulated reentrant trigger must not infinitely loop
            let nested = store.fireSimultaneousTriggers(for: .phrase("focus")) { _ in
                XCTFail("Reentrant trigger should be blocked")
            }
            XCTAssertTrue(nested.isEmpty)
        }
        XCTAssertEqual(matched.count, 2)
        XCTAssertEqual(firedTasks, ["Mute notifications", "Open Notes"])

        // Simultaneous speech marker rules on one utterance
        let engine = SpeechMarkerEngine()
        engine.addRule(SpeechMarkerRule(label: "Fillers", condition: .fillerWords, placement: .aboveSpeaker("Alex")))
        engine.addRule(SpeechMarkerRule(label: "Keywords", condition: .keywords(["ship"]), placement: .topOverlay))
        let simultaneousHits = engine.evaluate(SpeechUtterance(text: "Um, let's ship this today"))
        XCTAssertEqual(simultaneousHits.count, 2)
        XCTAssertEqual(Set(simultaneousHits.map(\.badgeText)), ["UM", "SHIP"])
    }

    @MainActor
    func testDirectivesReplacePauseResumeAndInvalidPatterns() throws {
        let (defaults, suite) = try makeIsolatedDefaults()
        defer { defaults.removePersistentDomain(forName: suite) }

        let store = RuleStore(defaults: defaults)
        _ = store.apply(try XCTUnwrap(RuleDirective.parse("When I snap, exit full screen")))
        XCTAssertEqual(store.rules.first?.task, "Exit full screen")

        // Replace
        let replaceCmd = try XCTUnwrap(RuleDirective.parse("Change the snap rule to Dismiss reply"))
        guard case .replaced(let updated) = store.apply(replaceCmd) else {
            return XCTFail("Expected replaced result")
        }
        XCTAssertEqual(updated.task, "Dismiss reply")

        // Pause & Resume via directive
        _ = store.apply(try XCTUnwrap(RuleDirective.parse("Pause the snap rule")))
        XCTAssertFalse(try XCTUnwrap(store.rules.first).enabled)
        _ = store.apply(try XCTUnwrap(RuleDirective.parse("Resume the snap rule")))
        XCTAssertTrue(try XCTUnwrap(store.rules.first).enabled)

        // Delete non-existent rule returns .notFound cleanly
        let missing = store.apply(try XCTUnwrap(RuleDirective.parse("Forget the nonexistent rule")))
        XCTAssertEqual(missing, .notFound("nonexistent"))

        // Invalid regex condition fails safely without crashing
        let invalidRegex = SpeechMarkerCondition.regex("[unclosed")
        XCTAssertFalse(invalidRegex.isValid)
        XCTAssertTrue(invalidRegex.matches(in: "um hello").isEmpty)

        // Non-rule question is not misparsed
        XCTAssertNil(RuleDirective.parse("What happens when I say hello?"))
    }
}
