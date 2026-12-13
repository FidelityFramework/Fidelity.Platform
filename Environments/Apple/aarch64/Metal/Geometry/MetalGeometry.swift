import Foundation
import Metal
import QuartzCore
import CoreGraphics

private typealias V = SIMD4<Float>
private typealias P = SIMD2<Float>

// One indexed quad per instance. The first quad samples the retained
// background. The remaining instances are in Clef painter order.
struct Quad {
    var ab, cd, ink, clip, parameters: SIMD4<Float>
}

private func vec(_ a: P, _ b: P) -> V { V(a.x, a.y, b.x, b.y) }
private func point(_ p: CGPoint) -> P { P(Float(p.x), Float(p.y)) }
private let unbounded = V(-1e6,-1e6,1e6,1e6)

// Keep the atlas compact even when the label set grows. Validation can
// abort inside Metal before makeTexture has a chance to return nil.
struct LabelAtlas {
    let labels: [String]
    let glyphStart: Int
    static let glyphCount = 95
    let advances: [CGFloat]

    init(_ names: [String] = []) {
        let ascii = (32...126).map { String(UnicodeScalar($0)!) }
        labels = names + ascii + ascii
        glyphStart = names.count
        let medium = names.count..<(names.count + Self.glyphCount)
        advances = labels.enumerated().map {
            labelAdvance($0.element, weight: medium.contains($0.offset) ? 600 : 700)
        }
    }

    func weight(_ slot: Int) -> Int {
        (glyphStart..<glyphStart+Self.glyphCount).contains(slot) ? 600 : 700
    }

    let columns = 8
    var rows: Int { (labels.count + columns - 1) / columns }
    var width: Int { columns * 240 }
    var height: Int { rows * 54 }

    func parameters(_ slot: Int, fraction: Float) -> SIMD4<Float> {
        SIMD4(3, Float(slot % columns)/Float(columns), Float(slot / columns)/Float(rows),
              fraction/Float(columns))
    }

    func rasterize() -> CGContext? {
        guard width > 0, height > 0, width <= 2048, height <= 2048,
              let ctx = CGContext(data: nil, width: width, height: height, bitsPerComponent: 8,
                                  bytesPerRow: (width + 255) & ~255, space: CGColorSpaceCreateDeviceGray(),
                                  bitmapInfo: CGImageAlphaInfo.none.rawValue) else { return nil }
        ctx.setFillColor(gray: 0, alpha: 1)
        ctx.fill(CGRect(x: 0, y: 0, width: width, height: height))
        ctx.translateBy(x: 0, y: CGFloat(height))
        ctx.scaleBy(x: 3, y: -3)
        ctx.setFillColor(gray: 1, alpha: 1)
        // A long custom label must fall back before it can overwrite its neighbor.
        guard advances.prefix(glyphStart).allSatisfy({ $0 <= 78 }) else { return nil }
        for (i, name) in labels.enumerated() {
            text(name, ctx, x: CGFloat((i % columns)*80 + 1),
                 y: CGFloat((i / columns)*18 + 13), size: 11, weight: weight(i),
                 anchor: "start")
        }
        ctx.flush()
        return ctx
    }
}

struct GeometryBatch {
    var items: [Quad] = []
    private var clip = unbounded
    private let pixel: Float

    init(width: Double, height: Double, scale: Double, atlas: LabelAtlas, shapes: [Shape]) {
        pixel = Float(1 / scale)
        items.reserveCapacity(512)
        rect(.zero, P(Float(width),Float(height)), V(repeating: 1), V(4,0,0,0))
        for s in shapes {
            let a = point(s.a), b = point(s.b), c = point(s.c), d = point(s.d)
            let w = Float(s.width)
            let ink = V(Float(s.rgb >> 16)/255, Float((s.rgb >> 8) & 255)/255,
                        Float(s.rgb & 255)/255, Float(s.alpha))
            clip = s.clip.map { V(Float($0.minX), Float($0.minY), Float($0.maxX), Float($0.maxY)) } ?? unbounded
            switch s.kind {
            case .panel:
                rect(a,b,V(b.x,b.y,w,1),V(6,Float(width),Float(height),0))
            case .paint: contour(s,ink)
            case .line: line(a,b,w,ink)
            case .quadratic:
                // Bounded subdivision in screen space. Straight edges take one segment.
                let curvature = a - b * 2 + c
                let steps = min(32, max(1, Int(ceil(sqrt(hypot(curvature.x,curvature.y) / pixel)))))
                var previous = a
                var join = StrokeEnd()
                for i in 1...steps {
                    let t = Float(i)/Float(steps), u = 1-t
                    let p = a * (u*u) + b * (2*u*t) + c * (t*t)
                    strokeSegment(previous,p,w,ink,&join)
                    previous = p
                }
            case .disk:
                let r = b.x + w/2
                let extent = P(repeating: r + pixel)
                rect(a-extent, extent*2, ink, V(1,r,w,pixel))
            case .plane:
                items.append(Quad(ab: vec(a,b), cd: vec(c,d), ink: ink, clip: clip, parameters: V(2,0,0,0)))
                if w <= 0 { continue }
                var outline = ink
                outline.w = 1
                line(a,b,w,outline); line(b,c,w,outline)
                line(c,d,w,outline); line(d,a,w,outline)
            case .label:
                let unit = w/11
                let anchor: Float = b.y == 1 ? 1 + Float(atlas.advances[Int(b.x)])/2 : 1
                let fraction: Float = Int(b.x) >= atlas.glyphStart ? 0.2 : 1
                rect(a-P(anchor,13)*unit, P(80*fraction,18)*unit, ink, atlas.parameters(Int(b.x), fraction: fraction))
            default: break
            }
        }
    }

