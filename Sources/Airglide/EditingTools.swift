import AppKit
import Foundation

enum EditingDomain: String, Equatable {
    case movie, shader, vector, shortcut, photo
}

@MainActor
final class EditingTools {
    let studio: MovieStudio
    private(set) var shader = ShaderDocument()
    private(set) var vector = VectorDocument()
    private(set) var photo: PhotoDocument?
    private(set) var shortcut: ShortcutWorkflow?
    private(set) var activeDomain: EditingDomain?
    private(set) var lastShortcutOutcome: ShortcutRunOutcome?

    var outputDirectory: URL? {
        didSet { studio.outputDirectory = outputDirectory }
    }
    var headlessMovie: Bool
    var secondsHandStepInterval: Duration = .seconds(1)
    private let shortcutHost: any ShortcutHostAdapter

    convenience init() {
        self.init(outputDirectory: nil, shortcutHost: MacShortcutsAdapter(), headlessMovie: false)
    }

    init(
        outputDirectory: URL? = nil,
        shortcutHost: any ShortcutHostAdapter = MacShortcutsAdapter(),
        headlessMovie: Bool = false
    ) {
        self.studio = MovieStudio()
        self.studio.outputDirectory = outputDirectory
        self.outputDirectory = outputDirectory
        self.shortcutHost = shortcutHost
        self.headlessMovie = headlessMovie
    }

    func close() {
        studio.close()
        activeDomain = nil
    }

    static func accepts(_ input: String) -> Bool {
        parseIntent(input) != nil
    }

    func canContinue(_ input: String) -> Bool {
        Self.parseIntent(input, activeDomain: activeDomain, lastMovieAdjustment: studio.state.last) != nil
    }

