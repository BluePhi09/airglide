import AppKit
import SwiftUI

struct ControlSnapshot: Equatable, Sendable {
    let name: String
    let role: String
    let frame: CGRect

    init(name: String, role: String, frame: CGRect) {
        self.name = name
        self.role = role
        self.frame = frame
    }

    init(_ control: NativeControl) {
        self.name = control.name
        self.role = control.role
        self.frame = control.frame
    }
}

enum AnchorStatus: String, Codable, Equatable, Sendable {
    case anchored
    case reanchored
    case stale
    case detached
}

struct ControlAnchor: Codable, Equatable, Sendable {
    var point: CGPoint
    var targetRect: CGRect? = nil
    var controlName: String? = nil
    var controlRole: String? = nil
    var shortcut: String? = nil
    var appBundleID: String? = nil
    var windowTitle: String? = nil
    var status: AnchorStatus = .anchored

    func resolved(
        againstSnapshots controls: [ControlSnapshot],
        display: CGRect,
        frontmostBundleID: String?,
        accessGranted: Bool = true
    ) -> ControlAnchor {
        var copy = self
        if !accessGranted {
            if controlName != nil {
                copy.status = .stale
            }
            return copy
        }
        if let expectedBundle = appBundleID, let front = frontmostBundleID,
           expectedBundle.caseInsensitiveCompare(front) != .orderedSame {
            copy.status = .stale
            return copy
        }
        guard let controlName, !controlName.isEmpty, display.width > 0, display.height > 0 else {
            return copy
        }
        let matches = controls.filter { candidate in
            let nameMatch = candidate.name.caseInsensitiveCompare(controlName) == .orderedSame
            let roleMatch = controlRole == nil || candidate.role == controlRole
            return nameMatch && roleMatch
        }
        guard matches.count == 1, let match = matches.first else {
            copy.status = .stale
            return copy
        }
        let normX = min(1, max(0, (match.frame.midX - display.minX) / display.width))
        let normY = min(1, max(0, (match.frame.midY - display.minY) / display.height))
        let normRect = CGRect(
            x: min(1, max(0, (match.frame.minX - display.minX) / display.width)),
            y: min(1, max(0, (match.frame.minY - display.minY) / display.height)),
            width: min(1, max(0, match.frame.width / display.width)),
            height: min(1, max(0, match.frame.height / display.height))
        )
        let moved = abs(normX - point.x) > 0.002 || abs(normY - point.y) > 0.002
        copy.point = CGPoint(x: normX, y: normY)
        copy.targetRect = normRect
        copy.status = moved ? .reanchored : .anchored
        return copy
    }

    func resolved(
        against controls: [NativeControl],
        display: CGRect,
        frontmostBundleID: String?,
        accessGranted: Bool = true
    ) -> ControlAnchor {
        resolved(
            againstSnapshots: controls.map(ControlSnapshot.init),
            display: display,
            frontmostBundleID: frontmostBundleID,
            accessGranted: accessGranted
        )
    }
}

struct AnnotationShape: Identifiable, Codable, Equatable, Sendable {
    enum Geometry: Codable, Equatable, Sendable {
        case circle(center: CGPoint, radius: Double)
        case ellipse(rect: CGRect)
        case rectangle(rect: CGRect, cornerRadius: Double)
        case line(from: CGPoint, to: CGPoint)
        case arrow(from: CGPoint, to: CGPoint, curved: Bool)
        case polyline(points: [CGPoint], closed: Bool)
        case label(text: String, at: CGPoint, language: String?)
    }

    var id = UUID()
    var geometry: Geometry
    var stroke: String = "white"
    var fill: String? = nil
    var lineWidth: Double = 3.0
    var stage: Int = 0

    var strokeRGB: UInt32 { ReplyStyle.rgb(stroke) ?? 0xffffff }
    var fillRGB: UInt32? { ReplyStyle.rgb(fill) }
}

struct ChecklistItem: Identifiable, Codable, Equatable, Sendable {
    enum Status: Codable, Equatable, Sendable {
        case pending
        case inProgress
        case verified
        case failed(String)

        var isVerified: Bool {
            if case .verified = self { return true }
            return false
        }

        var failureReason: String? {
            if case .failed(let reason) = self { return reason }
            return nil
        }
    }

    var id = UUID()
    var title: String
    var detail: String? = nil
    var status: Status = .pending
    var evidence: String? = nil
    var updatedAt = Date()
}

struct AnchoredAnnotation: Identifiable, Equatable, Sendable {
    enum Kind: String, Codable, Equatable, Sendable {
        case callout
        case checklist
        case drawing
    }