    // Flatten in screen space. The same segments drive fill and stroke.
    private mutating func contour(_ s: Shape, _ ink: V) {
        guard let path = s.path else { return }
        var edges: [(P,P)] = []
        var starts = IndexSet()
        var current = P.zero, start = P.zero
        let tolerance = pixel * 0.25
        func segment(_ p: P) {
            if p != current { edges.append((current,p)) }
            current = p
        }
        func curve(_ a: P, _ b: P, _ c: P, _ d: P, _ depth: Int) {
            let u = a - b*2 + c, v = b - c*2 + d
            if depth >= 8 || max(hypot(u.x,u.y), hypot(v.x,v.y)) <= tolerance {
                segment(d)
                return
            }
            let ab = (a+b)/2, bc = (b+c)/2, cd = (c+d)/2
            let left = (ab+bc)/2, right = (bc+cd)/2, middle = (left+right)/2
            curve(a,ab,left,middle,depth+1)
            curve(middle,right,cd,d,depth+1)
        }
        path.applyWithBlock { ptr in
            let e = ptr.pointee, p = e.points
            switch e.type {
            case .moveToPoint:
                starts.insert(edges.count)
                start = point(p[0])
                current = start
            case .addLineToPoint: segment(point(p[0]))
            case .addQuadCurveToPoint:
                let b = point(p[0]), c = point(p[1])
                curve(current,(current+b*2)/3,(c+b*2)/3,c,0)
            case .addCurveToPoint: curve(current,point(p[0]),point(p[1]),point(p[2]),0)
            case .closeSubpath: segment(start)
            @unknown default: break
            }
        }
        if s.alpha > 0 || s.endAlpha > 0 {
            let box = path.boundingBoxOfPath
            let params = s.endAlpha == s.alpha ? V(2,0,0,0) :
                V(5, Float(box.minY), Float(max(0.001,box.height)), Float(s.endAlpha))
            fill(edges, ink, params)
        }
        guard s.width > 0 else { return }
        let rgb = s.stroke
        let outline = V(Float(rgb >> 16)/255, Float((rgb >> 8) & 255)/255, Float(rgb & 255)/255, Float(s.strokeAlpha))
        var join = StrokeEnd()
        for (i,edge) in edges.enumerated() {
            if starts.contains(i) { join = StrokeEnd() }
            strokeSegment(edge.0,edge.1,Float(s.width),outline,&join)
        }
        if s.roundCaps, let first = edges.first, let last = edges.last {
            let r = Float(s.width)/2, size = P(repeating: r + pixel)
            for p in [first.0,last.1] { rect(p-size,size*2,outline,V(1,r,0,pixel)) }
        }
    }

