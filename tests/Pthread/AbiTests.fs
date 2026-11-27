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
    let scratch = Path.Combine(Path.GetTempPath(), "fidelity-platform-tests")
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
        use probe = Process.Start(ProcessStartInfo(binary, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true))
        let outTask = probe.StandardOutput.ReadToEndAsync()
        let errTask = probe.StandardError.ReadToEndAsync()
        awaitExit "Run the native Pthread scalar measurement" probe
        let output = outTask.Result.Trim()
        let identity = errTask.Result.Trim()
        if not (String.IsNullOrEmpty identity) then
            eprintfn "%s" identity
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

let private runtimeAbiProbeSource = """#define _GNU_SOURCE
#include <errno.h>
#include <pthread.h>
#include <sched.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define GUARD_MAGIC 0xEFACED0123456789ULL
#define ENV_MAGIC   0x123456789ABCDEF0ULL

typedef struct {
    size_t size;
    size_t alignment;
    size_t word_count;
    uint64_t *words;
    void *ptr;
} GuardedStorage;

static int alloc_guarded(const char *name, size_t size, size_t alignment, GuardedStorage *out) {
    if (alignment != _Alignof(uint64_t) || size == 0 || (size % alignment) != 0) {
        fprintf(stderr, "%s: invalid size=%zu alignment=%zu\n", name, size, alignment);
        return 1;
    }
    size_t words = size / sizeof(uint64_t) + 2;
    uint64_t *buf = (uint64_t *)calloc(words, sizeof(uint64_t));
    if (!buf) {
        fprintf(stderr, "%s: calloc failed\n", name);
        return 1;
    }
    buf[0] = GUARD_MAGIC;
    buf[words - 1] = GUARD_MAGIC;
    uintptr_t p = (uintptr_t)(buf + 1);
    if ((p % alignment) != 0) {
        fprintf(stderr, "%s: unaligned storage pointer\n", name);
        free(buf);
        return 1;
    }
    out->size = size;
    out->alignment = alignment;
    out->word_count = words;
    out->words = buf;
    out->ptr = (void *)(buf + 1);
    return 0;
}

static int check_guards(const char *name, const GuardedStorage *s) {
    if (s->words[0] != GUARD_MAGIC || s->words[s->word_count - 1] != GUARD_MAGIC) {
        fprintf(stderr, "%s: guard canary corrupted (head=0x%llx tail=0x%llx)\n",
                name, (unsigned long long)s->words[0], (unsigned long long)s->words[s->word_count - 1]);
        return 1;
    }
    return 0;
}

static void *observed_arg = NULL;
static uint64_t observed_val = 0;
static int callback_calls = 0;
static int fault_double_callback = 0;

static void *thread_entry(void *argument) {
    callback_calls++;
    observed_arg = argument;
    observed_val = *(uint64_t *)argument;
    if (fault_double_callback) {
        callback_calls++;
    }
    return argument;
}

static int popcount_bytes(const unsigned char *buf, size_t len) {
    int total = 0;
    for (size_t i = 0; i < len; i++) {
        total += __builtin_popcount((unsigned int)buf[i]);
    }
    return total;
}

int main(int argc, char **argv) {
    if (argc < 10) {
        fprintf(stderr, "usage: probe mutex_sz mutex_al cond_sz cond_al cpuset_sz cpuset_al thread_sz thread_al host_cpus [fault]\n");
        return 2;
    }
    size_t mutex_sz  = (size_t)strtoull(argv[1], NULL, 10);
    size_t mutex_al  = (size_t)strtoull(argv[2], NULL, 10);
    size_t cond_sz   = (size_t)strtoull(argv[3], NULL, 10);
    size_t cond_al   = (size_t)strtoull(argv[4], NULL, 10);
    size_t cpuset_sz = (size_t)strtoull(argv[5], NULL, 10);
    size_t cpuset_al = (size_t)strtoull(argv[6], NULL, 10);
    size_t thread_sz = (size_t)strtoull(argv[7], NULL, 10);
    size_t thread_al = (size_t)strtoull(argv[8], NULL, 10);
    int host_cpus    = atoi(argv[9]);
    const char *fault = (argc >= 11) ? argv[10] : "none";
    fault_double_callback = (strcmp(fault, "double-callback") == 0);

    if (mutex_sz < sizeof(pthread_mutex_t)) {
        fprintf(stderr, "pthread_mutex_t storage %zu smaller than glibc sizeof(pthread_mutex_t) %zu\n",
                mutex_sz, sizeof(pthread_mutex_t));
        return 3;
    }
    if (cond_sz < sizeof(pthread_cond_t)) {
        fprintf(stderr, "pthread_cond_t storage %zu smaller than glibc sizeof(pthread_cond_t) %zu\n",
                cond_sz, sizeof(pthread_cond_t));
        return 3;
    }
    if (cpuset_sz < sizeof(cpu_set_t)) {
        fprintf(stderr, "cpu_set_t storage %zu smaller than glibc sizeof(cpu_set_t) %zu\n",
                cpuset_sz, sizeof(cpu_set_t));
        return 3;
    }
    if (thread_sz != sizeof(pthread_t) || thread_al != _Alignof(pthread_t)) {
        fprintf(stderr, "pthread_t declared (%zu,%zu) differs from glibc (%zu,%zu)\n",
                thread_sz, thread_al, sizeof(pthread_t), _Alignof(pthread_t));
        return 3;
    }

    GuardedStorage mutex = {0}, cond = {0}, affinity = {0};
    if (alloc_guarded("pthread_mutex_t", mutex_sz, mutex_al, &mutex) != 0) return 4;
    if (alloc_guarded("pthread_cond_t", cond_sz, cond_al, &cond) != 0) return 4;
    if (alloc_guarded("cpu_set_t", cpuset_sz, cpuset_al, &affinity) != 0) return 4;

    if (pthread_mutex_init((pthread_mutex_t *)mutex.ptr, NULL) != 0) { fprintf(stderr, "pthread_mutex_init failed\n"); return 5; }
    if (pthread_cond_init((pthread_cond_t *)cond.ptr, NULL) != 0) { fprintf(stderr, "pthread_cond_init failed\n"); return 5; }
    if (pthread_mutex_lock((pthread_mutex_t *)mutex.ptr) != 0) { fprintf(stderr, "pthread_mutex_lock failed\n"); return 5; }

    errno = EDOM;
    int trylock_rc = pthread_mutex_trylock((pthread_mutex_t *)mutex.ptr);
    if (strcmp(fault, "clobber-errno") == 0) {
        errno = EBUSY;
    }
    if (trylock_rc != EBUSY) {
        fprintf(stderr, "pthread_mutex_trylock returned %d instead of EBUSY (%d)\n", trylock_rc, EBUSY);
        return 6;
    }
    if (errno != EDOM) {
        fprintf(stderr, "pthread_mutex_trylock clobbered errno: expected EDOM (%d), got %d\n", EDOM, errno);
        return 6;
    }
    if (pthread_mutex_unlock((pthread_mutex_t *)mutex.ptr) != 0) { fprintf(stderr, "pthread_mutex_unlock failed\n"); return 5; }
    if (pthread_cond_broadcast((pthread_cond_t *)cond.ptr) != 0) { fprintf(stderr, "pthread_cond_broadcast failed\n"); return 5; }

    pthread_t thread = 0;
    uint64_t env = ENV_MAGIC;
    void *returned = NULL;
    if (pthread_create(&thread, NULL, thread_entry, &env) != 0) { fprintf(stderr, "pthread_create failed\n"); return 7; }
    if (pthread_join(thread, &returned) != 0) { fprintf(stderr, "pthread_join failed\n"); return 7; }
    if (callback_calls != 1) {
        fprintf(stderr, "pthread_create callback invoked %d times (expected 1)\n", callback_calls);
        return 7;
    }
    if (observed_arg != (void *)&env || observed_val != ENV_MAGIC || returned != (void *)&env) {
        fprintf(stderr, "pthread_create/join explicit environment round-trip mismatch\n");
        return 7;
    }

    if (pthread_cond_destroy((pthread_cond_t *)cond.ptr) != 0) { fprintf(stderr, "pthread_cond_destroy failed\n"); return 5; }
    if (pthread_mutex_destroy((pthread_mutex_t *)mutex.ptr) != 0) { fprintf(stderr, "pthread_mutex_destroy failed\n"); return 5; }
    if (strcmp(fault, "corrupt-guard") == 0) {
        mutex.words[mutex.word_count - 1] ^= 1ULL;
    }
    if (check_guards("pthread_mutex_t", &mutex) != 0) return 8;
    if (check_guards("pthread_cond_t", &cond) != 0) return 8;

    if (sched_getaffinity(0, affinity.size, (cpu_set_t *)affinity.ptr) != 0) {
        fprintf(stderr, "sched_getaffinity failed\n");
        return 9;
    }
    if (check_guards("cpu_set_t", &affinity) != 0) return 8;
    if (strcmp(fault, "drop-affinity-bit") == 0) {
        unsigned char *bytes = (unsigned char *)affinity.ptr;
        for (size_t i = 0; i < affinity.size; i++) {
            if (bytes[i] != 0) {
                bytes[i] &= (unsigned char)(bytes[i] - 1);
                break;
            }
        }
    }
    int allowed = popcount_bytes((const unsigned char *)affinity.ptr, affinity.size);
    int counted = __sched_cpucount(affinity.size, (const cpu_set_t *)affinity.ptr);
    if (allowed <= 0 || counted != allowed || allowed != host_cpus) {
        fprintf(stderr, "cpu_set_t count mismatch: allowed=%d counted=%d host_cpus=%d\n", allowed, counted, host_cpus);
        return 9;
    }
    if (check_guards("cpu_set_t", &affinity) != 0) return 8;

    printf("pthread ABI verified: mutex=%zu, cond=%zu, thread=%zu; explicit environment round trip (calls=%d), direct EBUSY return, affinity=%d CPUs (host=%d)\n",
           mutex.size, cond.size, thread_sz, callback_calls, allowed, host_cpus);
    free(affinity.words);
    free(cond.words);
    free(mutex.words);
    return 0;
}
"""

