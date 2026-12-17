import AppKit

/// A command phrase the way it is compared: lowercased, with single spaces and without the punctuation
/// around it. Speech recognizers end a command with a period and sometimes double a space, so
/// "Chart selected table." and "chart  selected table" both say "chart selected table".
enum CommandPhrase {
    static func normalized(_ text: String) -> String {
        text.lowercased()
            .split(whereSeparator: \.isWhitespace)
            .joined(separator: " ")
            .trimmingCharacters(in: CharacterSet.whitespacesAndNewlines.union(.punctuationCharacters))
    }
}

@MainActor
enum ConversationTool {
    case selection(SelectionImport)
    case chartDraft(String)
    case history(TaskOverviewSnapshot)
    case productivity(ProductivityReviewDescriptor)
    case visual(VisualIntent)
    case playback(PlaybackCommand)
    case editing
    case translation(TranslationCommand)
    case recap(RecapCommand)
    case comments(CommentReadAloudRequest)
    case setupCheck

    init?(_ input: String, current: Worker, spoken: Bool) {
        let trimmed = input.trimmingCharacters(in: .whitespacesAndNewlines)
        if SetupCheck.matches(trimmed) {
            self = .setupCheck
        } else if let selection = SelectionImport(phrase: trimmed) {
            self = .selection(selection)
        } else if let prefix = trimmed.range(of: #"(?i)^draft (?:the )?chart (?:for|to) +"#, options: .regularExpression) {
            let words = String(trimmed[prefix.upperBound...])
            self = .chartDraft(EmailAddress.parse(words, spoken: spoken) ?? words)
        } else if let command = TranslationCommand.parse(input) {
            self = .translation(command)
        } else if spoken && current.translation.active {
            self = .translation(.translateOnce(text: input, targetLanguage: current.translation.targetLanguage))
        } else if let command = RecapCommand.parse(input) {
            self = .recap(command)
        } else if let request = CommentReadAloudRequest.parse(input) {
            self = .comments(request)
        } else if let intent = VisualIntent.parse(input) {
            self = .visual(intent)
        } else if let descriptor = ProductivityTools.reviewDescriptor(for: input) {
            self = .productivity(descriptor)
        } else if current.editor.activeDomain != nil && current.editor.canContinue(input)
                    && !current.editor.runsExportWithoutMovie(input) {
            self = .editing
        } else if let command = PlaybackCommand.parse(input) {
            self = .playback(command)
        } else if EditingTools.accepts(input) && !current.editor.runsExportWithoutMovie(input) {
            self = .editing
        } else {
            return nil
        }
    }

    var readsSelection: Bool {
        switch self {
        case .selection, .comments: return true
        default: return false
        }
    }

    var review: String? {
        switch self {
        case .history(let snapshot): return "Show \(snapshot.historical.count) earlier tasks on screen"
        case .recap(.generate): return "Show a recap of earlier requests"
        case .selection: return "Read the selected text and use it locally"
        case .chartDraft: return "Save an unsent email with the last chart attached"
        case .productivity(let descriptor):
            return descriptor.isConsequential && !descriptor.blocksExternalTransmission ? descriptor.summary : nil
        case .visual(.captureRegion), .visual(.recordRegionVideo), .visual(.countdownReference):
            return "Capture the current display and save locally"
        case .playback(.selectLocalMedia), .playback(.discoverLocalMedia), .playback(.analyzeVisualClues):
            return "Allow access to local media"
        case .editing: return "Edit or save locally"
        case .comments: return "Read selected text from the active document"
        default: return nil
        }
    }

    func perform(_ prompt: String, worker: Worker, display: Desktop, config: Settings,
                 launch: LaunchModel? = nil, selection: String = "") async throws -> Action {
        try Task.checkCancellation()
        let message: String
        switch self {
        case .history(let snapshot):
            message = snapshot.formattedReport(includeHistory: true)
        case .selection(let source):
            message = try await source.load(selection, worker: worker, display: display)
        case .chartDraft(let address):
            guard SelectionImport.isEmail(address) else { throw UserIssue("Specify one recipient email address.") }
            let draft = try worker.tools.draftChart(to: address)
            NSWorkspace.shared.activateFileViewerSelecting([draft.draftURL])
            message = "Saved unsent chart draft for \(draft.recipient) in \(draft.draftURL.lastPathComponent)."
        case .productivity(let descriptor):
            guard !descriptor.blocksExternalTransmission else { throw UserIssue(descriptor.summary) }
            message = "Local · " + (try await worker.productivity.perform(prompt, display: display))
        case .visual:
            let earlier = worker.visual.lastArtifactURL
            message = try await worker.visual.perform(prompt, display: display, drawings: worker.editor.drawings)
            if let saved = worker.visual.lastArtifactURL, saved != earlier { worker.tools.recordSaved(saved) }
        case .editing:
            message = try await worker.editor.perform(prompt, display: display)
            if let saved = worker.editor.savedFile { worker.tools.recordSaved(saved) }
        case .playback(let command):
            switch command {
            case .selectLocalMedia(let path), .discoverLocalMedia(_, .some(let path)), .analyzeVisualClues(let path, _):
                let url = URL(fileURLWithPath: (path as NSString).expandingTildeInPath)
                _ = try worker.media.authorizeLocalMedia(url)
            case .restoreMIDIPermission, .hitKeys, .playInstrumentPiece, .playAndWinGame, .checkAudioRouting:
                throw UserIssue("Connect a live player or browser instrument to use this command.")
            default: break
            }
            message = try await worker.media.perform(prompt, display: display)
        case .translation(let command):
            switch command {
            case .enable(let language):
                worker.translation.apply(command)
                message = "Translating speech into \(language)"
            case .disable:
                worker.translation.apply(command)
                message = "Translation stopped"
            case .clearText:
                worker.translation.apply(command)
                return Action(action: .done, dismiss: true)
            case .translateOnce(let text, let language):
                let result = try await TranslationHandoff.handoff(utterance: text, targetLanguage: language, settings: config,
                                                                  key: launch?.key(for: config),
                                                                  effort: launch?.effort(for: config))
                try Task.checkCancellation()
                worker.translation.record(result)
                message = result.translatedText
            }
        case .recap(let command):
            switch command {
            case .generate(let large, _, _):
                let turns = worker.history.dropLast().map(\.prompt)
                guard !turns.isEmpty else { throw UserIssue("Ask for a recap after your first task.") }
                worker.recap.buildPrimary(sessionEvents: turns, largeText: large)
            case .appendItem(let item): worker.recap.revisePrimary(append: [item])
            case .clearPanel(let id): worker.recap.clear(panelID: id)
            case .clearAll: worker.recap.clearAll()
            }
            let panels = worker.recap.replies()
            guard !panels.isEmpty else { return Action(action: .done, dismiss: true) }
            return Action(action: .done, message: panels.map(\.text).joined(separator: "\n\n"), style: panels.first?.style)
        case .comments(let request):
            let comments = selection.split(whereSeparator: \.isNewline).map { AudienceComment(author: "", text: String($0)) }
            message = try CommentReadAloud.select(from: comments, limit: request.count, reaction: "").spokenScript
        case .setupCheck:
            worker.progress = "Checking setup"
            let findings = try await SetupCheck.run(settings: config) { worker.progress = $0 }
            // The reply names the most important finding. The setup view shows them all, each with its fix.
            if !findings.isEmpty { NotificationCenter.default.post(name: .openSetupCheck, object: nil) }
            message = SetupCheck.summary(findings)
        }
        return Action(action: .done, message: message)
    }
}
