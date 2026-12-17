module internal Fsiond.RunTextWriter

open System
open System.IO
open System.Text

[<RequireQualifiedAccess>]
type DiagnosticNormalizer =
    | StdinFs0078
    | WindowsPath of sourcePath: string * fileName: string

let private stdinNeedle = "stdin(1,1): error FS0078"
let private stdinReplacement = "stdin(0,1): error FS0078"

let private isLocationHeader (text: ReadOnlySpan<char>) (startAfterParen: int) =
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

let private normalizeDiagnosticLine (sourcePath: string) (fileName: string) (line: ReadOnlySpan<char>) =
    let prefixLength = sourcePath.Length
    let length = line.Length
    let mutable matched = 0

    while matched < prefixLength && matched < length && line.[matched] = sourcePath.[matched] do
        matched <- matched + 1

    if matched = prefixLength && length > prefixLength && line.[prefixLength] = '(' && isLocationHeader line (prefixLength + 1) then
        let full = line.ToString()
        Some(fileName + "(" + full.Substring(prefixLength + 1))
    else
        None

let private normalizeStdinLine (line: ReadOnlySpan<char>) =
    if line.IndexOf(stdinNeedle.AsSpan(), StringComparison.Ordinal) >= 0 then
        Some(line.ToString().Replace(stdinNeedle, stdinReplacement, StringComparison.Ordinal))
    else
        None

let private applyNormalizer (normalizer: DiagnosticNormalizer) (line: ReadOnlySpan<char>) =
    match normalizer with
    | DiagnosticNormalizer.StdinFs0078 -> normalizeStdinLine line
    | DiagnosticNormalizer.WindowsPath(sourcePath, fileName) -> normalizeDiagnosticLine sourcePath fileName line

let private mapLines (normalizer: DiagnosticNormalizer) (text: string) =
    if text.Length = 0 then
        text
    else
        let span = text.AsSpan()
        let mutable builder: StringBuilder = null
        let mutable lineStart = 0
        let mutable pos = 0

        while pos <= span.Length do
            if pos = span.Length || span.[pos] = '\n' then
                let line = span.Slice(lineStart, pos - lineStart)

                match applyNormalizer normalizer line with
                | Some replacement ->
                    if isNull builder then
                        builder <- StringBuilder(text.Length + 16)
                        builder.Append(span.Slice(0, lineStart)) |> ignore

                    builder.Append replacement |> ignore
                | None ->
                    if not (isNull builder) then
                        builder.Append line |> ignore

                if pos < span.Length then
                    if not (isNull builder) then
                        builder.Append '\n' |> ignore

                    lineStart <- pos + 1

            pos <- pos + 1

        if isNull builder then text else builder.ToString()

let private indexOfInBuilderFrom (builder: StringBuilder) (needle: string) (startIndex: int) : int =
    if needle.Length = 0 then
        max 0 startIndex
    else
        let prefix = Array.zeroCreate<int> needle.Length
        let mutable len = 0
        let mutable index = 1

        while index < needle.Length do
            let mutable candidate = len

            while candidate > 0 && needle.[index] <> needle.[candidate] do
                candidate <- prefix.[candidate - 1]

            if needle.[index] = needle.[candidate] then
                candidate <- candidate + 1

            prefix.[index] <- candidate
            len <- candidate
            index <- index + 1

        let mutable matched = 0
        let mutable absolute = 0
        let mutable found = -1

        for chunk in builder.GetChunks() do
            if found < 0 then
                let span = chunk.Span
                let mutable offset = 0

                while offset < span.Length && found < 0 do
                    let c = span.[offset]

                    while matched > 0 && c <> needle.[matched] do
                        matched <- prefix.[matched - 1]

                    if c = needle.[matched] then
                        matched <- matched + 1

                    if matched = needle.Length then
                        let start = absolute + offset - matched + 1
                        if start >= startIndex then found <- start
                        matched <- prefix.[matched - 1]

                    offset <- offset + 1

            absolute <- absolute + chunk.Length

        found

let private hasDiagnosticHeader (builder: StringBuilder) (sourcePath: string) =
    let length = builder.Length
    let prefixLength = sourcePath.Length
    let mutable found = false
    let mutable lineStart = 0

    while lineStart < length && not found do
        let mutable matched = 0

        while matched < prefixLength && lineStart + matched < length && builder.[lineStart + matched] = sourcePath.[matched] do
            matched <- matched + 1

        if
            matched = prefixLength
            && lineStart + prefixLength < length
            && builder.[lineStart + prefixLength] = '('
        then
            let afterParen = lineStart + prefixLength + 1
            let mutable pos = afterParen

            while pos < length && Char.IsDigit builder.[pos] do
                pos <- pos + 1

            if pos > afterParen && pos < length && builder.[pos] = ',' then
                let colStart = pos + 1
                pos <- colStart

                while pos < length && Char.IsDigit builder.[pos] do
                    pos <- pos + 1

                if
                    pos > colStart
                    && pos + 3 <= length
                    && builder.[pos] = ')'
                    && builder.[pos + 1] = ':'
                    && builder.[pos + 2] = ' '
                then
                    found <- true

        if not found then
            let mutable next = lineStart

            while next < length && builder.[next] <> '\n' do
                next <- next + 1

            lineStart <- next + 1

    found

