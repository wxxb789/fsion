module internal Fsiond.FsiEvaluator

open System
open System.Collections.Generic
open System.Globalization
open System.IO
open System.Reflection
open System.Text
open System.Threading
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.Interactive.Shell
open FSharp.Compiler.Tokenization
open Fsion.Protocol
open Fsiond.Ambient
open Fsiond.GlobalHooks
open Fsiond.HandleTracker
open Fsiond.RuntimeGuards

let private isLocationHeader (text: string) (startAfterParen: int) =
    let mutable pos = startAfterParen
    let len = text.Length

    while pos < len && Char.IsDigit text.[pos] do
        pos <- pos + 1

    if pos > startAfterParen && pos < len && text.[pos] = ',' then
        let colStart = pos + 1
        pos <- colStart

        while pos < len && Char.IsDigit text.[pos] do
            pos <- pos + 1

        pos > colStart
        && pos + 3 <= len
        && text.[pos] = ')'
        && text.[pos + 1] = ':'
        && text.[pos + 2] = ' '
    else
        false

let normalizeDiagnosticLine (sourcePath: string) (fileName: string) (line: string) =
    let oldPrefix = sourcePath + "("

    if
        line.StartsWith(oldPrefix, StringComparison.Ordinal)
        && isLocationHeader line oldPrefix.Length
    then
        fileName + "(" + line.Substring(oldPrefix.Length)
    else
        line

let private mapLines (transform: string -> string) (text: string) =
    if text.Length = 0 then
        text
    else
        let builder = StringBuilder(text.Length)
        let mutable start = 0

        for index in 0 .. text.Length - 1 do
            if text.[index] = '\n' then
                builder.Append(transform (text.Substring(start, index - start))).Append('\n') |> ignore
                start <- index + 1

        if start < text.Length then
            builder.Append(transform (text.Substring start)) |> ignore

        builder.ToString()

type RunTextWriter() =
    inherit TextWriter()

    let inner = new StringWriter()
    let gate = obj ()
    let pending = new StringBuilder()
    let mutable sink: (string -> unit) option = None
    let mutable marker = ""
    let mutable stopped = false
    let mutable lineBuffered = false
    let mutable lineNormalizer = id

    let emit (text: string) =
        if text.Length > 0 then
            match sink with
            | Some write -> write text
            | None -> ()

    // Stream only text that cannot be part of the exit marker. Stdout flushes
    // immediately; stderr holds complete lines so header normalization applies.
    let pump () =
        match sink with
        | None -> ()
        | Some _ ->
            let text = pending.ToString()
            let found = if marker.Length = 0 then -1 else text.IndexOf(marker, StringComparison.Ordinal)

            if found >= 0 then
                let before = text.Substring(0, found)
                emit (if lineBuffered then mapLines lineNormalizer before else before)
                stopped <- true
                pending.Clear() |> ignore
            elif lineBuffered then
                let newline = text.LastIndexOf '\n'

                if newline >= 0 then
                    emit (mapLines lineNormalizer (text.Substring(0, newline + 1)))
                    pending.Remove(0, newline + 1) |> ignore
            elif marker.Length > 0 then
                // Hold back only a suffix that could still become the marker; a fixed
                // marker-length tail would delay the first short line by ~48 characters.
                let maxKeep = min (marker.Length - 1) text.Length
                let mutable keep = maxKeep

                while keep > 0 && not (text.EndsWith(marker.Substring(0, keep), StringComparison.Ordinal)) do
                    keep <- keep - 1

                let safeLength = text.Length - keep

                if safeLength > 0 then
                    emit (text.Substring(0, safeLength))
                    pending.Remove(0, safeLength) |> ignore
            else
                emit text
                pending.Clear() |> ignore

    let write (text: string) =
        lock gate (fun () ->
            inner.Write text

            match sink with
            | None -> ()
            | Some _ ->
                if stopped then () else pending.Append text |> ignore
                pump ())

    member _.SafeText() = lock gate (fun () -> inner.ToString())

    member _.SafeLength() = lock gate (fun () -> inner.GetStringBuilder().Length)

    member _.TruncateAt(index: int) = lock gate (fun () -> inner.GetStringBuilder().Length <- index)

    member _.ReplaceInBuilder(oldValue: string, newValue: string) =
        lock gate (fun () -> inner.GetStringBuilder().Replace(oldValue, newValue) |> ignore)

    member _.ReplaceDiagnosticSource(sourcePath: string, fileName: string) =
        lock gate (fun () ->
            let builder = inner.GetStringBuilder()
            let text = builder.ToString()
            let normalized = mapLines (normalizeDiagnosticLine sourcePath fileName) text

            if not (String.Equals(text, normalized, StringComparison.Ordinal)) then
                builder.Clear().Append normalized |> ignore)

    /// Stream every subsequent write to `write`; the exit marker and the trailing
    /// partial line (when `normalizer` is given) are never emitted.
    member _.EnableStreaming(write: string -> unit, exitMarker: string, normalizer: (string -> string) option) =
        lock gate (fun () ->
            sink <- Some write
            marker <- exitMarker
            stopped <- false
            lineBuffered <- normalizer.IsSome
            lineNormalizer <- defaultArg normalizer id
            pending.Clear() |> ignore
            pending.Append(inner.GetStringBuilder().ToString()) |> ignore
            pump ())

    member _.CompleteStreaming() =
        lock gate (fun () ->
            match sink with
            | None -> ()
            | Some _ ->
                if stopped then pending.Clear() |> ignore
                else
                    let text = pending.ToString()
                    let found = if marker.Length = 0 then -1 else text.IndexOf(marker, StringComparison.Ordinal)
                    let before = if found >= 0 then text.Substring(0, found) else text
                    emit (if lineBuffered then mapLines lineNormalizer before else before)
                    stopped <- true
                    pending.Clear() |> ignore)

    override _.Encoding = inner.Encoding

    override _.Write(value: char) =
        lock gate (fun () ->
            inner.Write value

            match sink with
            | None -> ()
            | Some _ ->
                if not stopped then pending.Append(value) |> ignore
                pump ())

    override _.Write(value: string) =
        if not (isNull value) then write value

    override _.Write(buffer: char[], index: int, count: int) =
        lock gate (fun () ->
            inner.Write(buffer, index, count)

            match sink with
            | None -> ()
            | Some _ ->
                if not stopped then pending.Append(buffer, index, count) |> ignore
                pump ())

    override _.WriteLine(value: string) = write (value + inner.NewLine)

    override _.WriteLine() = write inner.NewLine

    override _.Flush() = lock gate (fun () -> inner.Flush())

