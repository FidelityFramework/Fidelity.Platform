# Fidelity.Platform Agent Instructions

Authoritative specifications, platform package ownership rules, MMIO/device-grant contracts, and Rocq proofs live in `../clef-lang-spec/`:

- **Workspace instructions**: [../AGENTS.md](../AGENTS.md)
- **Platform descriptor, bindings, and package ownership**: [../clef-lang-spec/spec/platform-bindings.md](../clef-lang-spec/spec/platform-bindings.md)
- **Platform predicates and device access**: [../clef-lang-spec/spec/platform-predicates.md](../clef-lang-spec/spec/platform-predicates.md)
- **Memory regions and access kinds**: [../clef-lang-spec/spec/memory-regions.md](../clef-lang-spec/spec/memory-regions.md), [../clef-lang-spec/spec/access-kinds.md](../clef-lang-spec/spec/access-kinds.md)
- **Scheduler contract (Ariel)**: [../clef-lang-spec/spec/scheduler-contract.md](../clef-lang-spec/spec/scheduler-contract.md)
- **FFI and BAREWire contracts**: [../clef-lang-spec/spec/ffi-boundary.md](../clef-lang-spec/spec/ffi-boundary.md), [../clef-lang-spec/spec/barewire-representation.md](../clef-lang-spec/spec/barewire-representation.md)

Do not add standalone specification documents, status snapshots, or generator reports to this repository. Keep hardware-specific pinouts, schematics, and vendor provenance files beside their owning `Hardware/` packages, and update `../clef-lang-spec/` for any normative rule changes.