    func perform(_ input: String, display: Desktop) async throws -> String {
        try Task.checkCancellation()
        guard let intent = Self.parseIntent(input, activeDomain: activeDomain, lastMovieAdjustment: studio.state.last) else {
            throw UserIssue("Unrecognized editing command.")
        }
        switch intent {
        case .movieOpenPath(let path):
            activeDomain = .movie
            let url = URL(fileURLWithPath: path)
            return try await studio.open(url: url, display: display, headless: headlessMovie)

        case .movieEdits(let edits):
            activeDomain = .movie
            var outputs = [String]()
            for edit in edits {
                try Task.checkCancellation()
                let reply = try await studio.perform(edit, display: display, point: { _ in })
                outputs.append(reply)
            }
            return outputs.joined(separator: " · ")

        case .shaderOpen:
            activeDomain = .shader
            _ = try shader.renderPreview()
            return "Opened shader workspace · \(try shader.verify().summary)"

        case .shaderPalette(let palette):
            activeDomain = .shader
            try shader.update { $0.palette = palette }
            return try shader.verify().summary

        case .shaderAxes(let axes):
            activeDomain = .shader
            try shader.update { $0.rotationAxes = axes }
            return try shader.verify().summary

        case .shaderGrid(let cols, let rows):
            activeDomain = .shader
            try shader.update {
                $0.gridColumns = cols
                $0.gridRows = rows
            }
            return try shader.verify().summary

        case .shaderSave(let name):
            activeDomain = .shader
            let dir = try resolveOutputDirectory()
            let (shaderURL, previewURL) = try shader.save(to: dir, name: name)
            let verified = try shader.verify()
            return "Saved \(shaderURL.lastPathComponent) and \(previewURL.lastPathComponent) · \(verified.summary)"

        case .shaderVerify:
            activeDomain = .shader
            return try shader.verify().summary

        case .vectorNewSquare(let side):
            activeDomain = .vector
            vector.newDocument()
            try vector.makeSquare(side: side)
            let info = vector.inspectClock()
            return "Created square document \(Int(info.width))x\(Int(info.height)) pt at \(info.zoomPercent)% · \(info.displayTitle)"

        case .vectorDrawClock:
            activeDomain = .vector
            try vector.drawAnalogClock()
            let info = vector.inspectClock()
            return "Drew editable clock (\(info.individualObjectCount) objects, \(info.numeralCount) numerals) · \(info.displayTitle)"

        case .vectorSetTime(let hour, let minute, let second):
            activeDomain = .vector
            if let hour, let minute {
                try vector.setClockTime(hour: hour, minute: minute, second: second ?? 0)
            } else {
                let comps = Calendar.current.dateComponents([.hour, .minute, .second], from: Date())
                try vector.setClockTime(hour: comps.hour ?? 12, minute: comps.minute ?? 0, second: comps.second ?? 0)
            }
            let info = vector.inspectClock()
            return String(
                format: "Set clock hands (hour %.1f°, minute %.1f°, second %.1f°) · %@",
                info.hourAngleDegrees ?? 0, info.minuteAngleDegrees ?? 0, info.secondAngleDegrees ?? 0, info.displayTitle
            )

        case .vectorAddFineTicks:
            activeDomain = .vector
            try vector.addFineTicks()
            let info = vector.inspectClock()
            return "Added \(info.fineTickCount) fine ticks (\(info.individualObjectCount) objects) · \(info.displayTitle)"

        case .vectorMoveSecondsHand(let steps):
            activeDomain = .vector
            let records = try await vector.moveSecondsHand(steps: steps, interval: secondsHandStepInterval)
            let info = vector.inspectClock()
            let finalAngle = records.last?.angleDegrees ?? info.secondAngleDegrees ?? 0
            return String(format: "Moved seconds hand %d steps to %.1f° · %@ (unsaved)", records.count, finalAngle, info.displayTitle)

        case .vectorSave(let name):
            activeDomain = .vector
            let dir = try resolveOutputDirectory()
            let url = try vector.save(to: dir, name: name)
            let reopened = try VectorDocument.reopenAndVerify(from: url)
            return "Saved \(url.lastPathComponent) (\(Int(reopened.width))x\(Int(reopened.height)) pt, \(reopened.objectIDs.count) objects, \(reopened.numeralCount) numerals)"

        case .vectorVerify:
            activeDomain = .vector
            guard let url = vector.savedURL else {
                let info = vector.inspectClock()
                return "Document \(info.displayTitle) has unsaved changes (\(info.individualObjectCount) objects)"
            }
            let reopened = try VectorDocument.reopenAndVerify(from: url)
            let dirtyNote = vector.isModified ? "local document has newer unsaved edits" : "matches saved file"
            return "Reopened \(url.lastPathComponent) (\(reopened.objectIDs.count) objects, \(reopened.numeralCount) numerals) · \(dirtyNote)"

        case .shortcutCreateRSS(let name, let url, let limit):
            activeDomain = .shortcut
            var workflow = try ShortcutWorkflow.rssReader(name: name, feedURL: url, limit: limit)
            let dir = try resolveOutputDirectory()
            let saved = try workflow.exportPlist(to: dir)
            let verified = try ShortcutWorkflow.verifyExportedPlist(at: saved)
            workflow.savedURL = saved
            shortcut = workflow
            return "Created shortcut \"\(verified.name)\" (\(verified.actionIdentifiers.count) actions, feed \(verified.feedURL ?? url.absoluteString)) at \(saved.lastPathComponent)"

        case .shortcutRun(let name):
            activeDomain = .shortcut
            let targetName = name ?? shortcut?.name
            guard let targetName, !targetName.isEmpty else {
                throw UserIssue("Specify which shortcut to run.")
            }
            let outcome = try await shortcutHost.runShortcut(named: targetName)
            lastShortcutOutcome = outcome
            switch outcome {
            case .permissionRequired(let prompt):
                return "Shortcut \"\(targetName)\" paused for system permission: \(prompt)"
            case .denied(let reason):
                throw UserIssue("Shortcut \"\(targetName)\" denied: \(reason)")
            case .unavailable(let reason):
                throw UserIssue(reason)
            case .completed(let items, _):
                return "Shortcut \"\(targetName)\" returned \(items.count) items"
            }

        case .shortcutList:
            activeDomain = .shortcut
            let names = try await shortcutHost.listInstalledShortcuts()
            return names.isEmpty ? "No installed shortcuts found." : "Installed shortcuts (\(names.count)): \(names.prefix(8).joined(separator: ", "))"

        case .photoOpen(let path, let webEditorURL):
            activeDomain = .photo
            let doc = try PhotoDocument(sourceURL: URL(fileURLWithPath: path))
            if let webEditorURL {
                try doc.setApprovedWebEditor(webEditorURL)
            }
            doc.addLayer(AdjustmentLayer(name: "Curves Brighten", kind: .curves(.brightenUnderexposed)))
            let (_, inspection) = try doc.render()
            photo = doc
            let handoffNote = doc.approvedWebEditorURL.map { " · approved editor \($0.host ?? $0.absoluteString)" } ?? ""
            return "\(inspection.summary)\(handoffNote)"

        case .photoBrighten:
            activeDomain = .photo
            guard let doc = photo else { throw UserIssue("Open a photo to edit first.") }
            doc.addLayer(AdjustmentLayer(name: "Curves Lift", kind: .curves(.brightenUnderexposed)))
            let (_, inspection) = try doc.render()
            return inspection.summary

        case .photoRefineOverexposure:
            activeDomain = .photo
            guard let doc = photo else { throw UserIssue("Open a photo to edit first.") }
            doc.refineOverexposure()
            let (_, inspection) = try doc.render()
            return inspection.summary

        case .photoSetLayerVisibility(let name, let visible):
            activeDomain = .photo
            guard let doc = photo else { throw UserIssue("Open a photo to edit first.") }
            try doc.setLayerVisibility(named: name, visible: visible)
            let (_, inspection) = try doc.render()
            return inspection.summary

        case .photoSave(let name):
            activeDomain = .photo
            guard let doc = photo else { throw UserIssue("Open a photo to edit first.") }
            let dir = try resolveOutputDirectory()
            let url = try doc.save(to: dir, name: name)
            let reopened = try PhotoDocument.reopenAndVerify(from: url)
            return "Saved \(url.lastPathComponent) · \(reopened.summary)"

        case .photoVerify:
            activeDomain = .photo
            guard let doc = photo else { throw UserIssue("Open a photo to edit first.") }
            if let url = doc.savedURL {
                let reopened = try PhotoDocument.reopenAndVerify(from: url)
                let note = doc.isModified ? "unsaved edits pending" : "matches saved file"
                return "Reopened \(url.lastPathComponent) · \(reopened.summary) · \(note)"
            }
            let (_, inspection) = try doc.render()
            return inspection.summary

        case .undoActive:
            switch activeDomain {
            case .movie:
                return try await studio.perform(.undo, display: display, point: { _ in })
            case .shader:
                try shader.undo()
                return "Undid shader edit · \(try shader.verify().summary)"
            case .vector:
                try vector.undo()
                return "Undid vector edit · \(vector.displayTitle)"
            case .photo:
                guard let doc = photo else { throw UserIssue("Nothing to undo.") }
                try doc.undo()
                let (_, inspection) = try doc.render()
                return "Undid photo edit · \(inspection.summary)"
            case .shortcut, nil:
                throw UserIssue("Nothing to undo.")
            }
        }
    }