type private NoopEventLoop() =
    member _.Run() = true
    member _.Invoke(code: unit -> 'T) : 'T = code ()
    member _.ScheduleRestart() = ()

type private Settings() =
    member val FormatProvider: IFormatProvider = CultureInfo.InvariantCulture :> IFormatProvider
    member val FloatingPointFormat: string = "g10"
    member val AddedPrinters: Choice<Type * (obj -> string), Type * (obj -> obj)> list = []
    member val ShowDeclarationValues = false
    member val ShowIEnumerable = false
    member val ShowProperties = false
    member val PrintSize = 10000
    member val PrintDepth = 100
    member val PrintWidth = 78
    member val PrintLength = 100
    member val CommandLineArgs: string[] = [||] with get, set
    member val EventLoop: obj = box (NoopEventLoop()) with get, set

type WarmSession() =
    member val Session: FsiEvaluationSession option = None with get, set
    member val State: obj option = None with get, set
    member val CommandLineArgsProperty: PropertyInfo option = None with get, set
    member val ExitedProperty: PropertyInfo option = None with get, set
    member val ExitCodeProperty: PropertyInfo option = None with get, set
    member val CancellationTokenProperty: PropertyInfo option = None with get, set
    member val ExitCallbackProperty: PropertyInfo option = None with get, set
    member val ExitMarker: string = "" with get, set
    member val Prelude: Prelude.Tag = Prelude.Tag.Builtin with get, set
    member val CompilerDirectory: string = "" with get, set
    member val SetCompilerDirectory: (string -> unit) option = None with get, set
    member val PreludeTypes = HashSet<Type>() with get, set
    member val Handlers: SessionHandlers = emptySessionHandlers with get, set
    member val HandlerRegistration = 0 with get, set
    member val ManagedAssemblies = HashSet<string>(HandleTracker.pathComparer) with get, set

    member this.BindExecutionContext(runToken: CancellationToken, onExit: int -> string -> unit) =
        match this.CancellationTokenProperty, this.State with
        | Some property, Some state -> property.SetValue(state, box runToken)
        | _ -> ()

        match this.ExitCallbackProperty, this.State with
        | Some property, Some state ->
            property.SetValue(
                state,
                box (
                    Action(fun () ->
                        let code =
                            match this.ExitCodeProperty with
                            | Some p -> p.GetValue state :?> int
                            | None -> 0

                        onExit code this.ExitMarker)
                )
            )
        | _ -> ()

    member this.UnbindExecutionContext() =
        match this.CancellationTokenProperty, this.State with
        | Some property, Some state -> property.SetValue(state, box CancellationToken.None)
        | _ -> ()

        match this.ExitCallbackProperty, this.State with
        | Some property, Some state -> property.SetValue(state, null)
        | _ -> ()

    member this.DetachForCleanup() : FsiEvaluationSession option * SessionHandlers * int =
        match this.Session with
        | Some session -> clearScriptStatics this.PreludeTypes session.DynamicAssemblies
        | None -> ()

        clearCompilerAsyncLocals ()
        this.PreludeTypes.Clear()

        let session = this.Session
        let handlers = this.Handlers
        let registration = this.HandlerRegistration
        this.Session <- None
        this.State <- None
        this.CommandLineArgsProperty <- None
        this.ExitedProperty <- None
        this.ExitCodeProperty <- None
        this.CancellationTokenProperty <- None
        this.ExitCallbackProperty <- None
        this.SetCompilerDirectory <- None
        this.Handlers <- emptySessionHandlers
        this.HandlerRegistration <- 0
        session, handlers, registration

let removeOwnedHandlers (claimed: WarmSession) : HookSnapshot =
    match claimed.Session with
    | None -> emptySnapshot
    | Some session ->
        let assemblies =
            try
                session.DynamicAssemblies
            with _ ->
                [||]

        let owned = ownedSubset assemblies (flatten claimed.Handlers.Hooks) (snapshot ())
        remove owned
        owned

type PreparedSource =
    { SourceName: string
      SourcePath: string
      SourceExists: bool
      ScriptDirectory: string
      LoadedText: string option
      Rewritten: (string * string) option
      ManagedAssemblies: string list }

exception PreludeEvaluationFailure of attemptedTag: Prelude.Tag * inner: exn

let stripExitMarker (marker: string) (text: string) =
    let idx = text.IndexOf(marker, StringComparison.Ordinal)
    if idx >= 0 then text.Substring(0, idx) else text

let private severityText (severity: FSharpDiagnosticSeverity) =
    match severity with
    | FSharpDiagnosticSeverity.Error -> "error"
    | FSharpDiagnosticSeverity.Warning -> "warning"
    | FSharpDiagnosticSeverity.Info -> "info"
    | FSharpDiagnosticSeverity.Hidden -> "hidden"

let private scriptDiagnostic (diagnostic: FSharpDiagnostic) =
    { Code = diagnostic.ErrorNumberText
      Number = diagnostic.ErrorNumber
      Severity = severityText diagnostic.Severity
      Message = diagnostic.Message
      File = diagnostic.FileName
      StartLine = diagnostic.StartLine
      StartColumn = diagnostic.StartColumn
      EndLine = diagnostic.EndLine
      EndColumn = diagnostic.EndColumn }

let private mayMutateCompilerDirectory (text: string) =
    text.IndexOf("#cd", StringComparison.Ordinal) >= 0
    || text.IndexOf("#silentCd", StringComparison.Ordinal) >= 0
    || text.IndexOf("#load", StringComparison.Ordinal) >= 0

// EvalInteraction stops at the first top-level `;;` terminator, whereas `dotnet fsi` executes every
// `;;`-delimited interaction in a script. Use FCS's own `FSharpSourceTokenizer` to find top-level
// `SEMICOLON_SEMICOLON` tokens outside strings/comments/backtick identifiers/inactive `#if` blocks
// and outside interpolated `{...}` holes, closing/reopening any active `#if` scopes across chunk
// boundaries and preserving exact diagnostic line and column numbers.
let internal splitInteractions (defines: string[]) (source: string) (scriptName: string) : string[] =
    if
        source.IndexOf(";;", StringComparison.Ordinal) < 0
        && not (source.TrimStart().StartsWith(";", StringComparison.Ordinal))
    then
        [| source |]
    else
        let chunks = ResizeArray<string>()
        let length = source.Length
        let lineStarts = ResizeArray<int>()
        let lineEnds = ResizeArray<int>()
        let mutable scanIdx = 0
        let mutable curStart = 0

        while scanIdx < length do
            if source.[scanIdx] = '\n' then
                lineStarts.Add curStart
                let lineEnd = if scanIdx > curStart && source.[scanIdx - 1] = '\r' then scanIdx - 1 else scanIdx
                lineEnds.Add lineEnd
                curStart <- scanIdx + 1

            scanIdx <- scanIdx + 1

        lineStarts.Add curStart
        let finalEnd = if length > curStart && source.[length - 1] = '\r' then length - 1 else length
        lineEnds.Add finalEnd

        let tokenizer = FSharpSourceTokenizer("INTERACTIVE" :: List.ofArray defines, Some scriptName, None)
        let mutable lexState = FSharpTokenizerLexState.Initial
        let mutable hashIfDepth = 0
        let mutable interpDepth = 0
        let mutable chunkHasNonWs = false
        let mutable chunkStart = 0
        let mutable chunkStartLines = 0
        let mutable chunkStartCols = 0
        let mutable chunkOpenIfs = 0

        let emitChunk endExclusive nextStart nextLines nextCols closeIfs reopenIfs forceEmit =
            let body = source.Substring(chunkStart, endExclusive - chunkStart)

            if forceEmit || chunks.Count = 0 || body.Trim().Length > 0 || chunkOpenIfs > 0 then
                let hasCodeOnFirstLine =
                    let nl = body.IndexOf '\n'
                    let firstLine = if nl >= 0 then body.Substring(0, nl) else body
                    firstLine.Trim().Length > 0

                let colPrefix =
                    if chunkStartCols > 0 && hasCodeOnFirstLine then
                        String(' ', chunkStartCols)
                    else
                        ""

                let openLines =
                    if chunkOpenIfs > 0 then
                        String.replicate chunkOpenIfs "#if INTERACTIVE\n"
                    else
                        ""

                let padNewlines = max 0 (chunkStartLines - chunkOpenIfs)
                let prefix = openLines + (if padNewlines > 0 then String('\n', padNewlines) else "")
                let combined = prefix + colPrefix + body
                let suffix = if closeIfs > 0 then String.replicate closeIfs "\n#endif" else ""
                chunks.Add(combined + suffix)

            chunkStart <- nextStart
            chunkStartLines <- nextLines
            chunkStartCols <- nextCols
            chunkOpenIfs <- reopenIfs
            chunkHasNonWs <- false

        for lineIdx = 0 to lineStarts.Count - 1 do
            let lStart = lineStarts.[lineIdx]
            let lEnd = lineEnds.[lineIdx]
            let lineText = source.Substring(lStart, lEnd - lStart)
            let lineTokenizer = tokenizer.CreateLineTokenizer lineText

            let rec scanLine state =
                match lineTokenizer.ScanToken state with
                | Some tok, nextState ->
                    match tok.TokenName with
                    | "WHITESPACE"
                    | "LINE_COMMENT"
                    | "COMMENT"
                    | "INACTIVECODE" -> ()
                    | "HASH_IF" ->
                        let slice = lineText.Substring tok.LeftColumn

                        if slice.StartsWith("#if", StringComparison.Ordinal) then
                            hashIfDepth <- hashIfDepth + 1
                        elif slice.StartsWith("#endif", StringComparison.Ordinal) then
                            hashIfDepth <- max 0 (hashIfDepth - 1)
                    | "INTERP_STRING_BEGIN_PART" ->
                        chunkHasNonWs <- true
                        interpDepth <- interpDepth + 1
                    | "INTERP_STRING_END" ->
                        interpDepth <- max 0 (interpDepth - 1)
                    | "SEMICOLON" when interpDepth = 0 && not chunkHasNonWs ->
                        let nextStart = lStart + tok.RightColumn + 1
                        emitChunk nextStart nextStart lineIdx (tok.RightColumn + 1) hashIfDepth hashIfDepth true
                    | "SEMICOLON_SEMICOLON" when interpDepth = 0 ->
                        let semiStart = lStart + tok.LeftColumn
                        let nextStart = lStart + tok.RightColumn + 1
                        emitChunk semiStart nextStart lineIdx (tok.RightColumn + 1) hashIfDepth hashIfDepth false
                    | _ ->
                        chunkHasNonWs <- true

                    scanLine nextState
                | None, nextState -> nextState

            lexState <- scanLine lexState

        if chunkStart < length || chunks.Count = 0 || chunkOpenIfs > 0 then
            let lastLine = lineStarts.Count - 1
            let tailCols = if chunkStart >= lineStarts.[lastLine] then chunkStart - lineStarts.[lastLine] else 0
            emitChunk length length lastLine tailCols 0 0 false

        chunks.ToArray()

let private sessionArguments =
    [| "fsion"
       "--nologo"
       "--quiet"
       "--noninteractive"
       "--optimize-"
       "--multiemit-"
       "--targetprofile:netcore" |]

let private infrastructurePrelude =
    String.Concat(
        [ "type FsionFsiState() =\n"
          "    member val CommandLineArgs : string[] = [||] with get, set\n"
          "    member val Exited : bool = false with get, set\n"
          "    member val ExitCode : int = 0 with get, set\n"
          "    member val CancellationToken : System.Threading.CancellationToken = System.Threading.CancellationToken.None with get, set\n"
          "    member val OnExit : System.Action = null with get, set\n"
          "let fsionFsiState = FsionFsiState()\n"
          "let fsi = fsionFsiState\n"
          "exception FsionExit of int\n"
          "let exit (code: int) =\n"
          "    if true then\n"
          "        if not fsionFsiState.Exited then\n"
          "            fsionFsiState.Exited <- true\n"
          "            fsionFsiState.ExitCode <- code\n"
          "            if not (isNull fsionFsiState.OnExit) then fsionFsiState.OnExit.Invoke()\n"
          "        raise (FsionExit code)\n"
          "    else\n"
          "        Microsoft.FSharp.Core.Operators.exit code\n" ]
    )

let private builtinPrelude =
    """
module Fsion =
    let private warmAssemblies =
        [ typeof<System.IO.File>
          typeof<System.Text.StringBuilder>
          typeof<System.Text.Json.JsonDocument>
          typeof<System.Text.RegularExpressions.Regex>
          typeof<System.Net.Http.HttpClient>
          typeof<System.Linq.Enumerable> ]
        |> List.map (fun warmType -> warmType.Assembly.GetName().Name)

    let private warmTypicalJsonPipeline =
        use document = System.Text.Json.JsonDocument.Parse "[{\"a\":1,\"b\":\"x\",\"ok\":true}]"
        let root = document.RootElement
        root.EnumerateArray()
        |> Seq.filter (fun item -> item.GetProperty("ok").GetBoolean())
        |> Seq.map (fun item -> item.GetProperty("b").GetString(), item.GetProperty("a").GetInt32())
        |> Seq.sortBy (fun (label, score) -> -score, label)
        |> Seq.toArray
        |> Array.length

    type private WarmInput = { Number: int }
    type private WarmExpression = | Input of WarmInput | Constant of int
    let private warmCodegen =
        let value = match Input { Number = warmTypicalJsonPipeline } with Input row -> row.Number | Constant n -> n
        let text = System.Text.StringBuilder().Append(sprintf "%d" value).Append(' ').Append(0).ToString()
        try text.Split() |> Array.sumBy int with _ -> 0

    let cwd () : string = System.IO.Directory.GetCurrentDirectory()
    let path (rel: string) : string = System.IO.Path.GetFullPath rel
    let env (name: string) : string option =
        match System.Environment.GetEnvironmentVariable name with
        | null -> None
        | value -> Some value
    let envOr (name: string) (fallback: string) : string =
        match System.Environment.GetEnvironmentVariable name with
        | null -> fallback
        | value -> value
    let readText (path: string) : string = System.IO.File.ReadAllText path
    let writeText (path: string) (content: string) : unit = System.IO.File.WriteAllText(path, content)
    let json (text: string) : System.Text.Json.JsonDocument = System.Text.Json.JsonDocument.Parse text
"""

let private evaluateUserPrelude
    (session: FsiEvaluationSession)
    (logPath: string option)
    (path: string)
    : Prelude.Tag * string * string list =
    match Prelude.readAndHashFile path with
    | None ->
        let missingTag = Prelude.Tag.File(Path.GetFullPath path, "unreadable")
        raise (PreludeEvaluationFailure(missingTag, InvalidOperationException("configured prelude file could not be read: " + path)))
    | Some (text, contentHash) ->
        let exactTag = Prelude.Tag.File(Path.GetFullPath path, contentHash)

        try
            let directory =
                match Path.GetDirectoryName path with
                | null | "" -> AppContext.BaseDirectory
                | directory -> directory

            session.EvalInteraction("#cd @\"" + Prelude.escapeVerbatim directory + "\"")

            let managedAssemblies =
                match NugetCache.prepare session.InteractiveChecker logPath text directory path [||] contentHash with
                | Some plan ->
                    session.EvalInteraction(NugetCache.referenceBlock plan, "fsion-prelude-refs.fsx")
                    session.EvalInteraction(plan.RewrittenSource, path)
                    plan.ReferencedAssemblies
                | None ->
                    session.EvalInteraction(text, path)
                    []

            let trackedDirectory =
                if mayMutateCompilerDirectory text then "" else directory

            exactTag, trackedDirectory, managedAssemblies
        with ex ->
            raise (PreludeEvaluationFailure(exactTag, ex))

let createWarmSession
    (ensureBaselineWhenIdle: bool -> unit)
    (onSessionCreated: unit -> unit)
    (failedWarmOut: WarmSession option ref)
    (logPath: string option)
    (spec: Prelude.Spec)
    : WarmSession =
    ensureBaselineWhenIdle (match spec with Prelude.Spec.File _ -> true | _ -> false)
    let handlersBefore = snapshotSessionHandlers ()
    let settings = Settings()
    let config = FsiEvaluationSession.GetDefaultConfiguration(settings, false)

    let session =
        FsiEvaluationSession.Create(
            config,
            sessionArguments,
            new StringReader(""),
            outWriter,
            errorWriter,
            collectible = true
        )

    onSessionCreated ()
    let warm = WarmSession()
    warm.Session <- Some session
    warm.HandlerRegistration <- beginSessionOwnership ()
    setSessionAssemblies warm.HandlerRegistration (fun () -> session.DynamicAssemblies)
    warm.Handlers <-
        { Hooks =
            filterOtherSessionHandlers
                warm.HandlerRegistration
                (diffSessionHandlers handlersBefore).Hooks }

    setSessionHandlers warm.HandlerRegistration warm.Handlers
    let mutable succeeded = false

    try
        let exitMarker = "@@FSION-EXIT-" + Guid.NewGuid().ToString("N") + "@@"
        let creationOut = new StringWriter()
        let creationErr = new StringWriter()
        Ambient.set { Out = creationOut; Error = creationErr; In = TextReader.Null }

        let preludeTag, compilerDirectory, managedAssemblies =
            try
                try
                    match spec with
                    | Prelude.Spec.Bare ->
                        session.EvalInteraction infrastructurePrelude
                        recordBuiltinWarmBaseline ()
                        Prelude.Tag.Bare, "", []
                    | Prelude.Spec.Builtin ->
                        session.EvalInteraction(infrastructurePrelude + builtinPrelude)
                        recordBuiltinWarmBaseline ()
                        Prelude.Tag.Builtin, "", []
                    | Prelude.Spec.File path ->
                        session.EvalInteraction(infrastructurePrelude + builtinPrelude)
                        recordBuiltinWarmBaseline ()
                        evaluateUserPrelude session logPath path
                with
                | PreludeEvaluationFailure (exactTag, (:? FsiCompilationException as compEx)) ->
                    let diagnostics = creationErr.ToString()

                    let wrapped =
                        if diagnostics.Trim().Length = 0 then
                            compEx :> exn
                        else
                            Exception("configured prelude did not compile:" + Environment.NewLine + diagnostics)

                    raise (PreludeEvaluationFailure(exactTag, wrapped))
                | :? FsiCompilationException ->
                    let diagnostics = creationErr.ToString()

                    if diagnostics.Trim().Length = 0 then
                        reraise ()
                    else
                        failwith ("configured prelude did not compile:" + Environment.NewLine + diagnostics)
            finally
                Ambient.clear ()

        let state =
            match session.TryFindBoundValue "fsionFsiState" with
            | Some bound -> bound.Value.ReflectionValue
            | None -> failwith "fsion prelude did not expose fsionFsiState"

        let stateType = state.GetType()
        clearCompilerAsyncLocals ()
        warm.State <- Some state
        warm.CommandLineArgsProperty <- Some(stateType.GetProperty "CommandLineArgs")
        warm.ExitedProperty <- Some(stateType.GetProperty "Exited")
        warm.ExitCodeProperty <- Some(stateType.GetProperty "ExitCode")
        warm.CancellationTokenProperty <- Some(stateType.GetProperty "CancellationToken")
        warm.ExitCallbackProperty <- Some(stateType.GetProperty "OnExit")
        warm.ExitMarker <- exitMarker
        warm.Prelude <- preludeTag
        warm.CompilerDirectory <- compilerDirectory

        for reference in managedAssemblies do
            warm.ManagedAssemblies.Add reference |> ignore

        match tryGetCompilerDirectoryAccessor session with
        | Some (current, setter) ->
            warm.CompilerDirectory <- current
            warm.SetCompilerDirectory <- Some setter
        | None -> ()

        match spec with
        | Prelude.Spec.File _ -> ()
        | _ ->
            for assembly in session.DynamicAssemblies do
                warm.PreludeTypes.UnionWith(assembly.GetTypes())

        warm.Handlers <-
            { Hooks =
                filterOtherSessionHandlers
                    warm.HandlerRegistration
                    (diffSessionHandlers handlersBefore).Hooks }

        setSessionHandlers warm.HandlerRegistration warm.Handlers
        succeeded <- true
        warm
    finally
        if not succeeded then
            failedWarmOut.Value <- Some warm

            try
                retireSessionHandlers warm.HandlerRegistration warm.Handlers
            with _ ->
                ()

let private stripLeadingBom (text: string) =
    if text.Length > 0 && text.[0] = '\uFEFF' then text.Substring 1 else text

let private readUtf8File (path: string) =
    use stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete)
    use reader = new StreamReader(stream, Encoding.UTF8, true)
    reader.ReadToEnd()

