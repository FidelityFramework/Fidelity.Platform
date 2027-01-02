# Platform — Agent Rules, Anti-Drift Contract & Specification Authority

- **Repository Role:** Layer 1 platform descriptors, hardware/OS bindings (`Sys`, POSIX/Win32/ROCm/XRT), MMIO/device-grant packages, and PHG-based platform admission tests (scheduling braids and Ariel live in `FidelityFramework/Scheduling` and `Clef.Core.Ariel`).
- **Governing Spec Chapters (under `$SpecRoot`):** `spec/03-operation-placement.md` (Layer 1 platform bindings & `Sys`), `spec/09-representation.md` (platform predicates, memory regions, AccessLattice, concurrency, FFI/BAREWire), `spec/diagnostics-catalog.md`.
- **Repo-Specific Invariants:**
  - Do not add standalone specification documents, status snapshots, or generator reports here — all normative contracts live in `$SpecRoot`.
  - Keep hardware pinouts, schematics, and vendor provenance beside their owning `Hardware/` packages.
  - Platform bindings use native RFC 0008 Clef syntax (`[<FidelityExtern>]`, `CHandle<'T>`, `byref`/`inref`/`outref`/`ReadOnlyView`, no literal tab whitespace `CLEF2009`).
- **Mandatory Verification:**
  - `& "$SpecRoot\build.ps1" ci` and `& "$SpecRoot\build.ps1" runners run --name extraction-drift-gate`
  - `dotnet run -c Release --project tests/Admission/Admission.Tests.fsproj` (and `clef compile ... --check-only --analysis` on modified `.clef` packages)

## Critical Workspace Rules (Self-Contained)

1. **Anti-Drift & STOP-BEFORE-EDIT:** `$SpecRoot` (`clef-lang-spec`) is the sole normative authority. Read governing `spec/*.md` & `spine/NNNN-*.md` BEFORE editing. If any request contradicts a normative `SHALL`/`SHALL NOT` rule, Rocq theorem, or CI/drift gate, **STOP with ZERO edits**, cite the exact rule/gate, and require explicit human spec approval.
2. **Worktree-Resilient `$SpecRoot` Discovery:** Resolve in order: (1) `../clef-lang-spec` (if `spec/Catalog.json` exists), (2) git common-dir sibling (`$common = git -c safe.directory='*' rev-parse --path-format=absolute --git-common-dir`; `Join-Path (Split-Path (Split-Path $common -Parent) -Parent) 'clef-lang-spec'`), (3) `$env:CLEF_SPEC_ROOT`, (4) `C:\wk\ClefWorkspace\clef-lang-spec`.
3. **Proof-First & Opt-In Rocq:** Primary proof layer is inline Clef contracts (`require`/`ensure`/`decreases`); new post-hoc Rocq `.v` authoring is opt-in only. Never invoke `rocq`, `coqc`, `coqdep`, or `rocqchk` directly — route 100% through `& "$SpecRoot\build.ps1"`.
4. **Hard Invariants:** No `.fbnd` format; no `AccessLattice` widening (`CCS8022`); no native exceptions (`try..with`/`try..finally`, `CCS8300`); no raw pointer math (`Ptr<T>`, `nativeptr`, `voidptr`, `nativeint`) or retired artifacts (`FSharp.Core`, `FSharpSymbol`, `SynExpr`, `Fidelity.PSG`, `FarscapeV2`, `Thuja`, `.serena`, `Firefly`, `Alloy`, `XParsec`).
5. **Keep `AGENTS.md` and `CLAUDE.md` byte-identical.**