    // Sweep horizontal bands between vertices. Pair crossings for even-odd
    // holes and split bands at intersections (e.g. crossing chord ribbons).
    private mutating func fill(_ edges: [(P,P)], _ ink: V, _ params: V) {
        let sides = edges.filter { $0.0.y != $0.1.y }
        let levels = Set(sides.flatMap { [$0.0.y,$0.1.y] }).sorted()
        for (low,high) in zip(levels,levels.dropFirst()) {
            var spans: [P] = []
            for (a,b) in sides where min(a.y,b.y) <= low && max(a.y,b.y) >= high {
                let slope = (b.x-a.x)/(b.y-a.y)
                spans.append(P(a.x+(low-a.y)*slope,a.x+(high-a.y)*slope))
            }
            var cuts: [Float] = [0,1]
            for i in spans.indices {
                for j in 0..<i {
                    let delta = spans[i]-spans[j]
                    if delta.x*delta.y < 0 { cuts.append(delta.x/(delta.x-delta.y)) }
                }
            }
            cuts.sort()
            for (t,u) in zip(cuts,cuts.dropFirst()) where u > t {
                let mid = (t+u)/2
                func x(_ span: P, _ at: Float) -> Float { span.x + at*(span.y-span.x) }
                spans.sort { x($0,mid) < x($1,mid) }
                let y0 = low+t*(high-low), y1 = low+u*(high-low)
                for i in stride(from: 1, to: spans.count, by: 2) {
                    let l = spans[i-1], r = spans[i]
                    items.append(Quad(ab: V(x(l,t),y0,x(r,t),y0), cd: V(x(r,u),y1,x(l,u),y1),
                                      ink: ink, clip: clip, parameters: params))
                }
            }
        }
    }

    private mutating func rect(_ a: P, _ size: P, _ ink: V, _ parameters: V) {
        items.append(Quad(ab: vec(a,a+P(size.x,0)), cd: vec(a+size,a+P(0,size.y)),
                          ink: ink, clip: clip, parameters: parameters))
    }

    private struct StrokeEnd {
        var normal = P.zero
        var length: Float = 0
    }

    private mutating func line(_ a: P, _ b: P, _ width: Float, _ ink: V) {
        var isolated = StrokeEnd()
        strokeSegment(a,b,width,ink,&isolated)
    }

    // Intersect adjacent offset lines once and use the exact same two
    // vertices on both quads, including the antialias fringe. Extending
    // segments over each other would darken translucent strokes.
    private mutating func strokeSegment(_ a: P, _ b: P, _ width: Float, _ ink: V, _ previous: inout StrokeEnd) {
        let delta = b-a
        let length = hypot(delta.x,delta.y)
        guard length > 0.0001 else { return }
        let unit = P(-delta.y,delta.x) / length
        let extent = width/2 + pixel
        let normal = unit * extent
        var start = normal
        if previous.length > 0 {
            let n = previous.normal
            let cosine = n.x*unit.x + n.y*unit.y
            // Limit miters at reversals and prevent short edges folding over.
            if cosine >= 0 {
                let miter = (unit+n) * (extent / (1+cosine))
                let reach = abs(miter.x*unit.y - miter.y*unit.x)
                if reach < min(length,previous.length)*0.5 {
                    start = miter
                    let i = items.count-1
                    items[i].ab.z = a.x-start.x
                    items[i].ab.w = a.y-start.y
                    items[i].cd.x = a.x+start.x
                    items[i].cd.y = a.y+start.y
                }
            }
        }
        items.append(Quad(ab: vec(a-start,b-normal), cd: vec(b+normal,a+start),
                          ink: ink, clip: clip, parameters: V(0,width/2,pixel,0)))
        previous = StrokeEnd(normal: unit, length: length)
    }
}