let prepareExecution (logPath: string option) (checker: FSharpChecker) (request: ExecuteRequest) : PreparedSource =
    let sourceName = if request.Mode = "stdin" then "stdin.fsx" else "eval.fsx"

    let sourcePath =
        if Path.IsPathRooted request.Source then
            request.Source
        else
            Path.Combine(request.WorkingDirectory, request.Source)

    let sourceExists = request.Mode = "file" && File.Exists sourcePath

    let scriptDirectory =
        if request.Mode = "file" && sourceExists then
            match Path.GetDirectoryName sourcePath with
            | null | "" -> request.WorkingDirectory
            | directory -> directory
        else
            request.WorkingDirectory

    let loadedText =
        if request.Mode = "file" then
            if sourceExists then Some(readUtf8File sourcePath) else None
        else
            Some(stripLeadingBom request.Source)

    let rewritten =
        match loadedText with
        | Some text ->
            let directiveSource =
                if request.Mode = "file" && sourceExists then sourcePath else sourceName

            NugetCache.prepare checker logPath text scriptDirectory directiveSource request.Defines ""
            |> Option.map (fun plan -> NugetCache.referenceBlock plan, plan.RewrittenSource, plan.ReferencedAssemblies)
        | _ -> None

    { SourceName = sourceName
      SourcePath = sourcePath
      SourceExists = sourceExists
      ScriptDirectory = scriptDirectory
      LoadedText = loadedText
      Rewritten = rewritten |> Option.map (fun (block, source, _) -> block, source)
      ManagedAssemblies = rewritten |> Option.map (fun (_, _, paths) -> paths) |> Option.defaultValue [] }