    private func resolveOutputDirectory() throws -> URL {
        if let outputDirectory {
            try FileManager.default.createDirectory(at: outputDirectory, withIntermediateDirectories: true)
            return outputDirectory
        }
        return try FileManager.default.airglideOutputFolder()
    }

    // MARK: - Strict Intent Parsing

    private enum Intent {
        case movieOpenPath(String)
        case movieEdits([MovieEdit])
        case shaderOpen
        case shaderPalette(ShaderPalette)
        case shaderAxes([ShaderAxis])
        case shaderGrid(Int, Int)
        case shaderSave(String?)
        case shaderVerify
        case vectorNewSquare(Double?)
        case vectorDrawClock
        case vectorSetTime(Int?, Int?, Int?)
        case vectorAddFineTicks
        case vectorMoveSecondsHand(Int)
        case vectorSave(String?)
        case vectorVerify
        case shortcutCreateRSS(String, URL, Int)
        case shortcutRun(String?)
        case shortcutList
        case photoOpen(String, URL?)
        case photoBrighten
        case photoRefineOverexposure
        case photoSetLayerVisibility(String, Bool)
        case photoSave(String?)
        case photoVerify
        case undoActive
    }

    private static func parseIntent(
        _ raw: String,
        activeDomain: EditingDomain? = nil,
        lastMovieAdjustment: Adjustment? = nil
    ) -> Intent? {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return nil }
        let lower = trimmed.lowercased()