// The shader consumes exactly five float4s per instance. Runtime compilation
// avoids requiring an offline Metal toolchain on the development Mac.
private let shader = """
#include <metal_stdlib>
using namespace metal;
struct Quad { float4 ab, cd, ink, clip, parameters; };
struct Out {
    float4 position [[position]];
    float2 uv;
    float2 logical;
    float4 ink [[flat]];
    float4 bounds [[flat]];
    float4 params [[flat]];
};
vertex Out geometryVertex(uint id [[vertex_id]], uint instance [[instance_id]],
                    device const Quad *items [[buffer(0)]], constant float2 &size [[buffer(1)]]) {
    Quad q = items[instance];
    float2 p = id == 0 ? q.ab.xy : id == 1 ? q.ab.zw : id == 2 ? q.cd.xy : q.cd.zw;
    Out result;
    result.position = float4((p / size) * float2(2,-2) + float2(-1,1), 0, 1);
    result.uv = float2((id == 1 || id == 2) ? 1.0 : 0.0, id >= 2 ? 1.0 : 0.0);
    result.logical = p;
    result.ink = q.ink;
    result.bounds = q.clip;
    result.params = q.parameters;
    return result;
}
fragment float4 geometryFragment(Out v [[stage_in]], texture2d<float> background [[texture(0)]],
                          texture2d<float> labels [[texture(1)]]) {
    constexpr sampler smp(coord::normalized, address::clamp_to_edge, filter::linear);
    if (any(v.logical < v.bounds.xy) || any(v.logical >= v.bounds.zw)) discard_fragment();
    float4 p = v.params;
    float4 ink = v.ink;
    if (p.x == 6.0) {
        float2 q = abs(v.uv - 0.5) * ink.xy - 0.5 * ink.xy + ink.z;
        if (length(max(q, float2(0.0))) > ink.z) discard_fragment();
        return background.sample(smp,v.logical / p.yz);
    }
    if (p.x == 4.0) return background.sample(smp,v.uv);
    if (p.x == 0.0) {
        float distance = abs(v.uv.y * 2.0 - 1.0) * (p.y + p.z);
        ink.a *= saturate(0.5 + (p.y - distance) / p.z);
    } else if (p.x == 1.0) {
        float distance = length(v.uv * 2.0 - 1.0) * (p.y + p.w);
        if (p.z > 0.0) ink.rgb = mix(ink.rgb, float3(1.0), saturate(0.5 + (distance - p.y + p.z) / p.w));
        ink.a *= saturate(0.5 + (p.y - distance) / p.w);
    } else if (p.x == 5.0) {
        ink.a = mix(ink.a,p.w,saturate((v.logical.y-p.y)/p.z));
    } else if (p.x == 3.0) {
        ink.a *= labels.sample(smp, p.yz + v.uv * float2(p.w, 54.0 / float(labels.get_height()))).r;
    }
    return ink;
}
"""

final class MetalGeometry: @unchecked Sendable {
    let atlas: LabelAtlas
    let queue: MetalQueue
    let pipeline: MTLRenderPipelineState
    let indices: MTLBuffer
    let labels: MTLTexture
    private var available: [MTLBuffer] = []
    private let lock = NSLock()

    init?(queue: MetalQueue, atlas: LabelAtlas, log: (String) -> Void = { _ in }) {
        self.atlas = atlas
        self.queue = queue
        guard MemoryLayout<Quad>.stride == 80 else { return nil }
        do {
            let library = try queue.device.makeLibrary(source: shader, options: nil)
            let descriptor = MTLRenderPipelineDescriptor()
            descriptor.vertexFunction = library.makeFunction(name: "geometryVertex")
            descriptor.fragmentFunction = library.makeFunction(name: "geometryFragment")
            let target = descriptor.colorAttachments[0]!
            target.pixelFormat = .bgra8Unorm
            target.isBlendingEnabled = true
            target.sourceRGBBlendFactor = .sourceAlpha
            target.destinationRGBBlendFactor = .oneMinusSourceAlpha
            target.sourceAlphaBlendFactor = .one
            target.destinationAlphaBlendFactor = .oneMinusSourceAlpha
            pipeline = try queue.renderPipeline(descriptor)
        } catch {
            log("geometry pipeline unavailable: \(error)")
            return nil
        }
        let order: [UInt16] = [0,1,2,0,2,3]
        guard let index = queue.buffer(bytes: 12, storage: .shared),
              let texture = Self.labelAtlas(queue, atlas, log) else { return nil }
        order.withUnsafeBytes { index.contents().copyMemory(from: $0.baseAddress!, byteCount: $0.count) }
        indices = index
        labels = texture
        log("indexed Metal geometry ready")
    }

    private static func labelAtlas(_ queue: MetalQueue, _ atlas: LabelAtlas, _ log: (String) -> Void) -> MTLTexture? {
        guard let ctx = atlas.rasterize(), let bytes = ctx.data else {
            log("label atlas unavailable")
            return nil
        }
        let w = ctx.width, h = ctx.height
        log("label atlas \(w)x\(h), \(atlas.labels.count) entries")
        let desc = MTLTextureDescriptor.texture2DDescriptor(pixelFormat: .r8Unorm, width: w, height: h, mipmapped: false)
        desc.storageMode = .shared
        desc.usage = .shaderRead
        guard let texture = queue.texture(desc) else { return nil }
        texture.replace(region: MTLRegionMake2D(0,0,w,h), mipmapLevel: 0, withBytes: bytes, bytesPerRow: ctx.bytesPerRow)
        return texture
    }

