import SwiftUI

enum ReplyPlacement: String, Codable, Equatable, CaseIterable, Sendable {
    case top, bottom, left, right, center
    case topLeft = "top-left"
    case topRight = "top-right"
    case bottomLeft = "bottom-left"
    case bottomRight = "bottom-right"
}

struct ReplyFollowUp: Equatable, Sendable {
    var dismiss = false
    var clearAll = false
    var style = ReplyStyle()
    var syncArrowColor = false

    func asAction() -> Action {
        if dismiss || clearAll {
            return Action(action: .done, dismiss: true)
        }
        return Action(action: .done, style: style, restyle: true)
    }
}

struct ReplyStyle: Codable, Equatable, Sendable {
    var color: String?
    var background: String?
    var scale: Double?
    var bold: Bool?
    var italic: Bool?
    var placement: ReplyPlacement? = nil

    private static let colors = [
        "white": "FFFFFF", "black": "000000", "red": "FF334F", "orange": "FF9F0A",
        "yellow": "FFDA34", "green": "38DB79", "mint": "68F5C2", "teal": "34CEC0",
        "cyan": "58DBFF", "blue": "479DFF", "purple": "BF85FF", "pink": "FF66B3",
        "gold": "FFCC46", "gray": "AAAAAA", "grey": "AAAAAA", "navy": "142340",
        "indigo": "867AFF", "crimson": "D91E36", "amber": "FFBF00", "magenta": "FF3EA5",
        "sky": "5AC8FA", "dark green": "1E8E4E", "light green": "7CEB9F",
        "白色": "FFFFFF", "白": "FFFFFF", "黑色": "000000", "黑": "000000",
        "红色": "FF334F", "红": "FF334F", "橙色": "FF9F0A", "橘色": "FF9F0A",
        "黄色": "FFDA34", "黄": "FFDA34", "绿色": "38DB79", "绿": "38DB79",
        "青色": "58DBFF", "蓝色": "479DFF", "蓝": "479DFF", "紫色": "BF85FF",
        "紫": "BF85FF", "粉色": "FF66B3", "金色": "FFCC46", "灰色": "AAAAAA"
    ]

    static func rgb(_ value: String?) -> UInt32? {
        guard let value else { return nil }
        let trimmed = value.trimmingCharacters(in: .whitespacesAndNewlines)
        let hex = colors[trimmed.lowercased()] ?? colors[trimmed]
            ?? String(trimmed.dropFirst(trimmed.hasPrefix("#") ? 1 : 0))
        guard hex.count == 6, hex.allSatisfy(\.isHexDigit) else { return nil }
        return UInt32(hex, radix: 16)
    }

    var size: Double { min(4, max(0.75, scale ?? 1)) }

    mutating func apply(_ patch: ReplyStyle) {
        if Self.rgb(patch.color) != nil { color = patch.color }
        if Self.rgb(patch.background) != nil { background = patch.background }
        if patch.scale != nil { scale = patch.size }
        if let bold = patch.bold { self.bold = bold }
        if let italic = patch.italic { self.italic = italic }
        if let placement = patch.placement { self.placement = placement }
    }

    var fill: UInt32 { Self.rgb(background) ?? 0 }
    var ink: UInt32 {
        let preferred = Self.rgb(color) ?? 0xffffff
        if abs(Self.brightness(preferred) - Self.brightness(fill)) >= 55 { return preferred }
        return Self.brightness(fill) > 135 ? 0 : 0xffffff
    }

    static func brightness(_ rgb: UInt32) -> Double {
        let red = Double(rgb >> 16)
        let green = Double((rgb >> 8) & 255)
        return 0.299 * red + 0.587 * green + 0.114 * Double(rgb & 255)
    }
}

struct Reply: Equatable, Encodable, Sendable {
    enum CodingKeys: CodingKey { case text, style }
    var text: String
    var style = ReplyStyle()
    var reveal = UUID()
    var zoomStart = Date.distantPast
    var zoomFrom = 1.0

    func displaySize(at now: Date) -> Double {
        let t = min(1, max(0, now.timeIntervalSince(zoomStart) / 0.36))
        let eased = t * t * (3 - 2 * t)
        return zoomFrom + (style.size - zoomFrom) * eased
    }

    func styled(_ patch: ReplyStyle) -> Reply {
        var updated = self
        updated.style.apply(patch)
        if style.ink != updated.style.ink || style.fill != updated.style.fill {
            updated.reveal = UUID()
        }
        if style.size != updated.style.size {
            updated.zoomStart = Date()
            updated.zoomFrom = displaySize(at: updated.zoomStart)
        }
        return updated
    }

