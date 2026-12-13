import Foundation
import CoreGraphics
import Metal

// Clef owns projection and styles. Decode its borrowed records synchronously.
// All output coordinates (including clip and stroke width) are in points.
struct Shape {
    enum Kind: Int { case line, quadratic, disk, plane, label, transform, clip
        case move, segment, quad, cubic, close, paint, box, run, glyph, arc, panel
    }
    let kind: Kind
    let rgb: Int
    let alpha, width: CGFloat
    var a, b, c, d: CGPoint
    let clip: CGRect?
    var path: CGPath?
    var stroke = 0
    var strokeAlpha: CGFloat = 0
    var endAlpha: CGFloat = 0
    var roundCaps = false
    static func color(_ rgb: Int) -> CGColor {
        CGColor(srgbRed: CGFloat(rgb >> 16)/255, green: CGFloat((rgb >> 8) & 255)/255,
                blue: CGFloat(rgb & 255)/255, alpha: 1)
    }

    static func decode(_ data: UnsafeBufferPointer<Double>, origin: CGPoint, zoom: CGFloat, atlas: LabelAtlas) -> [Shape] {
        guard data.count.isMultiple(of: 12), zoom.isFinite, zoom > 0,
              data.allSatisfy({ $0.isFinite && abs($0) < 1e12 }) else { return [] }
        var result: [Shape] = []
        result.reserveCapacity(data.count / 12)
        var offset = origin, scale = zoom
        var path = CGMutablePath()
        var clip: CGRect?
        for i in stride(from: 0, to: data.count, by: 12) {
            guard let kind = Kind(rawValue: Int(data[i])) else { return [] }
            func point(_ j: Int) -> CGPoint {
                CGPoint(x: offset.x + scale * data[i+j], y: offset.y + scale * data[i+j+1])
            }
            let w = scale * data[i+3]
            switch kind {
            case .move: path.move(to: point(4))
            case .segment: path.addLine(to: point(4))
            case .quad: path.addQuadCurve(to: point(6), control: point(4))
            case .cubic: path.addCurve(to: point(8), control1: point(4), control2: point(6))
            case .arc:
                path.addArc(center: point(4), radius: w, startAngle: data[i+6], endAngle: data[i+7],
                            clockwise: data[i+6] > data[i+7])
            case .close: path.closeSubpath()
            case .panel:
                let size = CGPoint(x: scale*data[i+6], y: scale*data[i+7])
                result.append(Shape(kind: .panel, rgb: 0, alpha: 1, width: w, a: point(4), b: size,
                                    c: .zero, d: .zero, clip: clip))
            case .box:
                let rect = CGRect(origin: point(4), size: CGSize(width: scale*data[i+6], height: scale*data[i+7]))
                path.addRoundedRect(in: rect, cornerWidth: w, cornerHeight: w)
            case .paint:
                if !path.isEmpty {
                    let finalPath: CGPath = data[i+7] > 0
                        ? path.copy(dashingWithPhase: 0, lengths: [scale*data[i+7], scale*data[i+8]]) : path
                    result.append(Shape(kind: .paint, rgb: Int(data[i+1]), alpha: data[i+2], width: w,
                                        a: .zero, b: .zero, c: .zero, d: .zero, clip: clip, path: finalPath,
                                        stroke: Int(data[i+4]), strokeAlpha: data[i+5], endAlpha: data[i+6],
                                        roundCaps: data[i+9] != 0))
                }
                path = CGMutablePath()
            case .run:
                let count = Int(data[i+8])
                guard count >= 0, count <= (data.count-i)/12-1 else { return [] }
                let first = atlas.glyphStart + (data[i+7] == 1 ? LabelAtlas.glyphCount : 0)
                var pos = point(4)
                let start = result.count
                for j in 0..<count {
                    let k = i+12*(j+1)
                    let id = first + Int(data[k+1])-32
                    guard data[k] == Double(Kind.glyph.rawValue), (first..<first+LabelAtlas.glyphCount).contains(id) else { return [] }
                    result.append(Shape(kind: .label, rgb: Int(data[i+1]), alpha: 1, width: w, a: pos,
                                        b: CGPoint(x: id,y: 0), c: .zero, d: .zero, clip: clip))
                    pos.x += atlas.advances[id] * w/11
                }
                let shift = (pos.x - point(4).x) * (data[i+6] == 1 ? 0.5 : data[i+6] == 2 ? 1 : 0)
                if shift > 0 { for j in start..<result.count { result[j].a.x -= shift } }
            case .glyph: break
            default: break
            }
            if kind.rawValue >= Kind.move.rawValue { continue }
            if kind == .transform {
                offset = CGPoint(x: origin.x + zoom * data[i+4], y: origin.y + zoom * data[i+5])
                scale = zoom * data[i+3]
                clip = nil
                continue
            }
            if kind == .clip {
                clip = CGRect(origin: point(4), size: CGSize(width: scale * data[i+6], height: scale * data[i+7]))
                continue
            }
            var b = point(6)
            if kind == .disk { b = CGPoint(x: scale * data[i+6], y: 0) }
            if kind == .label {
                guard (0..<atlas.glyphStart).contains(Int(data[i+6])) else { return [] }
                b = CGPoint(x: data[i+6], y: data[i+7])
            }
            result.append(Shape(kind: kind, rgb: Int(data[i+1]), alpha: data[i+2],
                                width: scale * data[i+3], a: point(4), b: b, c: point(8), d: point(10), clip: clip))
        }
        return result
    }

