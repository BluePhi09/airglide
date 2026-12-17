import SwiftUI

// Rounded arrow with a short tail.
struct Pointer: Shape {
    func path(in rect: CGRect) -> Path {
        var path = Path()
        path.move(to: CGPoint(x: 0.05, y: 0.21))
        path.addQuadCurve(to: CGPoint(x: 0.22, y: 0.05), control: .zero)
        path.addLine(to: CGPoint(x: 0.9, y: 0.32))
        path.addCurve(to: CGPoint(x: 0.86, y: 0.6), control1: CGPoint(x: 1.04, y: 0.39), control2: CGPoint(x: 1, y: 0.54))
        path.addLine(to: CGPoint(x: 0.68, y: 0.65))
        path.addQuadCurve(to: CGPoint(x: 0.6, y: 0.86), control: CGPoint(x: 0.62, y: 0.67))
        path.addCurve(to: CGPoint(x: 0.32, y: 0.9), control1: CGPoint(x: 0.54, y: 1), control2: CGPoint(x: 0.39, y: 1.04))
        path.closeSubpath()
        return path.applying(CGAffineTransform(a: rect.width, b: 0, c: 0, d: rect.height, tx: rect.minX, ty: rect.minY))
    }
}

// The two strokes share a profile. Each waist bends with the sound level.
struct GlideMark: View, Animatable {
    var time: Double
    var level: Double
    var activity: Double
    var outlined = true
    var state: MarkState = .idle

    var animatableData: AnimatablePair<Double, Double> {
        get { AnimatablePair(level, activity) }
        set {
            level = newValue.first
            activity = newValue.second
        }
    }

    private func stroke(right: Bool, side: Double) -> Path {
        let sign = right ? 1.0 : -1.0
        let rawWave = sin(time)
        let wave: Double
        switch state {
        case .review:
            // Calm, poised breathing while awaiting user confirmation.
            wave = rawWave * 0.45
        case .retrying:
            // Distinct rhythmic hesitation when reconnecting or retrying.
            wave = rawWave * (0.65 + 0.35 * sin(time * 0.5))
        case .error:
            wave = 0
        case .idle, .listening, .working, .speaking:
            wave = rawWave
        }
        let offset = sign * wave * (0.044 + 0.016 * activity)
        let stretch = 1 + 0.045 * wave * sign + 0.16 * level
        let flex = sign * (sin(time + 0.6) * 0.021 * (state == .error ? 0 : 1) + level * 0.038)
        let x = right ? 0.322 : 0.0
        let y = right ? -0.074 : 0.0
        func point(_ u: Double, _ v: Double) -> CGPoint {
            CGPoint(x: (x + u) * side, y: (y + 0.54 + (v - 0.54) * stretch + offset) * side)
        }
        var path = Path()
        path.move(to: point(0.52, 0.135))
        path.addCurve(to: point(0.635, 0.26), control1: point(0.586, 0.12), control2: point(0.646, 0.18))
        path.addCurve(to: point(0.36 + flex, 0.55), control1: point(0.616, 0.407), control2: point(0.443 + flex, 0.442))
        path.addCurve(to: point(0.188, 0.94), control1: point(0.277 + flex, 0.658), control2: point(0.39, 0.932))
        path.addCurve(to: point(0.05, 0.794), control1: point(0.103, 0.945), control2: point(0.037, 0.88))
        path.addCurve(to: point(0.302 + flex, 0.51), control1: point(0.074, 0.64), control2: point(0.22 + flex, 0.615))
        path.addCurve(to: point(0.52, 0.135), control1: point(0.384 + flex, 0.405), control2: point(0.318, 0.181))
        path.closeSubpath()
        return path
    }

    var body: some View {
        Canvas { context, size in
            let side = min(size.width, size.height)
            if outlined {
                context.translateBy(x: side * 0.09, y: side * 0.09)
                context.scaleBy(x: 0.82, y: 0.82)
            }
            for right in [false, true] {
                let path = stroke(right: right, side: side)
                if outlined {
                    context.stroke(path, with: .color(.white.opacity(0.88)), lineWidth: side * 0.042)
                }
                context.fill(path, with: .color(.black))
            }
        }
    }