    var id = UUID()
    var workerID: UUID? = nil
    var kind: Kind = .callout
    var stepNumber: Int? = nil
    var title: String? = nil
    var text: String = ""
    var sourceLabel: String? = nil
    var shortcut: String? = nil
    var language: String? = nil
    var style = ReplyStyle()
    var arrowColor: String? = nil
    var syncArrowWithBackground = true
    var anchor: ControlAnchor? = nil
    var shapes: [AnnotationShape] = []
    var checklist: [ChecklistItem] = []
    var visibleStage: Int? = nil
    var reveal = UUID()
    var zoomStart = Date.distantPast
    var zoomFrom = 1.0
    var createdAt = Date()

    func displaySize(at now: Date) -> Double {
        let t = min(1, max(0, now.timeIntervalSince(zoomStart) / 0.36))
        let eased = t * t * (3 - 2 * t)
        return zoomFrom + (style.size - zoomFrom) * eased
    }

    var resolvedArrowRGB: UInt32 {
        if let explicit = ReplyStyle.rgb(arrowColor) { return explicit }
        if syncArrowWithBackground, let bg = ReplyStyle.rgb(style.background) { return bg }
        return ReplyStyle.rgb(style.color) ?? 0xffffff
    }

    var visibleShapes: [AnnotationShape] {
        guard let visibleStage else { return shapes }
        return shapes.filter { $0.stage <= visibleStage }
    }

    var maxStage: Int {
        shapes.map(\.stage).max() ?? 0
    }

    var verifiedCount: Int {
        checklist.filter { $0.status.isVerified }.count
    }

    var hasFailures: Bool {
        checklist.contains { $0.status.failureReason != nil }
    }

    var isComplete: Bool {
        !checklist.isEmpty && verifiedCount == checklist.count
    }

    func styled(_ patch: ReplyStyle, syncArrow: Bool = false) -> AnchoredAnnotation {
        var updated = self
        updated.style.apply(patch)
        if syncArrow && syncArrowWithBackground, let bg = patch.background, ReplyStyle.rgb(bg) != nil {
            updated.arrowColor = bg
        }
        let colorChanged = style.ink != updated.style.ink
            || style.fill != updated.style.fill
            || resolvedArrowRGB != updated.resolvedArrowRGB
        if colorChanged {
            updated.reveal = UUID()
        }
        if style.size != updated.style.size {
            updated.zoomStart = Date()
            updated.zoomFrom = displaySize(at: updated.zoomStart)
        }
        return updated
    }

    func advancingStage() -> AnchoredAnnotation {
        var updated = self
        let current = visibleStage ?? -1
        let next = min(maxStage, current + 1)
        updated.visibleStage = next
        return updated
    }
}

enum AnnotationLayout {
    static let margin: CGFloat = 20

    static func calloutSize(for annotation: AnchoredAnnotation, in screen: CGSize) -> CGSize {
        let size = annotation.style.size
        let bodyFont = NSFont.systemFont(ofSize: 15 * size, weight: annotation.style.bold == true ? .bold : .medium)
        let titleFont = NSFont.systemFont(ofSize: 16 * size, weight: .semibold)
        let maxAllowedWidth = max(160, min(screen.width - margin * 2, 340 * size))
        let innerWidth = max(120, maxAllowedWidth - 28 * size)

        var contentHeight: CGFloat = 0
        var measuredWidth: CGFloat = 0

        if let title = annotation.title, !title.isEmpty {
            let titleText = annotation.shortcut.map { "\(title) (\($0))" } ?? title
            let rect = (titleText as NSString).boundingRect(
                with: CGSize(width: innerWidth, height: 120),
                options: [.usesLineFragmentOrigin, .usesFontLeading],
                attributes: [.font: titleFont]
            )
            contentHeight += ceil(rect.height) + 6 * size
            measuredWidth = max(measuredWidth, ceil(rect.width) + (annotation.stepNumber != nil ? 28 * size : 0))
        }

        if let source = annotation.sourceLabel, !source.isEmpty {
            let sourceFont = NSFont.systemFont(ofSize: 12 * size, weight: .regular)
            let rect = (source as NSString).boundingRect(
                with: CGSize(width: innerWidth, height: 60),
                options: [.usesLineFragmentOrigin, .usesFontLeading],
                attributes: [.font: sourceFont]
            )
            contentHeight += ceil(rect.height) + 4 * size
            measuredWidth = max(measuredWidth, ceil(rect.width))
        }

        if !annotation.text.isEmpty {
            let rect = (annotation.text as NSString).boundingRect(
                with: CGSize(width: innerWidth, height: max(80, screen.height * 0.45)),
                options: [.usesLineFragmentOrigin, .usesFontLeading],
                attributes: [.font: bodyFont]
            )
            contentHeight += ceil(rect.height)
            measuredWidth = max(measuredWidth, ceil(rect.width))
        }

        if !annotation.checklist.isEmpty {
            for item in annotation.checklist {
                let rowText = item.detail.map { "\(item.title) — \($0)" } ?? item.title
                let rect = (rowText as NSString).boundingRect(
                    with: CGSize(width: max(80, innerWidth - 24 * size), height: 90),
                    options: [.usesLineFragmentOrigin, .usesFontLeading],
                    attributes: [.font: bodyFont]
                )
                contentHeight += max(22 * size, ceil(rect.height)) + 8 * size
                measuredWidth = max(measuredWidth, ceil(rect.width) + 28 * size)
            }
        }

        let width = min(maxAllowedWidth, max(120, measuredWidth + 28 * size))
        let height = min(max(44, screen.height * 0.65), max(40, contentHeight + 22 * size))
        return CGSize(width: width, height: height)
    }

