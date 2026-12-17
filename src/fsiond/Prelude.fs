module Fsiond.Prelude

open System
open System.Collections.Generic
open System.IO
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text
open System.Text.RegularExpressions
open Fsion
open Fsion.Protocol

[<NoComparison>]
type Spec =
    | Bare
    | Builtin
    | File of path: string

[<NoComparison>]
type Tag =
    | Bare
    | Builtin
    | File of path: string * contentHash: string

let private digest (bytes: byte[]) =
    SHA256.HashData bytes |> Convert.ToHexString |> fun value -> value.ToLowerInvariant()

let private normalizePath (path: string) =
    try
        Path.GetFullPath path
    with _ ->
        path

let hashText (text: string) = digest (Encoding.UTF8.GetBytes text)

let escapeVerbatim (value: string) = value.Replace("\"", "\"\"")

module private PosixOpen =
    // 2-argument `open(pathname, flags)` without `O_CREAT` passes no variadic `mode` argument
    // (safe on both x64 and Apple arm64). Regular files ignore `O_NONBLOCK` on read, so no
    // variadic `fcntl(F_SETFL, ...)` call is needed after verifying `stream.CanSeek`.
    [<DllImport("libc", EntryPoint = "open", SetLastError = true)>]
    extern int openFd(string pathname, int flags)

// On POSIX, opening a named FIFO with plain `FileStream(FileMode.Open)` blocks indefinitely inside
// `open(2)` when no writer is attached, which could stall background prelude tag polling or `creationGate`
// handoff. Open with `O_RDONLY | O_NONBLOCK | O_CLOEXEC` and reject non-regular files (`CanSeek = false`).
let private readAllBytesShared (path: string) : byte[] =
    if OperatingSystem.IsWindows() then
        use stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete)
        if not stream.CanSeek then
            raise (IOException("prelude path is not a regular seekable file: " + path))
        let length = stream.Length
        if length = 0L then
            [||]
        else
            use ms = new MemoryStream(if length <= int64 Int32.MaxValue then int length else 4096)
            stream.CopyTo ms
            ms.ToArray()
    else
        let oNonBlock = if OperatingSystem.IsMacOS() then 0x0004 else 0x0800
        let oCloExec = if OperatingSystem.IsMacOS() then 0x01000000 else 0x00080000
        let fd = PosixOpen.openFd(path, oNonBlock ||| oCloExec)
        if fd < 0 then
            raise (IOException("could not open prelude file: " + path))
        use safeHandle = new Microsoft.Win32.SafeHandles.SafeFileHandle(nativeint fd, ownsHandle = true)
        use stream = new FileStream(safeHandle, FileAccess.Read)
        if not stream.CanSeek then
            raise (IOException("prelude path is not a regular seekable file: " + path))
        let length = stream.Length
        if length = 0L then
            [||]
        else
            use ms = new MemoryStream(if length <= int64 Int32.MaxValue then int length else 4096)
            stream.CopyTo ms
            ms.ToArray()
let hashFile (path: string) : string option =
    try
        Some(digest (readAllBytesShared path))
    with _ ->
        None

let private startsAt (text: string) (pos: int) (prefix: string) =
    pos + prefix.Length <= text.Length
    && String.CompareOrdinal(text, pos, prefix, 0, prefix.Length) = 0

let private loadTargets (text: string) : string list =
    let targets = ResizeArray<string>()

    for line in text.Split '\n' do
        let directive = line.TrimStart()

        if
            directive.StartsWith("#load", StringComparison.Ordinal)
            && directive.Length > 5
            && Char.IsWhiteSpace directive.[5]
        then
            let rest = directive.Substring(5)
            let mutable pos = 0
            let mutable stopped = false

            while not stopped && pos < rest.Length do
                if Char.IsWhiteSpace rest.[pos] then
                    pos <- pos + 1
                elif startsAt rest pos "\"\"\"" then
                    let start = pos + 3
                    let finish = rest.IndexOf("\"\"\"", start, StringComparison.Ordinal)

                    if finish < 0 then
                        stopped <- true
                    else
                        let value = rest.Substring(start, finish - start)
                        if value.Length > 0 then targets.Add value
                        pos <- finish + 3
                elif startsAt rest pos "@\"" then
                    let builder = StringBuilder()
                    let mutable index = pos + 2
                    let mutable closed = false

                    while not closed && index < rest.Length do
                        if rest.[index] = '"' then
                            if index + 1 < rest.Length && rest.[index + 1] = '"' then
                                builder.Append('"') |> ignore
                                index <- index + 2
                            else
                                closed <- true
                                index <- index + 1
                        else
                            builder.Append(rest.[index]) |> ignore
                            index <- index + 1

                    if not closed then
                        stopped <- true
                    else
                        if builder.Length > 0 then targets.Add(builder.ToString())
                        pos <- index
                elif rest.[pos] = '"' then
                    let builder = StringBuilder()
                    let mutable index = pos + 1
                    let mutable closed = false

                    while not closed && index < rest.Length do
                        if rest.[index] = '\\' && index + 1 < rest.Length then
                            builder.Append(rest.[index]).Append(rest.[index + 1]) |> ignore
                            index <- index + 2
                        elif rest.[index] = '"' then
                            closed <- true
                            index <- index + 1
                        else
                            builder.Append(rest.[index]) |> ignore
                            index <- index + 1

                    if not closed then
                        stopped <- true
                    else
                        if builder.Length > 0 then targets.Add(builder.ToString())
                        pos <- index
                else
                    stopped <- true

    List.ofSeq targets