    // Match whole follow-ups only. Longer requests still reach the planner.
    func edit(_ request: String) -> Action? {
        parseFollowUp(request)?.asAction()
    }

    func parseFollowUp(_ request: String) -> ReplyFollowUp? {
        Self.parseFollowUp(request, currentSize: style.size)
    }

    static func parseFollowUp(_ request: String, currentSize: Double = 1.0) -> ReplyFollowUp? {
        let trimmed = request.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return nil }
        if let cjk = parseMandarinFollowUp(trimmed, currentSize: currentSize) {
            return cjk
        }
        return parseEnglishFollowUp(trimmed, currentSize: currentSize)
    }

    private static func parseMandarinFollowUp(_ raw: String, currentSize: Double) -> ReplyFollowUp? {
        let cleaned = raw
            .replacingOccurrences(of: #"[。，、！？?!.,“”「」\s]+"#, with: " ", options: .regularExpression)
            .trimmingCharacters(in: .whitespacesAndNewlines)
        guard !cleaned.isEmpty, cleaned.unicodeScalars.contains(where: { $0.value >= 0x4E00 && $0.value <= 0x9FFF }) else {
            return nil
        }
        let compact = cleaned.replacingOccurrences(of: " ", with: "")
        for negation in ["不要", "别", "不用", "先别", "不要把"] where compact.hasPrefix(negation) {
            return nil
        }
        for forbidden in ["文档", "邮件", "图表", "文件", "照片", "视频", "窗口", "时钟"] where compact.contains(forbidden) {
            return nil
        }
        let clearAllPhrases: Set<String> = [
            "清屏", "清屏就可以了", "清屏吧", "清一下屏", "清除屏幕", "清空屏幕",
            "把屏幕清掉", "清除所有", "全部清除", "清除标注", "清掉所有", "清空标注"
        ]
        if clearAllPhrases.contains(compact) {
            return ReplyFollowUp(dismiss: true, clearAll: true)
        }
        let dismissPhrases: Set<String> = [
            "清掉", "去掉", "隐藏", "隐藏掉", "关掉", "关闭标注", "删掉", "去掉这个", "把这个去掉"
        ]
        if dismissPhrases.contains(compact) {
            return ReplyFollowUp(dismiss: true)
        }

        let rawParts = cleaned
            .replacingOccurrences(of: "并且", with: " ")
            .replacingOccurrences(of: "而且", with: " ")
            .replacingOccurrences(of: "然后", with: " ")
            .split(whereSeparator: \.isWhitespace)
            .map(String.init)
        guard !rawParts.isEmpty else { return nil }

        var followUp = ReplyFollowUp()
        var matchedAny = false
        for var part in rawParts {
            for prefix in ["请", "可以", "能不能", "帮我", "麻烦", "稍微", "再", "把"] {
                if part.hasPrefix(prefix) && part.count > prefix.count {
                    part.removeFirst(prefix.count)
                }
            }
            if ["小一点", "小一点儿", "小一些", "小点", "小点儿", "缩小", "字小一点", "字小一点儿", "文字小一点", "文字小一点儿", "调小", "变小"].contains(part) {
                followUp.style.scale = currentSize / 1.5
                matchedAny = true
            } else if ["小很多", "更小", "最小", "缩小很多"].contains(part) {
                followUp.style.scale = currentSize / 2.25
                matchedAny = true
            } else if ["大一点", "大一点儿", "大一些", "大点", "大点儿", "放大", "字大一点", "字大一点儿", "文字大一点", "文字大一点儿", "调大", "变大", "写大一点"].contains(part) {
                followUp.style.scale = currentSize * 1.5
                matchedAny = true
            } else if ["大很多", "超级大", "很大", "特大", "写大很多"].contains(part) {
                followUp.style.scale = currentSize * 3
                matchedAny = true
            } else if ["正常大小", "恢复原样", "默认大小", "原来的大小"].contains(part) {
                followUp.style.scale = 1
                matchedAny = true
            } else if ["放到下面", "移到底部", "放到底部", "放下面", "往下移", "底部"].contains(part) {
                followUp.style.placement = .bottom
                matchedAny = true
            } else if ["放到上面", "移到顶部", "放到顶部", "放上面", "往上移", "顶部"].contains(part) {
                followUp.style.placement = .top
                matchedAny = true
            } else if ["放到左边", "移到左边", "放左边", "左边"].contains(part) {
                followUp.style.placement = .left
                matchedAny = true
            } else if ["放到右边", "移到右边", "放右边", "右边"].contains(part) {
                followUp.style.placement = .right
                matchedAny = true
            } else if ["居中", "放到中间", "移到中间", "中间"].contains(part) {
                followUp.style.placement = .center
                matchedAny = true
            } else if let bg = extractMandarinColor(from: part, prefixes: ["背景改成", "文字背景改成", "背景换成", "背景变成", "背景调成", "背景改为"]) {
                followUp.style.background = bg
                followUp.syncArrowColor = true
                matchedAny = true
            } else if let fg = extractMandarinColor(from: part, prefixes: ["用", "改成", "换成", "变成", "文字改成", "字改成", "颜色改成"]) {
                followUp.style.color = fg
                matchedAny = true
            } else {
                return nil
            }
        }
        return matchedAny ? followUp : nil
    }

    private static func extractMandarinColor(from part: String, prefixes: [String]) -> String? {
        for prefix in prefixes where part.hasPrefix(prefix) {
            var candidate = String(part.dropFirst(prefix.count))
            if candidate.hasSuffix("写") { candidate.removeLast() }
            if candidate.hasSuffix("的") { candidate.removeLast() }
            if ReplyStyle.rgb(candidate) != nil { return candidate }
        }
        return nil
    }

    private static func parseEnglishFollowUp(_ raw: String, currentSize: Double) -> ReplyFollowUp? {
        var words = raw.lowercased()
            .replacingOccurrences(of: #"[?!.,]+"#, with: "", options: .regularExpression)
            .split(whereSeparator: \.isWhitespace).joined(separator: " ")
        guard !words.isEmpty else { return nil }

        for negation in ["don't ", "dont ", "do not ", "never "] {
            if words.hasPrefix(negation) || words.contains(" " + negation) { return nil }
        }

        var changed = true
        while changed {
            changed = false
            for prefix in ["okay nice ", "okay ", "ok ", "um ", "uh ", "so ", "can you ", "could you ", "would you ", "please ", "actually ", "just "] {
                if words.hasPrefix(prefix) {
                    words.removeFirst(prefix.count)
                    changed = true
                }
            }
        }
        for suffix in [" please", " thanks", " thank you"] where words.hasSuffix(suffix) {
            words.removeLast(suffix.count)
        }

        let clearAllPhrases: Set<String> = [
            "clear screen", "clear the screen", "clear all", "clear all annotations",
            "clear annotations", "clear drawings", "clear the overlay", "clear overlays",
            "remove all annotations", "dismiss all"
        ]
        if clearAllPhrases.contains(words) {
            return ReplyFollowUp(dismiss: true, clearAll: true)
        }
        let dismissPhrases: Set<String> = [
            "get rid of that", "get rid of it", "dismiss", "dismiss that", "dismiss it",
            "clear the reply", "clear reply", "hide it", "hide that",
            "remove that", "remove it", "close that", "close it"
        ]
        if dismissPhrases.contains(words) {
            return ReplyFollowUp(dismiss: true)
        }

        for prefix in ["make ", "write ", "show ", "turn ", "change ", "set ", "put ", "move ", "place ", "reposition "] where words.hasPrefix(prefix) {
            words.removeFirst(prefix.count)
            break
        }
        for prefix in ["the response ", "the reply ", "the text ", "the answer ", "your answer ", "the callout ", "the label ", "the annotation ", "the note ", "it ", "that ", "this "] where words.hasPrefix(prefix) {
            words.removeFirst(prefix.count)
            break
        }

        var followUp = ReplyFollowUp()
        let parts = words.components(separatedBy: " and ").map { $0.trimmingCharacters(in: .whitespaces) }
        guard !parts.isEmpty, parts.allSatisfy({ !$0.isEmpty }) else { return nil }

        for var part in parts {
            switch part {
            case "bigger", "larger", "a little bigger", "a bit bigger", "slightly bigger", "make it bigger":
                followUp.style.scale = currentSize * 1.5
            case "huge", "way bigger", "much bigger", "really big", "super big", "extra large":
                followUp.style.scale = currentSize * 3
            case "double the size", "twice as big":
                followUp.style.scale = currentSize * 2
            case "smaller", "a little smaller", "a bit smaller", "slightly smaller", "tiny", "make it smaller":
                followUp.style.scale = currentSize / 1.5
            case "way smaller", "much smaller", "half the size":
                followUp.style.scale = currentSize / 2
            case "normal size", "the original size", "default size", "reset size":
                followUp.style.scale = 1
            case "bold":
                followUp.style.bold = true
            case "italic", "italics":
                followUp.style.italic = true
            case "regular":
                followUp.style.bold = false
                followUp.style.italic = false
            default:
                if let placement = parsePlacement(part) {
                    followUp.style.placement = placement
                } else if let background = parseBackgroundColor(part) {
                    followUp.style.background = background
                    followUp.syncArrowColor = true
                } else if let foreground = parseTextColor(part) {
                    followUp.style.color = foreground
                } else {
                    if part.hasPrefix("in ") { part.removeFirst(3) }
                    if part.hasPrefix("to ") { part.removeFirst(3) }
                    let pair = part.components(separatedBy: " on ")
                    guard pair.count <= 2, ReplyStyle.rgb(pair[0]) != nil else { return nil }
                    followUp.style.color = pair[0]
                    if pair.count == 2 {
                        guard ReplyStyle.rgb(pair[1]) != nil else { return nil }
                        followUp.style.background = pair[1]
                        followUp.syncArrowColor = true
                    }
                }
            }
        }
        return followUp
    }

    private static func parsePlacement(_ part: String) -> ReplyPlacement? {
        switch part {
        case "top", "on top", "on the top", "at the top", "to the top", "up": return .top
        case "bottom", "on bottom", "on the bottom", "at the bottom", "to the bottom", "down": return .bottom
        case "left", "on the left", "at the left", "to the left": return .left
        case "right", "on the right", "at the right", "to the right": return .right
        case "center", "centered", "in the center", "at the center", "to the center", "middle", "in the middle": return .center
        case "top left", "on the top left", "at the top left", "in the top left", "to the top left": return .topLeft
        case "top right", "on the top right", "at the top right", "in the top right", "to the top right": return .topRight
        case "bottom left", "on the bottom left", "at the bottom left", "in the bottom left", "to the bottom left": return .bottomLeft
        case "bottom right", "on the bottom right", "at the bottom right", "in the bottom right", "to the bottom right": return .bottomRight
        default: return nil
        }
    }

    private static func parseBackgroundColor(_ part: String) -> String? {
        let prefixes = [
            "the background of the text to ", "background of the text to ",
            "the background of the reply to ", "background of the reply to ",
            "the background of it to ", "the background of that to ",
            "the background color to ", "background color to ",
            "the background to ", "background to ",
            "the background ", "background ",
            "with a ", "with "
        ]
        for prefix in prefixes where part.hasPrefix(prefix) {
            var candidate = String(part.dropFirst(prefix.count))
            if prefix.hasPrefix("with") {
                guard candidate.hasSuffix(" background") else { continue }
                candidate.removeLast(" background".count)
            }
            if ReplyStyle.rgb(candidate) != nil { return candidate }
        }
        if part.hasSuffix(" background") {
            let candidate = String(part.dropLast(" background".count))
            if ReplyStyle.rgb(candidate) != nil { return candidate }
        }
        return nil
    }

    private static func parseTextColor(_ part: String) -> String? {
        let prefixes = [
            "the text color to ", "text color to ",
            "the font color to ", "font color to ",
            "the color to ", "color to "
        ]
        for prefix in prefixes where part.hasPrefix(prefix) {
            let candidate = String(part.dropFirst(prefix.count))
            if ReplyStyle.rgb(candidate) != nil { return candidate }
        }
        return nil
    }
}

extension Color {
    init(rgb: UInt32) {
        self.init(red: Double(rgb >> 16) / 255, green: Double((rgb >> 8) & 255) / 255,
                  blue: Double(rgb & 255) / 255)
    }
}

// Lay out the destination once, then scale the whole surface around its top center.
// Interpolating the font and mask separately can clip letters during a large jump.
private struct BubbleZoom: ViewModifier {
    let reply: Reply
    @Environment(\.accessibilityReduceMotion) private var reduce
    @State private var settled = Date.distantPast
    @State private var start = Date.distantPast

    func body(content: Content) -> some View {
        TimelineView(.animation(paused: reduce || settled == reply.zoomStart)) { frame in
            let _ = IdleReport.fired("reply zoom")
            let elapsed = max(0, frame.date.timeIntervalSince(start))
            let zoom = reply.displaySize(at: reply.zoomStart.addingTimeInterval(elapsed)) / reply.style.size
            content.scaleEffect(reduce ? 1 : zoom, anchor: .top)
        }
        .task(id: reply.zoomStart) {
            guard settled != reply.zoomStart else { return }
            start = Date()
            do { try await Task.sleep(for: .milliseconds(390)) } catch { return }
            settled = reply.zoomStart
        }
    }
}

struct ReplyBubble: View {
    let reply: Reply
    let screen: CGSize
    let dismiss: () -> Void
    @Environment(\.accessibilityReduceMotion) private var reduce
    @State private var progress = 0.0
    @State private var dot = 1.0
    @State private var hovering = false

    static func estimatedSize(for reply: Reply, in screen: CGSize) -> CGSize {
        let style = reply.style
        let size = style.size
        let font = NSFont.systemFont(ofSize: 19 * size, weight: style.bold == true ? .bold : .medium)
        let measured = (reply.text as NSString).size(withAttributes: [.font: font])
        let availableWidth = max(120, screen.width - 120 - 30 * size)
        let maxWidth = min(availableWidth, 480 * size, ceil(measured.width) + 2 * size)
        let maxHeight = max(44, min(360, screen.height * 0.40))
        let bounding = (reply.text as NSString).boundingRect(
            with: CGSize(width: max(1, maxWidth), height: maxHeight),
            options: [.usesLineFragmentOrigin, .usesFontLeading],
            attributes: [.font: font]
        )
        let width = maxWidth + 30 * size
        let height = min(maxHeight, ceil(bounding.height)) + 18 * size
        return CGSize(width: width, height: height)
    }

    var body: some View {
        let style = reply.style
        let size = style.size
        let fill = Color(rgb: style.fill)
        let ink = Color(rgb: style.ink)
        let radius = 21 * size
        let font = NSFont.systemFont(ofSize: 19 * size, weight: style.bold == true ? .bold : .medium)
        let width = (reply.text as NSString).size(withAttributes: [.font: font]).width
        let availableWidth = max(120, screen.width - 120 - 30 * size)
        let maxWidth = min(availableWidth, 480 * size, ceil(width) + 2 * size)
        let maxHeight = max(44, min(360, screen.height * 0.40))
        let label = Text(reply.text)
            .font(Font(font))
            .italic(style.italic == true)
            .foregroundStyle(ink)
            .textSelection(.enabled)
            .fixedSize(horizontal: false, vertical: true)
        ViewThatFits(in: .vertical) {
            label
            ScrollView { label.frame(maxWidth: .infinity, alignment: .leading) }
                .frame(width: maxWidth, height: maxHeight)
        }
        .frame(width: maxWidth)
        .frame(maxHeight: maxHeight)
        .padding(.horizontal, 15 * size)
        .padding(.vertical, 9 * size)
        .background(fill, in: RoundedRectangle(cornerRadius: radius))
        .mask {
            GeometryReader { box in
                RoundedRectangle(cornerRadius: radius)
                    .frame(width: 16 + progress * (box.size.width - 16))
            }
        }
        .overlay {
            GeometryReader { box in
                let diameter = 16 * min(1.6, size)
                Circle().fill(fill).overlay(Circle().fill(ink).padding(3).opacity(1 - progress))
                    .frame(width: diameter, height: diameter)
                    .scaleEffect(dot)
                    .position(x: diameter / 2 + progress * (box.size.width + 4), y: box.size.height / 2)
            }.allowsHitTesting(false)
        }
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
                .accessibilityLabel("Dismiss reply")
                .transition(.opacity)
            }
        }
        .shadow(color: .black.opacity(0.14), radius: 6, y: 3)
        .animation(nil, value: size)
        .modifier(BubbleZoom(reply: reply))
        .padding(.horizontal, 32)
        .padding(.top, 22)
        .onHover { over in
            if reduce { hovering = over }
            else { withAnimation(.easeOut(duration: 0.14)) { hovering = over } }
        }
        .contextMenu {
            Button("Copy reply") {
                NSPasteboard.general.clearContents()
                NSPasteboard.general.setString(reply.text, forType: .string)
            }
            Button("Dismiss", action: dismiss)
        }
        .task(id: reduce) {
            if reduce {
                progress = 1
                dot = 0
                return
            }
            withAnimation(.easeInOut(duration: 0.42)) { progress = 1 }
            do { try await Task.sleep(for: .seconds(1.65)) } catch { return }
            withAnimation(.easeOut(duration: 0.14)) { dot = 0 }
        }
    }
}