    static func calloutFrame(for annotation: AnchoredAnnotation, in screen: CGSize) -> CGRect {
        let size = calloutSize(for: annotation, in: screen)
        if let placement = annotation.style.placement {
            return clamped(origin: origin(for: placement, cardSize: size, screen: screen), size: size, in: screen)
        }
        if let anchor = annotation.anchor {
            let target = CGPoint(x: anchor.point.x * screen.width, y: anchor.point.y * screen.height)
            let targetBox = anchor.targetRect.map {
                CGRect(
                    x: $0.minX * screen.width,
                    y: $0.minY * screen.height,
                    width: $0.width * screen.width,
                    height: $0.height * screen.height
                )
            }
            let preferRight = target.x < screen.width * 0.55
            let preferBelow = target.y < screen.height * 0.55
            let gapX: CGFloat = 56
            let gapY: CGFloat = 44

            let candidateX: CGFloat
            if preferRight {
                candidateX = (targetBox?.maxX ?? target.x) + gapX
            } else {
                candidateX = (targetBox?.minX ?? target.x) - gapX - size.width
            }
            let candidateY: CGFloat
            if preferBelow {
                candidateY = (targetBox?.minY ?? target.y) + gapY
            } else {
                candidateY = (targetBox?.maxY ?? target.y) - gapY - size.height
            }
            return clamped(origin: CGPoint(x: candidateX, y: candidateY), size: size, in: screen)
        }
        return clamped(
            origin: CGPoint(x: (screen.width - size.width) / 2, y: margin + 56),
            size: size,
            in: screen
        )
    }

    static func arrowGeometry(
        from callout: CGRect,
        to target: CGPoint
    ) -> (start: CGPoint, control: CGPoint, tip: CGPoint) {
        let clampedX = min(callout.maxX, max(callout.minX, target.x))
        let clampedY = min(callout.maxY, max(callout.minY, target.y))
        let start: CGPoint
        if target.x < callout.minX {
            start = CGPoint(x: callout.minX, y: clampedY)
        } else if target.x > callout.maxX {
            start = CGPoint(x: callout.maxX, y: clampedY)
        } else if target.y < callout.minY {
            start = CGPoint(x: clampedX, y: callout.minY)
        } else {
            start = CGPoint(x: clampedX, y: callout.maxY)
        }

        let dx = target.x - start.x
        let dy = target.y - start.y
        let distance = max(1, hypot(dx, dy))
        let standoff = min(12, distance * 0.2)
        let tip = CGPoint(
            x: target.x - (dx / distance) * standoff,
            y: target.y - (dy / distance) * standoff
        )
        let mid = CGPoint(x: (start.x + tip.x) / 2, y: (start.y + tip.y) / 2)
        let bend = min(38, distance * 0.16)
        let perpX = -dy / distance
        let perpY = dx / distance
        let control = CGPoint(x: mid.x + perpX * bend, y: mid.y + perpY * bend)
        return (start, control, tip)
    }

    static func occlusionArea(of overlay: CGRect, over target: CGRect) -> CGFloat {
        let overlap = overlay.intersection(target)
        guard !overlap.isNull, !overlap.isEmpty else { return 0 }
        return overlap.width * overlap.height
    }

    static func occlusionRatio(of overlay: CGRect, over target: CGRect) -> Double {
        let targetArea = target.width * target.height
        guard targetArea > 0 else { return 0 }
        return Double(occlusionArea(of: overlay, over: target) / targetArea)
    }

