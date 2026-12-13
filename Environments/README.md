# Execution environments

Environment packages own ABI, startup, runtime services and native bindings.
They reference shared architecture facts. A profile selects a complete execution
target and any product-specific resources and workload budgets.

Implemented selections include Linux x86_64 bindings and the Cortex-M33
freestanding facts used by HelloBlinky. Freestanding x86_64 currently supplies
execution facts for a synthetic compiler-validation profile, without guest boot
or runtime mapping support. Linux and Windows now have eBPF reference contracts;
macOS has classic BPF and Metal reference contracts. These do not establish
native Windows/macOS targets. Android and iOS provide initial AArch64 window adapters sharing
[logical viewport geometry](../Contracts/Viewport.clef).

Instruction-host contracts live directly under their OS when independent of a
native ABI. Native bindings remain architecture-specific. See
[admission and accelerator handoffs](../docs/ADMISSION_AND_SIDECARS.md).

Packaging and deployment are driven by Composer. An OCI image or application
bundle does not by itself establish a hardware or runtime contract.

## Apple graphics on AArch64

[Core Graphics](Apple/aarch64/CoreGraphics/Fidelity.Platform.fidproj) and
[Metal](Apple/aarch64/Metal/Fidelity.Platform.fidproj) are shared by Apple
hosts. Neither package selects an OS, SDK, application lifecycle or device.
The macOS Metal reference contract and synthetic FPGA profile remain separate.

Use a package dependency for the Clef declarations. Link CoreGraphics for
the borrowed CGContext API. For Metal, compile the Swift files beside
`Encoders.clef` into the host and link Metal, Foundation and QuartzCore.
The adapters expose Objective-C protocol methods through scalar and opaque
handle calls. The host owns ARC resources. Clef borrows device, pipeline,
buffer, texture and encoder handles only during the supplying host scope.

* Select a queue using `MetalQueue.select` with optional device requirements
  or initialize it with a specific device. Check individual GPU families
  and buffer limits at runtime. A family query alone cannot establish
  support for every format, feature or shader.
* Supply a library function for compute or a render pipeline descriptor
  for graphics. Cache pipeline state per device. Validate buffer layouts,
  binding indices, usage flags and argument alignment against the shader.
* Encode ordered blit, render or compute passes through `submit`. An
  encoder is borrowed until its closure returns. Propagate a rejected
  operation by returning false. Only committed batches get a completion.
  Treat busy as backpressure. Keep resources immutable during GPU use and
  wait for successful completion before consuming results or recycling them.
* `MetalPixels` is an optional BGRA8 upload path for CPU rasterizers. It
  requires a matching writable drawable, a padded stride and a synchronous
  upload callback. Direct rendering and headless compute need no such surface.

The host uses the established command-buffer API. Metal 4 feature detection
does not select Metal 4 command allocators. The queue leaves shader selection and deployment policy to its caller.

### Optional Apple geometry renderer

Compile [Geometry](Apple/aarch64/Metal/Geometry) alongside the Metal host
sources and link CoreGraphics and CoreText for Fidelity.UI.Geometry streams.
The base Metal queue can be built independently.

1. Create a `LabelAtlas` with the application's fixed labels and pass it to
   `MetalGeometry(queue:atlas:log:)`. The renderer compiles its shader at
   initialization. A failed initializer leaves Core Graphics available.
2. Use that same atlas for `Shape.decode` on a trusted, bounded Clef stream
   while it is borrowed. Keep one producer per backdrop. Replace the
   `GeometryBackdrop` when layout or static content changes. Its context
   must contain an immutable premultiplied BGRA8 bitmap with top-left origin.
3. Call `prepare` on the decoded shapes and backdrop. Use `present` for a
   drawable or `render(to:completion:)` for an offscreen BGRA8 render target.
   Both keep frame resources alive until command completion. Check admission
   before waiting. A caller encoding its own batch must retain the frame
   through completion.
4. If the renderer or frame is unavailable, `GeometryBackdrop.draw` can
   rasterize into a second bitmap with matching dimensions, stride and scale.

The renderer caps its label texture at 2048 pixels per axis and background
textures at 4096. These are conservative renderer policies. The application
owns invalidation, scheduling, logging and fallback decisions.
