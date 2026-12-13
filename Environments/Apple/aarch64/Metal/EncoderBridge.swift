import Metal

// Borrowed objects are valid only within the matching MetalBatch closure.
// ARC retains the resources referenced by a normal command buffer through completion.
@_cdecl("fidelityMetalCopy")
public func copyBuffer(_ encoder: AnyObject, _ source: AnyObject, _ from: Int64,
                       _ destination: AnyObject, _ to: Int64, _ length: Int64) -> Int32 {
    guard let e = encoder as? MTLBlitCommandEncoder, let a = source as? MTLBuffer,
          let b = destination as? MTLBuffer, a.device === e.device, b.device === e.device,
          from >= 0, to >= 0, length > 0, length <= a.length, length <= b.length,
          from <= Int64(a.length) - length, to <= Int64(b.length) - length,
          (from | to | length) & 3 == 0, a !== b || abs(from - to) >= length else { return 0 }
    e.copy(from: a, sourceOffset: Int(from), to: b, destinationOffset: Int(to), size: Int(length))
    return 1
}

@_cdecl("fidelityMetalBindBuffer")
public func bindBuffer(_ encoder: AnyObject, _ stage: Int32, _ buffer: AnyObject,
                       _ offset: Int64, _ index: Int32) -> Int32 {
    guard let b = buffer as? MTLBuffer, offset >= 0, offset < b.length,
          index >= 0, index < 31, offset & 3 == 0 else { return 0 }
    if stage == 0, let e = encoder as? MTLComputeCommandEncoder, b.device === e.device {
        e.setBuffer(b, offset: Int(offset), index: Int(index))
    } else if let e = encoder as? MTLRenderCommandEncoder, b.device === e.device {
        switch stage {
        case 1: e.setVertexBuffer(b, offset: Int(offset), index: Int(index))
        case 2: e.setFragmentBuffer(b, offset: Int(offset), index: Int(index))
        default: return 0
        }
    } else { return 0 }
    return 1
}

@_cdecl("fidelityMetalDispatch")
public func dispatch(_ encoder: AnyObject, _ pipeline: AnyObject,
                     _ x: Int32, _ y: Int32, _ z: Int32,
                     _ tx: Int32, _ ty: Int32, _ tz: Int32) -> Int32 {
    guard let e = encoder as? MTLComputeCommandEncoder, let pipeline = pipeline as? MTLComputePipelineState,
          pipeline.device === e.device, min(x,y,z,tx,ty,tz) > 0 else { return 0 }
    let limit = e.device.maxThreadsPerThreadgroup
    guard tx <= limit.width, ty <= limit.height, tz <= limit.depth,
          Int(tx) * Int(ty) * Int(tz) <= pipeline.maxTotalThreadsPerThreadgroup else { return 0 }
    e.setComputePipelineState(pipeline)
    e.dispatchThreadgroups(MTLSize(width: Int(x), height: Int(y), depth: Int(z)),
                          threadsPerThreadgroup: MTLSize(width: Int(tx), height: Int(ty), depth: Int(tz)))
    return 1
}

@_cdecl("fidelityMetalDraw")
public func draw(_ encoder: AnyObject, _ pipeline: AnyObject, _ primitive: Int32,
                 _ first: Int32, _ count: Int32, _ instances: Int32) -> Int32 {
    guard let e = encoder as? MTLRenderCommandEncoder, let p = pipeline as? MTLRenderPipelineState,
          p.device === e.device, first >= 0, count > 0, instances > 0,
          primitive >= 0, let type = MTLPrimitiveType(rawValue: UInt(primitive)) else { return 0 }
    e.setRenderPipelineState(p)
    e.drawPrimitives(type: type, vertexStart: Int(first), vertexCount: Int(count), instanceCount: Int(instances))
    return 1
}

@_cdecl("fidelityMetalUploadBGRA")
public func uploadBGRA(_ encoder: AnyObject, _ source: AnyObject, _ target: AnyObject, _ stride: Int64) -> Int32 {
    guard let e = encoder as? MTLBlitCommandEncoder, let buffer = source as? MTLBuffer,
          let texture = target as? MTLTexture, texture.device === e.device, buffer.device === e.device,
          !texture.isFramebufferOnly, texture.textureType == .type2D, texture.pixelFormat == .bgra8Unorm,
          stride > 0, stride % 256 == 0, texture.width <= stride / 4,
          texture.height <= Int64(buffer.length) / stride else { return 0 }
    e.copy(from: buffer, sourceOffset: 0, sourceBytesPerRow: Int(stride),
           sourceBytesPerImage: Int(stride) * texture.height,
           sourceSize: MTLSize(width: texture.width, height: texture.height, depth: 1),
           to: texture, destinationSlice: 0, destinationLevel: 0,
           destinationOrigin: MTLOrigin(x: 0, y: 0, z: 0))
    return 1
}
