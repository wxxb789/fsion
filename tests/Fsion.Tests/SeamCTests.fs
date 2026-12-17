module Fsion.Tests.SeamCTests

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Xunit
open Fsion
open Fsion.Ipc
open Fsion.Protocol
open Fsion.Tests.TestInfra
open Fsiond.Server

let private nl = Environment.NewLine

let private requestPayload (build: BinaryWriter -> unit) : byte[] =
    use stream = new MemoryStream()
    use writer = new BinaryWriter(stream, UTF8Encoding(false), true)
    build writer
    writer.Flush()
    stream.ToArray()

let private responsePayload (build: BinaryWriter -> unit) : byte[] =
    requestPayload build

[<Fact>]
let ``protocol v8 encodes StreamOutput and decodes stdout and stderr chunk frames`` () =
    let request =
        { Mode = "eval"
          Source = "printfn \"x\""
          WorkingDirectory = "."
          Args = [| "eval.fsx" |]
          Environment = [||]
          IncludeDiagnostics = false
          SessionId = None
          Reset = false
          TimeoutMs = 0
          PreludePath = None
          NoPrelude = true
          Defines = [||]
          CheckOnly = false
          StreamOutput = true }

    use encoded = new MemoryStream()
    sendRequest encoded (Execute request)
    encoded.Position <- 0L
    let payload = (tryReceiveFrame encoded).Value
    let version, decoded = parseRequestWithVersion payload
    Assert.Equal(ProtocolVersion, version)

    match decoded with
    | Execute value -> Assert.True(value.StreamOutput)
    | other -> failwithf "unexpected request %A" other

    for kind, chunk in [ 18uy, StdoutChunk "out"B; 19uy, StderrChunk "err"B ] do
        use stream = new MemoryStream()
        sendResponse stream chunk
        stream.Position <- 0L
        let response = (tryReceiveFrame stream).Value
        match parseResponse response with
        | StdoutChunk data -> Assert.Equal<byte[]>("out"B, data)
        | StderrChunk data -> Assert.Equal<byte[]>("err"B, data)
        | other -> failwithf "unexpected response %A for kind %d" other kind

    let truncated =
        responsePayload (fun writer ->
            writer.Write ProtocolVersion
            writer.Write 18uy
            writer.Write 4
            writer.Write "ab"B)

    let failure = Assert.ThrowsAny<exn>(fun () -> parseResponse truncated |> ignore)
    Assert.Contains("invalid stdout chunk length 4", failure.Message)

let private writeRawFrame (stream: Stream) (payload: byte[]) =
    let header = BitConverter.GetBytes(int32 payload.Length)
    stream.Write(header, 0, 4)
    stream.Write(payload, 0, payload.Length)
    stream.Flush()

let private readPullStreamCount (count: int) (chunks: (byte[] * bool) list) : byte[] =
    let queue = Queue<byte[] * bool>(chunks)
    use connection = new MemoryStream()

    let readChunk (_: CancellationToken) =
        if queue.Count = 0 then None else Some(queue.Dequeue())

    use stream = new PullStdinStream(connection, obj (), CancellationToken.None, readChunk)
    let buffer = Array.zeroCreate<byte> 64
    let collected = List<byte>()
    let mutable read = stream.Read(buffer, 0, count)

    while read > 0 do
        for index in 0 .. read - 1 do
            collected.Add buffer.[index]

        read <- stream.Read(buffer, 0, count)

    collected.ToArray()

let private readPullStream (chunks: (byte[] * bool) list) : byte[] =
    readPullStreamCount 64 chunks

[<Fact>]
let ``PullStdinStream Detach returns while the send gate is held`` () =
    use connection = new MemoryStream()
    let sendGate = obj ()
    use gateHeld = new ManualResetEventSlim(false)
    use releaseGate = new ManualResetEventSlim(false)

    let holder =
        Thread(fun () ->
            lock sendGate (fun () ->
                gateHeld.Set()
                releaseGate.Wait()))

    holder.IsBackground <- true
    holder.Start()
    Assert.True(gateHeld.Wait 5000, "the test thread did not acquire the send gate")

    use stream = new PullStdinStream(connection, sendGate, CancellationToken.None, fun _ -> None)
    let read = Task.Run(fun () -> stream.Read(Array.zeroCreate 1, 0, 1))
    Thread.Sleep 100
    Assert.False(read.IsCompleted, "the read did not reach the blocked send gate")

    let stopwatch = Stopwatch.StartNew()
    let detach = Task.Run(fun () -> stream.Detach())
    Assert.True(detach.Wait 2000, "Detach blocked on the send gate")
    stopwatch.Stop()
    Assert.True(stopwatch.Elapsed.TotalSeconds < 2.0, "Detach waited for the send gate")

    releaseGate.Set()
    holder.Join(5000) |> ignore
    Assert.True(read.Wait 5000, "the pending read did not observe detach")
    Assert.Equal(0, read.Result)

