module Fidelity.Platform.Tools.SvdToClef.Program

open System
open System.IO
open Fidelity.Platform.Tools.SvdToClef.Generator

type private CliOptions = {
    SvdPath: string
    OutPath: string option
}

let private parseArgs (argv: string array) : Result<CliOptions, string> =
    let rec loop svdOpt outOpt idx =
        if idx >= argv.Length then
            match svdOpt with
            | None -> Error "Usage: SvdToClef <esp32s3.svd> [--out Registers.clef]"
            | Some svd -> Ok { SvdPath = svd; OutPath = outOpt }
        else
            match argv.[idx] with
            | "--out" ->
                if idx + 1 >= argv.Length || argv.[idx + 1].StartsWith("--", StringComparison.Ordinal) then
                    Error "Missing path after --out"
                else
                    loop svdOpt (Some argv.[idx + 1]) (idx + 2)
            | arg when arg.StartsWith("-", StringComparison.Ordinal) ->
                Error (sprintf "Unknown option '%s'" arg)
            | positional ->
                match svdOpt with
                | None -> loop (Some positional) outOpt (idx + 1)
                | Some _ -> Error (sprintf "Unexpected extra positional argument '%s'" positional)
    loop None None 0

let private writeAtomically (targetPath: string) (content: string) : Result<unit, string> =
    let fullPath = Path.GetFullPath(targetPath)
    let dir = Path.GetDirectoryName(fullPath)
    let tmpPath = Path.Combine(dir, "." + Path.GetFileName(fullPath) + "." + Guid.NewGuid().ToString("N") + ".tmp")
    try
        if not (String.IsNullOrEmpty dir) then Directory.CreateDirectory(dir) |> ignore
        File.WriteAllText(tmpPath, content)
        File.Move(tmpPath, fullPath, true)
        Ok ()
    with ex ->
        try if File.Exists tmpPath then File.Delete tmpPath with _ -> ()
        Error (sprintf "Failed to write '%s': %s" targetPath ex.Message)

[<EntryPoint>]
let main argv =
    match parseArgs argv with
    | Error msg ->
        eprintfn "%s" msg
        1
    | Ok opts ->
        if not (File.Exists opts.SvdPath) then
            eprintfn "SVD file not found: %s" opts.SvdPath
            1
        else
            let readResult =
                try Ok (File.ReadAllText(opts.SvdPath))
                with ex -> Error (sprintf "Failed to read '%s': %s" opts.SvdPath ex.Message)
            match readResult with
            | Error msg ->
                eprintfn "%s" msg
                1
            | Ok xmlText ->
                match generate defaultGeneratorLabel defaultSourceMetadata esp32S3Selection xmlText with
                | Error err ->
                    eprintfn "%s" (formatError err)
                    1
                | Ok (emitted, rendered) ->
                    let writeResult =
                        match opts.OutPath with
                        | None
                        | Some "-" ->
                            Console.Out.Write(rendered)
                            Ok "-"
                        | Some path ->
                            writeAtomically path rendered |> Result.map (fun () -> path)
                    match writeResult with
                    | Error msg ->
                        eprintfn "%s" msg
                        1
                    | Ok targetLabel ->
                        let regCount = emitted |> List.sumBy (fun p -> p.Registers.Length)
                        eprintfn "emitted %d registers over %d peripherals -> %s" regCount emitted.Length targetLabel
                        0
