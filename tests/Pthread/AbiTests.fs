module PthreadAbiTests

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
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

let private withLiteral (project: ProjectCheckResult) name field before after =
    let value, range = literal (publicLiterals project) name field
    Expect.equal value before "Selected public literal before the edit"
    Expect.equal range.Start.Line range.End.Line "Integer literal spans a single source line"
    let source = project.SourceFiles |> List.find (fun (path, _) -> path = range.File) |> snd
    let lines = source.Split('\n')
    let index = range.Start.Line - 1
    lines.[index] <- lines.[index].Remove(range.Start.Column, range.End.Column - range.Start.Column).Insert(range.Start.Column, after)
    check (Map.ofList [range.File, String.concat "\n" lines])

let private scalarProbeSource = """#include <pthread.h>
#include <stdio.h>
#if !defined(__x86_64__) || !defined(__linux__) || !defined(__GLIBC__)
#error "expected Linux x86_64 with glibc"
#endif
_Static_assert(sizeof(int) == 4 && sizeof(long) == 8 && sizeof(void *) == 8, "expected LP64");
int main(void) {
    fprintf(stderr, "Pthread ABI: x86_64 Linux, clang %s, glibc headers %d.%d\n",
            __clang_version__, __GLIBC__, __GLIBC_MINOR__);
    printf("%zu %zu %zu %zu\n", sizeof(pthread_t), _Alignof(pthread_t),
           sizeof(unsigned long), _Alignof(unsigned long));
    return 0;
}
"""

let private awaitExit operation (child: Process) =
    if not (child.WaitForExit(30000)) then
        if not child.HasExited then child.Kill(true)
        child.WaitForExit(5000) |> ignore
        failtestf "%s timed out after 30 seconds" operation
    Expect.equal child.ExitCode 0 operation

let private nativeScalarLayout () =
    if not (OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture = Architecture.X64) then
        skiptest "The selected Pthread project targets Linux x86_64 LP64"
    let scratch = Path.Combine(__SOURCE_DIRECTORY__, "../../artifacts/scratch")
    Directory.CreateDirectory(scratch) |> ignore
    let directory = Directory.CreateDirectory(Path.Combine(scratch, "pthread-abi-" + Guid.NewGuid().ToString("N")))
    let binary = Path.Combine(directory.FullName, "measure")
    try
        let compiler = ProcessStartInfo("clang", UseShellExecute = false, RedirectStandardInput = true)
        for arg in ["--target=x86_64-unknown-linux-gnu"; "-std=c11"; "-x"; "c"; "-"; "-o"; binary] do
            compiler.ArgumentList.Add(arg)
        use clang = Process.Start(compiler)
        clang.StandardInput.Write(scalarProbeSource)
        clang.StandardInput.Close()
        awaitExit "Compile the native Pthread scalar measurement" clang
        use probe = Process.Start(ProcessStartInfo(binary, UseShellExecute = false, RedirectStandardOutput = true))
        awaitExit "Run the native Pthread scalar measurement" probe
        let output = probe.StandardOutput.ReadToEnd().Trim()
        match output.Split(' ') |> Array.map Int64.Parse with
        | [| ps; pa; us; ua |] -> [("pthread_t", ps, pa); ("unsigned long", us, ua)]
        | _ -> failtestf "Expected four native Pthread size/alignment measurements, got %s" output
    finally
        directory.Delete(true)

let private scalarDisagreements project measurements =
    let literals = publicLiterals project
    [ for nativeType, size, alignment in measurements do
          for field, measured in ["Size", size; "Alignment", alignment] do
              let declared, _ = literal literals "pthread_t" field
              if declared <> measured then
                  yield sprintf "pthread_t.%s literal %d disagrees with native %s %d" field declared nativeType measured ]

let private recordDisagreements project =
    let literals = publicLiterals project
    let number name field = literal literals name field |> fst
    let descriptors = PlatformResolution.readDescriptors project.CheckResult.Graph
    Expect.isEmpty descriptors.Findings "Pthread project descriptor findings"
    // Farscape #227, comment 11451: same-clang-pair/{ubuntu,arch}/abi/measured.txt, rows 1–4.
    // https://forge.spkez.dev/FidelityFramework/Farscape/issues/227#issuecomment-11451
    [ for name, size, alignment in ["cpu_set_t", 128, 8; "pthread_mutex_t", 40, 8; "pthread_cond_t", 48, 8] do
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
    let native = lazy (nativeScalarLayout ())
    testList "Pthread public ABI" [
        testCase "selected record layouts match their literals and archived native measurements" <| fun () ->
            Expect.isEmpty (recordDisagreements baseline.Value) "Pthread record ABI disagreements"
        testCase "ABI check detects disagreement when only the selected mutex Size literal changes" <| fun () ->
            let changed = withLiteral baseline.Value "pthread_mutex_t" "Size" 40L "41"
            Expect.equal (recordDisagreements changed) ["pthread_mutex_t.Size literal 41 disagrees with descriptor 40"]
                "Only the selected public literal disagrees"
        testCase "selected pthread_t matches native pthread_t and unsigned long size and alignment" <| fun () ->
            Expect.isEmpty (scalarDisagreements baseline.Value native.Value) "Native scalar ABI disagreements"
        for field, changedValue in ["Size", "9"; "Alignment", "16"] do
            testCase ("changing only pthread_t." + field + " disagrees with both native C types") <| fun () ->
                let changed = withLiteral baseline.Value "pthread_t" field 8L changedValue
                Expect.isEmpty (recordDisagreements changed) "The edited scalar leaves all checked records intact"
                Expect.equal (scalarDisagreements changed native.Value)
                    [for cType in ["pthread_t"; "unsigned long"] ->
                         sprintf "pthread_t.%s literal %s disagrees with native %s 8" field changedValue cType]
                    ("Exactly two native " + field + " disagreements")
    ]