    func draw(_ ctx: CGContext, atlas: LabelAtlas) {
        ctx.saveGState()
        defer { ctx.restoreGState() }
        if let clip { ctx.clip(to: clip) }
        let color = Self.color(rgb)
        ctx.setFillColor(color)
        ctx.setStrokeColor(color)
        ctx.setLineWidth(width)
        switch kind {
        case .line, .quadratic:
            ctx.setAlpha(alpha)
            ctx.move(to: a)
            if kind == .line { ctx.addLine(to: b) }
            else { ctx.addQuadCurve(to: c, control: b) }
            ctx.strokePath()
        case .disk:
            ctx.setAlpha(alpha)
            ctx.setStrokeColor(gray: 1, alpha: 1)
            ctx.addEllipse(in: CGRect(x: a.x-b.x, y: a.y-b.x, width: 2*b.x, height: 2*b.x))
            ctx.drawPath(using: width > 0 ? .fillStroke : .fill)
        case .plane:
            ctx.setFillColor(color.copy(alpha: alpha)!)
            ctx.addLines(between: [a,b,c,d])
            ctx.closePath()
            ctx.drawPath(using: width > 0 ? .fillStroke : .fill)
        case .paint:
            guard let path else { return }
            if alpha > 0 || endAlpha > 0 {
                ctx.saveGState()
                ctx.addPath(path)
                if alpha == endAlpha {
                    ctx.setAlpha(alpha)
                    ctx.fillPath(using: .evenOdd)
                } else {
                    let box = path.boundingBoxOfPath
                    ctx.clip(using: .evenOdd)
                    let colors = [color.copy(alpha: alpha)!, color.copy(alpha: endAlpha)!]
                    let ramp = CGGradient(colorsSpace: color.colorSpace, colors: colors as CFArray, locations: nil)!
                    ctx.drawLinearGradient(ramp, start: box.origin, end: CGPoint(x: box.minX, y: box.maxY), options: [])
                }
                ctx.restoreGState()
            }
            if width > 0 {
                ctx.setAlpha(strokeAlpha)
                ctx.setStrokeColor(Self.color(stroke))
                if roundCaps { ctx.setLineCap(.round) }
                ctx.addPath(path)
                ctx.strokePath()
            }
        case .label:
            ctx.setAlpha(alpha)
            text(atlas.labels[Int(b.x)], ctx, x: a.x, y: a.y, size: width, weight: atlas.weight(Int(b.x)), anchor: b.y == 1 ? "middle" : "start")
        default: break
        }
    }
}


// One immutable BGRA8 backdrop per layout revision. A single producer
// owns the context. Committed frames retain their own texture reference.
final class GeometryBackdrop {
    let context: CGContext
    let width, height, scale: Double
    var backgroundTexture: MTLTexture?

    init(context: CGContext, width: Double, height: Double, scale: Double) {
        self.context = context
        self.width = width
        self.height = height
        self.scale = scale
    }

    func draw(_ shapes: [Shape], atlas: LabelAtlas, into output: CGContext) -> Bool {
        guard output.width == context.width, output.height == context.height,
              context.bitsPerPixel == 32, output.bitsPerPixel == 32,
              output.bytesPerRow == context.bytesPerRow,
              let src = context.data, let dst = output.data, dst != src else { return false }
        context.flush()
        memcpy(dst, src, context.bytesPerRow * context.height)
        for shape in shapes {
            if shape.kind == .panel {
                let r = CGRect(origin: shape.a, size: CGSize(width: shape.b.x, height: shape.b.y))
                let ctx = output
                ctx.saveGState()
                ctx.addPath(CGPath(roundedRect: r, cornerWidth: shape.width, cornerHeight: shape.width, transform: nil))
                ctx.clip()
                ctx.translateBy(x: 0, y: CGFloat(ctx.height)/scale)
                ctx.scaleBy(x: 1/scale, y: -1/scale)
                if let image = context.makeImage() {
                    ctx.draw(image, in: CGRect(x: 0, y: 0, width: ctx.width, height: ctx.height))
                }
                ctx.restoreGState()
            } else { shape.draw(output, atlas: atlas) }
        }
        return true
    }
}