let private assertBytes (expected: byte[]) (actual: byte[]) =
    Assert.Equal(Convert.ToHexString expected, Convert.ToHexString actual)

let private withSingleFrameServer (endpoint: Endpoint) (payload: byte[]) (body: unit -> unit) =
    use listener = createListener endpoint

    let server =
        Task.Run(fun () ->
            try
                use stream = listener.Accept().GetAwaiter().GetResult()

                match tryReceiveFrame stream with
                | Some _ -> writeRawFrame stream payload
                | None -> ()
            with _ ->
                ())

    try
        body ()
    finally
        try
            listener.Stop()
        with _ ->
            ()

        server.Wait 3000 |> ignore

let private assertFailsWith (expected: string) (action: unit -> unit) =
    let error =
        try
            action ()
            failwith "expected the call to fail"
        with ex ->
            ex

    Assert.Contains(expected, error.Message)

let private receiveWithTimeout (stream: Stream) (timeoutMs: int) =
    let task = Task.Run(fun () -> tryReceiveFrame stream)

    if not (task.Wait timeoutMs) then
        failwith "daemon did not answer within the timeout"

    task.GetAwaiter().GetResult()

let private connectEndpoint (endpointName: string) =
    match Ipc.tryConnect { Name = endpointName } (TimeSpan.FromSeconds 30.0) with
    | None -> failwith "daemon endpoint is not reachable"
    | Some stream -> stream

let private endpointNameOf (context: FsionContext) =
    context.Environment |> List.pick (fun (key, value) -> if key = "FSION_PIPE" then Some value else None)

let private runWithStagedStdin
    (workingDirectory: string)
    (environment: (string * string) list)
    (arguments: string list)
    (stage: Stream -> unit)
    (timeoutMs: int)
    : ProcessResult =
    let startInfo = ProcessStartInfo(fsionBinary)
    startInfo.WorkingDirectory <- workingDirectory
    startInfo.UseShellExecute <- false
    startInfo.CreateNoWindow <- true
    startInfo.RedirectStandardOutput <- true
    startInfo.RedirectStandardError <- true
    startInfo.RedirectStandardInput <- true
    startInfo.StandardOutputEncoding <- UTF8Encoding(false)
    startInfo.StandardErrorEncoding <- UTF8Encoding(false)

    for argument in arguments do
        startInfo.ArgumentList.Add argument

    for key, value in environment do
        if isNull value then
            startInfo.Environment.Remove key |> ignore
        else
            startInfo.Environment.[key] <- value

    let stopwatch = Stopwatch.StartNew()
    let started = Process.Start startInfo

    if isNull started then
        failwith "failed to start fsion"

    use child = started
    let stdoutTask = child.StandardOutput.ReadToEndAsync()
    let stderrTask = child.StandardError.ReadToEndAsync()
    stage child.StandardInput.BaseStream

    if not (child.WaitForExit timeoutMs) then
        child.Kill true
        failwith "staged stdin process timed out"

    child.WaitForExit()
    stopwatch.Stop()

    { ExitCode = child.ExitCode
      Stdout = stdoutTask.GetAwaiter().GetResult()
      Stderr = stderrTask.GetAwaiter().GetResult()
      DurationMs = stopwatch.Elapsed.TotalMilliseconds }

[<Fact>]
let ``shared TTL contract bounds, clamping, and millisecond rounding`` () =
    Assert.Equal(0.001, MinTtlMinutes)
    Assert.Equal(5256000.0, MaxTtlMinutes)
    Assert.Equal(60L, ttlMilliseconds MinTtlMinutes)
    Assert.Equal(3000L, ttlMilliseconds 0.05)
    Assert.Equal(315_360_000_000L, ttlMilliseconds MaxTtlMinutes)
    Assert.Equal(Some 0.001, parseTtlMinutes "0.001")
    Assert.Equal(Some MaxTtlMinutes, parseTtlMinutes "1e300")
    Assert.Equal(None, parseTtlMinutes "0")
    Assert.Equal(None, parseTtlMinutes "-1")
    Assert.Equal(None, parseTtlMinutes "0.0005")
    Assert.Equal(None, parseTtlMinutes "NaN")
    Assert.Equal(None, parseTtlMinutes "Infinity")
    Assert.Equal(Some 0.0, clampTrimIdleMinutes 0.0)
    Assert.Equal(Some MaxTtlMinutes, clampTrimIdleMinutes 1e300)
    Assert.Equal(None, clampTrimIdleMinutes -1.0)

[<Fact>]
let ``frame reader rejects non-positive and oversized lengths plus truncated payloads`` () =
    let headerOnly (length: int) =
        let stream = new MemoryStream()
        use writer = new BinaryWriter(stream, UTF8Encoding(false), true)
        writer.Write length
        writer.Flush()
        stream.ToArray()

    for length in [ 0; -1; MaxFrameLength + 1 ] do
        use stream = new MemoryStream(headerOnly length)
        assertFailsWith ("invalid frame length " + string length) (fun () -> tryReceiveFrame stream |> ignore)

    use truncated = new MemoryStream(headerOnly 10)
    Assert.Equal(None, tryReceiveFrame truncated)