    private static func origin(for placement: ReplyPlacement, cardSize: CGSize, screen: CGSize) -> CGPoint {
        let midX = (screen.width - cardSize.width) / 2
        let midY = (screen.height - cardSize.height) / 2
        switch placement {
        case .top: return CGPoint(x: midX, y: margin + 56)
        case .bottom: return CGPoint(x: midX, y: screen.height - cardSize.height - margin)
        case .left: return CGPoint(x: margin, y: midY)
        case .right: return CGPoint(x: screen.width - cardSize.width - margin, y: midY)
        case .center: return CGPoint(x: midX, y: midY)
        case .topLeft: return CGPoint(x: margin, y: margin + 56)
        case .topRight: return CGPoint(x: screen.width - cardSize.width - margin, y: margin + 56)
        case .bottomLeft: return CGPoint(x: margin, y: screen.height - cardSize.height - margin)
        case .bottomRight: return CGPoint(x: screen.width - cardSize.width - margin, y: screen.height - cardSize.height - margin)
        }
    }

    private static func clamped(origin: CGPoint, size: CGSize, in screen: CGSize) -> CGRect {
        let maxX = max(margin, screen.width - size.width - margin)
        let maxY = max(margin, screen.height - size.height - margin)
        return CGRect(
            x: min(maxX, max(margin, origin.x)),
            y: min(maxY, max(margin, origin.y)),
            width: size.width,
            height: size.height
        )
    }
}

// Overlay state is strictly read-only with respect to host apps and underlying documents.
@MainActor
final class AnnotationStore: ObservableObject {
    enum EditResult: Equatable, Sendable {
        case restyled(UUID, AnchoredAnnotation)
        case dismissed(UUID)
        case clearedAll(Int)
    }

    @Published private(set) var annotations: [AnchoredAnnotation] = []
    @Published var selectedID: UUID?
    private var stageTasks: [UUID: Task<Void, Never>] = [:]

    @discardableResult
    func show(_ annotation: AnchoredAnnotation) -> AnchoredAnnotation {
        if let index = annotations.firstIndex(where: { $0.id == annotation.id }) {
            annotations[index] = annotation
        } else {
            annotations.append(annotation)
        }
        selectedID = annotation.id
        return annotation
    }

    @discardableResult
    func showCoaching(
        text: String,
        title: String? = nil,
        shortcut: String? = nil,
        stepNumber: Int? = nil,
        anchor: ControlAnchor? = nil,
        style: ReplyStyle = ReplyStyle(color: "black", background: "white"),
        workerID: UUID? = nil,
        sourceLabel: String? = nil,
        language: String? = nil
    ) -> AnchoredAnnotation {
        let annotation = AnchoredAnnotation(
            workerID: workerID,
            kind: .callout,
            stepNumber: stepNumber,
            title: title,
            text: text,
            sourceLabel: sourceLabel,
            shortcut: shortcut ?? anchor?.shortcut,
            language: language,
            style: style,
            syncArrowWithBackground: true,
            anchor: anchor
        )
        return show(annotation)
    }

    @discardableResult
    func showProposal(
        title: String,
        items: [ChecklistItem],
        shapes: [AnnotationShape] = [],
        anchor: ControlAnchor? = nil,
        style: ReplyStyle = ReplyStyle(color: "black", background: "white"),
        workerID: UUID? = nil
    ) -> AnchoredAnnotation {
        let annotation = AnchoredAnnotation(
            workerID: workerID,
            kind: .checklist,
            title: title,
            style: style,
            anchor: anchor,
            shapes: shapes,
            checklist: items
        )
        return show(annotation)
    }

    @discardableResult
    func showDrawing(
        title: String? = nil,
        text: String = "",
        shapes: [AnnotationShape],
        anchor: ControlAnchor? = nil,
        style: ReplyStyle = ReplyStyle(color: "white", background: "black"),
        workerID: UUID? = nil,
        sourceLabel: String? = nil,
        language: String? = nil,
        staged: Bool = false
    ) -> AnchoredAnnotation {
        let annotation = AnchoredAnnotation(
            workerID: workerID,
            kind: .drawing,
            title: title,
            text: text,
            sourceLabel: sourceLabel,
            language: language,
            style: style,
            anchor: anchor,
            shapes: shapes,
            visibleStage: staged ? 0 : nil
        )
        return show(annotation)
    }