    @MainActor static func menuImage() -> NSImage? {
        let mark = GlideMark(time: 0, level: 0, activity: 0, outlined: false)
        let renderer = ImageRenderer(content: mark.frame(width: 18, height: 18))
        renderer.scale = 3
        let image = renderer.nsImage
        image?.isTemplate = true
        image?.accessibilityDescription = "Airglide"
        return image
    }
}

struct Flight {
    var origin: CGPoint
    var target: CGPoint
    var start = Date()
    var duration = 0.23
    var highlight: CGRect?
    var click = false
    var callout: String?
    var workerLabel: String?
    var halo = true

    var safeDuration: Double { max(0.001, duration) }
    var settledElapsed: Double { safeDuration + 0.70 }

    func point(_ t: Double) -> CGPoint {
        let clamped = min(1, max(0, t))
        let progress = clamped * clamped * (3 - 2 * clamped)
        let arc = min(46, abs(target.x - origin.x) * 0.12)
        return CGPoint(x: origin.x + (target.x - origin.x) * progress,
                       y: origin.y + (target.y - origin.y) * progress - arc * 4 * progress * (1 - progress))
    }

    func progress(at elapsed: Double, reduceMotion: Bool) -> Double {
        reduceMotion ? 1 : min(1, max(0, elapsed / safeDuration))
    }

    func pulse(at elapsed: Double, reduceMotion: Bool) -> Double {
        reduceMotion ? 1 : min(1, max(0, (elapsed - safeDuration) / 0.45))
    }

    func reveal(at elapsed: Double, reduceMotion: Bool) -> Double {
        reduceMotion ? 1 : min(1, max(0, (elapsed - safeDuration - 0.08) / 0.25))
    }

    func fade(at elapsed: Double, reduceMotion: Bool) -> Double {
        reduceMotion ? 1 : min(1, max(0, (elapsed - safeDuration - 0.54) / 0.14))
    }
}

struct AnimatedFlight: View {
    let flight: Flight
    @State private var finished = false
    @Environment(\.accessibilityReduceMotion) private var reduce

    var body: some View {
        TimelineView(.animation(paused: finished || reduce)) { context in
            let _ = IdleReport.fired("pointer flight")
            let elapsed = finished ? flight.settledElapsed : context.date.timeIntervalSince(flight.start)
            FlightView(flight: flight, elapsed: elapsed)
        }
        .allowsHitTesting(false)
        .task(id: flight.start) {
            finished = false
            guard !reduce else {
                finished = true
                return
            }
            do { try await Task.sleep(for: .seconds(flight.settledElapsed)) } catch { return }
            finished = true
        }
    }
}

private struct Note: View {
    let text: String
    let progress: Double
    let fading: Double

    var body: some View {
        Text(text).font(.system(size: 16)).foregroundStyle(.black)
            .lineLimit(5).frame(maxWidth: 244, alignment: .leading)
            .fixedSize(horizontal: false, vertical: true)
            .padding(12).background(.white.opacity(0.95), in: RoundedRectangle(cornerRadius: 10))
            .mask {
                GeometryReader { proxy in
                    Rectangle().frame(width: progress * proxy.size.width)
                }
            }
            .overlay {
                GeometryReader { proxy in
                    Circle().fill(.black).frame(width: 11, height: 11)
                        .position(x: progress * proxy.size.width, y: proxy.size.height / 2)
                        .opacity(1 - fading)
                }
            }
            .shadow(color: .black.opacity(0.15), radius: 7, y: 3)
    }
}

struct FlightView: View {
    let flight: Flight
    let elapsed: Double
    @Environment(\.accessibilityReduceMotion) private var reduce

