module AdmissionReferenceTests

open System
open System.Diagnostics
open System.IO
open BAREWire.Hardware
open BAREWire.Descriptors
open BAREWire.Platform
open Fidelity.Platform.Contracts.Admission
open Fidelity.Platform.Profiles.BPF_Reference
open Fidelity.Platform.Profiles.AppleSilicon_Metal_FPGA_Reference
open PhgPlatformReader

[<Literal>]
let ExpectedSharedSpaceCapacityBytes : int64 = 65536L

[<Literal>]
let ExpectedSharedPageAlignmentBytes : int = 4096

[<Literal>]
let ExpectedSharedPageGranularityBytes : int = 4096

[<Literal>]
let ExpectedSharedBufferCapacityBytes : int64 = 4096L

[<Literal>]
let ExpectedTileElementCount : int = 128

[<Literal>]
let ExpectedTileElementSizeBytes : int = 32

[<Literal>]
let ExpectedTileAlignmentBytes : int = 8

[<Literal>]
let ExpectedTileFieldCount : int = 4

[<Literal>]
let InvalidOverAlignedStructAlignmentBytes : int = 64

[<Literal>]
let ExpectedSharedPlacementCount : int = 3

[<Literal>]
let ExpectedSharedSpaceDescriptorCount : int = 3

[<Literal>]
let ExpectedSharedStructDescriptorCount : int = 3

[<Literal>]
let ExpectedInlinedPlacementStructDescriptorCount : int = 6

[<Literal>]
let ExpectedSharedViewDescriptorCount : int = 3

[<Literal>]
let ExpectedSharedRegionDescriptorCount : int = 3

[<Literal>]
let ExpectedSharedObligationsCount : int = 15

[<Literal>]
let ExpectedSingleObligationCount : int = 1

[<Literal>]
let OverlappingPlacementOffsetBytes : int64 = 2048L

let require condition message = if not condition then failwith message
let tests = ResizeArray<string * (unit -> unit)>()
let test name body = tests.Add(name, body)
let has standing subject findings =
    findings |> Array.exists (fun (item: Finding) -> item.Standing = standing && item.Subject = subject)

// Deliberately synthetic data: none of these labels is deployment evidence.
let limit: Budget = {
    Metric = "stack"; Unit = "bytes"; Scope = "combined-call-chain"
    Maximum = Some 512; Source = "synthetic fixture policy"
}
let profile: AdmissionProfile = {
    Profile.linux with
        Host = { Profile.linux.Host with Budgets = [| limit |] }
        Facts = Profile.linux.Host.RequiredFacts |> Array.map (fun name ->
            { Name = name; Value = Some "fixture"; Evidence = "fixture-only" })
        Digest = Some "fixture-profile-digest"
}
let resource: ResourceEvidence = {
    Metric = "stack"; Unit = "bytes"; Scope = "combined-call-chain"
    Value = 512; Standing = "checked-upper-bound"; Evidence = "fixture-analysis"
}
let report: AnalysisReport = {
    ProfileDigest = "fixture-profile-digest"; ArtifactDigest = "fixture-artifact-digest"
    Machine = "ebpf"; Features = [| "packet-read" |]; Resources = [| resource |]
    Obligations = profile.Host.Obligations |> Array.map (fun name ->
        { Name = name; Standing = "discharged"; Evidence = "fixture-discharge" })
}
let run selected result = Check.run selected "fixture-artifact-digest" result
let sidecar = Fidelity.Platform.Contracts.Sidecar.Check.run

// ===========================================================================
// PHG structural extractors for BAREWire.Platform.PlatformDescription and
// BAREWire.Platform.SharedBufferPlacement (no parallel hand-typed fixtures).
// ===========================================================================

let private reqField (_cp: CheckedProject) (fields: Map<string, NodeRef>) (name: string) : NodeRef =
    match Map.tryFind name fields with
    | Some id -> id
    | None -> failwith ("Missing record field in PHG: " + name)

let private reqRecord (cp: CheckedProject) (id: NodeRef) : Map<string, NodeRef> =
    match tryReadRecordFields cp id with
    | Some fields -> fields
    | None -> failwith "Expected ExprRecord in PHG"

let private reqString (cp: CheckedProject) (fields: Map<string, NodeRef>) (name: string) : string =
    match tryReadString cp (reqField cp fields name) with
    | Some s -> s
    | None -> failwith ("Expected string literal in PHG field: " + name)

let private reqInt64 (cp: CheckedProject) (fields: Map<string, NodeRef>) (name: string) : int64 =
    match tryReadInt64 cp (reqField cp fields name) with
    | Some v -> v
    | None -> failwith ("Expected int64 literal in PHG field: " + name)

let private reqInt (cp: CheckedProject) (fields: Map<string, NodeRef>) (name: string) : int =
    int (reqInt64 cp fields name)

let private reqBool (cp: CheckedProject) (fields: Map<string, NodeRef>) (name: string) : bool =
    match tryReadBool cp (reqField cp fields name) with
    | Some b -> b
    | None -> failwith ("Expected bool literal in PHG field: " + name)