[<Fact>]
let ``request parsing rejects invalid booleans, malformed UTF-8, bad counts, and trailing bytes`` () =
    let ping = requestPayload (fun writer ->
        writer.Write ProtocolVersion
        writer.Write 4uy
        writer.Write 0uy
        writer.Write 0uy)

    Assert.Equal(Ping(None, false, "", [||]), parseRequest ping)

    let badBoolean =
        requestPayload (fun writer ->
            writer.Write ProtocolVersion
            writer.Write 6uy
            writer.Write 2uy
            writer.Write 0)

    assertFailsWith "invalid boolean byte 2" (fun () -> parseRequest badBoolean |> ignore)

    let truncatedChunk =
        requestPayload (fun writer ->
            writer.Write ProtocolVersion
            writer.Write 6uy
            writer.Write 0uy
            writer.Write 5
            writer.Write "ab"B)

    assertFailsWith "invalid stdin chunk length 5" (fun () -> parseRequest truncatedChunk |> ignore)

    let trailingControl =
        requestPayload (fun writer ->
            writer.Write ProtocolVersion
            writer.Write 2uy
            writer.Write 0uy)

    assertFailsWith "unexpected trailing bytes" (fun () -> parseRequest trailingControl |> ignore)

    let invalidUtf8 =
        requestPayload (fun writer ->
            writer.Write ProtocolVersion
            writer.Write 4uy
            writer.Write 0uy
            writer.Write 1uy
            writer.Write 1uy
            writer.Write 0xFFuy)

    Assert.Throws<DecoderFallbackException>(fun () -> parseRequest invalidUtf8 |> ignore) |> ignore

    let negativeArgumentCount =
        requestPayload (fun writer ->
            writer.Write ProtocolVersion
            writer.Write 1uy
            writer.Write "eval"
            writer.Write "printfn \"x\""
            writer.Write "/"
            writer.Write -1)

    assertFailsWith "invalid argument count -1" (fun () -> parseRequest negativeArgumentCount |> ignore)

    let hugeArgumentCount =
        requestPayload (fun writer ->
            writer.Write ProtocolVersion
            writer.Write 1uy
            writer.Write "eval"
            writer.Write "printfn \"x\""
            writer.Write "/"
            writer.Write Int32.MaxValue)

    assertFailsWith "invalid argument count 2147483647" (fun () -> parseRequest hugeArgumentCount |> ignore)

[<Fact>]
let ``response parsing rejects invalid booleans, negative diagnostic counts, and trailing bytes`` () =
    let statusWithWarm (warmByte: byte) =
        responsePayload (fun writer ->
            writer.Write ProtocolVersion
            writer.Write 12uy
            writer.Write 42
            writer.Write "endpoint"
            writer.Write 1L
            writer.Write 2L
            writer.Write 3
            writer.Write warmByte)

    assertFailsWith "invalid boolean byte 2" (fun () -> parseResponse (statusWithWarm 2uy) |> ignore)

    let legacyStatus = parseResponse (statusWithWarm 1uy)

    match legacyStatus with
    | Status status ->
        Assert.True(status.Warm)
        Assert.Equal("", status.TargetFramework)
    | other -> failwithf "unexpected response %A" other

    let negativeDiagnosticCount =
        responsePayload (fun writer ->
            writer.Write ProtocolVersion
            writer.Write 11uy
            writer.Write 0
            writer.Write ""
            writer.Write ""
            writer.Write 0uy
            writer.Write -1)

    assertFailsWith "invalid diagnostic count -1" (fun () -> parseResponse negativeDiagnosticCount |> ignore)

    let trailingPong =
        responsePayload (fun writer ->
            writer.Write ProtocolVersion
            writer.Write 14uy
            writer.Write 0uy)

    assertFailsWith "unexpected trailing bytes" (fun () -> parseResponse trailingPong |> ignore)

