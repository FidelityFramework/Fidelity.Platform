import Metal

// Keep policy with the caller. Device selection can also be explicit, e.g.
// when a window or an existing texture already dictates the device.
public struct MetalRequirements {
    public var family: MTLGPUFamily?
    public var minimumBufferLength: Int
    public var requiresUnifiedMemory: Bool

    public init(family: MTLGPUFamily? = nil, minimumBufferLength: Int = 0,
                requiresUnifiedMemory: Bool = false) {
        self.family = family
        self.minimumBufferLength = minimumBufferLength
        self.requiresUnifiedMemory = requiresUnifiedMemory
    }

    public func accepts(_ device: MTLDevice) -> Bool {
        guard minimumBufferLength >= 0, minimumBufferLength <= device.maxBufferLength,
              !requiresUnifiedMemory || device.hasUnifiedMemory else { return false }
        return family.map(device.supportsFamily) ?? true
    }
}

extension MetalQueue {
    public static func select(_ requirements: MetalRequirements = MetalRequirements(),
                              maxInFlight: Int = 2) -> MetalQueue? {
        var devices = [MTLDevice]()
        if let device = MTLCreateSystemDefaultDevice() { devices.append(device) }
        #if os(macOS)
        for device in MTLCopyAllDevices() where !devices.contains(where: { $0.registryID == device.registryID }) {
            devices.append(device)
        }
        #endif
        for device in devices where requirements.accepts(device) {
            if let queue = MetalQueue(device: device, maxInFlight: maxInFlight) { return queue }
        }
        return nil
    }
}

@_cdecl("fidelityMetalFamily")
public func supportsFamily(_ object: AnyObject, _ family: Int32) -> Int32 {
    guard let device = object as? MTLDevice, family > 0,
          let requested = MTLGPUFamily(rawValue: Int(family)) else { return 0 }
    return device.supportsFamily(requested) ? 1 : 0
}

@_cdecl("fidelityMetalBufferLimit")
public func bufferLimit(_ object: AnyObject) -> Int64 {
    guard let device = object as? MTLDevice else { return 0 }
    return Int64(device.maxBufferLength)
}

@_cdecl("fidelityMetalUnified")
public func unifiedMemory(_ object: AnyObject) -> Int32 {
    (object as? MTLDevice)?.hasUnifiedMemory == true ? 1 : 0
}