        // Reject casual informational questions that are not actionable editing commands.
        let questionPrefixes = ["what is ", "how do ", "how does ", "why ", "explain ", "tell me about "]
        if questionPrefixes.contains(where: { lower.hasPrefix($0) }) {
            return nil
        }

        // Check negated non-undo commands early.
        let isUndoWithRejection = MovieEdit.parse(trimmed, last: lastMovieAdjustment) == .undo
        let isCancelExport = MovieEdit.parse(trimmed, last: lastMovieAdjustment) == .cancelExport
        if !isUndoWithRejection && !isCancelExport {
            let tokens = lower.replacingOccurrences(of: #"[,!?."“”]"#, with: "", options: .regularExpression)
                .split(separator: " ").map(String.init)
            if ["don't", "dont", "never", "not"].contains(where: tokens.contains) {
                return nil
            }
        }

        // 1. Shortcuts workflow
        if lower.contains("shortcut") {
            if lower.contains("list shortcut") || lower == "list shortcuts" {
                return .shortcutList
            }
            if lower.hasPrefix("run shortcut") || lower.hasPrefix("run the shortcut") {
                let tail = extractSuffix(from: trimmed, after: ["run shortcut ", "run the shortcut "])
                return .shortcutRun(tail)
            }
            if lower.contains("create") || lower.contains("build") || lower.contains("make") {
                if let url = extractURL(from: trimmed) {
                    let name = lower.contains("macstories") ? "MacStories RSS" : "RSS Feed Reader"
                    return .shortcutCreateRSS(name, url, extractLimit(from: lower) ?? 5)
                }
                if lower.contains("macstories") && lower.contains("rss") {
                    if let url = URL(string: "https://www.macstories.net/feed/") {
                        return .shortcutCreateRSS("MacStories RSS", url, extractLimit(from: lower) ?? 5)
                    }
                }
            }
        }

        // 2. Photo editing
        if lower.contains("photo") || lower.contains("image") || lower.contains("online editor") || lower.contains("overexpos") || lower.contains("layer") {
            if let path = extractFilePath(from: trimmed),
               lower.contains("edit") || lower.contains("open") || lower.contains("photo") || lower.contains("image") {
                let webURL = lower.contains("online editor") || lower.contains("photopea")
                    ? URL(string: "https://www.photopea.com")
                    : nil
                return .photoOpen(path, webURL)
            }
            if lower.contains("save photo") || lower.contains("save the photo") || lower.contains("export photo") {
                let name = extractSuffix(from: trimmed, after: [" as ", " named "])
                return .photoSave(name)
            }
            if lower.contains("verify photo") || lower.contains("reopen photo") || lower.contains("inspect photo") {
                return .photoVerify
            }
            if lower.contains("overexpos") || lower.contains("too bright") || lower.contains("darken photo") || lower.contains("darken the photo") || lower.contains("reduce exposure") {
                return .photoRefineOverexposure
            }
            if lower.contains("brighten photo") || lower.contains("brighten the photo") || lower.contains("apply curves") || lower.contains("add curves layer") {
                return .photoBrighten
            }
            if lower.hasPrefix("hide layer ") {
                return .photoSetLayerVisibility(String(trimmed.dropFirst("hide layer ".count)).trimmingCharacters(in: .whitespacesAndNewlines), false)
            }
            if lower.hasPrefix("show layer ") {
                return .photoSetLayerVisibility(String(trimmed.dropFirst("show layer ".count)).trimmingCharacters(in: .whitespacesAndNewlines), true)
            }
        }

        // 3. Shader iteration
        if lower.contains("shader") || lower.contains("rotate across") || lower.contains("two-by-two grid") || lower.contains("2x2 grid") || lower.contains("reds and blues") {
            if lower.contains("open the shader") || lower == "open shader" || lower == "open shader tool" {
                return .shaderOpen
            }
            if lower.contains("save shader") || lower.contains("save the shader") {
                let name = extractSuffix(from: trimmed, after: [" as ", " named "])
                return .shaderSave(name)
            }
            if lower.contains("verify shader") || lower.contains("inspect shader") {
                return .shaderVerify
            }
            if lower.contains("reds and blues") || lower.contains("red and blue") {
                return .shaderPalette(.redsAndBlues)
            }
            if lower.contains("warm") && lower.contains("shader") {
                return .shaderPalette(.warm)
            }
            if lower.contains("cool") && lower.contains("shader") {
                return .shaderPalette(.cool)
            }
            if lower.contains("rotate across") || (lower.contains("rotate") && lower.contains("axes")) {
                return .shaderAxes([.x, .y, .z])
            }
            if lower.contains("two-by-two") || lower.contains("2x2") || lower.contains("two by two") {
                return .shaderGrid(2, 2)
            }
            if let (c, r) = extractGridDimensions(from: lower) {
                return .shaderGrid(c, r)
            }
        }

        // 4. Vector clock & timed repeated edits
        if lower.contains("clock") || lower.contains("square document") || lower.contains("make a square") || lower.contains("fine ticks") || lower.contains("seconds hand") {
            if lower.contains("square") && (lower.contains("document") || lower.contains("make a square") || lower.contains("new square")) {
                return .vectorNewSquare(extractFirstPositiveNumber(from: lower))
            }
            if lower.contains("draw a clock") || lower.contains("draw an analog clock") || lower.contains("draw the clock") {
                return .vectorDrawClock
            }
            if lower.contains("fine ticks") || lower.contains("add ticks") {
                return .vectorAddFineTicks
            }
            if lower.contains("move the seconds hand") || lower.contains("move seconds hand") {
                let steps = extractFirstPositiveNumber(from: lower).map { Int($0) } ?? 9
                return .vectorMoveSecondsHand(steps)
            }
            if lower.contains("save clock") || lower.contains("save the clock") || lower.contains("save vector") {
                let name = extractSuffix(from: trimmed, after: [" as ", " named "])
                return .vectorSave(name)
            }
            if lower.contains("reopen clock") || lower.contains("verify clock") || lower.contains("inspect clock") {
                return .vectorVerify
            }
            if lower.contains("set clock") || lower.contains("clock to") {
                if let (h, m, s) = extractClockTime(from: lower) {
                    return .vectorSetTime(h, m, s)
                }
            }
        }
        if lower.contains("make that the current time") || lower.contains("set to current time") || lower.contains("set it to the current time") {
            return .vectorSetTime(nil, nil, nil)
        }

        // 5. Explicit local movie open
        if (lower.hasPrefix("open clip ") || lower.hasPrefix("open movie ") || lower.hasPrefix("edit movie ")),
           let path = extractFilePath(from: trimmed) {
            return .movieOpenPath(path)
        }

        // 6. Undo routed to active non-movie domain when applicable
        if isUndoWithRejection, let activeDomain, activeDomain != .movie {
            return .undoActive
        }

        // 7. Movie edits
        let edits = MovieEdit.parseSequence(trimmed, last: lastMovieAdjustment)
        if !edits.isEmpty {
            return .movieEdits(edits)
        }

        return nil
    }