    @discardableResult
    func updateChecklist(
        annotationID: UUID,
        itemID: UUID,
        status: ChecklistItem.Status,
        evidence: String? = nil
    ) -> Bool {
        guard let aIndex = annotations.firstIndex(where: { $0.id == annotationID }),
              let iIndex = annotations[aIndex].checklist.firstIndex(where: { $0.id == itemID }) else {
            return false
        }
        annotations[aIndex].checklist[iIndex].status = status
        if let evidence { annotations[aIndex].checklist[iIndex].evidence = evidence }
        annotations[aIndex].checklist[iIndex].updatedAt = Date()
        return true
    }

    @discardableResult
    func updateChecklist(
        annotationID: UUID,
        matchingTitle: String,
        status: ChecklistItem.Status,
        evidence: String? = nil
    ) -> Bool {
        guard let aIndex = annotations.firstIndex(where: { $0.id == annotationID }),
              let iIndex = annotations[aIndex].checklist.firstIndex(where: {
                  $0.title.caseInsensitiveCompare(matchingTitle) == .orderedSame
              }) else {
            return false
        }
        annotations[aIndex].checklist[iIndex].status = status
        if let evidence { annotations[aIndex].checklist[iIndex].evidence = evidence }
        annotations[aIndex].checklist[iIndex].updatedAt = Date()
        return true
    }

    @discardableResult
    func advanceStage(id: UUID) -> Bool {
        guard let index = annotations.firstIndex(where: { $0.id == id }) else { return false }
        let updated = annotations[index].advancingStage()
        let changed = updated.visibleStage != annotations[index].visibleStage
        annotations[index] = updated
        return changed
    }

    func playStages(id: UUID, interval: Duration = .milliseconds(220)) {
        stageTasks[id]?.cancel()
        stageTasks[id] = Task { [weak self] in
            while !Task.isCancelled {
                do { try await Task.sleep(for: interval) } catch { return }
                guard let self, !Task.isCancelled else { return }
                if !self.advanceStage(id: id) { break }
            }
            self?.stageTasks.removeValue(forKey: id)
        }
    }

    func cancelStaging(id: UUID? = nil) {
        if let id {
            stageTasks.removeValue(forKey: id)?.cancel()
        } else {
            for task in stageTasks.values { task.cancel() }
            stageTasks.removeAll()
        }
    }

    func reconcileAnchors(
        snapshots controls: [ControlSnapshot],
        display: CGRect,
        frontmostBundleID: String?,
        accessGranted: Bool = true
    ) {
        for index in annotations.indices {
            guard let anchor = annotations[index].anchor else { continue }
            annotations[index].anchor = anchor.resolved(
                againstSnapshots: controls,
                display: display,
                frontmostBundleID: frontmostBundleID,
                accessGranted: accessGranted
            )
        }
    }

    func reconcileAnchors(
        controls: [NativeControl],
        display: CGRect,
        frontmostBundleID: String?,
        accessGranted: Bool = true
    ) {
        reconcileAnchors(
            snapshots: controls.map(ControlSnapshot.init),
            display: display,
            frontmostBundleID: frontmostBundleID,
            accessGranted: accessGranted
        )
    }

    func applyLocalEdit(
        _ request: String,
        targetID: UUID? = nil,
        workerID: UUID? = nil
    ) -> EditResult? {
        guard !annotations.isEmpty else { return nil }
        let resolvedIndex: Int?
        if let targetID {
            resolvedIndex = annotations.firstIndex(where: { $0.id == targetID })
        } else if let workerID {
            resolvedIndex = annotations.lastIndex(where: { $0.workerID == workerID })
        } else if let selectedID, let idx = annotations.firstIndex(where: { $0.id == selectedID }) {
            resolvedIndex = idx
        } else {
            resolvedIndex = annotations.indices.last
        }
        guard let index = resolvedIndex else { return nil }
        let current = annotations[index]
        guard let followUp = Reply.parseFollowUp(request, currentSize: current.style.size) else {
            return nil
        }
        if followUp.clearAll {
            let removed = dismissAll()
            return .clearedAll(removed)
        }
        if followUp.dismiss {
            let id = current.id
            _ = dismiss(id: id)
            return .dismissed(id)
        }
        let updated = current.styled(followUp.style, syncArrow: followUp.syncArrowColor)
        annotations[index] = updated
        selectedID = updated.id
        return .restyled(updated.id, updated)
    }

    @discardableResult
    func dismiss(id: UUID) -> Bool {
        stageTasks.removeValue(forKey: id)?.cancel()
        guard let index = annotations.firstIndex(where: { $0.id == id }) else { return false }
        annotations.remove(at: index)
        if selectedID == id {
            selectedID = annotations.last?.id
        }
        return true
    }

    @discardableResult
    func dismiss(workerID: UUID) -> Int {
        let ids = annotations.filter { $0.workerID == workerID }.map(\.id)
        for id in ids { _ = dismiss(id: id) }
        return ids.count
    }