let private reqArray (cp: CheckedProject) (fields: Map<string, NodeRef>) (name: string) (readElem: NodeRef -> 'a) : 'a array =
    match tryReadElements cp (reqField cp fields name) with
    | Some ids -> ids |> List.map readElem |> List.toArray
    | None -> failwith ("Expected array literal in PHG field: " + name)

let private reqOption (cp: CheckedProject) (fields: Map<string, NodeRef>) (name: string) (readInner: NodeRef -> 'a) : 'a option =
    match tryReadOption cp (reqField cp fields name) with
    | Some (Some innerId) -> Some (readInner innerId)
    | Some None -> None
    | None -> failwith ("Expected option in PHG field: " + name)

let private extractPlatformDescription (graph: CheckedProject) (expectedId: string) : PlatformDescription =
    let readWidth id : WidthDeclaration =
        let f = reqRecord graph id
        { Name = reqString graph f "Name"; Bits = reqInt graph f "Bits" }
    let readRepresentation id : Representation =
        let f = reqRecord graph id
        { Name = reqString graph f "Name"
          Capability = reqString graph f "Capability"
          Family = reqString graph f "Family"
          Bits = reqInt graph f "Bits"
          MinMagnitude = reqString graph f "MinMagnitude"
          MaxMagnitude = reqString graph f "MaxMagnitude"
          Boundary = reqString graph f "Boundary" }
    let readCore id : TargetCore =
        let f = reqRecord graph id
        { Os = reqString graph f "Os"
          Arch = reqString graph f "Arch"
          WordSizeBits = reqInt graph f "WordSizeBits"
          Endianness = reqString graph f "Endianness"
          Runtime = reqString graph f "Runtime"
          Triple = reqString graph f "Triple"
          CpuModel = reqString graph f "CpuModel"
          Widths = reqArray graph f "Widths" readWidth
          Representations = reqArray graph f "Representations" readRepresentation }
    let readSpace id : MemorySpace =
        let f = reqRecord graph id
        { Name = reqString graph f "Name"
          Kind = reqString graph f "Kind"
          Base = reqOption graph f "Base" (fun inner ->
              match tryReadInt64 graph inner with
              | Some v -> v
              | None -> failwith "Expected int64 Base")
          Capacity = reqInt64 graph f "Capacity"
          Alignment = reqInt graph f "Alignment"
          Granularity = reqInt graph f "Granularity"
          Growth = reqString graph f "Growth"
          Access = reqString graph f "Access"
          Notes = reqString graph f "Notes"
          MapKind = reqString graph f "MapKind"
          Since = reqString graph f "Since"
          Until = reqString graph f "Until" }
    let readProgramLifetime id : ProgramLifetimeSpaces =
        let f = reqRecord graph id
        { Immutable = reqString graph f "Immutable"
          Mutable = reqOption graph f "Mutable" (fun inner ->
              match tryReadString graph inner with
              | Some s -> s
              | None -> failwith "Expected string Mutable") }
    let readContract id : Contract =
        let f = reqRecord graph id
        { Name = reqString graph f "Name"
          Statement = reqString graph f "Statement"
          Logic = reqString graph f "Logic"
          Refs = reqArray graph f "Refs" (fun inner ->
              match tryReadString graph inner with
              | Some s -> s
              | None -> failwith "Expected string Ref")
          Floor = reqInt64 graph f "Floor"
          AtMost = reqString graph f "AtMost" }
    let readDefault id : Default =
        let f = reqRecord graph id
        { Key = reqString graph f "Key"; Value = reqString graph f "Value" }
    let readEndpoint id : Endpoint =
        let f = reqRecord graph id
        { Name = reqString graph f "Name"
          Location = reqString graph f "Location"
          Address = reqString graph f "Address"
          Contracts = reqArray graph f "Contracts" readContract
          Signature = reqString graph f "Signature"
          Since = reqString graph f "Since"
          Until = reqString graph f "Until" }
    let readSurface id : BoundarySurface =
        let f = reqRecord graph id
        { Name = reqString graph f "Name"
          Kind = reqString graph f "Kind"
          Endpoints = reqArray graph f "Endpoints" readEndpoint
          Defaults = reqArray graph f "Defaults" readDefault
          Contracts = reqArray graph f "Contracts" readContract }
    let readBuffer id : BufferSchema =
        let f = reqRecord graph id
        { Name = reqString graph f "Name"
          Schema = reqString graph f "Schema"
          Capacity = reqInt64 graph f "Capacity"
          Framing = reqString graph f "Framing"
          Delimiter = reqInt graph f "Delimiter"
          TrimDelimiter = reqBool graph f "TrimDelimiter"
          Space = reqString graph f "Space"
          Lifetime = reqString graph f "Lifetime"
          Access = reqString graph f "Access"
          Slot = reqInt graph f "Slot" }
    let readTransport id : Transport =
        let f = reqRecord graph id
        { Name = reqString graph f "Name"
          Kind = reqString graph f "Kind"
          Endpoints = reqArray graph f "Endpoints" (fun inner ->
              match tryReadString graph inner with
              | Some s -> s
              | None -> failwith "Expected string Endpoint")
          RateHz = reqInt64 graph f "RateHz"
          MaxUnit = reqInt64 graph f "MaxUnit"
          Ordered = reqBool graph f "Ordered"
          Schema = reqString graph f "Schema"
          Since = reqString graph f "Since"
          Until = reqString graph f "Until" }
    let readClock id : Clock =
        let f = reqRecord graph id
        { Name = reqString graph f "Name"
          FrequencyHz = reqInt64 graph f "FrequencyHz" }
    let readReset id : Reset =
        let f = reqRecord graph id
        { Name = reqString graph f "Name"
          External = reqBool graph f "External"
          ActiveHigh = reqBool graph f "ActiveHigh" }
    let readLifecycle id : LifecycleFacts =
        let f = reqRecord graph id
        { Clocks = reqArray graph f "Clocks" readClock
          Resets = reqArray graph f "Resets" readReset
          Entry = reqString graph f "Entry"
          Teardown = reqString graph f "Teardown"
          Persistence = reqString graph f "Persistence" }
    let readLimit id : Limit =
        let f = reqRecord graph id
        { Name = reqString graph f "Name"
          Value = reqInt64 graph f "Value" }
    let rootOpt =
        findAllRecordNodes graph
        |> List.tryPick (fun (_, fields) ->
            if fields.ContainsKey "Id" && fields.ContainsKey "DisplayName" && fields.ContainsKey "Substrate" && fields.ContainsKey "Spaces" then
                if Map.tryFind "Id" fields |> Option.bind (tryReadString graph) = Some expectedId then
                    Some fields
                else None
            else None)
    match rootOpt with
    | None -> failwith ("PlatformDescription with Id '" + expectedId + "' not found in PHG")
    | Some f ->
        { Id = reqString graph f "Id"
          DisplayName = reqString graph f "DisplayName"
          Substrate = reqString graph f "Substrate"
          Core = reqOption graph f "Core" readCore
          Spaces = reqArray graph f "Spaces" readSpace
          ProgramLifetime = reqOption graph f "ProgramLifetime" readProgramLifetime
          Surfaces = reqArray graph f "Surfaces" readSurface
          Buffers = reqArray graph f "Buffers" readBuffer
          Transports = reqArray graph f "Transports" readTransport
          Lifecycle = readLifecycle (reqField graph f "Lifecycle")
          Notes = reqArray graph f "Notes" (fun inner ->
              match tryReadString graph inner with
              | Some s -> s
              | None -> failwith "Expected string Note")
          Limits = reqArray graph f "Limits" readLimit }

let private unionCaseNameOf (graph: CheckedProject) (id: NodeRef) : string option =
    tryReadUnionCaseName graph id

let private resolveQuotedBindingNode (graph: CheckedProject) (bindingName: string) : NodeRef =
    let bindingOpt =
        graph.Bindings
        |> List.tryFind (fun b ->
            b.ShortName = bindingName || b.QualifiedName.EndsWith("." + bindingName, StringComparison.Ordinal))
    match bindingOpt with
    | None -> failwith ("Binding '" + bindingName + "' not found in PHG")
    | Some b ->
        require (not b.IsMutable) ("Descriptor binding '" + bindingName + "' must be immutable")
        match resolveValue graph (NodeRef(b.FileIndex, b.RhsLocalId)) with
        | None -> failwith ("Binding '" + bindingName + "' did not resolve in PHG")
        | Some (valueRef, sawQuote) ->
            require (sawQuote || b.HasQuoteRhs) ("Descriptor binding '" + bindingName + "' must be an immutable quotation (<@ ... @>) in PHG")
            valueRef

let private extractSharedBufferPlacements (graph: CheckedProject) : SharedBufferPlacement array =
    let readBitFieldDescriptor id : BitFieldDescriptor =
        let f = reqRecord graph id
        { Name = reqString graph f "Name"
          Position = reqInt graph f "Position"
          Width = reqInt graph f "Width"
          Access = reqString graph f "Access" }
    let readFieldDescriptor id : FieldDescriptor =
        let f = reqRecord graph id
        { Name = reqString graph f "Name"
          Offset = reqInt graph f "Offset"
          Repr = reqString graph f "Repr"
          Count = reqInt graph f "Count"
          Access = reqString graph f "Access"
          BitFields = reqArray graph f "BitFields" readBitFieldDescriptor
          Documentation = reqOption graph f "Documentation" (fun inner ->
              match tryReadString graph inner with
              | Some s -> s
              | None -> failwith "Expected string Documentation") }
    let readStructLayout id : PeripheralLayout =
        let f = reqRecord graph id
        { Size = reqInt graph f "Size"
          Alignment = reqInt graph f "Alignment"
          Fields = reqArray graph f "Fields" readFieldDescriptor }
    let readFlexibleArrayDescriptor id : FlexibleArrayDescriptor =
        let f = reqRecord graph id
        { Name = reqString graph f "Name"
          Offset = reqInt graph f "Offset"
          Repr = reqString graph f "Repr"
          Access = reqString graph f "Access"
          CountField = reqString graph f "CountField"
          CountRule = reqString graph f "CountRule"
          Documentation = reqOption graph f "Documentation" (fun inner ->
              match tryReadString graph inner with
              | Some s -> s
              | None -> failwith "Expected string Documentation") }
    let readStructDescriptor id : StructDescriptor =
        let f = reqRecord graph id
        { Name = reqString graph f "Name"
          Layout = readStructLayout (reqField graph f "Layout")
          MayAlias = reqBool graph f "MayAlias"
          FlexibleArray = reqOption graph f "FlexibleArray" readFlexibleArrayDescriptor
          Documentation = reqOption graph f "Documentation" (fun inner ->
              match tryReadString graph inner with
              | Some s -> s
              | None -> failwith "Expected string Documentation") }
    let readViewLayoutDescriptor id : ViewLayoutDescriptor =
        let f = reqRecord graph id
        { Schema = reqString graph f "Schema"
          Element = reqString graph f "Element"
          Alignment = reqInt graph f "Alignment"
          Access = reqString graph f "Access" }
    let readMemorySpaceDescriptor id : MemorySpaceDescriptor =
        let f = reqRecord graph id
        { Space = reqString graph f "Space"
          MemoryRegion = reqString graph f "MemoryRegion"
          Access = reqString graph f "Access"
          ByteOrder = reqString graph f "ByteOrder"
          ElementSize = reqInt graph f "ElementSize"
          ElementCount = reqInt graph f "ElementCount"
          RegionByteExtent = reqInt graph f "RegionByteExtent"
          RegionAlignment = reqInt graph f "RegionAlignment"
          RegionLifetimeDepth = reqInt graph f "RegionLifetimeDepth"
          LibraryRetentionDepth = reqInt graph f "LibraryRetentionDepth" }
    let readPlacement id : SharedBufferPlacement =
        let f = reqRecord graph id
        { Name = reqString graph f "Name"
          SpaceDescriptor = readMemorySpaceDescriptor (reqField graph f "SpaceDescriptor")
          SpaceOffset = reqInt64 graph f "SpaceOffset"
          StructLayout = readStructDescriptor (reqField graph f "StructLayout")
          ViewLayout = readViewLayoutDescriptor (reqField graph f "ViewLayout")
          MeasuredElementSize = reqInt graph f "MeasuredElementSize"
          LayoutAlignment = reqInt graph f "LayoutAlignment"
          LayoutByteOrder = reqString graph f "LayoutByteOrder"
          HasRawPointerFields = reqBool graph f "HasRawPointerFields"
          HasVerifiedExports = reqBool graph f "HasVerifiedExports"
          MappedDepth = reqInt graph f "MappedDepth"
          FirstUseDepth = reqInt graph f "FirstUseDepth"
          LastUseDepth = reqInt graph f "LastUseDepth"
          LibraryRetentionEndDepth = reqInt graph f "LibraryRetentionEndDepth"
          UnmapDepth = reqInt graph f "UnmapDepth"
          LeakedAtExit = reqBool graph f "LeakedAtExit"
          ConcurrentClefMutation = reqBool graph f "ConcurrentClefMutation"
          LibraryMutatesBuffer = reqBool graph f "LibraryMutatesBuffer"
          OverlappingMutableShare = reqBool graph f "OverlappingMutableShare"
          MaxAccessedElementIndex = reqInt graph f "MaxAccessedElementIndex" }
    let standaloneStructsByName =
        [ "sharedTensorTileHostStruct"
          "sharedTensorTileDeviceStruct"
          "sharedTensorTileFileStruct" ]
        |> List.map (fun structBinding ->
            let structNodeId = resolveQuotedBindingNode graph structBinding
            let sd = readStructDescriptor structNodeId
            sd.Name, sd)
        |> Map.ofList
    [| "hostSharedTilePlacement"
       "deviceUnifiedTilePlacement"
       "fileMappedTilePlacement" |]
    |> Array.map (fun bindingName ->
        let nodeId = resolveQuotedBindingNode graph bindingName
        let placement = readPlacement nodeId
        match Map.tryFind placement.StructLayout.Name standaloneStructsByName with
        | None -> failwith ("Missing standalone quoted StructDescriptor for '" + placement.StructLayout.Name + "'")
        | Some standaloneStruct ->
            require (standaloneStruct = placement.StructLayout)
                ("Standalone quoted StructDescriptor '" + standaloneStruct.Name + "' diverged from inlined placement.StructLayout on '" + placement.Name + "'")
        placement)

let private extractSharedBufferRegions (graph: CheckedProject) : SharedBufferRegionDescriptor array =
    let readStringElem inner =
        match tryReadString graph inner with
        | Some s -> s
        | None -> failwith "Expected string element in SharedBufferRegionDescriptor array"
    let readRegion id : SharedBufferRegionDescriptor =
        let f = reqRecord graph id
        { Placement = reqString graph f "Placement"
          Acquire = reqString graph f "Acquire"
          Release = reqOption graph f "Release" readStringElem
          Sync = reqArray graph f "Sync" readStringElem
          ForeignUses = reqArray graph f "ForeignUses" readStringElem }
    [| "hostSharedRegionDescriptor"
       "deviceUnifiedRegionDescriptor"
       "fileMappedRegionDescriptor" |]
    |> Array.map (fun bindingName ->
        let nodeId = resolveQuotedBindingNode graph bindingName
        readRegion nodeId)

do
    test "exact-budget-boundary" (fun () -> require (run profile report |> Array.isEmpty) "Consistent fixture rejected")
    test "budget-overflow" (fun () ->
        require (run profile { report with Resources = [| { resource with Value = 513 } |] } |> has "violation" "stack") "Over-budget stack accepted")
    test "missing-budget-evidence" (fun () ->
        require (run profile { report with Resources = [||] } |> has "pending" "stack") "Missing evidence became zero")
    test "scope-does-not-collapse" (fun () ->
        require (run profile { report with Resources = [| { resource with Scope = "one-frame" } |] } |> has "pending" "stack") "Per-frame bound discharged call-chain budget")
    test "instructions-are-not-time" (fun () ->
        let selected = { profile with Host = { profile.Host with Budgets = [| { limit with Metric = "execution-work"; Unit = "nanoseconds"; Scope = "one-invocation" } |] } }
        let measured = { resource with Metric = "execution-work"; Unit = "instructions"; Scope = "one-invocation" }
        require (run selected { report with Resources = [| measured |] } |> has "pending" "execution-work") "Instruction count discharged a deadline")
    for standing in [ "estimate"; "measurement" ] do
        test (standing + "-cannot-discharge") (fun () ->
            let findings = run profile { report with Resources = [| { resource with Standing = standing; Value = 1 } |] }
            require (has "pending" "stack" findings && has "advisory" "stack" findings) "Advisory became a hard bound")
    test "unknown-limit" (fun () ->
        let selected = { profile with Host = { profile.Host with Budgets = [| { limit with Maximum = None } |] } }
        require (run selected report |> has "pending" "stack") "Unknown budget accepted")
    test "negative-evidence" (fun () ->
        require (run profile { report with Resources = [| { resource with Value = -1 } |] } |> has "violation" "stack") "Negative evidence accepted")
    test "duplicate-resource-evidence" (fun () ->
        require (run profile { report with Resources = [| resource; resource |] } |> has "violation" "stack") "Conflicting results silently selected")
    test "stale-profile" (fun () ->
        require (run profile { report with ProfileDigest = "old-profile" } |> has "violation" profile.Id) "Configuration drift reused evidence")
    test "changed-final-artifact" (fun () ->
        require (run profile { report with ArtifactDigest = "before-lowering" } |> has "violation" "artifact") "Lowered artifact reused earlier evidence")
    test "missing-host-fact" (fun () ->
        require (run { profile with Facts = [||] } report |> Array.exists (fun f -> f.Standing = "pending")) "Unpinned host accepted")
    test "duplicate-host-fact" (fun () ->
        require (run { profile with Facts = Array.append profile.Facts [| profile.Facts.[0] |] } report |> has "violation" "host facts") "Duplicate host identity accepted")
    test "missing-obligation" (fun () ->
        require (run profile { report with Obligations = [||] } |> has "pending" profile.Host.Obligations.[0]) "Empty proof set accepted")
    test "refuted-obligation" (fun () ->
        let evidence = Array.copy report.Obligations
        evidence.[0] <- { evidence.[0] with Standing = "refuted" }
        require (run profile { report with Obligations = evidence } |> has "violation" evidence.[0].Name) "Refutation ignored")
    test "macos-is-not-ebpf" (fun () ->
        require (run Profile.macos report |> has "violation" "machine") "eBPF admitted into cBPF contract")
    test "macos-has-no-xdp-verdict" (fun () ->
        require (run Profile.macos { report with Machine = "cbpf"; Features = [| "xdp-verdict" |] } |> has "violation" "xdp-verdict") "XDP semantics inherited by capture filter")
    test "reference-profiles-stay-unresolved" (fun () ->
        for selected in [ Profile.linux; Profile.windows; Profile.macos ] do
            require (run selected report |> has "pending" selected.Id) "Reference catalogue claimed pinned evidence")
    test "uma-does-not-prove-aliasing" (fun () ->
        require (sidecar Handoffs.cpuToGpu |> Array.contains "Aliasing or DMA mapping evidence is unresolved.") "UMA invented a mapping")
    test "ethernet-does-not-share-backing" (fun () ->
        require (sidecar { Handoffs.hostToFpga with Mechanism = "shared-backing"; MappingEvidence = Some "fixture" }
            |> Array.contains "Shared backing requires a shared-memory transport.") "Ethernet became coherent RAM")
    test "wire-layout-mismatch" (fun () ->
        let changed = { Handoffs.hostToFpga with Destination = { Handoffs.payload with Schema = "different-layout" } }
        require (sidecar changed |> Array.contains "BAREWire payload schema identities must agree.") "Different schemas accepted")
    test "buffer-capacity-and-release" (fun () ->
        let changed = { Handoffs.hostToFpga with Destination = { Handoffs.payload with Capacity = 100L }; ConsumerRelease = "" }
        require (sidecar changed |> Array.length = 2) "Capacity or release requirement lost")
    test "dma-needs-mapping" (fun () ->
        require (sidecar { Handoffs.hostToFpga with Mechanism = "dma" } |> Array.contains "Aliasing or DMA mapping evidence is unresolved.") "DMA mapping assumed")
    test "strix-uma-needs-mapping-too" (fun () ->
        let strix = Fidelity.Platform.Profiles.StrixHalo_ArtyLab.Handoffs.cpuToGpu
        require (sidecar strix |> Array.contains "Aliasing or DMA mapping evidence is unresolved.") "Strix UMA invented a GPU mapping")
    test "strix-and-metal-share-contract-not-bindings" (fun () ->
        let strix = Fidelity.Platform.Profiles.StrixHalo_ArtyLab.Handoffs.cpuToGpu
        require (strix.Transport.Kind = Handoffs.cpuToGpu.Transport.Kind) "Shared handoff lost common transport"
        require (strix.ConsumerRelease <> Handoffs.cpuToGpu.ConsumerRelease) "Vendor completion obligations collapsed")
    test "linux-x86_64-default-and-libc-ccs-and-platform-resolution" (fun () ->
        let root = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../.."))
        for relative in [
            "Profiles/Linux_x86_64_Default/Fidelity.Platform.fidproj"
            "Environments/Linux/x86_64/Fidelity.Libc.fidproj"
            "Environments/Linux/x86_64/Fidelity.SQLite.fidproj"
        ] do
            let path = Path.Combine(root, relative)
            match checkProject path with
            | Error message -> failwith message
            | Ok project ->
                require (not (hasErrors project)) (String.concat "\n" (getErrorMessages project)))
    test "m10-shared-buffer-placements-and-cvc5-discharge" (fun () ->
        let cvc5Path =
            let candidates =
                [ let localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
                  if not (String.IsNullOrWhiteSpace localApp) then
                      yield Path.Combine(localApp, "Composer", "toolchains", "cvc5-1.3.0", "bin", "cvc5.exe")
                  yield @"C:\tools\cvc5\cvc5-1.3.0\bin\cvc5.exe"
                  yield @"C:\tools\cvc5\bin\cvc5.exe" ]
            candidates |> List.tryFind File.Exists |> Option.defaultValue "cvc5"
        let runCvc5 (script: string) : string =
            let psi = ProcessStartInfo(cvc5Path, "--lang smt2")
            psi.RedirectStandardInput <- true
            psi.RedirectStandardOutput <- true
            psi.RedirectStandardError <- true
            psi.UseShellExecute <- false
            use proc = Process.Start(psi)
            proc.StandardInput.Write(script)
            proc.StandardInput.Close()
            let stdout = proc.StandardOutput.ReadToEnd().Trim()
            let stderr = proc.StandardError.ReadToEnd().Trim()
            proc.WaitForExit()
            if proc.ExitCode <> 0 then failwith ("cvc5 failed: " + stderr + " " + stdout)
            stdout
        let root = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../.."))
        // Compile Fidelity.Libc.fidproj once to cross-check every foreign call-role binding in sharedBufferRegions
        let libcPath = Path.Combine(root, "Environments/Linux/x86_64/Fidelity.Libc.fidproj")
        let libcGraph =
            match checkProject libcPath with
            | Error message -> failwith ("Failed to check Fidelity.Libc.fidproj: " + message)
            | Ok libcProj ->
                require (not (hasErrors libcProj)) ("Fidelity.Libc.fidproj had errors: " + String.concat "\n" (getErrorMessages libcProj))
                libcProj
        let pilotTomlText = File.ReadAllText(Path.Combine(root, "Environments/Linux/x86_64/pilot/libc.pilot.toml"))
        require (pilotTomlText.Contains("nonnull_returns = [\"mmap\", \"mmapDeviceUnified\", \"mmapFileMapped\"]"))
            "libc.pilot.toml must declare nonnull_returns for mmap, mmapDeviceUnified, and mmapFileMapped"
        let resultRangeByBinding =
            libcGraph.Bindings
            |> List.choose (fun b ->
                if b.RetTypeShortName = Some "ResultRangeDescriptor" || b.ShortName.EndsWith("ResultRange", StringComparison.Ordinal) then
                    match tryReadRecordFields libcGraph (NodeRef(b.FileIndex, b.RhsLocalId)) with
                    | Some f when f.ContainsKey "Binding" && f.ContainsKey "Hypothesis" ->
                        let targetBinding = reqString libcGraph f "Binding"
                        let hypFields = reqRecord libcGraph (reqField libcGraph f "Hypothesis")
                        let hypIdentity = reqString libcGraph hypFields "Identity"
                        Some (targetBinding, hypIdentity)
                    | _ -> None
                else None)
            |> Map.ofList
        let libcExternContractsByQualifiedName =
            libcGraph.Bindings
            |> List.choose (fun b ->
                match b.ExternAttr with
                | None -> None
                | Some _ ->
                    let descName = b.QualifiedName + "Descriptor"
                    match libcGraph.BindingsByQualified.TryGetValue(descName) with
                    | false, _ -> None
                    | true, descBinding ->
                        let funcFields = reqRecord libcGraph (NodeRef(descBinding.FileIndex, descBinding.RhsLocalId))
                        let cName = reqString libcGraph funcFields "CName"
                        let hasPointerParam =
                            match tryReadElements libcGraph (reqField libcGraph funcFields "Parameters") with
                            | None -> failwith ("Expected Parameters array on FunctionDescriptor for " + b.QualifiedName)
                            | Some paramIds ->
                                paramIds
                                |> List.exists (fun pId ->
                                    let pf = reqRecord libcGraph pId
                                    unionCaseNameOf libcGraph (reqField libcGraph pf "Type") = Some "Pointer")
                        let returnCase =
                            match unionCaseNameOf libcGraph (reqField libcGraph funcFields "ReturnType") with
                            | Some c -> c
                            | None -> failwith ("Expected ReturnType union case on FunctionDescriptor for " + b.QualifiedName)
                        let ownershipCase =
                            match unionCaseNameOf libcGraph (reqField libcGraph funcFields "OwnershipTransfer") with
                            | Some c -> c
                            | None -> failwith ("Expected OwnershipTransfer union case on FunctionDescriptor for " + b.QualifiedName)
                        let hasReturnResource =
                            libcGraph.BindingsByQualified.ContainsKey(b.QualifiedName + "ResourceDescriptor")
                        let resultRangeOpt = Map.tryFind b.QualifiedName resultRangeByBinding
                        Some (b.QualifiedName, (b.GlobalId, cName, hasReturnResource, hasPointerParam, returnCase, ownershipCase, resultRangeOpt)))
            |> Map.ofList
        // Verify auxiliary POSIX fd/shm contracts in Fidelity.Libc.fidproj and libc.pilot.toml
        for auxBinding, expectedCName, expectedOwnership, expectedHypIdentity in [
            "Fidelity.Libc.Memory.shm_open", "shm_open", "CallerOwns", "libc.shm_open.fd-result"
            "Fidelity.Libc.Memory.shm_unlink", "shm_unlink", "Undeclared", "libc.shm_unlink.status-result"
            "Fidelity.Libc.IO.open", "open", "CallerOwns", "libc.open.fd-result"
            "Fidelity.Libc.IO.close", "close", "CalleeOwns", "libc.close.status-result"
            "Fidelity.Libc.IO.fsync", "fsync", "Undeclared", "libc.fsync.status-result"
            "Fidelity.Libc.IO.pread", "pread", "Undeclared", "libc.pread.relational-result"
        ] do
            match Map.tryFind auxBinding libcExternContractsByQualifiedName with
            | None -> failwith ("Auxiliary POSIX contract '" + auxBinding + "' not found in Fidelity.Libc.fidproj")
            | Some (_, cName, _, _, retCase, ownCase, rrOpt) ->
                require (cName = expectedCName && retCase = "Integer" && ownCase = expectedOwnership && rrOpt.IsSome)
                    ("Unexpected FunctionDescriptor/ResultRangeDescriptor contract on '" + auxBinding + "'")
                require (rrOpt.Value = expectedHypIdentity && pilotTomlText.Contains("identity = \"" + expectedHypIdentity + "\""))
                    ("Expected ResultRangeDescriptor hypothesis '" + expectedHypIdentity + "' in Fidelity.Libc.fidproj and libc.pilot.toml")
        for relative, expectedId, requireZeroRawProjectErrors in [
            "Profiles/Linux_x86_64_Default/Fidelity.Platform.fidproj", "cpu-linux-x86_64", true
            "Profiles/Linux_x86_64_WrenHello/Fidelity.Platform.fidproj", "cpu-linux-x86_64-wrenhello", false
        ] do
            let path = Path.Combine(root, relative)
            match checkProject path with
            | Error message -> failwith message
            | Ok graph ->
                if requireZeroRawProjectErrors then
                    require (not (hasErrors graph)) (String.concat "\n" (getErrorMessages graph))
                else
                    let unexpectedErrors =
                        getErrorMessages graph
                        |> List.filter (fun msg ->
                            not (msg.Contains("BAREWire/src/Platform/Description.fs:")
                                 && msg.Contains("'int64' is not a Clef source type")))
                    require (List.isEmpty unexpectedErrors) ("Unexpected errors in " + relative + ": " + String.concat "\n" unexpectedErrors)
                let desc = extractPlatformDescription graph expectedId
                require (desc.Id = expectedId) ("Expected platform Id " + expectedId + " but got " + desc.Id)
                for spaceName, expectedAccess in [
                    "Fidelity.Platform.HostShared", "rw"
                    "Fidelity.Platform.DeviceUnified", "rw"
                    "Fidelity.Platform.FileMapped", "r"
                ] do
                    let spaceOpt = desc.Spaces |> Array.tryFind (fun s -> s.Name = spaceName)
                    require spaceOpt.IsSome ("Missing shared space " + spaceName + " in " + relative)
                    let sp = spaceOpt.Value
                    require (sp.Capacity = ExpectedSharedSpaceCapacityBytes && sp.Alignment = ExpectedSharedPageAlignmentBytes && sp.Granularity = ExpectedSharedPageGranularityBytes && sp.Access = expectedAccess)
                        ("Unexpected shared space attributes on " + spaceName + " in " + relative)
                for bufName, expectedSpace, expectedSchema in [
                    "sharedTensorTileHost", "Fidelity.Platform.HostShared", "SharedTensorTileHost"
                    "sharedTensorTileDevice", "Fidelity.Platform.DeviceUnified", "SharedTensorTileDevice"
                    "sharedTensorTileFile", "Fidelity.Platform.FileMapped", "SharedTensorTileFile"
                ] do
                    let bufOpt = desc.Buffers |> Array.tryFind (fun b -> b.Name = bufName)
                    require bufOpt.IsSome ("Missing shared buffer " + bufName + " in " + relative)
                    let bf = bufOpt.Value
                    require (bf.Capacity = ExpectedSharedBufferCapacityBytes && bf.Space = expectedSpace && bf.Schema = expectedSchema && bf.Framing = "fixed" && not bf.TrimDelimiter)
                        ("Unexpected shared buffer attributes on " + bufName + " in " + relative)
                // Verify each StructDescriptor resolves to a real Clef record type in PHG
                let layouts = readStructLayouts graph
                for structName in [ "SharedTensorTileHost"; "SharedTensorTileDevice"; "SharedTensorTileFile" ] do
                    let layoutOpt = layouts |> List.tryFind (fun l -> l.Name = structName)
                    require layoutOpt.IsSome ("Missing StructDescriptor for " + structName + " in " + relative)
                    let declLayout = layoutOpt.Value
                    require declLayout.RecordType.IsSome ("StructDescriptor " + structName + " did not resolve to a Clef record type in " + relative)
                    require (declLayout.FieldCount = ExpectedTileFieldCount) ("Expected 4 integer fields on " + structName + ", found " + string declLayout.FieldCount)
                    require (declLayout.Size = Some ExpectedTileElementSizeBytes && declLayout.Alignment = Some ExpectedTileAlignmentBytes)
                        ("Unexpected Size/Alignment on StructDescriptor " + structName)
                let allRecords = findAllRecordNodes graph
                let spaceDescriptorCount =
                    allRecords
                    |> List.filter (fun (_, f) -> f.ContainsKey "MemoryRegion" && f.ContainsKey "RegionByteExtent" && f.ContainsKey "RegionLifetimeDepth")
                    |> List.length
                require (spaceDescriptorCount = ExpectedSharedSpaceDescriptorCount) "Expected 3 MemorySpaceDescriptor records in PHG"
                let tileStructs =
                    allRecords
                    |> List.filter (fun (_, fields) ->
                        fields.ContainsKey "Layout" && fields.ContainsKey "MayAlias" &&
                        match Map.tryFind "Name" fields |> Option.bind (tryReadString graph) with
                        | Some ("SharedTensorTileHost" | "SharedTensorTileDevice" | "SharedTensorTileFile") -> true
                        | _ -> false)
                require (tileStructs.Length = ExpectedInlinedPlacementStructDescriptorCount) "Expected 6 SharedTensorTile* StructDescriptor records in PHG (3 module-level quotations + 3 inlined inside SharedBufferPlacement quotations)"
                let tileViews =
                    allRecords
                    |> List.filter (fun (_, fields) ->
                        fields.ContainsKey "Element" && fields.ContainsKey "Alignment" && fields.ContainsKey "Access" &&
                        match Map.tryFind "Schema" fields |> Option.bind (tryReadString graph) with
                        | Some ("sharedTensorTileHost" | "sharedTensorTileDevice" | "sharedTensorTileFile") -> true
                        | _ -> false)
                require (tileViews.Length = ExpectedSharedViewDescriptorCount) "Expected 3 sharedTensorTile* ViewLayoutDescriptor records in PHG"
                let regionRecordCount =
                    allRecords
                    |> List.filter (fun (_, f) -> f.ContainsKey "Placement" && f.ContainsKey "Acquire" && f.ContainsKey "ForeignUses")
                    |> List.length
                require (regionRecordCount = ExpectedSharedRegionDescriptorCount) "Expected 3 SharedBufferRegionDescriptor records in PHG"
                // Extract full SharedBufferPlacement[] and SharedBufferRegionDescriptor[] directly from the compiled PHG quotations
                let placements = extractSharedBufferPlacements graph
                let regions = extractSharedBufferRegions graph
                require (placements.Length = ExpectedSharedPlacementCount) ("Expected 3 SharedBufferPlacement elements, found " + string placements.Length)
                require (placements.[0].Name = "hostSharedTilePlacement" && placements.[1].Name = "deviceUnifiedTilePlacement" && placements.[2].Name = "fileMappedTilePlacement")
                    "Unexpected placement order or names"
                for sp in placements do
                    let matchedBuf = desc.Buffers |> Array.tryFind (fun b -> b.Name = sp.ViewLayout.Schema)
                    require matchedBuf.IsSome ("ViewLayout.Schema '" + sp.ViewLayout.Schema + "' did not match any BufferSchema.Name in " + relative)
                require (regions.Length = ExpectedSharedRegionDescriptorCount) ("Expected 3 SharedBufferRegionDescriptor elements, found " + string regions.Length)
                // Validate every placement's StructDescriptor against System V AMD64 ABI (BAREWire.Hardware.Validator)
                for p in placements do
                    let verdict = BAREWire.Hardware.Validator.validate Abi.sysvAmd64 p.StructLayout
                    require (verdict.Agrees && Array.isEmpty verdict.Findings)
                        ("StructDescriptor " + p.StructLayout.Name + " failed SysV AMD64 ABI validation with " + string verdict.Findings.Length + " findings")
                // Validate SharedBufferRegionDescriptor call roles and cross-check every binding against Fidelity.Libc.fidproj and libc.pilot.toml
                let regionFindings = BAREWire.Platform.Check.checkSharedBufferRegions placements regions
                require (Array.isEmpty regionFindings) ("SharedBufferRegionDescriptor check failed on " + relative + ": " + BAREWire.Platform.Check.explain regionFindings)
                for reg in regions do
                    let roleBindings =
                        [ reg.Acquire
                          yield! Option.toList reg.Release
                          yield! reg.Sync
                          yield! reg.ForeignUses ]
                    for roleBinding in roleBindings do
                        let shortName =
                            let idx = roleBinding.LastIndexOf '.'
                            if idx >= 0 then roleBinding.Substring(idx + 1) else roleBinding
                        require (pilotTomlText.Contains("\"" + shortName + "\"") && pilotTomlText.Contains("name = \"" + shortName + "\""))
                            ("Region role binding '" + roleBinding + "' is missing from namespace functions or [[options.bindings]] in libc.pilot.toml")
                        match Map.tryFind roleBinding libcExternContractsByQualifiedName with
                        | None ->
                            failwith ("Region role binding '" + roleBinding + "' on placement '" + reg.Placement + "' is not a verified [<FidelityExtern>] with FunctionDescriptor in Fidelity.Libc.fidproj")
                        | Some (_, cName, hasReturnResource, hasPointerParam, returnCase, ownershipCase, resultRangeOpt) ->
                            require hasPointerParam
                                ("Region role binding '" + roleBinding + "' on placement '" + reg.Placement + "' must declare a Pointer parameter in FunctionDescriptor.Parameters")
                            if shortName <> cName then
                                require (pilotTomlText.Contains("name = \"" + shortName + "\"\nsymbol = \"" + cName + "\"")
                                         || pilotTomlText.Contains("name = \"" + shortName + "\"\r\nsymbol = \"" + cName + "\""))
                                    ("Aliased region role binding '" + roleBinding + "' must declare symbol = \"" + cName + "\" in libc.pilot.toml")
                            if roleBinding = reg.Acquire then
                                require (returnCase = "Pointer" && ownershipCase = "CallerOwns" && cName = "mmap")
                                    ("Acquire role '" + roleBinding + "' on placement '" + reg.Placement + "' must be a CallerOwns pointer-returning mmap binding")
                            elif reg.Release = Some roleBinding then
                                require (returnCase = "Integer" && ownershipCase = "CalleeOwns" && cName = "munmap")
                                    ("Release role '" + roleBinding + "' on placement '" + reg.Placement + "' must be a CalleeOwns integer-returning munmap binding")
                            else
                                require (returnCase = "Integer" && ownershipCase = "Undeclared")
                                    ("Sync / ForeignUses role '" + roleBinding + "' on placement '" + reg.Placement + "' must be an Undeclared integer-returning live-region borrower")
                            match returnCase with
                            | "Integer" ->
                                require resultRangeOpt.IsSome
                                    ("Integer-returning region role binding '" + roleBinding + "' is missing a ResultRangeDescriptor in Fidelity.Libc.fidproj")
                                let hypId = resultRangeOpt.Value
                                require (pilotTomlText.Contains("identity = \"" + hypId + "\""))
                                    ("ResultRangeDescriptor hypothesis '" + hypId + "' for '" + roleBinding + "' is missing from libc.pilot.toml")
                            | "Pointer" ->
                                require (roleBinding = reg.Acquire && not hasReturnResource)
                                    ("Pointer-returning region role binding '" + roleBinding + "' is only permitted for virtual-memory Acquire")
                            | other ->
                                failwith ("Unexpected ReturnType case '" + other + "' on region role binding '" + roleBinding + "'")
                let descFindings =
                    BAREWire.Platform.Check.runWithLayouts desc (fun schema ->
                        placements
                        |> Array.tryFind (fun p ->
                            p.StructLayout.Name = schema
                            || p.ViewLayout.Schema = schema)
                        |> Option.map (fun p -> p.StructLayout.Layout))
                require (Array.isEmpty descFindings) ("PlatformDescription check failed on " + relative + ": " + BAREWire.Platform.Check.explain descFindings)
                let sharedFindings = BAREWire.Platform.Check.checkSharedBuffers desc placements
                require (Array.isEmpty sharedFindings) ("SharedBufferPlacement check failed on " + relative + ": " + BAREWire.Platform.Check.explain sharedFindings)
                let descObligations = BAREWire.Platform.Obligations.ofDescription desc
                for expectedTransportObId in [
                    "fits_posix_shared_memory_sharedtensortilehost"
                    "fits_posix_shared_memory_device_sharedtensortiledevice"
                    "fits_posix_shared_memory_file_sharedtensortilefile"
                ] do
                    require (descObligations |> Array.exists (fun ob -> ob.Id = expectedTransportObId && ob.Kind = ObligationKind.TransportUnit))
                        ("Missing expected transport-unit obligation '" + expectedTransportObId + "' in " + relative)
                let sharedObligations = BAREWire.Platform.Obligations.sharedBufferObligations desc placements
                require (sharedObligations.Length = ExpectedSharedObligationsCount) "Expected 15 shared-buffer obligations (5 per placement)"
                for ob in Array.append descObligations sharedObligations do
                    let smt = BAREWire.Platform.Obligations.smtLib ob
                    let negatedGoal = "(assert (not " + ob.Id + "))"
                    require (smt.Contains(negatedGoal)) ("Missing negated goal assertion in SMT script for " + ob.Id)
                    // 1. Non-vacuity of premises H: SAT(H)
                    let premisesVerdict = runCvc5 (BAREWire.Platform.Obligations.smtLibPremises ob)
                    require (premisesVerdict = "sat") ("Premises H are vacuous (unsat) for obligation " + ob.Id + ": got " + premisesVerdict)
                    // 2. Non-tautology of conclusion C without premises: SAT(not C)
                    let unpinnedVerdict = runCvc5 (BAREWire.Platform.Obligations.smtLibUnpinned ob)
                    require (unpinnedVerdict = "sat") ("Conclusion C is tautological without H for obligation " + ob.Id + ": got " + unpinnedVerdict)
                    // 3. Per-clause falsifiability: SAT(not C_i) for every conjunct C_i of C
                    let clauseScripts = BAREWire.Platform.Obligations.smtLibClauseNonVacuity ob
                    require (clauseScripts.Length >= ExpectedSingleObligationCount) ("Expected >= 1 clause in obligation " + ob.Id)
                    for clauseIdx, clauseSmt in Array.indexed clauseScripts do
                        let clauseVerdict = runCvc5 clauseSmt
                        require (clauseVerdict = "sat")
                            ("Clause " + string clauseIdx + " of obligation " + ob.Id + " is tautological (unsat under not C_i): got " + clauseVerdict)
                    // 4. Satisfiability of premises + conclusion: SAT(H /\ C)
                    let witnessSmt = smt.Replace(negatedGoal, "(assert " + ob.Id + ")")
                    let witnessVerdict = runCvc5 witnessSmt
                    require (witnessVerdict = "sat") ("Expected sat for H /\\ C on obligation " + ob.Id + " but got " + witnessVerdict)
                    // 5. Universal validity / discharge: UNSAT(H /\ not C)
                    let dischargeVerdict = runCvc5 smt
                    require (dischargeVerdict = "unsat") ("Expected unsat for obligation " + ob.Id + " but got " + dischargeVerdict)
                let hostPlacement = placements |> Array.find (fun p -> p.Name = "hostSharedTilePlacement")
                let filePlacement = placements |> Array.find (fun p -> p.Name = "fileMappedTilePlacement")
                // Negative control for BAREWire.Hardware.Validator: over-aligned struct (64 vs natural 8) must fail SysV AMD64 ABI validation
                let overAlignedStruct =
                    { hostPlacement.StructLayout with
                        Layout = { hostPlacement.StructLayout.Layout with Alignment = InvalidOverAlignedStructAlignmentBytes } }
                let overAlignedVerdict = BAREWire.Hardware.Validator.validate Abi.sysvAmd64 overAlignedStruct
                require (not overAlignedVerdict.Agrees) "Expected over-aligned StructDescriptor to fail SysV AMD64 ABI validation"
                require (overAlignedVerdict.Findings |> Array.exists (fun f -> f.Kind = BAREWire.Hardware.FindingKind.AlignmentMismatch && f.Expected = int64 ExpectedTileAlignmentBytes && f.Actual = int64 InvalidOverAlignedStructAlignmentBytes))
                    "Expected AlignmentMismatch(8, 64) on over-aligned StructDescriptor"
                // Negative controls for Check.checkSharedBufferRegions (missing region, colliding roles, shared role across placements)
                let missingRegionFindings = BAREWire.Platform.Check.checkSharedBufferRegions placements (regions |> Array.tail)
                require (missingRegionFindings |> Array.exists (fun f -> f.Kind = FindingKind.SharedBufferLifetimeInvalid && f.Subject = "hostSharedTilePlacement"))
                    "Expected FS9222 SharedBufferLifetimeInvalid when hostSharedTilePlacement region descriptor is missing"
                let collidingRoleRegion = { regions.[0] with Release = Some regions.[0].Acquire }
                let collidingRoleFindings = BAREWire.Platform.Check.checkSharedBufferRegions [| hostPlacement |] [| collidingRoleRegion |]
                require (collidingRoleFindings |> Array.exists (fun f -> f.Kind = FindingKind.SharedBufferLifetimeInvalid && f.Subject = "hostSharedTilePlacement"))
                    "Expected FS9222 SharedBufferLifetimeInvalid when Acquire and Release name the same binding"
                let sharedRoleRegion1 = { regions.[1] with Sync = [| regions.[0].Acquire |] }
                let sharedRoleFindings = BAREWire.Platform.Check.checkSharedBufferRegions [| placements.[0]; placements.[1] |] [| regions.[0]; sharedRoleRegion1 |]
                require (sharedRoleFindings |> Array.exists (fun f -> f.Kind = FindingKind.SharedBufferLayoutInvalid && f.Subject = "deviceUnifiedTilePlacement"))
                    "Expected FS9220 SharedBufferLayoutInvalid when two placements share a call-role binding"
                // Negative controls for FS9220, FS9221 (extent), FS9222, FS9223
                let badLayout = { hostPlacement with Name = "badLayout"; LayoutByteOrder = "big" }
                let badExtent = { hostPlacement with Name = "badExtent"; MaxAccessedElementIndex = ExpectedTileElementCount }
                let badLifetime = { hostPlacement with Name = "badLifetime"; UnmapDepth = hostPlacement.LibraryRetentionEndDepth }
                let badAccess = { filePlacement with Name = "badAccess"; LibraryMutatesBuffer = true }
                for bad, expectedCode, expectedFormKind in [
                    badLayout, FindingKind.SharedBufferLayoutInvalid, FormKind.SharedBufferLayout
                    badExtent, FindingKind.SharedBufferExtentInvalid, FormKind.SharedBufferExtent
                    badLifetime, FindingKind.SharedBufferLifetimeInvalid, FormKind.SharedBufferLifetime
                    badAccess, FindingKind.SharedBufferConflictingAccess, FormKind.SharedBufferExclusivity
                ] do
                    let findings = BAREWire.Platform.Check.checkSharedBuffers desc [| bad |]
                    require (findings |> Array.exists (fun f -> f.Kind = expectedCode && f.Subject = bad.Name))
                        ("Expected finding " + expectedCode + " for " + bad.Name)
                    let badObs =
                        BAREWire.Platform.Obligations.sharedBufferObligations desc [| bad |]
                        |> Array.filter (fun o -> o.Form.Kind = expectedFormKind)
                    require (badObs.Length = ExpectedSingleObligationCount) ("Expected 1 obligation of form " + expectedFormKind)
                    let verdict = runCvc5 (BAREWire.Platform.Obligations.smtLib badObs.[0])
                    require (verdict = "sat") ("Expected sat (counterexample) for negative control " + bad.Name + " but got " + verdict)
                // 5th Negative control: FormKind.SharedBufferSpaceExtent (overlapping placements in one space)
                let overlappingHostPlacement = { hostPlacement with Name = "overlappingHostPlacement"; SpaceOffset = OverlappingPlacementOffsetBytes }
                let overlapFindings = BAREWire.Platform.Check.checkSharedBuffers desc [| hostPlacement; overlappingHostPlacement |]
                require (overlapFindings |> Array.exists (fun f -> f.Kind = FindingKind.SharedBufferExtentInvalid && f.Subject = "Fidelity.Platform.HostShared"))
                    "Expected FS9221 SharedBufferExtentInvalid finding on Fidelity.Platform.HostShared for overlapping placements"
                let spaceExtentObs =
                    BAREWire.Platform.Obligations.sharedBufferObligations desc [| hostPlacement; overlappingHostPlacement |]
                    |> Array.filter (fun o -> o.Form.Kind = FormKind.SharedBufferSpaceExtent && o.Id = "fs9221_space_fidelity_platform_hostshared")
                require (spaceExtentObs.Length = ExpectedSingleObligationCount) "Expected 1 SharedBufferSpaceExtent obligation for Fidelity.Platform.HostShared"
                let overlapVerdict = runCvc5 (BAREWire.Platform.Obligations.smtLib spaceExtentObs.[0])
                require (overlapVerdict = "sat") ("Expected sat (counterexample) for overlapping SharedBufferSpaceExtent but got " + overlapVerdict))
    test "ccs-checks-original-clef-packages" (fun () ->
        let root = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../.."))
        for relative in [ "Profiles/BPF_Reference/Fidelity.Platform.fidproj"; "Profiles/AppleSilicon_Metal_FPGA_Reference/Fidelity.Platform.fidproj"; "Profiles/StrixHalo_ArtyLab/Fidelity.Platform.Handoffs.fidproj" ] do
            let path = Path.Combine(root, relative)
            match checkProject path with
            | Error message -> failwith message
            | Ok project ->
                require (not (hasErrors project)) (String.concat "\n" (getErrorMessages project)))

let private runAdmissionChecks () =
    let mutable failures = 0
    for name, body in tests do
        try body (); printfn "PASS %s" name
        with error -> failures <- failures + 1; eprintfn "FAIL %s: %s" name error.Message
    printfn "%d/%d reference checks passed" (tests.Count - failures) tests.Count
    if failures = 0 then 0 else 1

[<EntryPoint>]
let main args =
    match List.ofArray args with
    | [ "--pthread-abi" ] ->
        Expecto.Tests.runTestsWithCLIArgs [] [||] PthreadAbiTests.tests
    | [ "--ariel-lifecycle" ] ->
        Expecto.Tests.runTestsWithCLIArgs [] [||] ArielLifecycleModelTests.tests
    | [ "--svd" ] ->
        Expecto.Tests.runTestsWithCLIArgs [] [||] SvdToClefTests.tests
    | [ "--native-runners-unit" ] ->
        Expecto.Tests.runTestsWithCLIArgs [] [||] PlatformNativeRunners.unitTests
    | "--ariel-native" :: rest ->
        match PlatformNativeRunners.parseNativeRunnerOptions rest |> Result.bind PlatformNativeRunners.arielNativeExpectoSuite with
        | Error msg -> eprintfn "%s" msg; 1
        | Ok suite -> Expecto.Tests.runTestsWithCLIArgs [] [||] suite
    | "--wayland-native" :: rest ->
        match PlatformNativeRunners.parseNativeRunnerOptions rest |> Result.bind PlatformNativeRunners.waylandNativeExpectoSuite with
        | Error msg -> eprintfn "%s" msg; 1
        | Ok suite -> Expecto.Tests.runTestsWithCLIArgs [] [||] suite
    | [] ->
        let admissionExit = runAdmissionChecks ()
        let expectoSuite =
            Expecto.Tests.testList "Fidelity.Platform .NET validation suites" [
                PthreadAbiTests.tests
                ArielLifecycleModelTests.tests
                SvdToClefTests.tests
                PlatformNativeRunners.unitTests
            ]
        let expectoExit = Expecto.Tests.runTestsWithCLIArgs [] [||] expectoSuite
        max admissionExit expectoExit
    | other ->
        eprintfn "Unknown arguments: %s" (String.concat " " other)
        eprintfn "Supported flags: [--pthread-abi | --ariel-lifecycle | --svd | --native-runners-unit | --ariel-native [--composer <dll>] [--stages ...] [--artifacts-dir <dir>] | --wayland-native [--composer <dll>] [--stages ...] [--artifacts-dir <dir>]]"
        1
