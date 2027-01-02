# Platform

Platform declarations, hardware descriptions, execution environments, protocols, and workload profiles for the Fidelity framework.

[Wiki](https://forge.brdpt.dev/FidelityFramework/Platform/wiki/Home) | [Canonical Spec](https://forge.brdpt.dev/FidelityFramework/Platform/wiki/CANONICAL_PLATFORM_SPEC) | [Composition](https://forge.brdpt.dev/FidelityFramework/Platform/wiki/PLATFORM_COMPOSITION) | [Display Model](https://forge.brdpt.dev/FidelityFramework/Platform/wiki/DISPLAY_MODEL) | [Issues](https://forge.brdpt.dev/FidelityFramework/Platform/issues) | [Milestones](https://forge.brdpt.dev/FidelityFramework/Platform/milestones)

Normative specifications for `PlatformDescriptor`, package ownership and selection, MMIO/device-access predicates, and scoped callbacks live in [clef-lang-spec](https://forge.brdpt.dev/FidelityFramework/clef-lang-spec/src/branch/main/spec/platform-bindings.md).

## Layout

- `Contracts/` — shared viewport geometry, MMIO, admission-evidence, and BAREWire-backed handoff contracts
- `AbstractMachines/` — cBPF/eBPF instruction descriptions
- `Hardware/Silicon/` — architecture, part, and package facts
- `Hardware/Products/` — board/product wiring, component selection, and vendor hardware reference packs
- `Hardware/VirtualMachines/` — guest-machine descriptions
- `Environments/` — target ABIs, runtime services, native bindings, and admission contracts
- `Protocols/` — protocol layouts and transports (`WebSocket`, `Virtio`, `Radio`)
- `Profiles/` — deployable `[platform] description` selections and reference catalogues

## Selecting a Platform

Applications select a profile through their `platform` dependency in `.fidproj`:

```toml
[dependencies]
platform = { path = "../../../../Platform/Profiles/EK_RA6M5_HelloBlinky/Platform.fidproj" }
```

## Reference Checks

The [admission test harness](tests/Admission/Admission.Tests.fsproj) uses F# and .NET to check platform declarations. The command below runs that harness. Native Clef applications select their platform through the project manifest above.

```sh
dotnet run --project tests/Admission/Admission.Tests.fsproj
```