    // Called by the sole scene producer. Background textures are immutable
    // after creation, including while the next orientation is being prepared.
    func prepare(_ shapes: [Shape], base: GeometryBackdrop) -> MetalFrame? {
        let ctx = base.context
        guard ctx.bitsPerPixel == 32, ctx.bitsPerComponent == 8,
              ctx.bitmapInfo.contains(.byteOrder32Little), ctx.alphaInfo == .premultipliedFirst,
              ctx.width <= 4096, ctx.height <= 4096,
              base.width > 0, base.height > 0, base.scale > 0 else { return nil }
        if base.backgroundTexture?.device.registryID != queue.device.registryID {
            ctx.flush()
            let desc = MTLTextureDescriptor.texture2DDescriptor(pixelFormat: .bgra8Unorm, width: ctx.width,
                                                                height: ctx.height, mipmapped: false)
            desc.storageMode = .shared
            desc.usage = .shaderRead
            guard let texture = queue.texture(desc), let bytes = ctx.data else { return nil }
            texture.replace(region: MTLRegionMake2D(0,0,ctx.width,ctx.height), mipmapLevel: 0,
                            withBytes: bytes, bytesPerRow: ctx.bytesPerRow)
            base.backgroundTexture = texture
        }
        guard let background = base.backgroundTexture else { return nil }
        let items = GeometryBatch(width: Double(base.width), height: Double(base.height),
                                  scale: base.scale, atlas: atlas, shapes: shapes).items
        lock.lock()
        let recycled = available.popLast()
        lock.unlock()
        let length = items.count * MemoryLayout<Quad>.stride
        guard let buffer = (recycled?.length ?? 0) >= length ? recycled : queue.buffer(bytes: max(length, 65536), storage: .shared)
        else { return nil }
        items.withUnsafeBytes { buffer.contents().copyMemory(from: $0.baseAddress!, byteCount: length) }
        return MetalFrame(renderer: self, background: background, buffer: buffer, count: items.count,
                          size: P(Float(base.width),Float(base.height)))
    }

    func recycle(_ buffer: MTLBuffer) {
        lock.lock()
        if available.count < 3 { available.append(buffer) }
        lock.unlock()
    }
}

// The command completion captures the frame. Its buffer is returned to the
// pool only after the last host and GPU reference has been retired.
final class MetalFrame: @unchecked Sendable {
    let renderer: MetalGeometry
    let background: MTLTexture
    let buffer: MTLBuffer
    let count: Int
    let size: SIMD2<Float>
    init(renderer: MetalGeometry, background: MTLTexture, buffer: MTLBuffer, count: Int, size: SIMD2<Float>) {
        self.renderer = renderer; self.background = background; self.buffer = buffer
        self.count = count; self.size = size
    }
    deinit { renderer.recycle(buffer) }

    func encode(_ batch: MetalBatch, target: MTLTexture) -> Bool {
        guard target.device.registryID == renderer.queue.device.registryID,
              target.textureType == .type2D, target.sampleCount == 1,
              target.usage.isEmpty || target.usage.contains(.renderTarget),
              target.pixelFormat == .bgra8Unorm, target.width == background.width,
              target.height == background.height else { return false }
        let pass = MTLRenderPassDescriptor()
        pass.colorAttachments[0].texture = target
        pass.colorAttachments[0].loadAction = .dontCare
        pass.colorAttachments[0].storeAction = .store
        return batch.render(pass) { e in
            var dimensions = size
            e.setRenderPipelineState(renderer.pipeline)
            e.setVertexBuffer(buffer, offset: 0, index: 0)
            e.setVertexBytes(&dimensions, length: MemoryLayout<SIMD2<Float>>.stride, index: 1)
            e.setFragmentTexture(background, index: 0)
            e.setFragmentTexture(renderer.labels, index: 1)
            e.drawIndexedPrimitives(type: .triangle, indexCount: 6, indexType: .uint16,
                                    indexBuffer: renderer.indices, indexBufferOffset: 0, instanceCount: count)
            return true
        }
    }

    // Keep the instance buffer out of the pool until offscreen work completes.
    func render(to target: MTLTexture,
                completion: @escaping @Sendable (MTLCommandBufferStatus, Error?) -> Void) -> MetalQueue.Admission {
        renderer.queue.submit(encode: { self.encode($0, target: target) },
                              completion: { [self] status, error in
            withExtendedLifetime(self) { completion(status, error) }
        })
    }

    func present(_ drawable: CAMetalDrawable,
                 completion: @escaping @Sendable (MTLCommandBufferStatus, Error?) -> Void) -> MetalQueue.Admission {
        renderer.queue.submit(present: drawable, encode: { self.encode($0, target: drawable.texture) },
                              completion: { [self] status, error in
            withExtendedLifetime(self) { completion(status, error) }
        })
    }
}
