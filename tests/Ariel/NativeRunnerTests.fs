module PlatformNativeRunners

open System
open System.Diagnostics
open System.Globalization
open System.IO
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text.RegularExpressions
open Expecto
open Clef.Compiler.Syntax
open Clef.Compiler.NativeService
open Clef.Compiler.PSGSaturation.SemanticGraph
open Clef.Compiler.PSGSaturation.SemanticGraph.Types

let private repoRoot =
    Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../.."))

let private scratchRoot () =
    Path.Combine(Path.GetTempPath(), "fidelity-platform-tests")

let arielStages = [ "Allocation"; "CreateJoin"; "EmptyOutput"; "Startup"; "Affinity"; "Lifecycle" ]
let waylandStages = [ "InterfaceTables"; "ResvgIdentity" ]
let expectedEmptyOutputMessage = "Foreign reference newthread requires at least one element"

type NativeRunnerOptions = {
    ComposerDll: string
    Stages: string list option
    ArtifactsDir: string option
}

let parseNativeRunnerOptions (rest: string list) : Result<NativeRunnerOptions, string> =
    let defaultComposer =
        Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../../../Composer/src/bin/Debug/net10.0/Composer.dll"))
    let rec loop composerOpt stagesOpt artifactsOpt remaining =
        match remaining with
        | [] ->
            Ok { ComposerDll = composerOpt |> Option.defaultValue defaultComposer; Stages = stagesOpt; ArtifactsDir = artifactsOpt }
        | "--composer" :: path :: tail when not (path.StartsWith("-", StringComparison.Ordinal)) ->
            if composerOpt.IsSome then
                Error "Duplicate --composer option"
            else
                loop (Some path) stagesOpt artifactsOpt tail
        | "--composer" :: _ ->
            Error "Missing valid path after --composer"
        | "--artifacts-dir" :: path :: tail when not (path.StartsWith("-", StringComparison.Ordinal)) ->
            if artifactsOpt.IsSome then
                Error "Duplicate --artifacts-dir option"
            else
                loop composerOpt stagesOpt (Some path) tail
        | "--artifacts-dir" :: _ ->
            Error "Missing valid path after --artifacts-dir"
        | "--stages" :: tail ->
            if stagesOpt.IsSome then
                Error "Duplicate --stages option"
            else
                let rec takeStages acc (items: string list) =
                    match items with
                    | s :: more when not (s.StartsWith("-", StringComparison.Ordinal)) -> takeStages (s :: acc) more
                    | _ -> List.rev acc, items
                let picked, after = takeStages [] tail
                if List.isEmpty picked then
                    Error "Expected at least one stage name after --stages"
                elif (picked |> List.distinct |> List.length) <> picked.Length then
                    Error "Duplicate stage name in --stages"
                else
                    loop composerOpt (Some picked) artifactsOpt after
        | unknown :: _ ->
            Error ("Unknown option: " + unknown)
    loop None None None rest

/// Parse a Linux cpuset range list (e.g. "0-3,5,8-9") into sorted distinct CPU IDs.
let parseCpuList (spec: string) : Result<int list, string> =
    let trimmed = if isNull spec then "" else spec.Trim()
    if String.IsNullOrEmpty trimmed then
        Error "CPU affinity mask list is empty"
    else
        let parts = trimmed.Split(',', StringSplitOptions.None)
        let rec loop acc idx =
            if idx >= parts.Length then
                Ok (acc |> List.distinct |> List.sort)
            else
                let token = parts.[idx].Trim()
                if String.IsNullOrEmpty token then
                    Error (sprintf "Empty token in CPU affinity list '%s'" trimmed)
                elif token.Contains('-') then
                    match token.Split('-') with
                    | [| loRaw; hiRaw |] ->
                        match Int32.TryParse(loRaw, NumberStyles.Integer, CultureInfo.InvariantCulture),
                              Int32.TryParse(hiRaw, NumberStyles.Integer, CultureInfo.InvariantCulture) with
                        | (true, lo), (true, hi) when lo >= 0 && hi >= lo ->
                            loop ([ lo .. hi ] @ acc) (idx + 1)
                        | _ -> Error (sprintf "Invalid CPU range '%s' in '%s'" token trimmed)
                    | _ -> Error (sprintf "Malformed CPU range '%s' in '%s'" token trimmed)
                else
                    match Int32.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture) with
                    | true, cpu when cpu >= 0 -> loop (cpu :: acc) (idx + 1)
                    | _ -> Error (sprintf "Invalid CPU id '%s' in '%s'" token trimmed)
        loop [] 0

let readAllowedCpus () : Result<int list, string> =
    if not (File.Exists "/proc/self/status") then
        Error "/proc/self/status is unavailable on this host"
    else
        let lineOpt =
            File.ReadLines("/proc/self/status")
            |> Seq.tryFind (fun l -> l.StartsWith("Cpus_allowed_list:", StringComparison.Ordinal))
        match lineOpt with
        | None -> Error "Cpus_allowed_list entry missing from /proc/self/status"
        | Some line ->
            let value = line.Substring("Cpus_allowed_list:".Length)
            parseCpuList value

let affinityTestSizes (allowed: int list) : int list =
    let n = allowed.Length
    if n <= 0 then []
    else [ 1; min 3 n; n ] |> List.distinct |> List.sort