    var body: some View {
        let t = flight.progress(at: elapsed, reduceMotion: reduce)
        let pulse = flight.pulse(at: elapsed, reduceMotion: reduce)
        let point = flight.point(t)
        let stretch = reduce ? 0 : sin(t * .pi)
        let hasDelta = hypot(flight.target.x - flight.origin.x, flight.target.y - flight.origin.y) > 0.5
        let angle = hasDelta ? atan2(flight.target.y - flight.origin.y, flight.target.x - flight.origin.x) - .pi / 4 : 0

        ZStack(alignment: .topLeading) {
            Color.clear
            if let note = flight.callout, t == 1 {
                GeometryReader { geometry in
                    let layout = FlightGeometry.calloutLayout(for: point, in: geometry.size)
                    let dx: CGFloat = point.x < geometry.size.width / 2 ? 1 : -1
                    let dy: CGFloat = point.y < geometry.size.height / 2 ? 1 : -1
                    Path { line in
                        line.move(to: layout.arrowStart)
                        line.addQuadCurve(to: layout.arrowTip, control: layout.arrowControl)
                        line.addLine(to: CGPoint(x: layout.arrowTip.x + dx * 14, y: layout.arrowTip.y))
                        line.move(to: layout.arrowTip)
                        line.addLine(to: CGPoint(x: layout.arrowTip.x, y: layout.arrowTip.y + dy * 14))
                    }
                    .trim(from: 0, to: pulse)
                    .stroke(.white, style: StrokeStyle(lineWidth: 4, lineCap: .round, lineJoin: .round))
                    .shadow(color: .black.opacity(0.4), radius: 3)
                    let reveal = flight.reveal(at: elapsed, reduceMotion: reduce)
                    let fade = flight.fade(at: elapsed, reduceMotion: reduce)
                    Note(text: note, progress: reveal * reveal * (3 - 2 * reveal), fading: fade)
                        .position(layout.noteCenter)
                }
            }
            if let box = flight.highlight {
                RoundedRectangle(cornerRadius: 10)
                    .fill(.cyan.opacity(0.12))
                    .overlay(RoundedRectangle(cornerRadius: 10).trim(from: 0, to: pulse).stroke(.cyan, lineWidth: 3))
                    .frame(width: box.width, height: box.height)
                    .position(x: box.midX, y: box.midY).opacity(t)
            }
            if flight.click && t == 1 {
                if reduce {
                    Circle().stroke(.black.opacity(0.55), lineWidth: 2)
                        .overlay(Circle().stroke(.white.opacity(0.8), lineWidth: 1))
                        .frame(width: 34, height: 34)
                        .position(point)
                } else {
                    Circle().stroke(.cyan, lineWidth: 3).frame(width: 55, height: 55)
                        .scaleEffect(0.1 + pulse).opacity(1 - pulse).position(point)
                }
            }
            if flight.halo {
                let haloScale: CGFloat = reduce ? 1.0 : (0.92 + 0.16 * stretch + 0.08 * (1 - pulse))
                let haloOpacity: Double = reduce ? 0.24 : (0.18 + 0.20 * stretch + 0.12 * (1 - pulse))
                Circle()
                    .fill(RadialGradient(
                        colors: [.white.opacity(0.85), .black.opacity(0.18), .clear],
                        center: .center,
                        startRadius: 2,
                        endRadius: 22
                    ))
                    .frame(width: 44, height: 44)
                    .scaleEffect(haloScale)
                    .opacity(haloOpacity)
                    .position(x: point.x + 9, y: point.y + 9)
            }
            Pointer().fill(.black).overlay(Pointer().stroke(.white, lineWidth: 1.8))
                .frame(width: 21, height: 21)
                .scaleEffect(x: 1 - 0.15 * stretch, y: 1 + 0.48 * stretch, anchor: .topLeading)
                .rotationEffect(.radians(stretch * angle), anchor: .topLeading)
                .shadow(radius: 2, y: 2).position(x: point.x + 9, y: point.y + 9)
            if let label = flight.workerLabel, !label.isEmpty {
                Text(label)
                    .font(.system(size: 11, weight: .semibold))
                    .foregroundStyle(.white)
                    .lineLimit(1)
                    .padding(.horizontal, 7)
                    .padding(.vertical, 3)
                    .background(.black.opacity(0.78), in: Capsule())
                    .overlay(Capsule().stroke(.white.opacity(0.55), lineWidth: 1))
                    .shadow(color: .black.opacity(0.2), radius: 3, y: 1)
                    .position(x: point.x + 34, y: point.y + 28)
            }
        }
        .allowsHitTesting(false)
    }
}
