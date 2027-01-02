# Linux x86-64 environment

[Environment.clef](Environment.clef) owns the Linux ABI, libc process lifecycle,
declared service surfaces and software numeric choices. It references shared
[x86-64 architecture facts](../../../Hardware/Silicon/CPU/x86_64/README.md).
Pointer width remains an ABI declaration here; it does not determine an MMIO
transaction width.

The [environment metadata package](Platform.Environment.fidproj)
owns Console and Environment sources once. Console's line capacity remains an
explicit library API constraint. The [binding package](Platform.fidproj)
adds runtime helpers and APIs without selecting an application memory budget.

Applications select the [default Linux profile](../../../Profiles/Linux_x86_64_Default/README.md)
or another implemented profile. The
[compiler surface](Platform.CompilerSurface.fidproj) is a lightweight
selector of the same default profile description, with its metadata dependencies
and Console but without the rest of the binding tree.

Linux OS substrate bindings (Storage, Net, Sync, Http, Libc, Pthread, SQLite) remain in this environment.
Scheduling braids and the target-transparent Ariel contract live in `FidelityFramework/Scheduling` (and `Clef.Core.Ariel`), bound automatically by `[platform]` in `.fidproj`.
Display, windowing, and compositor hosts (`Wayland`, `GBM`, `GTK3/WebKit`, `Terminal`) live in `FidelityFramework/UI/src/Hosts/`, and SVG rasterization lives in `FidelityFramework/Image`.
[ROCm](ROCm/README.md) and [XRT](XRT/README.md) are CPU-hosted library integrations;
their presence does not create a GPU/NPU compilation target.