let checkAffinityExitCode (size: int) (budget: int) (exitCode: int) : Result<unit, string> =
    let expected = min size budget
    if exitCode = expected then Ok ()
    else Error (sprintf "Affinity count: expected %d (min(mask=%d, budget=%d)), got %d" expected size budget exitCode)

let checkEmptyRejectionOutcome (signaled: bool) (signalNum: int) (exitCode: int) (output: string) : Result<unit, string> =
    let sigAbrt = 6
    if not signaled || signalNum <> sigAbrt then
        Error (sprintf "Empty pthread output: expected SIGABRT (%d), got signaled=%b signal=%d exit=%d; output: %s" sigAbrt signaled signalNum exitCode output)
    elif not (output.Contains(expectedEmptyOutputMessage, StringComparison.Ordinal)) then
        Error (sprintf "Empty pthread output: missing expected message '%s'; got: %s" expectedEmptyOutputMessage output)
    else
        Ok ()

/// Read carrier_budget directly from Clef source text via standalone CCS parse + check
/// (failing closed on any parse/type error or missing/non-positive literal).
let readCarrierBudgetFromSource (filePath: string) (source: string) : Result<int, string> =
    match parseAndCheck source filePath with
    | ParseFailure errors ->
        Error (sprintf "Parse errors in %s: %s" filePath (String.concat "; " errors))
    | CheckFailure checkResult ->
        let msgs = checkResult.Diagnostics |> List.map (fun d -> d.Message)
        Error (sprintf "CCS errors in %s: %s" filePath (String.concat "; " msgs))
    | Success checkResult ->
        let graph = checkResult.Graph
        let matches =
            graph.Nodes
            |> Map.toList
            |> List.choose (fun (_, node) ->
                match node.Kind with
                | SemanticKind.Binding ("carrier_budget", false, _, _) ->
                    List.tryLast node.Children |> Option.bind (PlatformResolution.int64Of graph)
                | _ -> None)
        match matches with
        | [ v ] when v > 0L && v <= int64 Int32.MaxValue -> Ok (int v)
        | [ v ] -> Error (sprintf "carrier_budget must be positive int32, got %d" v)
        | [] -> Error ("carrier_budget binding not found in " + filePath)
        | many -> Error (sprintf "Expected one positive carrier_budget binding, found %d" many.Length)

let readCarrierBudget () : Result<int, string> =
    let capPath = Path.Combine(repoRoot, "Environments/Linux/x86_64/Ariel/Capabilities.clef")
    if not (File.Exists capPath) then
        Error ("Capabilities.clef not found at " + capPath)
    else
        try
            readCarrierBudgetFromSource capPath (File.ReadAllText capPath)
        with ex ->
            Error (sprintf "Failed to read %s: %s" capPath ex.Message)

let private ptySigabrtRunnerSource = """#define _GNU_SOURCE
#include <errno.h>
#include <pty.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/resource.h>
#include <sys/wait.h>
#include <unistd.h>

int main(int argc, char **argv) {
    if (argc < 2) {
        fprintf(stderr, "usage: pty-runner <binary>\n");
        return 2;
    }
    int master = -1, slave = -1;
    if (openpty(&master, &slave, NULL, NULL, NULL) != 0) {
        perror("openpty");
        return 2;
    }
    pid_t pid = fork();
    if (pid < 0) {
        perror("fork");
        close(master);
        close(slave);
        return 2;
    }
    if (pid == 0) {
        close(master);
        struct rlimit rl = { 0, 0 };
        setrlimit(RLIMIT_CORE, &rl);
        dup2(slave, STDOUT_FILENO);
        dup2(slave, STDERR_FILENO);
        if (slave > STDERR_FILENO) close(slave);
        execv(argv[1], &argv[1]);
        _exit(127);
    }
    close(slave);
    char buf[4096];
    for (;;) {
        ssize_t n = read(master, buf, sizeof(buf));
        if (n > 0) {
            fwrite(buf, 1, (size_t)n, stdout);
        } else if (n == 0 || (n < 0 && errno == EIO)) {
            break;
        } else if (errno == EINTR) {
            continue;
        } else {
            break;
        }
    }
    close(master);
    int status = 0;
    if (waitpid(pid, &status, 0) < 0) {
        perror("waitpid");
        return 2;
    }
    fflush(stdout);
    if (WIFSIGNALED(status)) {
        fprintf(stderr, "PTY_STATUS signaled=1 signal=%d exit=0\n", WTERMSIG(status));
    } else if (WIFEXITED(status)) {
        fprintf(stderr, "PTY_STATUS signaled=0 signal=0 exit=%d\n", WEXITSTATUS(status));
    } else {
        fprintf(stderr, "PTY_STATUS signaled=0 signal=0 exit=255\n");
    }
    return 0;
}
"""