[<Fact>]
let ``Ping rejects half-present optional trailing fields`` () =
    let legacy =
        requestPayload (fun writer ->
            writer.Write ProtocolVersion
            writer.Write 4uy
            writer.Write 0uy
            writer.Write 0uy)

    match parseRequest legacy with
    | Ping (None, false, "", environment) -> Assert.Empty environment
    | other -> failwithf "unexpected legacy Ping %A" other

    let withCwdOnly =
        requestPayload (fun writer ->
            writer.Write ProtocolVersion
            writer.Write 4uy
            writer.Write 0uy
            writer.Write 0uy
            writer.Write "cwd")

    Assert.Throws<EndOfStreamException>(fun () -> parseRequest withCwdOnly |> ignore) |> ignore

    let withEmptyEnvironment =
        requestPayload (fun writer ->
            writer.Write ProtocolVersion
            writer.Write 4uy
            writer.Write 0uy
            writer.Write 0uy
            writer.Write "cwd"
            writer.Write 0)

    match parseRequest withEmptyEnvironment with
    | Ping (None, false, "cwd", environment) -> Assert.Empty environment
    | other -> failwithf "unexpected Ping %A" other

    let withHalfPair =
        requestPayload (fun writer ->
            writer.Write ProtocolVersion
            writer.Write 4uy
            writer.Write 0uy
            writer.Write 0uy
            writer.Write "cwd"
            writer.Write 1
            writer.Write "KEY")

    Assert.Throws<EndOfStreamException>(fun () -> parseRequest withHalfPair |> ignore) |> ignore

    let legacyWithTrailingByte =
        requestPayload (fun writer ->
            writer.Write ProtocolVersion
            writer.Write 4uy
            writer.Write 0uy
            writer.Write 0uy
            writer.Write "cwd"
            writer.Write 0
            writer.Write 0uy)

    assertFailsWith "unexpected trailing bytes" (fun () -> parseRequest legacyWithTrailingByte |> ignore)

[<Fact>]
let ``PullStdinStream strips one UTF-8 BOM across arbitrary chunk splits`` () =
    let payload = Encoding.UTF8.GetBytes "hello\n"
    let bom = [| 0xEFuy; 0xBBuy; 0xBFuy |]
    let empty = Array.empty<byte>

    assertBytes payload (readPullStream [ Array.append bom payload, false; empty, true ])

    assertBytes
        payload
        (readPullStream [ [| 0xEFuy |], false; Array.append [| 0xBBuy; 0xBFuy |] payload, false; empty, true ])

    assertBytes
        payload
        (readPullStream [ [| 0xEFuy; 0xBBuy |], false; Array.append [| 0xBFuy |] payload, false; empty, true ])

    assertBytes payload (readPullStream [ bom, false; payload, false; empty, true ])

    let interiorBom = Array.append bom (Array.append bom payload)
    assertBytes (Array.append bom payload) (readPullStream [ interiorBom, false; empty, true ])

    let nonBom = Array.append [| 0xEFuy; 0xBBuy; 0x00uy |] payload
    assertBytes nonBom (readPullStream [ nonBom, false; empty, true ])

    assertBytes [| 0xEFuy |] (readPullStream [ [| 0xEFuy |], true ])
    assertBytes [| 0xEFuy; 0xBBuy |] (readPullStream [ [| 0xEFuy; 0xBBuy |], true ])

[<Fact>]
let ``PullStdinStream drains buffered prefix and pending bytes after EOF when reads are one byte`` () =
    let eof = Array.empty<byte>

    assertBytes
        [| 0xEFuy; 0xBBuy |]
        (readPullStreamCount 1 [ [| 0xEFuy; 0xBBuy |], false; eof, true ])

    assertBytes
        [| 0xEFuy; 0xBBuy; 0x00uy; 0x41uy |]
        (readPullStreamCount 1 [ [| 0xEFuy; 0xBBuy; 0x00uy; 0x41uy |], false; eof, true ])

