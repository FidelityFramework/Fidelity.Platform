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
open Clef.Compiler.Project
open Clef.Compiler.NativeTypedTree.NativeTypes
open Clef.Compiler.PSGSaturation.SemanticGraph
open Clef.Compiler.PSGSaturation.SemanticGraph.Types
open Clef.Compiler.PSGSaturation.SemanticGraph.Core

[<Literal>]
let ExpectedSharedSpaceCapacityBytes : int64 = 65536L

[<Literal>]
let ExpectedSharedPageAlignmentBytes : int = 4096

[<Literal>]
let ExpectedSharedPageGranularityBytes : int = 4096

[<Literal>]
let ExpectedSharedBufferCapacityBytes : int64 = 4096L

[<Literal>]
let ExpectedTileElementCount : int = 64

[<Literal>]
let ExpectedSharedPlacementCount : int = 3

[<Literal>]
let ExpectedSharedSpaceDescriptorCount : int = 3

[<Literal>]
let ExpectedSharedStructDescriptorCount : int = 2

[<Literal>]
let ExpectedSharedViewDescriptorCount : int = 2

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
// PSG structural extractors for BAREWire.Platform.PlatformDescription and
// BAREWire.Platform.SharedBufferPlacement (no parallel hand-typed fixtures).
// ===========================================================================

let private reqField (graph: SemanticGraph) (fields: (string * NodeId) list) (name: string) : NodeId =
    match PlatformResolution.field name fields with
    | Some id -> id
    | None -> failwith ("Missing record field in PSG: " + name)

let private reqRecord (graph: SemanticGraph) (id: NodeId) : (string * NodeId) list =
    match PlatformResolution.recordOf graph id with
    | Some (_, fields) -> fields
    | None -> failwith "Expected RecordExpr in PSG"

let private reqString (graph: SemanticGraph) (fields: (string * NodeId) list) (name: string) : string =
    match PlatformResolution.stringOf graph (reqField graph fields name) with
    | Some s -> s
    | None -> failwith ("Expected string literal in PSG field: " + name)

let private reqInt64 (graph: SemanticGraph) (fields: (string * NodeId) list) (name: string) : int64 =
    match PlatformResolution.int64Of graph (reqField graph fields name) with
    | Some v -> v
    | None -> failwith ("Expected int64 literal in PSG field: " + name)

let private reqInt (graph: SemanticGraph) (fields: (string * NodeId) list) (name: string) : int =
    int (reqInt64 graph fields name)

let private reqBool (graph: SemanticGraph) (fields: (string * NodeId) list) (name: string) : bool =
    match PlatformResolution.valueOf graph (reqField graph fields name) with
    | Some ({ Kind = SemanticKind.Literal (NativeLiteral.Bool b) } : SemanticNode) -> b
    | _ -> failwith ("Expected bool literal in PSG field: " + name)

let private reqArray (graph: SemanticGraph) (fields: (string * NodeId) list) (name: string) (readElem: NodeId -> 'a) : 'a array =
    match PlatformResolution.elementsOf graph (reqField graph fields name) with
    | Some ids -> ids |> List.map readElem |> List.toArray
    | None -> failwith ("Expected array literal in PSG field: " + name)

let private reqOption (graph: SemanticGraph) (fields: (string * NodeId) list) (name: string) (readInner: NodeId -> 'a) : 'a option =
    match PlatformResolution.optionOf graph (reqField graph fields name) with
    | Some (Some innerId) -> Some (readInner innerId)
    | Some None -> None
    | None -> failwith ("Expected option in PSG field: " + name)

let private extractPlatformDescription (graph: SemanticGraph) (expectedId: string) : PlatformDescription =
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
              match PlatformResolution.int64Of graph inner with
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
              match PlatformResolution.stringOf graph inner with
              | Some s -> s
              | None -> failwith "Expected string Mutable") }
    let readContract id : Contract =
        let f = reqRecord graph id
        { Name = reqString graph f "Name"
          Statement = reqString graph f "Statement"
          Logic = reqString graph f "Logic"
          Refs = reqArray graph f "Refs" (fun inner ->
              match PlatformResolution.stringOf graph inner with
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
              match PlatformResolution.stringOf graph inner with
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
        graph.Nodes
        |> Map.toList
        |> List.tryPick (fun (_, node) ->
            match node.Kind, PlatformResolution.typeName node with
            | SemanticKind.RecordExpr (fields, _), Some "PlatformDescription" ->
                if PlatformResolution.field "Id" fields |> Option.bind (PlatformResolution.stringOf graph) = Some expectedId then
                    Some fields
                else None
            | _ -> None)
    match rootOpt with
    | None -> failwith ("PlatformDescription with Id '" + expectedId + "' not found in PSG")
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
              match PlatformResolution.stringOf graph inner with
              | Some s -> s
              | None -> failwith "Expected string Note")
          Limits = reqArray graph f "Limits" readLimit }