/// Dedicated launcher that applies RLIMIT_CORE=0 and sched_setaffinity before execv,
/// and writes its final AFFINITY_STATUS line to a dedicated O_CLOEXEC status file so
/// neither launcher exit status 1 nor child stderr output can spoof the probe result.
let private affinityLauncherSource = """#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <sched.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/resource.h>
#include <sys/wait.h>
#include <unistd.h>

int main(int argc, char **argv) {
    if (argc < 4) {
        fprintf(stderr, "AFFINITY_LAUNCHER_ERROR usage: affinity-launcher <status_file> <cpu_csv> <binary>\n");
        return 2;
    }
    int status_fd = open(argv[1], O_WRONLY | O_CREAT | O_TRUNC | O_CLOEXEC, 0600);
    if (status_fd < 0) {
        fprintf(stderr, "AFFINITY_LAUNCHER_ERROR open status file errno=%d\n", errno);
        return 2;
    }
    cpu_set_t set;
    CPU_ZERO(&set);
    char *copy = strdup(argv[2]);
    if (!copy) { close(status_fd); return 2; }
    char *saveptr = NULL;
    int added = 0;
    for (char *tok = strtok_r(copy, ",", &saveptr); tok != NULL; tok = strtok_r(NULL, ",", &saveptr)) {
        char *end = NULL;
        long cpu = strtol(tok, &end, 10);
        if (!end || *end != '\0' || cpu < 0 || cpu >= CPU_SETSIZE) {
            fprintf(stderr, "AFFINITY_LAUNCHER_ERROR invalid cpu id '%s'\n", tok);
            free(copy);
            close(status_fd);
            return 2;
        }
        CPU_SET((int)cpu, &set);
        added++;
    }
    free(copy);
    if (added == 0) {
        fprintf(stderr, "AFFINITY_LAUNCHER_ERROR empty cpu set\n");
        close(status_fd);
        return 2;
    }

    int errpipe[2];
    if (pipe2(errpipe, O_CLOEXEC) != 0) {
        fprintf(stderr, "AFFINITY_LAUNCHER_ERROR pipe2 errno=%d\n", errno);
        close(status_fd);
        return 2;
    }
    pid_t pid = fork();
    if (pid < 0) {
        fprintf(stderr, "AFFINITY_LAUNCHER_ERROR fork errno=%d\n", errno);
        close(errpipe[0]);
        close(errpipe[1]);
        close(status_fd);
        return 2;
    }
    if (pid == 0) {
        close(status_fd);
        close(errpipe[0]);
        struct rlimit rl = { 0, 0 };
        setrlimit(RLIMIT_CORE, &rl);
        if (sched_setaffinity(0, sizeof(set), &set) != 0) {
            int e = errno;
            (void)write(errpipe[1], &e, sizeof(e));
            _exit(126);
        }
        execv(argv[3], &argv[3]);
        int e = errno;
        (void)write(errpipe[1], &e, sizeof(e));
        _exit(127);
    }
    close(errpipe[1]);
    int child_errno = 0;
    ssize_t n = read(errpipe[0], &child_errno, sizeof(child_errno));
    close(errpipe[0]);

    int status = 0;
    if (waitpid(pid, &status, 0) < 0) {
        fprintf(stderr, "AFFINITY_LAUNCHER_ERROR waitpid errno=%d\n", errno);
        close(status_fd);
        return 2;
    }
    if (n > 0) {
        fprintf(stderr, "AFFINITY_LAUNCHER_ERROR pre-exec failed errno=%d (%s)\n", child_errno, strerror(child_errno));
        close(status_fd);
        return 2;
    }
    FILE *sf = fdopen(status_fd, "w");
    if (!sf) {
        fprintf(stderr, "AFFINITY_LAUNCHER_ERROR fdopen errno=%d\n", errno);
        close(status_fd);
        return 2;
    }
    if (WIFSIGNALED(status)) {
        fprintf(sf, "AFFINITY_STATUS exec=1 signaled=1 signal=%d exit=0\n", WTERMSIG(status));
    } else if (WIFEXITED(status)) {
        fprintf(sf, "AFFINITY_STATUS exec=1 signaled=0 signal=0 exit=%d\n", WEXITSTATUS(status));
    } else {
        fprintf(sf, "AFFINITY_STATUS exec=1 signaled=0 signal=0 exit=255\n");
    }
    fclose(sf);
    return 0;
}
"""

let private runProcess (fileName: string) (args: string list) (workingDir: string) (timeoutMs: int) : Result<int * string * string, string> =
    let psi = ProcessStartInfo(fileName, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = workingDir)
    for a in args do psi.ArgumentList.Add(a)
    try
        use proc = Process.Start(psi)
        let outTask = proc.StandardOutput.ReadToEndAsync()
        let errTask = proc.StandardError.ReadToEndAsync()
        if not (proc.WaitForExit(timeoutMs)) then
            if not proc.HasExited then proc.Kill(true)
            proc.WaitForExit(5000) |> ignore
            Error (sprintf "Process '%s' timed out after %d ms" fileName timeoutMs)
        else
            Ok (proc.ExitCode, outTask.Result, errTask.Result)
    with ex ->
        Error (sprintf "Failed to launch '%s': %s" fileName ex.Message)

let private compileCSource (source: string) (extraArgs: string list) (outputPath: string) : Result<unit, string> =
    let psi = ProcessStartInfo("clang", UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true)
    for arg in [ "-std=c11"; "-x"; "c"; "-"; "-o"; outputPath ] @ extraArgs do
        psi.ArgumentList.Add(arg)
    try
        use proc = Process.Start(psi)
        let outTask = proc.StandardOutput.ReadToEndAsync()
        let errTask = proc.StandardError.ReadToEndAsync()
        proc.StandardInput.Write(source)
        proc.StandardInput.Close()
        if not (proc.WaitForExit(30000)) then
            if not proc.HasExited then proc.Kill(true)
            proc.WaitForExit(5000) |> ignore
            Error "clang timed out compiling helper"
        elif proc.ExitCode <> 0 then
            Error (sprintf "clang exited %d: %s %s" proc.ExitCode errTask.Result outTask.Result)
        else
            Ok ()
    with ex ->
        Error (sprintf "Failed to launch clang: %s" ex.Message)