    private static func extractFilePath(from text: String) -> String? {
        if let regex = try? NSRegularExpression(pattern: #"(/(?:[^\s"']+))"#) {
            let range = NSRange(text.startIndex..., in: text)
            if let match = regex.firstMatch(in: text, range: range),
               let r = Range(match.range(at: 1), in: text) {
                return String(text[r]).trimmingCharacters(in: CharacterSet(charactersIn: ".,;!?\"'"))
            }
        }
        return nil
    }

    private static func extractURL(from text: String) -> URL? {
        if let regex = try? NSRegularExpression(pattern: #"https?://[^\s"'>]+"#) {
            let range = NSRange(text.startIndex..., in: text)
            if let match = regex.firstMatch(in: text, range: range),
               let r = Range(match.range(at: 0), in: text) {
                let raw = String(text[r]).trimmingCharacters(in: CharacterSet(charactersIn: ".,;!?"))
                return URL(string: raw)
            }
        }
        return nil
    }

    private static func extractSuffix(from text: String, after markers: [String]) -> String? {
        let lower = text.lowercased()
        for marker in markers {
            if let range = lower.range(of: marker) {
                let value = String(text[range.upperBound...]).trimmingCharacters(in: CharacterSet.whitespacesAndNewlines.union(.punctuationCharacters))
                if !value.isEmpty { return value }
            }
        }
        return nil
    }

