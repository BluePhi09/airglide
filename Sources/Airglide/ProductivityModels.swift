import AppKit
import Foundation

// MARK: - Review & Intent Descriptors

enum ProductivityDomain: String, Codable, Equatable, Sendable {
    case mailDraft
    case mailRichText
    case calendar
    case recipeOrder
    case inboxTriage
    case analyticsTransfer
    case socialDraft
}

struct ProductivityReviewDescriptor: Equatable, Sendable {
    let domain: ProductivityDomain
    let summary: String
    let isConsequential: Bool
    let requiresDraftOnlyGuard: Bool
    let blocksExternalTransmission: Bool
}

// MARK: - Host Bridge Protocol

@MainActor
protocol ProductivityHost: AnyObject {
    func verifyAccess(for domain: ProductivityDomain) throws
    func verifyTarget(expectedApp: String?, display: Desktop) throws
    func openDocument(at url: URL, preferredBundleID: String?, display: Desktop) async throws -> String
    func openLink(_ url: URL, display: Desktop) async throws -> String
}

@MainActor
final class MacProductivityHost: ProductivityHost {
    func verifyAccess(for domain: ProductivityDomain) throws {
        // Local file-backed drafts and read-only inspection do not require Accessibility.
        // Host app launching uses NSWorkspace and reports actual errors if unavailable.
        _ = domain
    }

    func verifyTarget(expectedApp: String?, display: Desktop) throws {
        guard CGDisplayBounds(display.id) == display.bounds else {
            throw UserIssue("The active display changed. Retry your request.")
        }
        guard let expectedApp, !expectedApp.isEmpty else { return }
        let state = Workspace(display)
        if state.front > 0, state.front != getpid(),
           state.frontName.caseInsensitiveCompare(expectedApp) != .orderedSame,
           state.frontBundle?.caseInsensitiveCompare(expectedApp) != .orderedSame {
            throw UserIssue("Target app changed from \(expectedApp) to \(state.frontName). Draft preserved; retry when ready.")
        }
    }

    func openDocument(at url: URL, preferredBundleID: String?, display: Desktop) async throws -> String {
        try Task.checkCancellation()
        guard FileManager.default.fileExists(atPath: url.path) else {
            throw UserIssue("Expected local file is missing at \(url.lastPathComponent).")
        }
        let workspace = NSWorkspace.shared
        if let bundle = preferredBundleID,
           let appURL = workspace.urlForApplication(withBundleIdentifier: bundle) {
            let config = NSWorkspace.OpenConfiguration()
            config.activates = false
            _ = try await workspace.open([url], withApplicationAt: appURL, configuration: config)
            return "Opened \(url.lastPathComponent) in \(appURL.deletingPathExtension().lastPathComponent)"
        }
        let opened = workspace.open(url)
        guard opened else {
            throw UserIssue("Could not open \(url.lastPathComponent) in a host application.")
        }
        return "Opened \(url.lastPathComponent)"
    }

    func openLink(_ url: URL, display: Desktop) async throws -> String {
        try Task.checkCancellation()
        guard let scheme = url.scheme?.lowercased(), ["https", "http", "file"].contains(scheme) else {
            throw UserIssue("Blocked unsupported link scheme for \(url.absoluteString).")
        }
        if scheme == "file" {
            guard FileManager.default.fileExists(atPath: url.path) else {
                throw UserIssue("Linked local file not found: \(url.lastPathComponent).")
            }
        }
        guard NSWorkspace.shared.open(url) else {
            throw UserIssue("Could not open link \(url.absoluteString).")
        }
        return url.absoluteString
    }
}

// MARK: - Mail Contacts, Drafts & Rich Text

struct MailContact: Codable, Equatable, Sendable {
    let name: String
    let email: String
    let note: String?
}

struct DraftParagraph: Codable, Equatable, Sendable {
    var text: String
    var fontName: String
    var fontSize: Double
    var underlinedTerms: [String]

    init(text: String, fontName: String = "Helvetica", fontSize: Double = 14, underlinedTerms: [String] = []) {
        self.text = text
        self.fontName = fontName
        self.fontSize = fontSize
        self.underlinedTerms = underlinedTerms
    }
}

struct DraftSignature: Codable, Equatable, Sendable {
    var text: String
    var fontName: String
    var fontSize: Double

    init(text: String = "Best,\nSender", fontName: String = "Garamond", fontSize: Double = 10) {
        self.text = text
        self.fontName = fontName
        self.fontSize = fontSize
    }
}

struct EmailDraft: Codable, Equatable, Sendable {
    enum Status: String, Codable, Equatable, Sendable {
        case draft
        case closedRecoverable
    }