    @discardableResult
    func dismissAll() -> Int {
        let count = annotations.count
        cancelStaging()
        annotations.removeAll()
        selectedID = nil
        return count
    }

    func annotations(for workerID: UUID) -> [AnchoredAnnotation] {
        annotations.filter { $0.workerID == workerID }
    }
}

extension AnnotationStore {
    /// How often coaching on screen is checked against the controls it points at.
    static let followInterval: Duration = .milliseconds(700)

    /// Moves coaching arrows with the controls they point at: `check` runs every `followInterval` while any coaching
    /// is on screen. With none it returns at once, so nothing wakes Airglide while no coaching shows.
    func follow(sleep: (Duration) async throws -> Void = { try await Task.sleep(for: $0) },
                check: () async -> Void) async {
        while !Task.isCancelled, !annotations.isEmpty {
            do { try await sleep(Self.followInterval) } catch { return }
            guard !Task.isCancelled, !annotations.isEmpty else { return }
            IdleReport.fired("coaching anchor checks")
            await check()
        }
    }
}

struct CoachingOverlayView: View {
    @ObservedObject var store: AnnotationStore
    let screen: CGSize
    var onDismiss: ((UUID) -> Void)? = nil

    var body: some View {
        ZStack(alignment: .topLeading) {
            Color.clear
            ForEach(store.annotations) { annotation in
                SingleAnnotationOverlay(
                    annotation: annotation,
                    screen: screen,
                    dismiss: {
                        store.dismiss(id: annotation.id)
                        onDismiss?(annotation.id)
                    }
                )
                .id(annotation.reveal)
            }
        }
        .frame(width: screen.width, height: screen.height, alignment: .topLeading)
    }
}

private struct SingleAnnotationOverlay: View {
    let annotation: AnchoredAnnotation
    let screen: CGSize
    let dismiss: () -> Void
    @Environment(\.accessibilityReduceMotion) private var reduce
    @State private var arrowProgress = 0.0
    @State private var cardProgress = 0.0
    @State private var hovering = false

    var body: some View {
        let cardFrame = AnnotationLayout.calloutFrame(for: annotation, in: screen)
        let hasCard = !(annotation.title ?? "").isEmpty || !annotation.text.isEmpty || !annotation.checklist.isEmpty

        ZStack(alignment: .topLeading) {
            if !annotation.visibleShapes.isEmpty {
                AnnotationShapesLayer(shapes: annotation.visibleShapes, screen: screen, progress: arrowProgress)
                    .allowsHitTesting(false)
            }

            if let anchor = annotation.anchor, hasCard {
                let target = CGPoint(x: anchor.point.x * screen.width, y: anchor.point.y * screen.height)
                let curve = AnnotationLayout.arrowGeometry(from: cardFrame, to: target)
                let color = Color(rgb: annotation.resolvedArrowRGB)
                let stale = anchor.status == .stale

                AnchoredArrowShape(start: curve.start, control: curve.control, tip: curve.tip)
                    .trim(from: 0, to: arrowProgress)
                    .stroke(
                        color.opacity(stale ? 0.45 : 0.96),
                        style: StrokeStyle(
                            lineWidth: 3.5,
                            lineCap: .round,
                            lineJoin: .round,
                            dash: stale ? [6, 5] : []
                        )
                    )
                    .shadow(color: .black.opacity(0.32), radius: 3, y: 1)
                    .allowsHitTesting(false)
            }

            if hasCard {
                AnnotationCardView(
                    annotation: annotation,
                    width: cardFrame.width,
                    hovering: hovering,
                    dismiss: dismiss
                )
                .opacity(cardProgress)
                .scaleEffect(reduce ? 1 : (0.94 + 0.06 * cardProgress), anchor: .topLeading)
                .position(x: cardFrame.midX, y: cardFrame.midY)
                .onHover { over in
                    if reduce { hovering = over }
                    else { withAnimation(.easeOut(duration: 0.14)) { hovering = over } }
                }
            }
        }
        .task(id: annotation.reveal) {
            if reduce {
                arrowProgress = 1
                cardProgress = 1
                return
            }
            arrowProgress = 0
            cardProgress = 0
            withAnimation(.easeInOut(duration: 0.30)) { arrowProgress = 1 }
            do { try await Task.sleep(for: .milliseconds(90)) } catch { return }
            withAnimation(.easeOut(duration: 0.24)) { cardProgress = 1 }
        }
    }
}

private struct AnchoredArrowShape: Shape {
    let start: CGPoint
    let control: CGPoint
    let tip: CGPoint