[<Fact>]
let ``invalid TTL flags fail before starting a daemon and excessive values clamp across the wire`` () =
    withContext "ttl-config" (fun context _ ->
        let invalidVectors =
            [ "--idle-ttl", "0"
              "--idle-ttl", "-5"
              "--idle-ttl", "nan"
              "--idle-ttl", "inf"
              "--idle-ttl", "0.0005"
              "--session-ttl", "0"
              "--session-ttl", "-1e9"
              "--session-ttl", "0.0009"
              "--session-ttl", "inf" ]

        for flag, value in invalidVectors do
            let result = context.Run([ flag; value; "warmup" ], timeoutMs = 30000)
            Assert.NotEqual(0, result.ExitCode)
            Assert.Contains("invalid " + flag + " value", result.Stderr)

        let status = context.Run([ "daemon"; "status" ], timeoutMs = 30000)
        Assert.Contains("fsiond not running", status.Stdout)

        let warm = context.Run([ "--idle-ttl"; "1e300"; "--session-ttl"; "1e300"; "warmup" ], timeoutMs = 180000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        let clamped = context.Run([ "daemon"; "status" ], timeoutMs = 30000)
        Assert.Contains("idleTtl=5256000m", clamped.Stdout)
        Assert.Contains("sessionTtl=5256000m", clamped.Stdout))

[<Fact>]
let ``minimum TTL value is accepted by the client and rounds through the daemon status`` () =
    withContext "ttl-min" (fun context _ ->
        let warm = context.Run([ "--session-ttl"; "0.001"; "warmup" ], timeoutMs = 180000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        let status = context.Run([ "daemon"; "status" ], timeoutMs = 30000)
        Assert.Contains("sessionTtl=0.001m", status.Stdout))

[<Fact>]
let ``invalid environment TTLs fall back to defaults and over-max values clamp without self-shutdown`` () =
    withContext "ttl-env" (fun context _ ->
        let warm =
            context.Run(
                [ "warmup" ],
                timeoutMs = 180000,
                extraEnv = [ "FSION_IDLE_TTL_MINUTES", "-5"; "FSION_SESSION_TTL_MINUTES", "1e20" ]
            )

        Assert.True(warm.ExitCode = 0, warm.Stderr)
        let before = context.DaemonPid()
        Assert.True(before.IsSome)

        Thread.Sleep 750

        let after = context.DaemonPid()
        Assert.Equal(before, after)

        let status = context.Run([ "daemon"; "status" ], timeoutMs = 30000)
        Assert.Contains("idleTtl=30m", status.Stdout)
        Assert.Contains("sessionTtl=5256000m", status.Stdout))

[<Fact>]
let ``batch item prelude overrides CLI --no-prelude and invalid cwd breaks only that item`` () =
    withContext "batch-precedence" (fun context directory ->
        writeFile directory "item_prelude.fsx" "let itemValue = 41\n"
        writeFile directory "run_item.fsx" "printfn \"item=%d\" (itemValue + 1)\n"
        let preludePath = Path.Combine(directory, "item_prelude.fsx")
        let scriptPath = Path.Combine(directory, "run_item.fsx")
        let missingCwd = Path.Combine(directory, "missing-cwd")

        let lines =
            [ JsonSerializer.Serialize {| id = "override"; prelude = preludePath; file = scriptPath |}
              JsonSerializer.Serialize {| id = "conflict"; noPrelude = true; prelude = preludePath; code = "printfn \"never\"" |}
              JsonSerializer.Serialize {| id = "bad-cwd"; cwd = missingCwd; code = "printfn \"never\"" |}
              JsonSerializer.Serialize {| id = "after"; code = "printfn \"ALIVE\"" |} ]

        let batch = context.Run([ "--no-prelude"; "batch" ], stdin = String.Join("\n", lines) + "\n", timeoutMs = 180000)
        Assert.True(batch.ExitCode = 0, batch.Stderr)
        let outLines = batch.Stdout.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
        Assert.Equal(lines.Length, outLines.Length)

        use overrideResult = JsonDocument.Parse(outLines.[0])
        Assert.Equal("override", overrideResult.RootElement.GetProperty("id").GetString())
        Assert.Equal(0, overrideResult.RootElement.GetProperty("exitCode").GetInt32())
        Assert.Equal("item=42" + nl, overrideResult.RootElement.GetProperty("stdout").GetString())

        use conflict = JsonDocument.Parse(outLines.[1])
        Assert.Equal(1, conflict.RootElement.GetProperty("exitCode").GetInt32())
        Assert.Contains("noPrelude cannot be combined with prelude", conflict.RootElement.GetProperty("stderr").GetString())

        use badCwd = JsonDocument.Parse(outLines.[2])
        Assert.Equal(1, badCwd.RootElement.GetProperty("exitCode").GetInt32())
        let badCwdError = badCwd.RootElement.GetProperty("stderr").GetString()
        Assert.Contains("working directory not found", badCwdError)
        Assert.DoesNotContain("DirectoryNotFoundException", badCwdError)

        use after = JsonDocument.Parse(outLines.[3])
        Assert.Equal(0, after.RootElement.GetProperty("exitCode").GetInt32())
        Assert.Equal("ALIVE" + nl, after.RootElement.GetProperty("stdout").GetString()))

[<Fact>]
let ``batch noPrelude true and false select the right scope over CLI and env preludes`` () =
    withContext "batch-no-prelude" (fun context directory ->
        writeFile directory "scope_prelude.fsx" "let scopeValue = 41\n"
        let preludePath = Path.Combine(directory, "scope_prelude.fsx")
        let environment = [ "FSION_PRELUDE", preludePath ]
        let lines =
            [ JsonSerializer.Serialize {| id = "bare"; noPrelude = true; code = "printfn \"%d\" scopeValue" |}
              JsonSerializer.Serialize {| id = "auto"; noPrelude = false; code = "printfn \"%d\" scopeValue" |} ]

        let runBatch (arguments: string list) =
            let batch =
                context.Run(
                    arguments @ [ "batch" ],
                    stdin = String.Join("\n", lines) + "\n",
                    timeoutMs = 180000,
                    extraEnv = environment
                )

            Assert.True(batch.ExitCode = 0, batch.Stderr)
            batch.Stdout.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)

        let assertScopes (outLines: string[]) =
            Assert.Equal(2, outLines.Length)

            use bare = JsonDocument.Parse(outLines.[0])
            Assert.Equal("bare", bare.RootElement.GetProperty("id").GetString())
            Assert.NotEqual(0, bare.RootElement.GetProperty("exitCode").GetInt32())
            Assert.Equal("FS0039", bare.RootElement.GetProperty("diagnostics").[0].GetProperty("code").GetString())

            use auto = JsonDocument.Parse(outLines.[1])
            Assert.Equal("auto", auto.RootElement.GetProperty("id").GetString())
            Assert.Equal(0, auto.RootElement.GetProperty("exitCode").GetInt32())
            Assert.Equal("41" + nl, auto.RootElement.GetProperty("stdout").GetString())

        assertScopes (runBatch [])
        assertScopes (runBatch [ "--no-prelude" ]))

[<Fact>]
let ``batch item noPrelude false keeps default config prelude discovery under CLI --no-prelude`` () =
    withContext "batch-default-prelude" (fun context directory ->
        writeFile directory ".fsion-config/prelude.fsx" "let configValue = 7\n"
        let line =
            JsonSerializer.Serialize
                {| id = "auto"
                   noPrelude = false
                   code = "printfn \"%d\" configValue" |}

        let batch = context.Run([ "--no-prelude"; "batch" ], stdin = line + "\n", timeoutMs = 180000)
        Assert.True(batch.ExitCode = 0, batch.Stderr)
        let outLines = batch.Stdout.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
        Assert.Equal(1, outLines.Length)

        use result = JsonDocument.Parse(outLines.[0])
        Assert.Equal(0, result.RootElement.GetProperty("exitCode").GetInt32())
        Assert.Equal("7" + nl, result.RootElement.GetProperty("stdout").GetString()))

[<Fact>]
let ``batch item prelude resolves relative to the item working directory`` () =
    withContext "batch-relative-prelude" (fun context directory ->
        writeFile directory "subdir/prelude.fsx" "let relativeValue = 5\n"
        let line =
            JsonSerializer.Serialize
                {| id = "relative"
                   cwd = "subdir"
                   prelude = "prelude.fsx"
                   code = "printfn \"%d\" relativeValue" |}

        let batch = context.Run([ "batch" ], stdin = line + "\n", timeoutMs = 180000)
        Assert.True(batch.ExitCode = 0, batch.Stderr)
        let outLines = batch.Stdout.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
        Assert.Equal(1, outLines.Length)

        use result = JsonDocument.Parse(outLines.[0])
        Assert.Equal(0, result.RootElement.GetProperty("exitCode").GetInt32())
        Assert.Equal("5" + nl, result.RootElement.GetProperty("stdout").GetString()))

[<Fact>]
let ``batch root-relative prelude does not resolve under the item working directory`` () =
    if isWindows then
        withContext "batch-root-relative-prelude" (fun context directory ->
            let name = "fsion-root-probe-" + Guid.NewGuid().ToString("N") + ".fsx"
            writeFile directory name "let rootRelativeValue = 9\n"
            let line =
                JsonSerializer.Serialize
                    {| id = "rooted"
                       cwd = directory
                       prelude = "\\" + name
                       code = "printfn \"%d\" rootRelativeValue" |}

            let batch = context.Run([ "batch" ], stdin = line + "\n", timeoutMs = 180000)
            Assert.True(batch.ExitCode = 0, batch.Stderr)
            let outLines = batch.Stdout.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
            Assert.Equal(1, outLines.Length)

            use result = JsonDocument.Parse(outLines.[0])
            Assert.NotEqual(0, result.RootElement.GetProperty("exitCode").GetInt32())
            Assert.Contains("prelude file not found", result.RootElement.GetProperty("stderr").GetString()))

[<Fact>]
let ``empty environment values survive client serialization`` () =
    withContext "env-empty" (fun context _ ->
        let code =
            "printfn \"EMPTY=%b\" (System.Environment.GetEnvironmentVariable(\"FSION_EMPTY_PROBE\") = \"\")"

        let result = context.Run([ "-e"; code ], timeoutMs = 60000, extraEnv = [ "FSION_EMPTY_PROBE", "" ])
        Assert.True(result.ExitCode = 0, result.Stderr)
        Assert.Equal("EMPTY=true" + nl, result.Stdout))

[<Fact>]
let ``daemon rejects a missing working directory before claiming a session`` () =
    withContext "cwd-gate" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 180000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)
        let missing = Path.Combine(directory, "does-not-exist")

        for workingDirectory in [ missing; "" ] do
            use connection = connectEndpoint (endpointNameOf context)

            sendRequest
                connection
                (Execute
                    { Mode = "eval"
                      Source = "printfn \"never\""
                      WorkingDirectory = workingDirectory
                      Args = [| "eval.fsx" |]
                      Environment = environmentSnapshot ()
                      IncludeDiagnostics = false
                      SessionId = None
                      Reset = false
                      TimeoutMs = 10000
                      PreludePath = None
                      NoPrelude = true; Defines = [||]; CheckOnly = false; StreamOutput = false })

            match receiveWithTimeout connection 30000 with
            | Some payload ->
                match parseResponse payload with
                | Executed result ->
                    Assert.Equal(1, result.ExitCode)
                    Assert.StartsWith("fsion: working directory not found:", result.StandardError)
                    Assert.DoesNotContain("DirectoryNotFoundException", result.StandardError)
                | other -> failwithf "unexpected daemon response %A" other
            | None -> failwith "daemon closed the connection"

        let healthy = context.Run([ "-e"; "printfn \"ok\"" ], timeoutMs = 60000)
        Assert.True(healthy.ExitCode = 0, healthy.Stderr)
        Assert.Equal("ok" + nl, healthy.Stdout))