let private independentHostCpuCount () =
    let lineOpt =
        File.ReadLines("/proc/self/status")
        |> Seq.tryFind (fun l -> l.StartsWith("Cpus_allowed_list:", StringComparison.Ordinal))
    match lineOpt with
    | None -> failtest "Cpus_allowed_list missing from /proc/self/status"
    | Some line ->
        let raw = line.Substring("Cpus_allowed_list:".Length).Trim()
        raw.Split(',', StringSplitOptions.RemoveEmptyEntries)
        |> Array.sumBy (fun part ->
            match part.Split('-') with
            | [| single |] -> int (Int32.Parse(single) >= 0 |> fun ok -> if ok then 1 else 0)
            | [| lo; hi |] -> Int32.Parse(hi) - Int32.Parse(lo) + 1
            | _ -> failtestf "Unexpected Cpus_allowed_list token '%s'" part)

let private runGlibcRuntimeAbiProbe
    (mutexSize: int64, mutexAlign: int64)
    (condSize: int64, condAlign: int64)
    (cpusetSize: int64, cpusetAlign: int64)
    (threadSize: int64, threadAlign: int64)
    (faultMode: string)
    : int * string * string =
    if not (OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture = Architecture.X64) then
        skiptest "The selected Pthread project targets Linux x86_64 LP64"
    let hostCpus = independentHostCpuCount ()
    let scratch = Path.Combine(Path.GetTempPath(), "fidelity-platform-tests")
    Directory.CreateDirectory(scratch) |> ignore
    let directory = Directory.CreateDirectory(Path.Combine(scratch, "pthread-runtime-abi-" + Guid.NewGuid().ToString("N")))
    let binary = Path.Combine(directory.FullName, "runtime-probe")
    try
        let compiler = ProcessStartInfo("clang", UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true)
        for arg in [ "--target=x86_64-unknown-linux-gnu"; "-std=c11"; "-pthread"; "-x"; "c"; "-"; "-o"; binary ] do
            compiler.ArgumentList.Add(arg)
        use clang = Process.Start(compiler)
        let clangOut = clang.StandardOutput.ReadToEndAsync()
        let clangErr = clang.StandardError.ReadToEndAsync()
        clang.StandardInput.Write(runtimeAbiProbeSource)
        clang.StandardInput.Close()
        if not (clang.WaitForExit(30000)) then
            if not clang.HasExited then clang.Kill(true)
            clang.WaitForExit(5000) |> ignore
            failtest "Compile the native glibc Pthread runtime ABI probe timed out after 30 seconds"
        if clang.ExitCode <> 0 then
            failtestf "Compile the native glibc Pthread runtime ABI probe failed (exit %d): %s %s" clang.ExitCode clangErr.Result clangOut.Result

        let psi = ProcessStartInfo(binary, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true)
        for arg in [
            string mutexSize; string mutexAlign
            string condSize; string condAlign
            string cpusetSize; string cpusetAlign
            string threadSize; string threadAlign
            string hostCpus
            faultMode
        ] do
            psi.ArgumentList.Add(arg)
        use probe = Process.Start(psi)
        let outTask = probe.StandardOutput.ReadToEndAsync()
        let errTask = probe.StandardError.ReadToEndAsync()
        if not (probe.WaitForExit(30000)) then
            if not probe.HasExited then probe.Kill(true)
            probe.WaitForExit(5000) |> ignore
            failtest "Native glibc Pthread runtime ABI probe timed out after 30 seconds"
        probe.ExitCode, outTask.Result.Trim(), errTask.Result.Trim()
    finally
        directory.Delete(true)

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
        testCase "live glibc runtime ABI: guarded mutex/cond, direct EBUSY without errno clobber, single callback round-trip, and independent cpu_set_t affinity" <| fun () ->
            let lits = publicLiterals baseline.Value
            let pair name = fst (literal lits name "Size"), fst (literal lits name "Alignment")
            let rc, stdout, stderr =
                runGlibcRuntimeAbiProbe (pair "pthread_mutex_t") (pair "pthread_cond_t") (pair "cpu_set_t") (pair "pthread_t") "none"
            Expect.equal rc 0 ("Live glibc runtime ABI probe failed: " + stderr)
            Expect.stringContains stdout "direct EBUSY return" "Verified direct EBUSY return without errno clobber"
            Expect.stringContains stdout "explicit environment round trip (calls=1)" "Verified single pthread_create/join callback round-trip"
        testCase "negative control: undersized pthread_mutex_t storage is refused against glibc" <| fun () ->
            let lits = publicLiterals baseline.Value
            let pair name = fst (literal lits name "Size"), fst (literal lits name "Alignment")
            let rc, _, stderr =
                runGlibcRuntimeAbiProbe (8L, 8L) (pair "pthread_cond_t") (pair "cpu_set_t") (pair "pthread_t") "none"
            Expect.equal rc 3 "Undersized mutex rejected with exact status"
            Expect.stringContains stderr "pthread_mutex_t storage 8 smaller than glibc sizeof(pthread_mutex_t)" "Exact undersized refusal"
        testCase "fault injection: corrupted storage guard canary is detected" <| fun () ->
            let lits = publicLiterals baseline.Value
            let pair name = fst (literal lits name "Size"), fst (literal lits name "Alignment")
            let rc, _, stderr =
                runGlibcRuntimeAbiProbe (pair "pthread_mutex_t") (pair "pthread_cond_t") (pair "cpu_set_t") (pair "pthread_t") "corrupt-guard"
            Expect.equal rc 8 "Guard corruption detected"
            Expect.stringContains stderr "guard canary corrupted" "Exact guard-canary refusal"
        testCase "fault injection: clobbered errno on pthread_mutex_trylock is detected" <| fun () ->
            let lits = publicLiterals baseline.Value
            let pair name = fst (literal lits name "Size"), fst (literal lits name "Alignment")
            let rc, _, stderr =
                runGlibcRuntimeAbiProbe (pair "pthread_mutex_t") (pair "pthread_cond_t") (pair "cpu_set_t") (pair "pthread_t") "clobber-errno"
            Expect.equal rc 6 "Errno clobber detected"
            Expect.stringContains stderr "clobbered errno" "Exact errno-preservation refusal"
        testCase "fault injection: duplicated pthread callback invocation is detected" <| fun () ->
            let lits = publicLiterals baseline.Value
            let pair name = fst (literal lits name "Size"), fst (literal lits name "Alignment")
            let rc, _, stderr =
                runGlibcRuntimeAbiProbe (pair "pthread_mutex_t") (pair "pthread_cond_t") (pair "cpu_set_t") (pair "pthread_t") "double-callback"
            Expect.equal rc 7 "Duplicate callback detected"
            Expect.stringContains stderr "callback invoked 2 times (expected 1)" "Exact callback multiplicity refusal"
        testCase "fault injection: dropped cpu_set_t affinity bit disagrees with independent /proc/self/status host count" <| fun () ->
            let lits = publicLiterals baseline.Value
            let pair name = fst (literal lits name "Size"), fst (literal lits name "Alignment")
            let rc, _, stderr =
                runGlibcRuntimeAbiProbe (pair "pthread_mutex_t") (pair "pthread_cond_t") (pair "cpu_set_t") (pair "pthread_t") "drop-affinity-bit"
            Expect.equal rc 9 "Affinity bit drop detected against independent host count"
            Expect.stringContains stderr "cpu_set_t count mismatch:" "Exact affinity mismatch refusal"
    ]