let private resolveLoadPath (containingFile: string) (literal: string) =
    try
        match Path.GetDirectoryName containingFile with
        | null
        | "" -> normalizePath literal
        | directory -> normalizePath (Path.Combine(directory, literal))
    with _ ->
        literal

let private graphKey (path: string) =
    if OperatingSystem.IsWindows() then path.ToLowerInvariant() else path

// Hash the prelude plus every explicitly #load-ed .fs/.fsx reachable from it. The
// canonical path and raw bytes participate, so editing any file in the graph (or
// pointing at a different graph) invalidates the tag; a visited set makes cycles
// terminate. Nothing outside the explicit directive graph is read.
let private graphHashOf (rootPath: string) (rootBytes: byte[] option) : string option =
    let visited = HashSet<string>(StringComparer.Ordinal)
    let builder = StringBuilder()
    let mutable rootReadable = false

    let rec visit (path: string) (bytes: byte[] option) (isRoot: bool) =
        if visited.Count < 4096 then
            let canonical = normalizePath path

            if visited.Add(graphKey canonical) then
                let content =
                    match bytes with
                    | Some value -> Some value
                    | None ->
                        try
                            Some(readAllBytesShared canonical)
                        with _ ->
                            None

                if isRoot then
                    rootReadable <- content.IsSome

                match content with
                | None -> builder.Append(canonical).Append('\n').Append("unreadable\n") |> ignore
                | Some value ->
                    builder.Append(canonical).Append('\n').Append(digest value).Append('\n') |> ignore

                    use reader = new StreamReader(new MemoryStream(value), Encoding.UTF8, true)
                    let text = reader.ReadToEnd()

                    for literal in loadTargets text do
                        visit (resolveLoadPath canonical literal) None false

    visit rootPath rootBytes true

    if rootReadable then
        Some(digest (Encoding.UTF8.GetBytes(builder.ToString())))
    else
        None

let hashLoadGraph (path: string) : string option = graphHashOf path None

// Decode with BOM detection and hash the transitive #load graph: a BOM'd prelude
// must tag exactly like tagOfSpec computes on claims.
let readAndHashFile (path: string) : (string * string) option =
    try
        let bytes = readAllBytesShared path
        use reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, true)
        let text = reader.ReadToEnd()

        match graphHashOf path (Some bytes) with
        | Some contentHash -> Some(text, contentHash)
        | None -> None
    with _ ->
        None

let tagOfSpec (spec: Spec) : Tag =
    match spec with
    | Spec.Bare -> Tag.Bare
    | Spec.Builtin -> Tag.Builtin
    | Spec.File path ->
        let path = normalizePath path

        match hashLoadGraph path with
        | Some contentHash -> Tag.File(path, contentHash)
        | None -> Tag.File(path, "unreadable")

let specOfRequest (request: ExecuteRequest) : Spec =
    if request.NoPrelude then
        Spec.Bare
    elif request.PreludePath.IsSome then
        Spec.File(normalizePath request.PreludePath.Value)
    else
        match PreludeConfig.userPreludePathForEnvironment request.WorkingDirectory request.Environment with
        | Some path -> Spec.File(normalizePath path)
        | None -> Spec.Builtin

let specOfOptions (preludePath: string option) (noPrelude: bool) : Spec =
    if noPrelude then
        Spec.Bare
    elif preludePath.IsSome then
        Spec.File(normalizePath preludePath.Value)
    else
        Spec.Builtin