let internal changeCompilerDirectory (claimed: WarmSession) (session: FsiEvaluationSession) (directory: string) =
    if not (String.Equals(claimed.CompilerDirectory, directory, StringComparison.Ordinal)) then
        match claimed.SetCompilerDirectory with
        | Some setDirectory when Path.IsPathFullyQualified directory && Directory.Exists directory -> setDirectory directory
        | _ -> session.EvalInteraction("#cd @\"" + Prelude.escapeVerbatim directory + "\"")

        claimed.CompilerDirectory <- directory

let internal typecheckChunks
    (session: FsiEvaluationSession)
    (chunks: (string * string)[])
    (missingTopLevelFile: bool)
    (cancellationToken: CancellationToken)
    : ScriptDiagnostic[] option =
    tryRunTypecheckOnly session (fun () ->
        chunks
        |> Array.collect (fun (chunk, name) ->
            let _, diagnostics =
                session.EvalInteractionNonThrowing(chunk, name, cancellationToken = cancellationToken)

            diagnostics
            |> Array.map (fun diagnostic ->
                let mapped = scriptDiagnostic diagnostic

                if missingTopLevelFile && mapped.File = "stdin" && mapped.StartLine = 1 then
                    { mapped with StartLine = 0; EndLine = 0 }
                else
                    mapped)))
    |> Option.map (fun diagnostics ->
        diagnostics
        |> Array.filter (fun diagnostic -> diagnostic.Number <> 971))

