module internal Fsiond.CheckEvaluator

open System
open System.Globalization
open System.IO
open System.Threading
open FSharp.Compiler.Interactive.Shell
open Fsion.Protocol
open Fsiond.Ambient
open Fsiond.FsiEvaluator
open Fsiond.RunTextWriter

let private formatDiagnostics (diagnostics: ScriptDiagnostic[]) : string =
    if diagnostics.Length = 0 then
        ""
    else
        diagnostics
        |> Array.map (fun diagnostic ->
            String.Format(
                CultureInfo.InvariantCulture,
                "{0}({1},{2}): {3} {4}: {5}",
                diagnostic.File,
                diagnostic.StartLine,
                diagnostic.StartColumn + 1,
                diagnostic.Severity,
                diagnostic.Code,
                diagnostic.Message
            ))
        |> fun lines -> String.Join(Environment.NewLine, lines) + Environment.NewLine

// `fsion --check`: compile every interaction with FCS typecheck-only mode so no IL is emitted and
// no user code runs, while `#load`/`#I`/`#cd` still resolve against the committed warm state.
let evaluateCheck
    (claimed: WarmSession)
    (request: ExecuteRequest)
    (prepared: PreparedSource)
    (errWriter: RunTextWriter)
    (cancellationToken: CancellationToken)
    : int * ScriptDiagnostic[] =
    let session = claimed.Session.Value
    let savedDirectory = claimed.CompilerDirectory
    let missingTopLevelFile = request.Mode = "file" && not prepared.SourceExists
    let scriptName = if request.Mode = "file" && prepared.SourceExists then prepared.SourcePath else prepared.SourceName
    let escapedSource = request.Source.Replace("\"", "\"\"")
    let collected = ResizeArray<ScriptDiagnostic>()

    let restoreDirectory () =
        if savedDirectory.Length = 0 then
            claimed.CompilerDirectory <- ""
        else
            try
                changeCompilerDirectory claimed session savedDirectory
            with _ ->
                ()

    let saved = Ambient.get ()
    let mutable failure: string option = None
    let mutable typecheckSupported = true
    Ambient.set { Out = TextWriter.Null; Error = TextWriter.Null; In = TextReader.Null }

    try
        try
            let sources =
                match prepared.Rewritten with
                | Some (referenceBlock, rewrittenSource) ->
                    changeCompilerDirectory claimed session prepared.ScriptDirectory
                    session.EvalInteraction(referenceBlock, "fsion-nuget-refs.fsx")
                    splitInteractions request.Defines rewrittenSource scriptName
                    |> Array.map (fun chunk -> chunk, scriptName)
                | None when missingTopLevelFile ->
                    changeCompilerDirectory claimed session request.WorkingDirectory
                    [| ("#load @\"" + escapedSource + "\"", "stdin") |]
                | None ->
                    let directory =
                        if request.Mode = "file" then prepared.ScriptDirectory else request.WorkingDirectory

                    changeCompilerDirectory claimed session directory
                    splitInteractions request.Defines (defaultArg prepared.LoadedText "") scriptName
                    |> Array.map (fun chunk -> chunk, scriptName)

            match
                typecheckChunks session sources missingTopLevelFile cancellationToken
            with
            | None -> typecheckSupported <- false
            | Some diagnostics ->
                diagnostics
                |> Array.filter (fun diagnostic -> diagnostic.Severity <> "hidden")
                |> fun values -> collected.AddRange values
        with
        | :? OperationCanceledException -> reraise ()
        | ex -> failure <- Some ex.Message

    finally
        try
            restoreDirectory ()
        with _ ->
            ()

        match saved with
        | Some state -> Ambient.set state
        | None -> Ambient.clear ()

    let diagnostics = collected.ToArray()
    let hasError = diagnostics |> Array.exists (fun diagnostic -> diagnostic.Severity = "error")

    match failure with
    | Some message ->
        errWriter.Write("fsion: typecheck failed: " + message + Environment.NewLine)
        1, [||]
    | None when not typecheckSupported ->
        errWriter.Write("fsion: typecheck-only mode is unavailable in this runtime" + Environment.NewLine)
        1, [||]
    | None ->
        errWriter.Write(formatDiagnostics diagnostics)
        (if hasError then 1 else 0), diagnostics
