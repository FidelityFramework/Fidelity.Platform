import Metal
import QuartzCore

// Upload one complete BGRA surface. Keep the producer's resource immutable
// until completion. Other renderers can instead encode straight to the drawable.
public typealias MetalUpload = @convention(c) (AnyObject, AnyObject, AnyObject, Int64) -> Int64

public struct MetalPixels {
    public let buffer: MTLBuffer
    public let width: Int
    public let height: Int
    public let stride: Int

    public init?(queue: MetalQueue, width: Int, height: Int, stride: Int) {
        guard width > 0, height > 0, stride > 0, stride % 256 == 0, width <= stride / 4,
              height <= queue.device.maxBufferLength / stride,
              let buffer = queue.buffer(bytes: stride * height, storage: .shared) else { return nil }
        self.buffer = buffer
        self.width = width
        self.height = height
        self.stride = stride
    }

    public func present(on queue: MetalQueue, drawable: CAMetalDrawable, upload: MetalUpload,
                        completion: @escaping @Sendable (MTLCommandBufferStatus, Error?) -> Void) -> MetalQueue.Admission {
        let target = drawable.texture
        guard queue.device === buffer.device, target.device === buffer.device,
              !target.isFramebufferOnly, target.pixelFormat == .bgra8Unorm,
              target.width == width, target.height == height else { return .failed }
        return queue.submit(present: drawable, encode: { batch in
            batch.blit { encoder in
                upload(encoder, buffer, target, Int64(stride)) == 1
            }
        }, completion: completion)
    }
}