let runEmptyOutputRejectionGate (workDir: string) (binaryPath: string) : Result<unit, string> =
    let runnerBin = Path.Combine(workDir, "pty-sigabrt-runner-" + Guid.NewGuid().ToString("N"))
    match compileCSource ptySigabrtRunnerSource [ "-lutil" ] runnerBin with
    | Error e -> Error e
    | Ok () ->
        try
            runProcess runnerBin [ binaryPath ] repoRoot 15000
            |> Result.bind (fun (rc, stdout, stderr) ->
                if rc <> 0 then
                    Error (sprintf "PTY runner failed with exit %d: %s" rc stderr)
                else
                    let statusLine =
                        stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                        |> Array.tryFind (fun l -> l.StartsWith("PTY_STATUS ", StringComparison.Ordinal))
                    match statusLine with
                    | None -> Error (sprintf "PTY runner emitted no status line; stderr=%s" stderr)
                    | Some line ->
                        let kv =
                            line.Substring("PTY_STATUS ".Length).Split(' ', StringSplitOptions.RemoveEmptyEntries)
                            |> Array.choose (fun part ->
                                match part.Split('=') with
                                | [| k; v |] -> Some (k, v)
                                | _ -> None)
                            |> Map.ofArray
                        let signaled = Map.tryFind "signaled" kv = Some "1"
                        let sigNum = Map.tryFind "signal" kv |> Option.bind (fun s -> match Int32.TryParse s with true, n -> Some n | _ -> None) |> Option.defaultValue 0
                        let exitCode = Map.tryFind "exit" kv |> Option.bind (fun s -> match Int32.TryParse s with true, n -> Some n | _ -> None) |> Option.defaultValue -1
                        checkEmptyRejectionOutcome signaled sigNum exitCode stdout)
        finally
            try if File.Exists runnerBin then File.Delete runnerBin with _ -> ()

let runAffinityWithSpec (workDir: string) (cpuSpec: string) (binaryPath: string) : Result<int, string> =
    let token = Guid.NewGuid().ToString("N")
    let launcherBin = Path.Combine(workDir, "affinity-launcher-" + token)
    let statusFile = Path.Combine(workDir, "affinity-status-" + token + ".txt")
    match compileCSource affinityLauncherSource [] launcherBin with
    | Error e -> Error e
    | Ok () ->
        try
            runProcess launcherBin [ statusFile; cpuSpec; binaryPath ] repoRoot 15000
            |> Result.bind (fun (rc, _, stderr) ->
                if rc <> 0 then
                    Error (sprintf "Affinity launcher refused (%d): %s" rc (stderr.Trim()))
                elif not (File.Exists statusFile) then
                    Error (sprintf "Affinity launcher wrote no isolated status file; stderr=%s" (stderr.Trim()))
                else
                    let statusText = File.ReadAllText(statusFile)
                    let statusLine =
                        statusText.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                        |> Array.tryFind (fun l -> l.StartsWith("AFFINITY_STATUS ", StringComparison.Ordinal))
                    match statusLine with
                    | None -> Error (sprintf "Affinity launcher produced no AFFINITY_STATUS line in status file; content=%s" (statusText.Trim()))
                    | Some line ->
                        let kv =
                            line.Substring("AFFINITY_STATUS ".Length).Split(' ', StringSplitOptions.RemoveEmptyEntries)
                            |> Array.choose (fun part ->
                                match part.Split('=') with
                                | [| k; v |] -> Some (k, v)
                                | _ -> None)
                            |> Map.ofArray
                        if Map.tryFind "exec" kv <> Some "1" then
                            Error ("Affinity launcher did not confirm child execution: " + line)
                        elif Map.tryFind "signaled" kv = Some "1" then
                            Error ("Affinity probe terminated by signal: " + line)
                        else
                            match Map.tryFind "exit" kv |> Option.bind (fun s -> match Int32.TryParse s with true, n -> Some n | _ -> None) with
                            | Some code -> Ok code
                            | None -> Error ("Affinity launcher reported unparseable exit status: " + line))
        finally
            try if File.Exists launcherBin then File.Delete launcherBin with _ -> ()
            try if File.Exists statusFile then File.Delete statusFile with _ -> ()

let runAffinityGate (workDir: string) (binaryPath: string) (budget: int) : Result<unit, string> =
    readAllowedCpus ()
    |> Result.bind (fun allowed ->
        let sizes = affinityTestSizes allowed
        let rec loop remaining =
            match remaining with
            | [] -> Ok ()
            | size :: rest ->
                let cpuSpec =
                    allowed
                    |> List.take size
                    |> List.map string
                    |> String.concat ","
                runAffinityWithSpec workDir cpuSpec binaryPath
                |> Result.bind (checkAffinityExitCode size budget)
                |> Result.bind (fun () -> loop rest)
        loop sizes)

