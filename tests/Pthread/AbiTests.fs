module PthreadAbiTests

open System
open System.IO
open Expecto
open Clef.Compiler.Project
open Clef.Compiler.PSGSaturation.SemanticGraph
open Clef.Compiler.PSGSaturation.SemanticGraph.Types

let private projectPath =
    Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../../Environments/Linux/x86_64/Fidelity.Pthread.fidproj"))

let private check overrides =
    match ProjectChecker.checkProjectWithVolatile projectPath overrides with
    | Error message -> failtest message
    | Ok result when ProjectChecker.hasErrors result ->
        ProjectChecker.getErrorMessages result |> String.concat "\n" |> failtest
    | Ok result -> result

let private publicLiterals (project: ProjectCheckResult) =
    let graph = project.CheckResult.Graph
    let selected =
        project.Options.SourceFiles
        |> List.map (fun path -> Path.GetFullPath(Path.Combine(project.Options.ProjectDirectory, path)))
        |> Set.ofList
    graph.Nodes
    |> Map.toList
    |> List.choose (fun (_, node) ->
        match node.Kind with
        | SemanticKind.Binding (("Size" | "Alignment"), false, _, _) when selected.Contains node.Range.File ->
            match PlatformResolution.qualifiedExportName graph node, List.tryLast node.Children with
            | Some name, Some rhs ->
                match PlatformResolution.valuePath graph rhs, PlatformResolution.int64Of graph rhs with
                | Some ({ Kind = SemanticKind.Literal _ } as value, _), Some number when value.Range.File = node.Range.File ->
                    Some (name, (number, value.Range))
                | _ -> None
            | _ -> None
        | _ -> None)
    |> List.groupBy fst
    |> Map.ofList

let private literal literals typeName field =
    let name = "Fidelity.Pthread.Types." + typeName + "." + field
    match Map.tryFind name literals with
    | Some [_, value] -> value
    | _ -> failtestf "Expected one immutable selected integer binding for %s" name

let private disagreements project =
    let literals = publicLiterals project
    let number name field = literal literals name field |> fst
    let descriptors = PlatformResolution.readDescriptors project.CheckResult.Graph
    Expect.isEmpty descriptors.Findings "Pthread project descriptor findings"
    // Farscape #227, comment 11451: same-clang-pair/{ubuntu,arch}/abi/measured.txt, rows 1–4.
    // https://forge.spkez.dev/FidelityFramework/Farscape/issues/227#issuecomment-11451
    [ if (number "pthread_t" "Size", number "pthread_t" "Alignment") <> (8L, 8L) then
          yield "pthread_t declared LP64 Size/Alignment differs from native unsigned long (8/8)"
      for name, size, alignment in ["cpu_set_t", 128, 8; "pthread_mutex_t", 40, 8; "pthread_cond_t", 48, 8] do
          match descriptors.Layouts |> List.filter (fun row -> row.Name = name) with
          | [row] ->
              for field, observed, expected in ["Size", row.Size, size; "Alignment", row.Alignment, alignment] do
                  match observed with
                  | None -> yield sprintf "%s.%s missing from checked descriptor" name field
                  | Some value ->
                      let published = number name field
                      if published <> int64 value then
                          yield sprintf "%s.%s literal %d disagrees with descriptor %d" name field published value
                      if value <> expected then
                          yield sprintf "%s.%s descriptor %d differs from native %d" name field value expected
          | rows -> yield sprintf "%s expected one checked descriptor, found %d" name rows.Length ]

let tests =
    let baseline = lazy (check Map.empty)
    testList "Pthread public ABI" [
        testCase "selected record layouts and declared LP64 scalar agree with native measurements" <| fun () ->
            Expect.isEmpty (disagreements baseline.Value) "Pthread public ABI disagreements"
        testCase "ABI check detects disagreement when only the selected mutex Size literal changes" <| fun () ->
            let project = baseline.Value
            let size, range = literal (publicLiterals project) "pthread_mutex_t" "Size"
            let source = project.SourceFiles |> List.find (fun (path, _) -> path = range.File) |> snd
            let lines = source.Split('\n')
            let line = lines.[range.Start.Line - 1]
            let width = range.End.Column - range.Start.Column
            Expect.equal range.Start.Line range.End.Line "Integer literal spans a single source line"
            Expect.equal size 40L "Selected mutex Size agrees with native baseline before the fault"
            lines.[range.Start.Line - 1] <- line.Remove(range.Start.Column, width).Insert(range.Start.Column, "41")
            let changed = check (Map.ofList [range.File, String.concat "\n" lines])
            Expect.equal (disagreements changed) ["pthread_mutex_t.Size literal 41 disagrees with descriptor 40"]
                "Only the selected public literal disagrees"
    ]