    func path(in rect: CGRect) -> Path {
        var path = Path()
        path.move(to: start)
        path.addQuadCurve(to: tip, control: control)
        let angle = atan2(tip.y - control.y, tip.x - control.x)
        let wing: CGFloat = 13
        let spread: CGFloat = 0.52
        let left = CGPoint(x: tip.x - wing * cos(angle - spread), y: tip.y - wing * sin(angle - spread))
        let right = CGPoint(x: tip.x - wing * cos(angle + spread), y: tip.y - wing * sin(angle + spread))
        path.move(to: left)
        path.addLine(to: tip)
        path.addLine(to: right)
        return path
    }
}

private struct AnnotationShapesLayer: View {
    let shapes: [AnnotationShape]
    let screen: CGSize
    let progress: Double

    private func pt(_ p: CGPoint) -> CGPoint {
        CGPoint(x: p.x * screen.width, y: p.y * screen.height)
    }

    private func rect(_ r: CGRect) -> CGRect {
        CGRect(x: r.minX * screen.width, y: r.minY * screen.height,
               width: r.width * screen.width, height: r.height * screen.height)
    }

    var body: some View {
        ZStack(alignment: .topLeading) {
            ForEach(shapes) { shape in
                let strokeColor = Color(rgb: shape.strokeRGB)
                switch shape.geometry {
                case let .circle(center, radius):
                    let diameter = CGFloat(radius * 2) * min(screen.width, screen.height)
                    let pos = pt(center)
                    Circle()
                        .trim(from: 0, to: progress)
                        .stroke(strokeColor, style: StrokeStyle(lineWidth: shape.lineWidth, lineCap: .round))
                        .frame(width: diameter, height: diameter)
                        .position(pos)
                        .shadow(color: .black.opacity(0.35), radius: 2)
                case let .ellipse(r):
                    let box = rect(r)
                    Ellipse()
                        .trim(from: 0, to: progress)
                        .stroke(strokeColor, style: StrokeStyle(lineWidth: shape.lineWidth, lineCap: .round))
                        .frame(width: box.width, height: box.height)
                        .position(x: box.midX, y: box.midY)
                case let .rectangle(r, cornerRadius):
                    let box = rect(r)
                    RoundedRectangle(cornerRadius: cornerRadius)
                        .trim(from: 0, to: progress)
                        .stroke(strokeColor, style: StrokeStyle(lineWidth: shape.lineWidth, lineCap: .round))
                        .frame(width: box.width, height: box.height)
                        .position(x: box.midX, y: box.midY)
                case let .line(from, to):
                    Path { p in
                        p.move(to: pt(from))
                        p.addLine(to: pt(to))
                    }
                    .trim(from: 0, to: progress)
                    .stroke(strokeColor, style: StrokeStyle(lineWidth: shape.lineWidth, lineCap: .round))
                case let .arrow(from, to, curved):
                    let a = pt(from)
                    let b = pt(to)
                    let mid = CGPoint(x: (a.x + b.x) / 2, y: (a.y + b.y) / 2 + (curved ? -24 : 0))
                    AnchoredArrowShape(start: a, control: mid, tip: b)
                        .trim(from: 0, to: progress)
                        .stroke(strokeColor, style: StrokeStyle(lineWidth: shape.lineWidth, lineCap: .round, lineJoin: .round))
                case let .polyline(points, closed):
                    Path { p in
                        guard let first = points.first else { return }
                        p.move(to: pt(first))
                        for point in points.dropFirst() { p.addLine(to: pt(point)) }
                        if closed { p.closeSubpath() }
                    }
                    .trim(from: 0, to: progress)
                    .stroke(strokeColor, style: StrokeStyle(lineWidth: shape.lineWidth, lineCap: .round, lineJoin: .round))
                case let .label(text, at, _):
                    Text(text)
                        .font(.system(size: 13, weight: .semibold))
                        .foregroundStyle(strokeColor)
                        .padding(.horizontal, 8)
                        .padding(.vertical, 4)
                        .background(.black.opacity(0.72), in: Capsule())
                        .position(pt(at))
                        .opacity(progress)
                }
            }
        }
    }
}

private struct AnnotationCardView: View {
    let annotation: AnchoredAnnotation
    let width: CGFloat
    let hovering: Bool
    let dismiss: () -> Void