    let id: String
    var recipient: MailContact?
    var pendingRecipientQuery: String?
    var recipientCandidates: [MailContact]
    var subject: String
    var greeting: String
    var paragraphs: [DraftParagraph]
    var haikuLines: [String]
    var signature: DraftSignature
    var status: Status
    var draftOnlyLocked: Bool
    var lastRestrictionNotice: String?
    var lastSuggestion: String?
    var savedFilePath: String?

    init(
        id: String = UUID().uuidString,
        recipient: MailContact? = nil,
        pendingRecipientQuery: String? = nil,
        recipientCandidates: [MailContact] = [],
        subject: String = "",
        greeting: String = "",
        paragraphs: [DraftParagraph] = [],
        haikuLines: [String] = [],
        signature: DraftSignature = DraftSignature(),
        status: Status = .draft,
        draftOnlyLocked: Bool = true,
        lastRestrictionNotice: String? = nil,
        lastSuggestion: String? = nil,
        savedFilePath: String? = nil
    ) {
        self.id = id
        self.recipient = recipient
        self.pendingRecipientQuery = pendingRecipientQuery
        self.recipientCandidates = recipientCandidates
        self.subject = subject
        self.greeting = greeting
        self.paragraphs = paragraphs
        self.haikuLines = haikuLines
        self.signature = signature
        self.status = status
        self.draftOnlyLocked = draftOnlyLocked
        self.lastRestrictionNotice = lastRestrictionNotice
        self.lastSuggestion = lastSuggestion
        self.savedFilePath = savedFilePath
    }

    func plainBody() -> String {
        var blocks: [String] = []
        if !greeting.isEmpty { blocks.append(greeting) }
        blocks.append(contentsOf: paragraphs.map(\.text))
        if !haikuLines.isEmpty {
            blocks.append(haikuLines.joined(separator: "\n"))
        }
        if !signature.text.isEmpty {
            blocks.append(signature.text)
        }
        return blocks.joined(separator: "\n\n")
    }

    func renderedRTF() throws -> Data {
        let output = NSMutableAttributedString()

        func resolveFont(name: String, size: Double, bold: Bool = false) -> NSFont {
            if let font = NSFont(name: name, size: CGFloat(size)) {
                return font
            }
            return bold ? NSFont.boldSystemFont(ofSize: CGFloat(size)) : NSFont.systemFont(ofSize: CGFloat(size))
        }

        func appendBlock(_ text: String, fontName: String, fontSize: Double, underlinedTerms: [String] = [], bold: Bool = false) {
            let block = NSMutableAttributedString(string: text + "\n\n", attributes: [
                .font: resolveFont(name: fontName, size: fontSize, bold: bold)
            ])
            let nsText = text as NSString
            for term in underlinedTerms where !term.isEmpty {
                var searchRange = NSRange(location: 0, length: nsText.length)
                while searchRange.location < nsText.length {
                    let found = nsText.range(of: term, options: .caseInsensitive, range: searchRange)
                    if found.location == NSNotFound { break }
                    block.addAttribute(.underlineStyle, value: NSUnderlineStyle.single.rawValue, range: found)
                    let next = found.location + found.length
                    searchRange = NSRange(location: next, length: nsText.length - next)
                }
            }
            output.append(block)
        }

        let recipientLine = recipient.map { "\($0.name) <\($0.email)>" } ?? "(unassigned)"
        // Subject is intentionally plain text (no underline attributes, matching Gmail/host restriction).
        appendBlock("To: \(recipientLine)\nSubject: \(subject)", fontName: "Helvetica", fontSize: 13, bold: true)

        if !greeting.isEmpty {
            appendBlock(greeting, fontName: paragraphs.first?.fontName ?? "Helvetica", fontSize: 14)
        }
        for paragraph in paragraphs {
            appendBlock(paragraph.text, fontName: paragraph.fontName, fontSize: paragraph.fontSize, underlinedTerms: paragraph.underlinedTerms)
        }
        if !haikuLines.isEmpty {
            let haikuUnderlines = paragraphs.flatMap(\.underlinedTerms)
            appendBlock(haikuLines.joined(separator: "\n"), fontName: "Georgia", fontSize: 14, underlinedTerms: haikuUnderlines)
        }
        if !signature.text.isEmpty {
            appendBlock(signature.text, fontName: signature.fontName, fontSize: signature.fontSize)
        }

        return try output.data(
            from: NSRange(location: 0, length: output.length),
            documentAttributes: [.documentType: NSAttributedString.DocumentType.rtf]
        )
    }
}

// MARK: - Calendar Reading & Rescheduling

enum WeekdayColumn: Int, Codable, CaseIterable, Comparable, Sendable {
    case monday = 1
    case tuesday = 2
    case wednesday = 3
    case thursday = 4
    case friday = 5
    case saturday = 6
    case sunday = 7

