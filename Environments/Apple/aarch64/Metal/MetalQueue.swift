import Foundation
import Metal

// One queue per device. A slot is returned on failure before commit or
// on GPU completion. Use a separate admission budget for resource bytes.
public final class MetalQueue {
    public let device: MTLDevice
    private let queue: MTLCommandQueue
    private let slots: DispatchSemaphore

    public init?(device: MTLDevice, maxInFlight: Int) {
        guard maxInFlight > 0, let queue = device.makeCommandQueue() else { return nil }
        self.device = device
        self.queue = queue
        slots = DispatchSemaphore(value: maxInFlight)
    }

    public func buffer(bytes: Int, storage: MTLStorageMode) -> MTLBuffer? {
        guard bytes > 0, bytes <= device.maxBufferLength,
              storage == .shared || storage == .private else { return nil }
        return device.makeBuffer(length: bytes, options: storage == .shared ? .storageModeShared : .storageModePrivate)
    }

    public func texture(_ descriptor: MTLTextureDescriptor) -> MTLTexture? {
        device.makeTexture(descriptor: descriptor)
    }

    public func computePipeline(_ kernel: MTLFunction) throws -> MTLComputePipelineState {
        try device.makeComputePipelineState(function: kernel)
    }

    public func renderPipeline(_ descriptor: MTLRenderPipelineDescriptor) throws -> MTLRenderPipelineState {
        try device.makeRenderPipelineState(descriptor: descriptor)
    }

    public enum Admission { case busy, failed, committed }

    // Encode synchronously. False discards the whole batch. Completion runs
    // on Metal's callback thread, only for committed work.
    public func submit(present: MTLDrawable? = nil, encode: (MetalBatch) -> Bool,
                       completion: @escaping @Sendable (MTLCommandBufferStatus, Error?) -> Void) -> Admission {
        guard slots.wait(timeout: .now()) == .success else { return .busy }
        guard let commands = queue.makeCommandBuffer() else { slots.signal(); return .failed }
        let batch = MetalBatch(commands)
        let accepted = encode(batch)
        batch.finish()
        guard accepted else { slots.signal(); return .failed }
        if let present { commands.present(present) }
        commands.addCompletedHandler { [slots] buffer in
            slots.signal()
            completion(buffer.status, buffer.error)
        }
        commands.commit()
        return .committed
    }
}

// Only one encoder may be open at once. The caller must stay on the
// submission thread and must not retain an encoder beyond its closure.
public final class MetalBatch {
    private var commands: MTLCommandBuffer?
    private var encoding = false
    fileprivate init(_ commands: MTLCommandBuffer) { self.commands = commands }
    fileprivate func finish() { commands = nil }

    private func use<E: MTLCommandEncoder>(_ create: (MTLCommandBuffer) -> E?,
                                            _ body: (E) -> Bool) -> Bool {
        guard !encoding, let commands, let encoder = create(commands) else { return false }
        encoding = true
        defer { encoder.endEncoding(); encoding = false }
        return body(encoder)
    }

    public func blit(_ body: (MTLBlitCommandEncoder) -> Bool) -> Bool {
        use({ $0.makeBlitCommandEncoder() }, body)
    }

    public func compute(_ body: (MTLComputeCommandEncoder) -> Bool) -> Bool {
        use({ $0.makeComputeCommandEncoder() }, body)
    }

    public func render(_ pass: MTLRenderPassDescriptor, _ body: (MTLRenderCommandEncoder) -> Bool) -> Bool {
        use({ $0.makeRenderCommandEncoder(descriptor: pass) }, body)
    }
}