    var body: some View {
        let style = annotation.style
        let size = style.size
        let fill = Color(rgb: style.fill)
        let ink = Color(rgb: style.ink)

        VStack(alignment: .leading, spacing: 6 * size) {
            if annotation.stepNumber != nil || annotation.title != nil || annotation.shortcut != nil {
                HStack(spacing: 8 * size) {
                    if let step = annotation.stepNumber {
                        Text("\(step)")
                            .font(.system(size: 12 * size, weight: .bold))
                            .foregroundStyle(fill)
                            .frame(width: 22 * size, height: 22 * size)
                            .background(ink, in: Circle())
                    }
                    if let title = annotation.title {
                        Text(title)
                            .font(.system(size: 16 * size, weight: .semibold))
                            .foregroundStyle(ink)
                    }
                    if let shortcut = annotation.shortcut {
                        Text(shortcut)
                            .font(.system(size: 12 * size, weight: .bold, design: .monospaced))
                            .foregroundStyle(ink)
                            .padding(.horizontal, 6 * size)
                            .padding(.vertical, 2 * size)
                            .overlay(RoundedRectangle(cornerRadius: 5 * size).stroke(ink.opacity(0.65), lineWidth: 1))
                    }
                    Spacer(minLength: 0)
                }
            }

            if let source = annotation.sourceLabel, !source.isEmpty {
                Text("UI row: \(source)")
                    .font(.system(size: 11.5 * size, weight: .medium))
                    .foregroundStyle(ink.opacity(0.72))
            }

            if !annotation.text.isEmpty {
                Text(annotation.text)
                    .font(.system(size: 15 * size, weight: style.bold == true ? .bold : .medium))
                    .italic(style.italic == true)
                    .foregroundStyle(ink)
                    .fixedSize(horizontal: false, vertical: true)
            }

            if !annotation.checklist.isEmpty {
                VStack(alignment: .leading, spacing: 6 * size) {
                    ForEach(annotation.checklist) { item in
                        HStack(alignment: .top, spacing: 8 * size) {
                            checklistIcon(for: item.status, size: size, ink: ink)
                            VStack(alignment: .leading, spacing: 2) {
                                Text(item.title)
                                    .font(.system(size: 14 * size, weight: .semibold))
                                    .foregroundStyle(ink)
                                if let detail = item.detail, !detail.isEmpty {
                                    Text(detail)
                                        .font(.system(size: 12 * size))
                                        .foregroundStyle(ink.opacity(0.78))
                                }
                                if let reason = item.status.failureReason {
                                    Text(reason)
                                        .font(.system(size: 11.5 * size, weight: .medium))
                                        .foregroundStyle(Color(rgb: 0xFF334F))
                                } else if let evidence = item.evidence, !evidence.isEmpty {
                                    Text(evidence)
                                        .font(.system(size: 11.5 * size))
                                        .foregroundStyle(ink.opacity(0.70))
                                }
                            }
                        }
                    }
                }
                .padding(.top, 2 * size)
            }
        }
        .frame(width: width - 28 * size, alignment: .leading)
        .padding(.horizontal, 14 * size)
        .padding(.vertical, 11 * size)
        .background(fill, in: RoundedRectangle(cornerRadius: 14 * size, style: .continuous))
        .shadow(color: .black.opacity(0.18), radius: 8, y: 3)
        .overlay(alignment: .topLeading) {
            if hovering {
                Button(action: dismiss) {
                    Image(systemName: "xmark.circle.fill")
                        .symbolRenderingMode(.palette)
                        .foregroundStyle(.white, .black.opacity(0.85))
                        .font(.system(size: 16))
                        .frame(width: 24, height: 24)
                }
                .buttonStyle(.plain)
                .offset(x: -8, y: -8)
                .accessibilityLabel("Dismiss annotation")
            }
        }
        .contextMenu {
            if !annotation.text.isEmpty {
                Button("Copy text") {
                    NSPasteboard.general.clearContents()
                    NSPasteboard.general.setString(annotation.text, forType: .string)
                }
            }
            Button("Dismiss", action: dismiss)
        }
    }

    @ViewBuilder
    private func checklistIcon(for status: ChecklistItem.Status, size: Double, ink: Color) -> some View {
        switch status {
        case .pending:
            Image(systemName: "circle")
                .font(.system(size: 14 * size))
                .foregroundStyle(ink.opacity(0.55))
        case .inProgress:
            Image(systemName: "circle.dotted")
                .font(.system(size: 14 * size))
                .foregroundStyle(ink.opacity(0.85))
        case .verified:
            Image(systemName: "checkmark.circle.fill")
                .font(.system(size: 14 * size))
                .foregroundStyle(Color(rgb: 0x38DB79))
        case .failed:
            Image(systemName: "exclamationmark.triangle.fill")
                .font(.system(size: 14 * size))
                .foregroundStyle(Color(rgb: 0xFF334F))
        }
    }
}
