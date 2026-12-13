import Foundation
import CoreText
import CoreGraphics

private struct LabelKey: Hashable {
    let value: String
    let size: CGFloat
    let weight: Int
}
private let lineLock = NSLock()
private var lines: [LabelKey: CTLine] = [:]

private func shapedLine(_ value: String, size: CGFloat, weight: Int) -> CTLine {
    lineLock.lock()
    defer { lineLock.unlock() }
    let key = LabelKey(value: value, size: size, weight: weight)
    if let line = lines[key] { return line }
    let name = weight >= 700 ? "HelveticaNeue-Bold" : weight >= 500 ? "HelveticaNeue-Medium" : "HelveticaNeue"
    let font = CTFontCreateWithName(name as CFString, size, nil)
    let string = NSAttributedString(string: value, attributes: [
        NSAttributedString.Key(kCTFontAttributeName as String): font,
        NSAttributedString.Key(kCTForegroundColorFromContextAttributeName as String): true])
    let line = CTLineCreateWithAttributedString(string)
    if lines.count >= 256 { lines.removeAll(keepingCapacity: true) }
    lines[key] = line
    return line
}

func text(_ value: String, _ ctx: CGContext, x: CGFloat, y: CGFloat,
                  size: CGFloat, weight: Int, anchor: String) {
    let line = shapedLine(value, size: size, weight: weight)
    let width = CGFloat(CTLineGetTypographicBounds(line, nil, nil, nil))
    ctx.saveGState()
    ctx.translateBy(x: x, y: y)
    ctx.scaleBy(x: 1, y: -1)
    ctx.textMatrix = .identity
    ctx.textPosition = CGPoint(x: anchor == "middle" ? -width / 2 : anchor == "end" ? -width : 0, y: 0)
    CTLineDraw(line, ctx)
    ctx.restoreGState()
}

func labelAdvance(_ value: String, weight: Int) -> CGFloat {
    CGFloat(CTLineGetTypographicBounds(shapedLine(value, size: 11, weight: weight), nil, nil, nil))
}
