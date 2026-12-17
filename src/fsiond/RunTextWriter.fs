module internal Fsiond.RunTextWriter

open System
open System.IO
open System.Text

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

type RunTextWriter() as this =
    inherit TextWriter()

    let inner = new StringWriter()
    let gate = obj ()
    let pending = new StringBuilder()
    let mutable sink: (string -> bool) option = None
    let mutable marker = ""
    let mutable normalizer: (string -> string) option = None
    let mutable stopped = false
    let mutable lastStreamed = '\n'
    let streamingBufferLimit = 8 * 1024 * 1024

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
            | Some transform ->
                let newline = text.LastIndexOf '\n'

                if newline >= 0 then
                    emit (mapLines transform (text.Substring(0, newline + 1)))
                    pending.Remove(0, newline + 1) |> ignore
            | None ->
                emit text
                pending.Clear() |> ignore
        | _ -> ()

    let appendPending (text: string) =
        let found = if marker.Length = 0 then -1 else text.IndexOf(marker, StringComparison.Ordinal)

        if found >= 0 then
            if found > 0 then
                pending.Append(text.Substring(0, found)) |> ignore

            // The run is ending: flush the held partial line too, matching
            // CompleteStreaming (pump alone would discard it on Windows).
            let before = pending.ToString()
            emit (match normalizer with Some transform -> mapLines transform before | None -> before)
            stopped <- true
            pending.Clear() |> ignore
        else
            pending.Append text |> ignore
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

    member _.StreamingStarted = lock gate (fun () -> sink.IsSome)

    member _.LastStreamedChar = lock gate (fun () -> lastStreamed)

    /// Normalize a fully buffered error text with the same line policy used for
    /// streamed stderr. No-op once streaming owns the writer.
    member _.NormalizeBuffered(transform: string -> string) =
        lock gate (fun () ->
            if sink.IsSome then
                ()
            else
                let builder = inner.GetStringBuilder()
                let text = builder.ToString()
                let normalized = mapLines transform text

                if not (String.Equals(text, normalized, StringComparison.Ordinal)) then
                    builder.Clear().Append normalized |> ignore)

    /// Stream every subsequent write through `write`; the exit marker is never
    /// emitted, while the partial line before it is flushed when the run ends.
    /// `write` returns false after a transport failure, permanently detaching it.
    member _.EnableStreaming(write: string -> bool, exitMarker: string, lineNormalizer: (string -> string) option) =
        lock gate (fun () ->
            sink <- Some write
            marker <- exitMarker
            normalizer <- lineNormalizer
            stopped <- false
            pending.Clear() |> ignore
            appendPending (inner.GetStringBuilder().ToString()))

    member _.CompleteStreaming() =
        lock gate (fun () ->
            match sink with
            | None -> ()
            | Some _ ->
                if stopped then
                    pending.Clear() |> ignore
                else
                    let text = pending.ToString()
                    let found = if marker.Length = 0 then -1 else text.IndexOf(marker, StringComparison.Ordinal)
                    let before = if found >= 0 then text.Substring(0, found) else text
                    emit (match normalizer with Some transform -> mapLines transform before | None -> before)
                    stopped <- true
                    pending.Clear() |> ignore)

    override _.Encoding = inner.Encoding

    override _.Write(value: char) =
        writeCore
            (fun () -> appendInnerChar value)
            (fun () -> pending.Append(value) |> ignore; pump ())

    override _.Write(value: string) =
        if not (isNull value) then
            writeCore (fun () -> appendInnerText value) (fun () -> appendPending value)

    override _.Write(buffer: char[], index: int, count: int) =
        writeCore
            (fun () -> appendInnerChars(buffer, index, count))
            (fun () -> pending.Append(buffer, index, count) |> ignore; pump ())

    override _.WriteLine(value: string) = this.Write(value + inner.NewLine)

    override _.WriteLine() = this.Write inner.NewLine

    override _.Flush() = lock gate (fun () -> inner.Flush())