[<Fact>]
let ``client rejects a truncated StdinReadRequest response`` () =
    withContext "proto-truncated-17" (fun _ directory ->
        let endpoint = { Name = "fsion-proto17-" + Guid.NewGuid().ToString("N") }

        let payload =
            requestPayload (fun writer ->
                writer.Write ProtocolVersion
                writer.Write 17uy)

        withSingleFrameServer endpoint payload (fun () ->
            let result =
                runProcess fsionBinary [ "-e"; "printfn \"x\"" ] directory [ "FSION_PIPE", endpoint.Name ] None 30000

            Assert.Equal(1, result.ExitCode)
            Assert.Contains("closed the connection without a response", result.Stderr)))

[<Fact>]
let ``client rejects an Executed response with invalid UTF-8`` () =
    withContext "proto-invalid-utf8" (fun _ directory ->
        let endpoint = { Name = "fsion-proto-utf8-" + Guid.NewGuid().ToString("N") }

        let payload =
            requestPayload (fun writer ->
                writer.Write ProtocolVersion
                writer.Write 11uy
                writer.Write 0
                writer.Write 1uy
                writer.Write 0xFFuy
                writer.Write 0uy
                writer.Write 0uy
                writer.Write 0)

        withSingleFrameServer endpoint payload (fun () ->
            let result =
                runProcess fsionBinary [ "-e"; "printfn \"x\"" ] directory [ "FSION_PIPE", endpoint.Name ] None 30000

            Assert.Equal(1, result.ExitCode)
            Assert.Contains("closed the connection without a response", result.Stderr)))