let private extractSharedBufferPlacements (graph: SemanticGraph) : SharedBufferPlacement array =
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
              match PlatformResolution.stringOf graph inner with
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
              match PlatformResolution.stringOf graph inner with
              | Some s -> s
              | None -> failwith "Expected string Documentation") }
    let readStructDescriptor id : StructDescriptor =
        let f = reqRecord graph id
        { Name = reqString graph f "Name"
          Layout = readStructLayout (reqField graph f "Layout")
          MayAlias = reqBool graph f "MayAlias"
          FlexibleArray = reqOption graph f "FlexibleArray" readFlexibleArrayDescriptor
          Documentation = reqOption graph f "Documentation" (fun inner ->
              match PlatformResolution.stringOf graph inner with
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
    let placementsBindingOpt =
        graph.Nodes
        |> Map.toList
        |> List.tryPick (fun (_, node) ->
            match node.Kind with
            | SemanticKind.Binding (name, _, _, _)
                when name = "sharedBufferPlacements" || name.EndsWith(".sharedBufferPlacements", StringComparison.Ordinal) ->
                node.Children |> List.tryLast
            | _ -> None)
    match placementsBindingOpt with
    | None -> failwith "Binding 'sharedBufferPlacements' not found in PSG"
    | Some arrayNodeId ->
        match PlatformResolution.elementsOf graph arrayNodeId with
        | None -> failwith "Binding 'sharedBufferPlacements' is not an array literal in PSG"
        | Some elemIds -> elemIds |> List.map readPlacement |> List.toArray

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
            match ProjectChecker.checkProject path with
            | Error message -> failwith message
            | Ok project ->
                require (not (ProjectChecker.hasErrors project)) (String.concat "\n" (ProjectChecker.getErrorMessages project)))
    test "m10-shared-buffer-placements-and-cvc5-discharge" (fun () ->
        let runCvc5 (script: string) : string =
            let psi = ProcessStartInfo("cvc5", "--lang smt2")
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
        for relative, expectedId, requireZeroRawProjectErrors in [
            "Profiles/Linux_x86_64_Default/Fidelity.Platform.fidproj", "cpu-linux-x86_64", true
            "Profiles/Linux_x86_64_WrenHello/Fidelity.Platform.fidproj", "cpu-linux-x86_64-wrenhello", false
        ] do
            let path = Path.Combine(root, relative)
            match ProjectChecker.checkProject path with
            | Error message -> failwith message
            | Ok project ->
                if requireZeroRawProjectErrors then
                    require (not (ProjectChecker.hasErrors project)) (String.concat "\n" (ProjectChecker.getErrorMessages project))
                else
                    // WrenHello compiles Description.clef directly (`sources = ["Description.clef"]`),
                    // so only the known upstream BAREWire/src/Platform/Description.fs (`Fidelity.Platform#12`)
                    // `'int64' is not a Clef source type` diagnostic is permitted; any `.clef` or other error fails immediately.
                    let unexpectedErrors =
                        ProjectChecker.getErrorMessages project
                        |> List.filter (fun msg ->
                            not (msg.Contains("BAREWire/src/Platform/Description.fs:")
                                 && msg.Contains("'int64' is not a Clef source type")))
                    require (List.isEmpty unexpectedErrors) ("Unexpected errors in " + relative + ": " + String.concat "\n" unexpectedErrors)
                let graph = project.CheckResult.Graph
                let resolved = PlatformResolution.read graph
                require (List.isEmpty resolved.Findings) ("PlatformResolution reported findings on " + relative)
                let declaredPlatform =
                    match resolved.Platform with
                    | Some p -> p
                    | None -> failwith ("PlatformResolution did not find description in " + relative)
                require (declaredPlatform.Id = expectedId) ("Expected platform Id " + expectedId + " but got " + declaredPlatform.Id)
                for spaceName, expectedAccess in [
                    "Fidelity.Platform.HostShared", "rw"
                    "Fidelity.Platform.DeviceUnified", "rw"
                    "Fidelity.Platform.FileMapped", "r"
                ] do
                    let spaceOpt = declaredPlatform.Spaces |> List.tryFind (fun (s: PlatformResolution.DeclaredSpace) -> s.Name = spaceName)
                    require spaceOpt.IsSome ("Missing shared space " + spaceName + " in " + relative)
                    let sp = spaceOpt.Value
                    require (sp.Capacity = ExpectedSharedSpaceCapacityBytes && sp.Alignment = ExpectedSharedPageAlignmentBytes && sp.Granularity = ExpectedSharedPageGranularityBytes && sp.Access = expectedAccess)
                        ("Unexpected shared space attributes on " + spaceName + " in " + relative)
                for bufName, expectedSpace in [
                    "sharedTensorTileHost", "Fidelity.Platform.HostShared"
                    "sharedTensorTileDevice", "Fidelity.Platform.DeviceUnified"
                    "sharedTensorTileFile", "Fidelity.Platform.FileMapped"
                ] do
                    let bufOpt = declaredPlatform.Buffers |> List.tryFind (fun (b: PlatformResolution.DeclaredBuffer) -> b.Name = bufName)
                    require bufOpt.IsSome ("Missing shared buffer " + bufName + " in " + relative)
                    let bf = bufOpt.Value
                    require (bf.Capacity = ExpectedSharedBufferCapacityBytes && bf.Space = expectedSpace && bf.Framing = "fixed" && not bf.TrimDelimiter)
                        ("Unexpected shared buffer attributes on " + bufName + " in " + relative)
                let recordNodesOfType shortTypeName =
                    graph.Nodes
                    |> Map.toList
                    |> List.choose (fun (_, node) ->
                        match node.Kind, PlatformResolution.typeName node with
                        | SemanticKind.RecordExpr (fields, _), Some t when t = shortTypeName -> Some (node, fields)
                        | _ -> None)
                require ((recordNodesOfType "MemorySpaceDescriptor").Length = ExpectedSharedSpaceDescriptorCount) "Expected 3 MemorySpaceDescriptor records in PSG"
                let tileStructs =
                    recordNodesOfType "StructDescriptor"
                    |> List.filter (fun (_, fields) ->
                        PlatformResolution.field "Name" fields |> Option.bind (PlatformResolution.stringOf graph) = Some "BAREWire.SharedTensorTile")
                require (tileStructs.Length = ExpectedSharedStructDescriptorCount) "Expected 2 BAREWire.SharedTensorTile StructDescriptor records in PSG"
                let tileViews =
                    recordNodesOfType "ViewLayoutDescriptor"
                    |> List.filter (fun (_, fields) ->
                        PlatformResolution.field "Schema" fields |> Option.bind (PlatformResolution.stringOf graph) = Some "BAREWire.SharedTensorTile")
                require (tileViews.Length = ExpectedSharedViewDescriptorCount) "Expected 2 BAREWire.SharedTensorTile ViewLayoutDescriptor records in PSG"
                // Extract full PlatformDescription and SharedBufferPlacement[] directly from the compiled PSG
                let desc = extractPlatformDescription graph expectedId
                let placements = extractSharedBufferPlacements graph
                require (placements.Length = ExpectedSharedPlacementCount) ("Expected 3 SharedBufferPlacement elements in sharedBufferPlacements, found " + string placements.Length)
                require (placements.[0].Name = "hostSharedTilePlacement" && placements.[1].Name = "deviceUnifiedTilePlacement" && placements.[2].Name = "fileMappedTilePlacement")
                    "Unexpected placement order or names in sharedBufferPlacements"
                let descFindings =
                    BAREWire.Platform.Check.runWithLayouts desc (fun schema ->
                        placements
                        |> Array.tryFind (fun p -> p.StructLayout.Name = schema)
                        |> Option.map (fun p -> p.StructLayout.Layout))
                require (Array.isEmpty descFindings) ("PlatformDescription check failed on " + relative + ": " + BAREWire.Platform.Check.explain descFindings)
                let sharedFindings = BAREWire.Platform.Check.checkSharedBuffers desc placements
                require (Array.isEmpty sharedFindings) ("SharedBufferPlacement check failed on " + relative + ": " + BAREWire.Platform.Check.explain sharedFindings)
                let descObligations = BAREWire.Platform.Obligations.ofDescription desc
                let sharedObligations = BAREWire.Platform.Obligations.sharedBufferObligations desc placements
                require (sharedObligations.Length = ExpectedSharedObligationsCount) "Expected 15 shared-buffer obligations (5 per placement)"
                for ob in Array.append descObligations sharedObligations do
                    let smt = BAREWire.Platform.Obligations.smtLib ob
                    let negatedGoal = "(assert (not " + ob.Id + "))"
                    require (smt.Contains(negatedGoal)) ("Missing negated goal assertion in SMT script for " + ob.Id)
                    // 1. Non-vacuity of premises H: SAT(H)
                    let premisesOnlySmt = smt.Replace(negatedGoal, "(assert true)")
                    let premisesVerdict = runCvc5 premisesOnlySmt
                    require (premisesVerdict = "sat") ("Premises H are vacuous (unsat) for obligation " + ob.Id + ": got " + premisesVerdict)
                    // 2. Satisfiability of premises + conclusion: SAT(H /\ C)
                    let witnessSmt = smt.Replace(negatedGoal, "(assert " + ob.Id + ")")
                    let witnessVerdict = runCvc5 witnessSmt
                    require (witnessVerdict = "sat") ("Expected sat for H /\\ C on obligation " + ob.Id + " but got " + witnessVerdict)
                    // 3. Universal validity / discharge: UNSAT(H /\ not C)
                    let dischargeVerdict = runCvc5 smt
                    require (dischargeVerdict = "unsat") ("Expected unsat for obligation " + ob.Id + " but got " + dischargeVerdict)
                let hostPlacement = placements |> Array.find (fun p -> p.Name = "hostSharedTilePlacement")
                let filePlacement = placements |> Array.find (fun p -> p.Name = "fileMappedTilePlacement")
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
            match ProjectChecker.checkProject path with
            | Error message -> failwith message
            | Ok project ->
                require (not (ProjectChecker.hasErrors project)) (String.concat "\n" (ProjectChecker.getErrorMessages project)))

[<EntryPoint>]
let main _ =
    let mutable failures = 0
    for name, body in tests do
        try body (); printfn "PASS %s" name
        with error -> failures <- failures + 1; eprintfn "FAIL %s: %s" name error.Message
    printfn "%d/%d reference checks passed" (tests.Count - failures) tests.Count
    if failures = 0 then 0 else 1