let copyFreshIntermediates (intermediateRoot: string) (beganUtc: DateTime) (destRoot: string) : int =
    if not (Directory.Exists intermediateRoot) then 0
    else
        let mutable copied = 0
        for filePath in Directory.EnumerateFiles(intermediateRoot, "*", SearchOption.AllDirectories) do
            if File.GetLastWriteTimeUtc(filePath) >= beganUtc then
                let rel = Path.GetRelativePath(intermediateRoot, filePath)
                let dest = Path.Combine(destRoot, rel)
                let parent = Path.GetDirectoryName(dest)
                if not (String.IsNullOrEmpty parent) then Directory.CreateDirectory(parent) |> ignore
                File.Copy(filePath, dest, true)
                copied <- copied + 1
        copied

let private runProcessToLog (fileName: string) (args: string list) (workingDir: string) (logPath: string) (timeoutMs: int) : Result<int, string> =
    let psi = ProcessStartInfo(fileName, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = workingDir)
    for a in args do psi.ArgumentList.Add(a)
    try
        use logWriter = new StreamWriter(logPath, false)
        let writeLock = obj ()
        let mutable closed = false
        let appendLine (line: string) =
            if not (isNull line) then
                lock writeLock (fun () ->
                    if not closed then
                        logWriter.WriteLine(line)
                        logWriter.Flush())
        use proc = new Process(StartInfo = psi)
        proc.OutputDataReceived.Add(fun e -> appendLine e.Data)
        proc.ErrorDataReceived.Add(fun e -> appendLine e.Data)
        if not (proc.Start()) then
            Error (sprintf "Failed to start '%s'" fileName)
        else
            proc.BeginOutputReadLine()
            proc.BeginErrorReadLine()
            let exited = proc.WaitForExit(timeoutMs)
            if not exited then
                if not proc.HasExited then proc.Kill(true)
                proc.WaitForExit(5000) |> ignore
                lock writeLock (fun () -> closed <- true)
                Error (sprintf "Process '%s' timed out after %d ms" fileName timeoutMs)
            else
                proc.WaitForExit()
                lock writeLock (fun () -> closed <- true)
                Ok proc.ExitCode
    with ex ->
        Error (sprintf "Failed to run '%s': %s" fileName ex.Message)

let private ansiRegex = Regex(@"\x1b\[[0-9;]*m", RegexOptions.Compiled)

let private summarizeCompileFailure (compileLog: string) : string =
    if not (File.Exists compileLog) then "(compile log missing)"
    else
        let lines = File.ReadAllLines(compileLog) |> Array.map (fun l -> ansiRegex.Replace(l, ""))
        let errorLines =
            lines
            |> Array.filter (fun l ->
                l.Contains(": error ", StringComparison.OrdinalIgnoreCase)
                || l.Contains("Error:", StringComparison.OrdinalIgnoreCase)
                || l.Contains("Exception", StringComparison.Ordinal))
        let tail = if lines.Length > 40 then lines.[lines.Length - 40 ..] else lines
        let errSection =
            if Array.isEmpty errorLines then ""
            else "--- error lines ---\n" + String.concat "\n" (errorLines |> Array.truncate 40) + "\n"
        errSection + "--- tail ---\n" + String.concat "\n" tail

let checkFreshCompiledBinary (binaryPath: string) (beganUtc: DateTime) : Result<string, string> =
    if not (File.Exists binaryPath) then
        Error (sprintf "Compile did not produce executable at %s" binaryPath)
    else
        let writtenUtc = File.GetLastWriteTimeUtc(binaryPath)
        if writtenUtc < beganUtc then
            Error (sprintf "Executable %s predates compile start (%s < %s)" binaryPath (writtenUtc.ToString("O")) (beganUtc.ToString("O")))
        else
            let bytes = File.ReadAllBytes(binaryPath)
            let digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()
            Ok digest

/// Compile a single native stage into an empty stage directory so an earlier run's binary
/// or intermediates can never masquerade as current evidence.
let runStageCompile
    (stage: string)
    (stageDir: string)
    (intermediateRoot: string)
    (compileTool: string)
    (compileArgs: string list)
    (workingDir: string)
    (compileTimeoutMs: int)
    : Result<string * string, string> =
    if Directory.Exists(stageDir) && (Directory.EnumerateFileSystemEntries(stageDir) |> Seq.isEmpty |> not) then
        Error (sprintf "Stage artifact directory must be empty before compile (refusing potential stale artifacts in %s)" stageDir)
    else
        Directory.CreateDirectory(stageDir) |> ignore
        let binary = Path.Combine(stageDir, "probe")
        let compileLog = Path.Combine(stageDir, "compile.log")
        let beganUtc = DateTime.UtcNow
        match runProcessToLog compileTool compileArgs workingDir compileLog compileTimeoutMs with
        | Error msg ->
            Error (sprintf "%s: %s (see %s)" stage msg compileLog)
        | Ok rc ->
            copyFreshIntermediates intermediateRoot beganUtc (Path.Combine(stageDir, "intermediates")) |> ignore
            if rc <> 0 then
                Error (sprintf "%s: compile failed (exit %d); log %s\n%s" stage rc compileLog (summarizeCompileFailure compileLog))
            else
                match checkFreshCompiledBinary binary beganUtc with
                | Error msg ->
                    Error (sprintf "%s: compile exited 0 without producing fresh executable (%s); log %s" stage msg compileLog)
                | Ok digest ->
                    File.WriteAllText(Path.Combine(stageDir, "probe.sha256"), sprintf "%s  probe\n" digest)
                    Ok (binary, digest)