    static func < (lhs: WeekdayColumn, rhs: WeekdayColumn) -> Bool {
        lhs.rawValue < rhs.rawValue
    }

    var name: String {
        switch self {
        case .monday: return "Monday"
        case .tuesday: return "Tuesday"
        case .wednesday: return "Wednesday"
        case .thursday: return "Thursday"
        case .friday: return "Friday"
        case .saturday: return "Saturday"
        case .sunday: return "Sunday"
        }
    }

    var next: WeekdayColumn {
        WeekdayColumn(rawValue: rawValue == 7 ? 1 : rawValue + 1) ?? .monday
    }

    static func parse(_ token: String) -> WeekdayColumn? {
        let lower = token.lowercased().trimmingCharacters(in: .whitespacesAndNewlines)
        for day in allCases {
            if day.name.lowercased() == lower || String(day.name.lowercased().prefix(3)) == lower {
                return day
            }
        }
        return nil
    }
}

struct CalendarEventItem: Codable, Equatable, Sendable {
    let id: String
    var title: String
    var day: WeekdayColumn
    /// Minutes from midnight (e.g. 09:30 -> 570).
    var startMinute: Int
    var durationMinutes: Int
    var colorLabel: String
    var attendees: [String]
    var notes: String

    var endMinute: Int { startMinute + durationMinutes }

    var timeRangeText: String {
        "\(Self.format(minute: startMinute))–\(Self.format(minute: endMinute))"
    }

    func overlaps(_ other: CalendarEventItem) -> Bool {
        guard day == other.day, id != other.id else { return false }
        return startMinute < other.endMinute && other.startMinute < endMinute
    }

    static func format(minute: Int) -> String {
        let clamped = max(0, min(24 * 60, minute))
        let h = clamped / 60
        let m = clamped % 60
        return String(format: "%02d:%02d", h, m)
    }
}

struct CalendarMoveReceipt: Codable, Equatable, Sendable {
    let eventID: String
    let title: String
    let oldDay: WeekdayColumn
    let oldStartMinute: Int
    let newDay: WeekdayColumn
    let newStartMinute: Int
    let durationMinutes: Int
    let neighboringTitles: [String]
    let resolvedConflictWith: [String]
    let notificationsSent: Bool
    let persistedPath: String?
}

// MARK: - Recipe Extraction & Order Review

struct IngredientItem: Codable, Equatable, Sendable {
    let quantity: String?
    let unit: String?
    let name: String
    let rawLine: String
    let isIllegible: Bool
    let note: String?
}

struct RecipeExtractionResult: Codable, Equatable, Sendable {
    let title: String
    let items: [IngredientItem]
    let illegibleLines: [String]

    var verifiedItems: [IngredientItem] {
        items.filter { !$0.isIllegible }
    }
}

struct OrderReviewState: Codable, Equatable, Sendable {
    enum Status: String, Codable, Equatable, Sendable {
        case stoppedAtReview
    }

    let storeName: String
    let items: [IngredientItem]
    let excludedIllegibleLines: [String]
    let status: Status
    let checkoutExecuted: Bool
    let reviewFilePath: String?
}

// MARK: - Local Inbox Triage & Link Navigation

struct InboxMessage: Codable, Equatable, Sendable {
    let id: String
    let senderName: String
    let senderEmail: String
    let subject: String
    let snippet: String
    let body: String
    let links: [String]
    let isUnread: Bool
    let isFlagged: Bool
    let priorityScore: Int
}

struct InboxTriageResult: Codable, Equatable, Sendable {
    let prioritized: [InboxMessage]
    let omitted: [InboxMessage]
    let summaryBlocks: [String]
}

// MARK: - Browser Tabs, Analytics CSV Transfer & Social Draft

struct BrowserTab: Codable, Equatable, Sendable {
    let id: String
    var title: String
    var url: String
    var isActive: Bool
}

struct AnalyticsRow: Codable, Equatable, Sendable {
    let id: String
    /// ISO date string YYYY-MM-DD
    let date: String
    let title: String
    let impressions: Int
    let link: String
}

struct AnalyticsTransferResult: Codable, Equatable, Sendable {
    let sourceTabID: String
    let reusedExistingTab: Bool
    let targetDocumentTitle: String
    let reusedExistingDocument: Bool
    let rangeStart: String
    let rangeEnd: String
    let rows: [AnalyticsRow]
    let excludedOutOfRangeCount: Int
    let provenanceWarning: String?
    let csvPath: String?
    let documentPath: String?
}

struct SocialDraftState: Codable, Equatable, Sendable {
    var platform: String
    var text: String
    var isComposerOpen: Bool
    var isPosted: Bool
    var draftOnlyLocked: Bool
    var savedFilePath: String?
}