[<Fact>]
let ``client rejects a Status response with trailing bytes`` () =
    withContext "proto-status-trailing" (fun _ directory ->
        let endpoint = { Name = "fsion-proto-status-" + Guid.NewGuid().ToString("N") }

        let payload =
            requestPayload (fun writer ->
                writer.Write ProtocolVersion
                writer.Write 12uy
                writer.Write 42
                writer.Write "endpoint"
                writer.Write 1L
                writer.Write 2L
                writer.Write 3
                writer.Write 0uy
                writer.Write 0uy)

        withSingleFrameServer endpoint payload (fun () ->
            let result =
                runProcess fsionBinary [ "daemon"; "status" ] directory [ "FSION_PIPE", endpoint.Name ] None 30000

            Assert.Equal(0, result.ExitCode)
            Assert.Contains("fsiond not running", result.Stdout)))

[<Fact>]
let ``piped stdin strips one UTF-8 BOM in file and eval modes`` () =
    withContext "stdin-bom-data" (fun context directory ->
        let code = "let s = stdin.ReadLine()\nprintfn \"len=%d first=%d\" s.Length (int s.[0])"
        let expected = "len=5 first=104" + nl
        writeFile directory "read_line.fsx" (code + "\n")

        let fileResult = context.Run([ "read_line.fsx" ], stdin = "\uFEFFhello\n", timeoutMs = 60000)
        Assert.True(fileResult.ExitCode = 0, fileResult.Stderr)
        Assert.Equal(expected, fileResult.Stdout)

        let evalResult = context.Run([ "-e"; code ], stdin = "\uFEFFhello\n", timeoutMs = 60000)
        Assert.True(evalResult.ExitCode = 0, evalResult.Stderr)
        Assert.Equal(expected, evalResult.Stdout))