let private buildStageExpectoSuite
    (suiteName: string)
    (suitePrefix: string)
    (projectDir: string)
    (opts: NativeRunnerOptions)
    (allowedStages: string list)
    (compileTimeoutMs: int)
    (postCompileCheck: string -> string -> string -> Result<unit, string>)
    : Result<Test, string> =
    let resolvedComposer = Path.GetFullPath(opts.ComposerDll)
    let selected = opts.Stages |> Option.defaultValue allowedStages
    let invalid = selected |> List.filter (fun s -> not (List.contains s allowedStages))
    if not (File.Exists resolvedComposer) then
        Error ("Composer assembly does not exist: " + resolvedComposer)
    elif not (List.isEmpty invalid) then
        Error (sprintf "Unknown %s stages: %s (allowed: %s)" suiteName (String.concat ", " invalid) (String.concat ", " allowedStages))
    else
        let artifactsDir =
            match opts.ArtifactsDir with
            | Some dir -> Path.GetFullPath(dir)
            | None ->
                let root = scratchRoot ()
                Directory.CreateDirectory(root) |> ignore
                Path.Combine(root, suitePrefix + "-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(artifactsDir) |> ignore
        printfn "Native artifacts: %s" artifactsDir

        let cases = [
            for stage in selected ->
                testCase stage <| fun () ->
                    let stageDir = Path.Combine(artifactsDir, stage)
                    let binary = Path.Combine(stageDir, "probe")
                    let fidproj = Path.Combine(projectDir, stage + ".fidproj")
                    let intermediateRoot = Path.Combine(projectDir, "targets/intermediates")
                    let args = [ resolvedComposer; "compile"; fidproj; "--output"; binary; "--keep-intermediates"; "--verbose" ]
                    match runStageCompile stage stageDir intermediateRoot "dotnet" args repoRoot compileTimeoutMs with
                    | Error err -> failtest err
                    | Ok (builtBinary, digest) ->
                        match postCompileCheck stage stageDir builtBinary with
                        | Ok () -> printfn "%s: PASS (probe sha256=%s)" stage digest
                        | Error err -> failtestf "%s: %s; artifacts %s" stage err stageDir
        ]
        Ok (testSequenced (testList suiteName cases))

let arielNativeExpectoSuite (opts: NativeRunnerOptions) : Result<Test, string> =
    let selected = opts.Stages |> Option.defaultValue arielStages
    let budgetResult =
        if List.contains "Affinity" selected then readCarrierBudget ()
        else Ok 0
    budgetResult
    |> Result.bind (fun budget ->
        let projectDir = Path.Combine(repoRoot, "tests/Ariel/native")
        buildStageExpectoSuite "Ariel native gates" "ariel-native" projectDir opts arielStages 240000 (fun stage stageDir binary ->
            match stage with
            | "EmptyOutput" -> runEmptyOutputRejectionGate stageDir binary
            | "Affinity" -> runAffinityGate stageDir binary budget
            | _ ->
                runProcess "prlimit" [ "--core=0"; binary ] repoRoot 30000
                |> Result.bind (fun (rc, stdout, stderr) ->
                    if rc = 0 then Ok ()
                    else Error (sprintf "native gate failed with status %d; stdout=%s stderr=%s" rc (stdout.Trim()) (stderr.Trim())))))

let waylandNativeExpectoSuite (opts: NativeRunnerOptions) : Result<Test, string> =
    let projectDir = Path.Combine(repoRoot, "tests/WaylandNative")
    buildStageExpectoSuite "WaylandNative display gates" "display-native" projectDir opts waylandStages 600000 (fun _ _ binary ->
        runProcess "prlimit" [ "--core=0"; binary ] repoRoot 30000
        |> Result.bind (fun (rc, stdout, stderr) ->
            if rc = 0 then Ok ()
            else Error (sprintf "native gate failed with status %d; stdout=%s stderr=%s" rc (stdout.Trim()) (stderr.Trim()))))

let private affinityProbeC = """#define _GNU_SOURCE
#include <sched.h>
#include <stdio.h>
#include <stdlib.h>

int main(int argc, char **argv) {
    cpu_set_t set;
    CPU_ZERO(&set);
    if (sched_getaffinity(0, sizeof(set), &set) != 0) return 250;
    int count = CPU_COUNT(&set);
    int budget = 64;
    if (argc > 1) budget = atoi(argv[1]);
    return count < budget ? count : budget;
}
"""

let private affinityFaultC = """int main(void) { return 99; }"""

let private affinitySpoofC = """#include <stdio.h>
int main(void) {
    fprintf(stderr, "AFFINITY_STATUS exec=1 signaled=0 signal=0 exit=1\n");
    return 99;
}
"""

let private emptyRejectionGoodC = """#include <stdio.h>
#include <stdlib.h>
int main(void) {
    puts("Foreign reference newthread requires at least one element");
    abort();
}
"""

let private emptyRejectionNoAbortC = """#include <stdio.h>
int main(void) {
    puts("Foreign reference newthread requires at least one element");
    return 0;
}
"""

let private emptyRejectionWrongMsgC = """#include <stdio.h>
#include <stdlib.h>
int main(void) {
    puts("Unrelated abort message");
    abort();
}
"""

let unitTests =
    testList "Platform .NET native runner harnesses (Ariel & Wayland)" [
        testCase "parseCpuList parses ranges and singletons and refuses malformed specs" <| fun () ->
            Expect.equal (parseCpuList "0-3,5,8-9") (Ok [ 0; 1; 2; 3; 5; 8; 9 ]) "Valid CPU list"
            Expect.isError (parseCpuList "") "Empty list refused"
            Expect.isError (parseCpuList "5-2") "Reversed range refused"
            Expect.isError (parseCpuList "0,abc") "Non-integer refused"
            Expect.equal (checkAffinityExitCode 128 64 64) (Ok ()) "budget < size caps expected exit code at budget"
            match checkAffinityExitCode 128 64 128 with
            | Ok () -> failtest "Expected uncapped exit code 128 to be refused when budget is 64"
            | Error msg -> Expect.stringContains msg "expected 64" "Exact capped budget expectation reported"

        testCase "parseNativeRunnerOptions refuses empty --stages, duplicate flags, and flag-as-value" <| fun () ->
            Expect.isOk (parseNativeRunnerOptions [ "--stages"; "Allocation"; "Affinity" ]) "Valid stages accepted"
            Expect.isError (parseNativeRunnerOptions [ "--stages" ]) "Empty --stages refused"
            Expect.isError (parseNativeRunnerOptions [ "--stages"; "--composer"; "a.dll" ]) "Empty --stages before next flag refused"
            Expect.isError (parseNativeRunnerOptions [ "--stages"; "Allocation"; "--stages"; "Affinity" ]) "Duplicate --stages refused"
            Expect.isError (parseNativeRunnerOptions [ "--stages"; "Allocation"; "Allocation" ]) "Duplicate stage name refused"
            Expect.isError (parseNativeRunnerOptions [ "--composer"; "--stages"; "Allocation" ]) "Flag as composer path refused"
            match parseNativeRunnerOptions [ "--composer"; "a.dll"; "--composer"; "b.dll" ] with
            | Error msg -> Expect.stringContains msg "Duplicate --composer" "Duplicate --composer refused"
            | Ok _ -> failtest "Expected duplicate --composer to fail"
            match parseNativeRunnerOptions [ "--artifacts-dir"; "dirA"; "--artifacts-dir"; "dirB" ] with
            | Error msg -> Expect.stringContains msg "Duplicate --artifacts-dir" "Duplicate --artifacts-dir refused"
            | Ok _ -> failtest "Expected duplicate --artifacts-dir to fail"

        testCase "stage compile refuses reused non-empty stage dir, exit-0 missing output, and stale pre-dated binary" <| fun () ->
            let baseTmp = scratchRoot ()
            Directory.CreateDirectory(baseTmp) |> ignore
            let root = Path.Combine(baseTmp, "freshness-unit-" + Guid.NewGuid().ToString("N"))
            let src = Path.Combine(root, "src")
            let dst = Path.Combine(root, "dst")
            Directory.CreateDirectory(src) |> ignore
            Directory.CreateDirectory(dst) |> ignore
            try
                let staleFile = Path.Combine(src, "stale.mlir")
                let freshFile = Path.Combine(src, "fresh.mlir")
                let beganUtc = DateTime.UtcNow
                File.WriteAllText(staleFile, "stale")
                File.SetLastWriteTimeUtc(staleFile, beganUtc.AddMilliseconds(-500.0))
                File.WriteAllText(freshFile, "fresh")
                File.SetLastWriteTimeUtc(freshFile, beganUtc.AddMilliseconds(500.0))

                let copied = copyFreshIntermediates src beganUtc dst
                Expect.equal copied 1 "Exactly one fresh intermediate copied"
                Expect.isFalse (File.Exists(Path.Combine(dst, "stale.mlir"))) "Stale file written 500ms before start excluded"
                Expect.isTrue (File.Exists(Path.Combine(dst, "fresh.mlir"))) "Fresh file written after start retained"

                // Negative 1: pre-populated stage dir containing a prior passing probe + stale intermediate is refused before compile.
                let reusedStage = Path.Combine(root, "reused-stage")
                Directory.CreateDirectory(Path.Combine(reusedStage, "intermediates")) |> ignore
                File.WriteAllText(Path.Combine(reusedStage, "probe"), "stale-passing-probe")
                File.WriteAllText(Path.Combine(reusedStage, "intermediates/stale.mlir"), "stale")
                match runStageCompile "Allocation" reusedStage src "true" [] root 5000 with
                | Ok _ -> failtest "Expected non-empty stage directory with prior probe to be refused"
                | Error msg -> Expect.stringContains msg "must be empty before compile" "Non-empty stage dir refused before execution"

                // Negative 2: clean stage dir + compiler stub exiting 0 without writing probe is refused before execution.
                let emptyStage = Path.Combine(root, "noop-compile-stage")
                match runStageCompile "Allocation" emptyStage src "true" [] root 5000 with
                | Ok _ -> failtest "Expected exit-0 compile without output binary to fail"
                | Error msg -> Expect.stringContains msg "exited 0 without producing fresh executable" "Missing binary refused even on exit 0"

                // Negative 3: binary pre-dating compile start is refused by freshness predicate.
                let predated = Path.Combine(root, "predated-probe")
                File.WriteAllText(predated, "old")
                File.SetLastWriteTimeUtc(predated, beganUtc.AddMilliseconds(-500.0))
                match checkFreshCompiledBinary predated beganUtc with
                | Ok _ -> failtest "Expected pre-dated binary to fail freshness check"
                | Error msg -> Expect.stringContains msg "predates compile start" "Pre-dated binary refused"
            finally
                Directory.Delete(root, true)

        testCase "readCarrierBudget reads checked carrier_budget = 64 from Capabilities.clef PSG with zero CCS errors and refuses invalid budgets" <| fun () ->
            Expect.equal (readCarrierBudget ()) (Ok 64) "Checked carrier_budget literal"
            match readCarrierBudgetFromSource "SyntheticBad.clef" "module SyntheticBad\n[<Literal>]\nlet carrier_budget: int = -1\n" with
            | Ok v -> failtestf "Expected negative carrier_budget to fail, got %d" v
            | Error msg -> Expect.stringContains msg "must be positive" "Negative budget refused"
            match readCarrierBudgetFromSource "SyntheticMissing.clef" "module SyntheticMissing\nlet other: int = 1\n" with
            | Ok v -> failtestf "Expected missing carrier_budget to fail, got %d" v
            | Error msg -> Expect.stringContains msg "not found" "Missing budget refused"

        testCase "live PTY + RLIMIT_CORE=0 SIGABRT gate passes good binary and rejects fault-injection negatives" <| fun () ->
            if not (OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture = Architecture.X64) then
                skiptest "Linux x86_64 required for PTY SIGABRT harness"
            let baseTmp = scratchRoot ()
            Directory.CreateDirectory(baseTmp) |> ignore
            let workDir = Path.Combine(baseTmp, "runner-unit-" + Guid.NewGuid().ToString("N"))
            Directory.CreateDirectory(workDir) |> ignore
            try
                let goodBin = Path.Combine(workDir, "good_abort")
                let noAbortBin = Path.Combine(workDir, "no_abort")
                let wrongMsgBin = Path.Combine(workDir, "wrong_msg")
                Expect.equal (compileCSource emptyRejectionGoodC [] goodBin) (Ok ()) "Compile positive SIGABRT probe"
                Expect.equal (compileCSource emptyRejectionNoAbortC [] noAbortBin) (Ok ()) "Compile exit-0 negative probe"
                Expect.equal (compileCSource emptyRejectionWrongMsgC [] wrongMsgBin) (Ok ()) "Compile wrong-msg negative probe"

                Expect.equal (runEmptyOutputRejectionGate workDir goodBin) (Ok ()) "Positive SIGABRT + message passes"
                match runEmptyOutputRejectionGate workDir noAbortBin with
                | Ok () -> failtest "Expected exit-0 probe without SIGABRT to fail"
                | Error msg -> Expect.stringContains msg "expected SIGABRT" "Exact signal refusal"
                match runEmptyOutputRejectionGate workDir wrongMsgBin with
                | Ok () -> failtest "Expected wrong-message SIGABRT probe to fail"
                | Error msg -> Expect.stringContains msg "missing expected message" "Exact message refusal"
            finally
                Directory.Delete(workDir, true)

        testCase "live C11 affinity launcher isolates status channel, passes restricted CPU masks, rejects wrong count and spoofed stderr" <| fun () ->
            if not (OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture = Architecture.X64) then
                skiptest "Linux x86_64 required for affinity launcher harness"
            let baseTmp = scratchRoot ()
            Directory.CreateDirectory(baseTmp) |> ignore
            let workDir = Path.Combine(baseTmp, "affinity-unit-" + Guid.NewGuid().ToString("N"))
            Directory.CreateDirectory(workDir) |> ignore
            try
                let goodBin = Path.Combine(workDir, "good_affinity")
                let badBin = Path.Combine(workDir, "bad_affinity")
                let spoofBin = Path.Combine(workDir, "spoof_affinity")
                Expect.equal (compileCSource affinityProbeC [] goodBin) (Ok ()) "Compile positive affinity probe"
                Expect.equal (compileCSource affinityFaultC [] badBin) (Ok ()) "Compile faulty affinity probe"
                Expect.equal (compileCSource affinitySpoofC [] spoofBin) (Ok ()) "Compile spoofed-stderr affinity probe"

                Expect.equal (runAffinityGate workDir goodBin 64) (Ok ()) "Positive affinity probe passes all mask sizes"
                match runAffinityGate workDir badBin 64 with
                | Ok () -> failtest "Expected faulty affinity probe returning 99 to fail"
                | Error msg -> Expect.stringContains msg "got 99" "Exact mismatch exit count reported"
                match runAffinityGate workDir spoofBin 64 with
                | Ok () -> failtest "Expected child stderr AFFINITY_STATUS spoof to be ignored and real exit 99 rejected"
                | Error msg -> Expect.stringContains msg "got 99" "Isolated status channel ignores spoofed child stderr"
                match runAffinityWithSpec workDir "999999" goodBin with
                | Ok code -> failtestf "Expected invalid CPU id launcher refusal, got exit code %d" code
                | Error msg -> Expect.stringContains msg "AFFINITY_LAUNCHER_ERROR" "Launcher failure reported explicitly and cannot pass as 1-CPU count"
                match runAffinityWithSpec workDir "0" (Path.Combine(workDir, "nonexistent-probe")) with
                | Ok code -> failtestf "Expected missing binary launcher refusal, got exit code %d" code
                | Error msg -> Expect.stringContains msg "pre-exec failed" "Missing binary refused explicitly"
            finally
                Directory.Delete(workDir, true)
    ]