let evaluate
    (claimed: WarmSession)
    (request: ExecuteRequest)
    (prepared: PreparedSource)
    (outWriter: RunTextWriter)
    (errWriter: RunTextWriter)
    (cancellationToken: CancellationToken)
    : int * ScriptDiagnostic[] =
    let session = claimed.Session.Value
    let state = claimed.State.Value
    claimed.CommandLineArgsProperty.Value.SetValue(state, box request.Args)
    claimed.ExitedProperty.Value.SetValue(state, box false)
    claimed.ExitCodeProperty.Value.SetValue(state, box 0)

    let changeDirectory (directory: string) = changeCompilerDirectory claimed session directory

    let escapedSource = request.Source.Replace("\"", "\"\"")
    let mutable checkedSource = false

    let emittedTypeCount () =
        session.DynamicAssemblies
        |> Array.sumBy (fun assembly ->
            try
                assembly.GetTypes().Length
            with _ ->
                0)

    let checkedSourceName =
        if request.Mode = "file" && prepared.SourceExists then
            prepared.SourcePath
        else
            prepared.SourceName

    let mutable attemptedCode = ""
    let mutable attemptedScriptName = prepared.SourceName
    let mutable attemptedDirectory = ""
    let mutable typesBeforeCurrentEval = 0

    let evalCode (code: string) (scriptName: string) (normalizeWindowsHeader: bool) =
        let chunks = splitInteractions request.Defines code scriptName

        try
            for chunk in chunks do
                checkedSource <- true
                attemptedCode <- chunk
                attemptedScriptName <- scriptName
                // An earlier interaction may have executed `#cd`; replay diagnostics from the directory
                // this chunk actually ran in, not from the script's original directory.
                attemptedDirectory <-
                    match tryGetCompilerDirectoryAccessor session with
                    | Some (directory, _) -> directory
                    | None -> ""
                typesBeforeCurrentEval <- emittedTypeCount ()
                let errLenBefore = errWriter.SafeLength()
                session.EvalInteraction(chunk, scriptName, cancellationToken = cancellationToken)
                // FCS `EvalInteraction` returns without throwing on syntax/indentation errors (printing
                // `): error FSxxxx:` without emitting any CLR types), whereas warning-only empty/stray-`;`
                // interactions print only `warning FSxxxx:` and must stay exit 0.
                if errWriter.SafeLength() > errLenBefore then
                    let errAfter = errWriter.SafeText()

                    if
                        errAfter.IndexOf("): error FS", errLenBefore, StringComparison.Ordinal) >= 0
                        && emittedTypeCount () = typesBeforeCurrentEval
                    then
                        raise (FsiCompilationException("compile error", None))
        finally
            if mayMutateCompilerDirectory code then
                claimed.CompilerDirectory <- ""

            // Windows `dotnet fsi` strips the directory from diagnostic headers when `sourcePath`
            // shares the process drive (`file.fsx(l,c):`), whereas Linux/macOS `dotnet fsi` prints
            // the full `/path/to/file.fsx(l,c):` header emitted by FCS (verified on 3-OS CI).
            if normalizeWindowsHeader && OperatingSystem.IsWindows() then
                let fileName = Path.GetFileName prepared.SourcePath

                if not (String.Equals(prepared.SourcePath, fileName, StringComparison.Ordinal)) then
                    errWriter.ReplaceDiagnosticSource(prepared.SourcePath, fileName)

    let run () =
        match prepared.Rewritten with
        | Some (referenceBlock, rewrittenSource) ->
            changeDirectory prepared.ScriptDirectory
            session.EvalInteraction(referenceBlock, "fsion-nuget-refs.fsx")
            evalCode rewrittenSource checkedSourceName (request.Mode = "file" && prepared.SourceExists)
        | None ->
            if request.Mode = "file" then
                if prepared.SourceExists then
                    changeDirectory prepared.ScriptDirectory
                    evalCode (defaultArg prepared.LoadedText "") checkedSourceName true
                else
                    changeDirectory request.WorkingDirectory
                    checkedSource <- true
                    attemptedCode <- "#load @\"" + escapedSource + "\""
                    attemptedScriptName <- "stdin"

                    try
                        try
                            session.EvalInteraction(attemptedCode, "stdin")
                        with :? FsiCompilationException ->
                            // dotnet fsi reports the synthetic #load location as stdin(0,1); FCS uses stdin(1,1).
                            errWriter.ReplaceInBuilder("stdin(1,1): error FS0078", "stdin(0,1): error FS0078")
                            reraise ()
                    finally
                        claimed.CompilerDirectory <- ""
            else
                changeDirectory request.WorkingDirectory
                evalCode (defaultArg prepared.LoadedText "") prepared.SourceName false

    // Throwing Eval* APIs print diagnostics to the error writer but construct FsiCompilationException
    // with ErrorInfos = None (runtime failures throw the same type), so only a non-throwing evaluation
    // can classify the failure and return structured diagnostics. The failing chunk is never executed
    // twice: the diagnostic pass compiles it with the session switched to typecheck-only mode, which
    // processes #load/#I/#cd and resolves loaded bindings against the same committed state without
    // emitting or running code, then restores the interaction state and directory. A chunk that
    // typechecks cleanly therefore failed at runtime and has no compile diagnostics; FS0971 is the
    // IL-generation "Undefined value 'it'" artifact of skipping codegen, not a script error.
    let compileDiagnostics () =
        if not checkedSource then
            [||]
        else
            changeDirectory (
                if attemptedDirectory.Length > 0 then
                    attemptedDirectory
                elif request.Mode = "file" && prepared.SourceExists then
                    prepared.ScriptDirectory
                else
                    request.WorkingDirectory
            )

            let missingTopLevelFile = request.Mode = "file" && not prepared.SourceExists

            // Route "Stopped due to error" from the typecheck-only pass to TextWriter.Null so
            // stderr stays byte-identical to the throwing pass.
            let saved = Ambient.get ()
            Ambient.set { Out = TextWriter.Null; Error = TextWriter.Null; In = TextReader.Null }

            try
                match
                    typecheckChunks
                        session
                        [| attemptedCode, attemptedScriptName |]
                        missingTopLevelFile
                        cancellationToken
                with
                | None -> [||]
                | Some diagnostics ->
                    if diagnostics |> Array.exists (fun diagnostic -> diagnostic.Severity = "error") then
                        diagnostics
                    else
                        [||]
            finally
                match saved with
                | Some s -> Ambient.set s
                | None -> Ambient.clear ()

    let applyExitIfTriggered () =
        if claimed.ExitedProperty.Value.GetValue state :?> bool then
            let outText = outWriter.SafeText()
            let outIdx = outText.IndexOf(claimed.ExitMarker, StringComparison.Ordinal)

            if outIdx >= 0 then
                outWriter.TruncateAt outIdx

            let errText = errWriter.SafeText()
            let errIdx = errText.IndexOf(claimed.ExitMarker, StringComparison.Ordinal)

            if errIdx >= 0 then
                errWriter.TruncateAt errIdx

            Some(claimed.ExitCodeProperty.Value.GetValue state :?> int, [||])
        else
            None

    try
        run ()

        match applyExitIfTriggered () with
        | Some res -> res
        | None -> 0, [||]
    with :? FsiCompilationException ->
        match applyExitIfTriggered () with
        | Some res -> res
        | None ->
            if request.IncludeDiagnostics then
                1, compileDiagnostics ()
            else
                1, [||]