[<Fact>]
let ``daemon strips a BOM-only first chunk and returns short piped lines without a third byte`` () =
    withContext "stdin-bom-protocol" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 180000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        let execute source =
            Execute
                { Mode = "eval"
                  Source = source
                  WorkingDirectory = directory
                  Args = [| "eval.fsx" |]
                  Environment = environmentSnapshot ()
                  IncludeDiagnostics = false
                  SessionId = None
                  Reset = false
                  TimeoutMs = 30000
                  PreludePath = None
                  NoPrelude = true; Defines = [||]; CheckOnly = false; StreamOutput = false }

        use bomConnection = connectEndpoint (endpointNameOf context)

        sendRequest
            bomConnection
            (execute "let s = stdin.ReadLine()\nprintfn \"len=%d first=%d\" s.Length (int s.[0])")

        match receiveWithTimeout bomConnection 30000 with
        | Some _ ->
            sendRequest bomConnection (StdinChunk([| 0xEFuy; 0xBBuy; 0xBFuy |], false))

            match receiveWithTimeout bomConnection 30000 with
            | Some _ ->
                sendRequest bomConnection (StdinChunk(Encoding.UTF8.GetBytes "hello\n", true))

                match receiveWithTimeout bomConnection 30000 with
                | Some payload ->
                    match parseResponse payload with
                    | Executed result ->
                        Assert.Equal(0, result.ExitCode)
                        Assert.Equal("len=5 first=104" + nl, result.StandardOut)
                    | other -> failwithf "unexpected response %A" other
                | None -> failwith "daemon closed the connection before the BOM result"
            | None -> failwith "daemon closed the connection before requesting the post-BOM chunk"
        | None -> failwith "daemon closed the connection before requesting stdin"

        use shortConnection = connectEndpoint (endpointNameOf context)
        sendRequest shortConnection (execute "let s = stdin.ReadLine()\nprintfn \"got=%s\" s")

        match receiveWithTimeout shortConnection 30000 with
        | Some _ ->
            sendRequest shortConnection (StdinChunk(Encoding.UTF8.GetBytes "a\n", true))

            match receiveWithTimeout shortConnection 30000 with
            | Some payload ->
                match parseResponse payload with
                | Executed result ->
                    Assert.Equal(0, result.ExitCode)
                    Assert.Equal("got=a" + nl, result.StandardOut)
                | other -> failwithf "unexpected response %A" other
            | None -> failwith "daemon closed the connection before returning the short line"
        | None -> failwith "daemon closed the connection before requesting stdin")

[<Fact>]
let ``an unclosed two-byte stdin line returns from ReadLine without waiting for EOF`` () =
    withContext "stdin-open-pipe" (fun context directory ->
        let stage (stdin: Stream) =
            let line = Encoding.UTF8.GetBytes "a\n"
            stdin.Write(line, 0, line.Length)
            stdin.Flush()

        let result =
            runWithStagedStdin
                directory
                context.Environment
                [ "-e"; "let s = stdin.ReadLine()\nprintfn \"got=%s\" s" ]
                stage
                60000

        Assert.True(result.ExitCode = 0, result.Stderr)
        Assert.Equal("got=a" + nl, result.Stdout))

[<Fact>]
let ``posix relative path normalization keeps segments past the old 256-component cap`` () =
    if not isWindows then
        withContext "deep-path" (fun context directory ->
            let relative = String.Join("/", Array.create 300 "d")
            let deep = Path.Combine(directory, relative)
            Directory.CreateDirectory deep |> ignore

            let warm = context.Run([ "warmup" ], timeoutMs = 180000)
            Assert.True(warm.ExitCode = 0, warm.Stderr)

            let line =
                JsonSerializer.Serialize
                    {| id = "deep"
                       cwd = relative
                       code = "System.Console.Write(System.IO.Directory.GetCurrentDirectory())" |}

            let batch = context.Run([ "batch" ], stdin = line + "\n", timeoutMs = 180000)
            Assert.True(batch.ExitCode = 0, batch.Stderr)
            let outLines = batch.Stdout.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
            Assert.Equal(1, outLines.Length)

            use result = JsonDocument.Parse(outLines.[0])
            Assert.Equal(0, result.RootElement.GetProperty("exitCode").GetInt32())

            let actual = result.RootElement.GetProperty("stdout").GetString().TrimEnd('/')

            if OperatingSystem.IsMacOS() then
                Assert.EndsWith(relative, actual, StringComparison.Ordinal)
            else
                Assert.Equal(deep.TrimEnd('/'), actual))

[<Fact>]
let ``posix input paths longer than 4096 bytes normalize to the real working directory`` () =
    if not isWindows then
        withContext "long-input-path" (fun context directory ->
            let relative = String.Join("/", Array.create 300 "d")
            let deep = Path.Combine(directory, relative)
            Directory.CreateDirectory deep |> ignore

            let paddedCwd = String.replicate 2200 "./" + relative
            Assert.True(paddedCwd.Length > 4096)

            let warm = context.Run([ "warmup" ], timeoutMs = 180000)
            Assert.True(warm.ExitCode = 0, warm.Stderr)

            let line =
                JsonSerializer.Serialize
                    {| id = "long-input"
                       cwd = paddedCwd
                       code = "System.Console.Write(System.IO.Directory.GetCurrentDirectory())" |}

            let batch = context.Run([ "batch" ], stdin = line + "\n", timeoutMs = 180000)
            Assert.True(batch.ExitCode = 0, batch.Stderr)
            let outLines = batch.Stdout.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
            Assert.Equal(1, outLines.Length)

            use result = JsonDocument.Parse(outLines.[0])
            Assert.Equal(0, result.RootElement.GetProperty("exitCode").GetInt32())

            let actual = result.RootElement.GetProperty("stdout").GetString().TrimEnd('/')

            if OperatingSystem.IsMacOS() then
                Assert.EndsWith(relative, actual, StringComparison.Ordinal)
            else
                Assert.Equal(deep.TrimEnd('/'), actual))