    private static func extractGridDimensions(from lower: String) -> (Int, Int)? {
        guard let regex = try? NSRegularExpression(pattern: #"(\d)\s*(?:x|by)\s*(\d)"#) else { return nil }
        let range = NSRange(lower.startIndex..., in: lower)
        guard let match = regex.firstMatch(in: lower, range: range),
              let r1 = Range(match.range(at: 1), in: lower),
              let r2 = Range(match.range(at: 2), in: lower),
              let c = Int(lower[r1]), let r = Int(lower[r2]) else { return nil }
        return (c, r)
    }

    private static func extractFirstPositiveNumber(from lower: String) -> Double? {
        guard let regex = try? NSRegularExpression(pattern: #"\b(\d+(?:\.\d+)?)\b"#) else { return nil }
        let range = NSRange(lower.startIndex..., in: lower)
        guard let match = regex.firstMatch(in: lower, range: range),
              let r = Range(match.range(at: 1), in: lower),
              let val = Double(lower[r]), val > 0 else { return nil }
        return val
    }

    private static func extractLimit(from lower: String) -> Int? {
        guard let regex = try? NSRegularExpression(pattern: #"\b(?:latest|top|last)\s+(\d+)\b"#) else { return nil }
        let range = NSRange(lower.startIndex..., in: lower)
        guard let match = regex.firstMatch(in: lower, range: range),
              let r = Range(match.range(at: 1), in: lower) else { return nil }
        return Int(lower[r])
    }

    private static func extractClockTime(from lower: String) -> (Int, Int, Int?)? {
        guard let regex = try? NSRegularExpression(pattern: #"\b(\d{1,2}):(\d{2})(?::(\d{2}))?\b"#) else { return nil }
        let range = NSRange(lower.startIndex..., in: lower)
        guard let match = regex.firstMatch(in: lower, range: range),
              let r1 = Range(match.range(at: 1), in: lower),
              let r2 = Range(match.range(at: 2), in: lower),
              let h = Int(lower[r1]), let m = Int(lower[r2]) else { return nil }
        let s: Int?
        if match.numberOfRanges > 3, let r3 = Range(match.range(at: 3), in: lower) {
            s = Int(lower[r3])
        } else {
            s = nil
        }
        return (h, m, s)
    }
}
