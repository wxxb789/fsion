module Fsion.Tests.SeamCTests

open System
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

let private nl = Environment.NewLine

let private requestPayload (build: BinaryWriter -> unit) : byte[] =
    use stream = new MemoryStream()
    use writer = new BinaryWriter(stream, UTF8Encoding(false), true)
    build writer
    writer.Flush()
    stream.ToArray()

let private responsePayload (build: BinaryWriter -> unit) : byte[] =
    requestPayload build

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
                      NoPrelude = true })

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
                  NoPrelude = true }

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
            let relative = String.Join("/", Array.init 300 (fun index -> "d" + string index))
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
            Assert.Equal(deep.TrimEnd('/'), actual))