let private needsNormalization (normalizer: DiagnosticNormalizer) (builder: StringBuilder) =
    if builder.Length = 0 then
        false
    else
        match normalizer with
        | DiagnosticNormalizer.StdinFs0078 -> indexOfInBuilderFrom builder stdinNeedle 0 >= 0
        | DiagnosticNormalizer.WindowsPath(sourcePath, _) -> hasDiagnosticHeader builder sourcePath

type RunTextWriter() as this =
    inherit TextWriter()

    let inner = new StringWriter()
    let gate = obj ()
    let pending = new StringBuilder()
    let mutable sink: (string -> bool) option = None
    let mutable flusher: (unit -> bool) option = None
    let mutable marker = ""
    let mutable normalizer: DiagnosticNormalizer option = None
    let mutable stopped = false
    let mutable lastStreamed = '\n'
    let mutable passthroughLine = false
    let streamingBufferLimit = 8 * 1024 * 1024
    let maxNormalizedLineChars = 4096

    let emit (text: string) =
        if text.Length > 0 && not stopped then
            match sink with
            | Some write ->
                if write text then
                    lastStreamed <- text.[text.Length - 1]
                else
                    stopped <- true
            | None -> ()

    // Stdout flushes immediately; stderr holds complete lines so normalization
    // never rewrites a partial line. The exit marker is always written by one
    // Write(string), so no prefix of it is ever held back.
    let pump () =
        match sink with
        | Some _ when not stopped ->
            let text = pending.ToString()

            match normalizer with
            | Some activeNormalizer ->
                let newline = text.LastIndexOf '\n'

                if newline >= 0 then
                    pending.Remove(0, newline + 1) |> ignore
                    emit (mapLines activeNormalizer (text.Substring(0, newline + 1)))
            | None ->
                pending.Clear() |> ignore
                emit text
        | _ -> ()

    let flushPartial () =
        if pending.Length > 0 then
            let text = pending.ToString()
            pending.Clear() |> ignore

            match normalizer with
            | Some activeNormalizer ->
                emit (mapLines activeNormalizer text)
                passthroughLine <- true
            | None -> emit text

    let appendPending (text: string) =
        let found = if marker.Length = 0 then -1 else text.IndexOf(marker, StringComparison.Ordinal)

        if found >= 0 then
            if found > 0 then
                if passthroughLine then
                    emit (text.Substring(0, found))
                else
                    pending.Append(text.Substring(0, found)) |> ignore

            // The run is ending: flush the held partial line too, matching
            // CompleteStreaming (pump alone would discard it on Windows).
            let before = pending.ToString()

            if passthroughLine then
                emit before
            else
                emit (match normalizer with Some activeNormalizer -> mapLines activeNormalizer before | None -> before)

            stopped <- true
            pending.Clear() |> ignore
            passthroughLine <- false
        else
            let mutable remaining = text

            if passthroughLine then
                let newline = remaining.IndexOf '\n'

                if newline < 0 then
                    emit remaining
                    remaining <- ""
                else
                    emit (remaining.Substring(0, newline + 1))
                    passthroughLine <- false
                    remaining <- remaining.Substring(newline + 1)

            if remaining.Length > 0 then
                pending.Append remaining |> ignore

                if normalizer.IsSome then
                    if remaining.IndexOf '\n' >= 0 then pump ()

                    while pending.Length >= maxNormalizedLineChars && not stopped do
                        flushPartial ()
                else
                    pump ()

    let appendPendingChar (value: char) =
        if normalizer.IsSome then
            appendPending (string value)
        else
            pending.Append(value) |> ignore
            pump ()

    let appendPendingChars (buffer: char[], index: int, count: int) =
        if normalizer.IsSome then
            appendPending (String(buffer, index, count))
        else
            pending.Append(buffer, index, count) |> ignore
            pump ()

    // Streaming already delivered the bytes. Keep a bounded copy only for the
    // diagnostic/truncation helpers so a runaway producer cannot exhaust memory
    // while the timeout/retirement path is trying to report.
    let appendInnerText (text: string) =
        if sink.IsNone then
            inner.Write text
        else
            let remaining = streamingBufferLimit - inner.GetStringBuilder().Length

            if remaining > 0 then
                inner.Write(text, 0, min text.Length remaining)

    let appendInnerChar (value: char) =
        if sink.IsNone || inner.GetStringBuilder().Length < streamingBufferLimit then
            inner.Write value

    let appendInnerChars (buffer: char[], index: int, count: int) =
        if sink.IsNone then
            inner.Write(buffer, index, count)
        else
            let remaining = streamingBufferLimit - inner.GetStringBuilder().Length

            if remaining > 0 then
                inner.Write(buffer, index, min count remaining)

    let writeCore (appendInner: unit -> unit) (appendBuffered: unit -> unit) =
        lock gate (fun () ->
            appendInner ()

            match sink with
            | Some _ when not stopped -> appendBuffered ()
            | _ -> ())

    member _.SafeText() = lock gate (fun () -> inner.ToString())

    member _.SafeLength() = lock gate (fun () -> inner.GetStringBuilder().Length)

    member _.TruncateAt(index: int) = lock gate (fun () -> inner.GetStringBuilder().Length <- index)

    member _.SafeContainsFrom(startIndex: int, value: string) =
        lock gate (fun () ->
            let builder = inner.GetStringBuilder()
            let start = max 0 startIndex

            if start >= builder.Length then
                false
            else
                indexOfInBuilderFrom builder value start >= 0)

    member _.SafeTextBeforeMarker(marker: string) =
        lock gate (fun () ->
            let builder = inner.GetStringBuilder()

            if String.IsNullOrEmpty marker then
                builder.ToString()
            else
                let index = indexOfInBuilderFrom builder marker 0
                if index < 0 then builder.ToString() else builder.ToString(0, index))

    member _.TruncateBeforeMarker(marker: string) =
        lock gate (fun () ->
            let builder = inner.GetStringBuilder()
            let index = if String.IsNullOrEmpty marker then -1 else indexOfInBuilderFrom builder marker 0

            if index >= 0 then
                builder.Length <- index
                true
            else
                false)

    member _.StreamingStarted = lock gate (fun () -> sink.IsSome)

    member _.LastStreamedChar = lock gate (fun () -> lastStreamed)

    /// Normalize a fully buffered error text with the same line policy used for
    /// streamed stderr. No-op once streaming owns the writer.
    member _.NormalizeBuffered(activeNormalizer: DiagnosticNormalizer) =
        lock gate (fun () ->
            if sink.IsSome then
                ()
            else
                let builder = inner.GetStringBuilder()

                if needsNormalization activeNormalizer builder then
                    let text = builder.ToString()
                    let normalized = mapLines activeNormalizer text

                    if not (String.Equals(text, normalized, StringComparison.Ordinal)) then
                        builder.Clear().Append normalized |> ignore)

    /// Stream every subsequent write through `write`; the exit marker is never
    /// emitted, while the partial line before it is flushed when the run ends.
    /// `write` returns false after a transport failure, permanently detaching it.
    member _.EnableStreaming
        (
            write: string -> bool,
            flush: unit -> bool,
            exitMarker: string,
            lineNormalizer: DiagnosticNormalizer option
        ) =
        lock gate (fun () ->
            sink <- Some write
            flusher <- Some flush
            marker <- exitMarker
            normalizer <- lineNormalizer
            stopped <- false
            passthroughLine <- false
            pending.Clear() |> ignore
            appendPending (inner.GetStringBuilder().ToString()))

    member _.CompleteStreaming() =
        lock gate (fun () ->
            match sink with
            | None -> ()
            | Some _ ->
                if stopped then
                    pending.Clear() |> ignore
                    passthroughLine <- false
                else
                    let text = pending.ToString()
                    let found = if marker.Length = 0 then -1 else text.IndexOf(marker, StringComparison.Ordinal)
                    let before = if found >= 0 then text.Substring(0, found) else text

                    if passthroughLine then
                        emit before
                    else
                        emit (match normalizer with Some activeNormalizer -> mapLines activeNormalizer before | None -> before)

                    stopped <- true
                    pending.Clear() |> ignore
                    passthroughLine <- false)

    override _.Encoding = inner.Encoding

    override _.Write(value: char) =
        writeCore
            (fun () -> appendInnerChar value)
            (fun () -> appendPendingChar value)

    override _.Write(value: string) =
        if not (isNull value) then
            writeCore (fun () -> appendInnerText value) (fun () -> appendPending value)

    override _.Write(buffer: char[], index: int, count: int) =
        writeCore
            (fun () -> appendInnerChars(buffer, index, count))
            (fun () -> appendPendingChars(buffer, index, count))

    override _.WriteLine(value: string) = this.Write(value + inner.NewLine)

    override _.WriteLine() = this.Write inner.NewLine

    override _.Flush() =
        let flush =
            lock gate (fun () ->
                inner.Flush()

                match sink, flusher with
                | Some _, Some write when not stopped ->
                    if pending.Length > 0 then
                        let text = pending.ToString()
                        pending.Clear() |> ignore

                        match normalizer with
                        | Some activeNormalizer ->
                            emit (mapLines activeNormalizer text)

                            if text.Length > 0 then
                                passthroughLine <- text.[text.Length - 1] <> '\n'
                        | None -> emit text

                    if stopped then None else Some write
                | _ -> None)

        match flush with
        | Some write -> write () |> ignore
        | None -> ()
