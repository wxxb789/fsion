module internal Fsiond.RunTextWriter

open System
open System.Buffers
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
        Some(String.Concat(fileName.AsSpan(), "(".AsSpan(), line.Slice(prefixLength + 1)))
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
    | DiagnosticNormalizer.WindowsPath(sourcePath, fileName) ->
        match normalizeDiagnosticLine sourcePath fileName line with
        | Some replaced ->
            if replaced.IndexOf(stdinNeedle, StringComparison.Ordinal) >= 0 then
                Some(replaced.Replace(stdinNeedle, stdinReplacement, StringComparison.Ordinal))
            else
                Some replaced
        | None -> normalizeStdinLine line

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
        let needleLength = needle.Length
        let mutable absolute = 0
        let mutable found = -1
        let mutable carryLength = 0
        let carry =
            if needleLength > 1 then
                ArrayPool<char>.Shared.Rent(needleLength - 1)
            else
                null

        try
            for chunk in builder.GetChunks() do
                if found < 0 then
                    let span = chunk.Span
                    let chunkStart = absolute
                    let chunkEnd = chunkStart + span.Length

                    if chunkEnd > startIndex && span.Length > 0 then
                        if chunkStart >= startIndex && carryLength > 0 then
                            let mutable k = min carryLength (needleLength - 1)

                            while found < 0 && k >= 1 do
                                if chunkStart - k >= startIndex && span.Length >= needleLength - k then
                                    let mutable prefixLength = 0
                                    let mutable prefixOk = true

                                    while prefixOk && prefixLength < k do
                                        if carry.[carryLength - k + prefixLength] <> needle.[prefixLength] then
                                            prefixOk <- false
                                        else
                                            prefixLength <- prefixLength + 1

                                    if prefixOk then
                                        let mutable suffixLength = k
                                        let mutable ok = true

                                        while ok && suffixLength < needleLength do
                                            if span.[suffixLength - k] <> needle.[suffixLength] then
                                                ok <- false
                                            else
                                                suffixLength <- suffixLength + 1

                                        if ok then
                                            found <- chunkStart - k

                                k <- k - 1

                        if found < 0 then
                            let searchStart = max 0 (startIndex - chunkStart)

                            if searchStart < span.Length then
                                let hit = span.Slice(searchStart).IndexOf(needle.AsSpan(), StringComparison.Ordinal)

                                if hit >= 0 then
                                    found <- chunkStart + searchStart + hit

                    if found < 0 && needleLength > 1 && span.Length > 0 && chunkEnd > startIndex then
                        let capacity = needleLength - 1
                        let keep = min capacity (carryLength + span.Length)

                        if span.Length >= keep then
                            span.Slice(span.Length - keep).CopyTo(Span(carry, 0, keep))
                            carryLength <- keep
                        else
                            let oldKeep = keep - span.Length

                            if oldKeep > 0 then
                                Array.Copy(carry, carryLength - oldKeep, carry, 0, oldKeep)

                            span.CopyTo(Span(carry, oldKeep, span.Length))
                            carryLength <- keep

                    absolute <- chunkEnd
        finally
            if not (isNull carry) then
                ArrayPool<char>.Shared.Return carry

        found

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

                if builder.Length > 0 then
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
