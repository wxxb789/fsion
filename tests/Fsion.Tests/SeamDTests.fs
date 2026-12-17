module Fsion.Tests.SeamDTests

open System
open System.Diagnostics
open System.IO
open System.Security.Cryptography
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

let private connectEndpoint (endpointName: string) =
    match Ipc.tryConnect { Name = endpointName } (TimeSpan.FromSeconds 30.0) with
    | None -> failwith "daemon endpoint is not reachable"
    | Some stream -> stream

let private endpointNameOf (context: FsionContext) =
    context.Environment |> List.pick (fun (key, value) -> if key = "FSION_PIPE" then Some value else None)

let private receiveWithTimeout (stream: Stream) (timeoutMs: int) =
    let task = Task.Run(fun () -> tryReceiveFrame stream)

    if not (task.Wait timeoutMs) then
        failwith "daemon did not answer within the timeout"

    task.GetAwaiter().GetResult()

let private execute (directory: string) (source: string) =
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

let private executeStreamingTimeout (directory: string) (source: string) (timeoutMs: int) =
    Execute
        { Mode = "eval"
          Source = source
          WorkingDirectory = directory
          Args = [| "eval.fsx" |]
          Environment = environmentSnapshot ()
          IncludeDiagnostics = false
          SessionId = None
          Reset = false
          TimeoutMs = timeoutMs
          PreludePath = None
          NoPrelude = true; Defines = [||]; CheckOnly = false; StreamOutput = true }

let private expectExecuted (payload: byte[] option) (expected: string) =
    match payload with
    | None -> failwith "daemon closed the connection before the result"
    | Some bytes ->
        match parseResponse bytes with
        | Executed result ->
            Assert.Equal(0, result.ExitCode)
            Assert.Equal(expected + nl, result.StandardOut)
        | other -> failwithf "unexpected response %A" other

let private readAllTextEventually (path: string) =
    let deadline = DateTime.UtcNow.AddSeconds 20.0
    let mutable text = ""
    let mutable complete = false

    while not complete && DateTime.UtcNow < deadline do
        try
            text <- File.ReadAllText path
            complete <- true
        with :? IOException ->
            Thread.Sleep 100

    text

let private waitForLog (path: string) (needle: string) =
    let deadline = DateTime.UtcNow.AddSeconds 20.0
    let mutable text = ""

    while not (text.Contains needle) && DateTime.UtcNow < deadline do
        text <- readAllTextEventually path
        if not (text.Contains needle) then Thread.Sleep 100

    text

let private countOf (needle: string) (text: string) =
    let mutable index = 0
    let mutable count = 0

    while index >= 0 do
        index <- text.IndexOf(needle, index, StringComparison.Ordinal)

        if index >= 0 then
            count <- count + 1
            index <- index + needle.Length

    count

[<Fact>]
let ``one IPC connection serves sequential execute, ping, status and execute requests`` () =
    withContext "keepalive-conversation" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 120000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        use connection = connectEndpoint (endpointNameOf context)

        sendRequest connection (execute directory "printfn \"first\"")
        expectExecuted (receiveWithTimeout connection 30000) "first"

        sendRequest connection (Ping(None, true, directory, environmentSnapshot ()))

        match receiveWithTimeout connection 30000 with
        | Some payload ->
            match parseResponse payload with
            | Pong -> ()
            | other -> failwithf "expected Pong on the reused connection, got %A" other
        | None -> failwith "daemon closed the connection before the ping reply"

        sendRequest connection (execute directory "printfn \"second\"")
        expectExecuted (receiveWithTimeout connection 30000) "second"

        sendRequest connection GetStatus

        match receiveWithTimeout connection 30000 with
        | Some payload ->
            match parseResponse payload with
            | Status status ->
                Assert.True(status.Pid > 0)
                Assert.Equal(ProtocolVersion, status.ProtocolVersion)
            | other -> failwithf "expected Status on the reused connection, got %A" other
        | None -> failwith "daemon closed the connection before the status reply"

        sendRequest connection (execute directory "printfn \"third\"")
        expectExecuted (receiveWithTimeout connection 30000) "third")

[<Fact>]
let ``a stale stdin chunk sent between runs is discarded instead of feeding the next Execute`` () =
    withContext "keepalive-stale-stdin" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 120000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        use connection = connectEndpoint (endpointNameOf context)

        sendRequest connection (execute directory "printfn \"no-stdin\"")
        expectExecuted (receiveWithTimeout connection 30000) "no-stdin"

        // No Execute is active: this frame must be dropped, never buffered for
        // the next run's PullStdinStream.
        sendRequest connection (StdinChunk(Encoding.UTF8.GetBytes "STALE-LINE\n", false))

        sendRequest connection (execute directory "let s = stdin.ReadLine()\nprintfn \"eof=%b\" (isNull s)")

        match receiveWithTimeout connection 30000 with
        | Some payload ->
            match parseResponse payload with
            | StdinReadRequest _ ->
                // The script really reaches stdin, and only the fresh EOF reply
                // (not the stale chunk) can satisfy it.
                sendRequest connection (StdinChunk(Array.empty, true))
                expectExecuted (receiveWithTimeout connection 30000) "eof=true"
            | other -> failwithf "expected a fresh StdinReadRequest, got %A" other
        | None -> failwith "daemon closed the connection before requesting stdin")

[<Fact>]
let ``fsion batch reuses one IPC connection for the whole NDJSON stream`` () =
    withContext "batch-keepalive" (fun context directory ->
        let logPath = Path.Combine(directory, "daemon.log")
        let logEnv = [ "FSIOND_LOG", logPath ]

        let warm = context.Run([ "warmup" ], timeoutMs = 120000, extraEnv = logEnv)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        let items =
            [ for index in 1..100 do
                  yield JsonSerializer.Serialize {| id = "item-" + string index; code = "printfn \"%d\"" + string index |} ]

        let batch = context.Run([ "batch" ], stdin = String.Join("\n", items) + "\n", timeoutMs = 180000, extraEnv = logEnv)
        Assert.True(batch.ExitCode = 0, batch.Stderr)

        let outLines = batch.Stdout.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
        Assert.Equal(items.Length, outLines.Length)
        Assert.Equal("100" + nl, (JsonDocument.Parse outLines.[99]).RootElement.GetProperty("stdout").GetString())

        let log = waitForLog logPath "connection served 100 request(s)"
        Assert.Equal(1, countOf "connection served 100 request(s)" log))

[<Fact>]
let ``fsion batch reconnects and keeps serving when the daemon stops mid-stream`` () =
    withContext "batch-midstream-disconnect" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 120000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        let startInfo = ProcessStartInfo(fsionBinary)
        startInfo.WorkingDirectory <- directory
        startInfo.UseShellExecute <- false
        startInfo.CreateNoWindow <- true
        startInfo.RedirectStandardInput <- true
        startInfo.RedirectStandardOutput <- true
        startInfo.RedirectStandardError <- true
        startInfo.StandardInputEncoding <- UTF8Encoding(false)
        startInfo.StandardOutputEncoding <- UTF8Encoding(false)
        startInfo.StandardErrorEncoding <- UTF8Encoding(false)
        startInfo.ArgumentList.Add "batch"

        for key, value in context.Environment do
            if isNull value then
                startInfo.Environment.Remove key |> ignore
            else
                startInfo.Environment.[key] <- value

        let startedChild = Process.Start startInfo
        Assert.True(not (isNull startedChild), "failed to start fsion batch")
        use child = startedChild

        let stderrTask = child.StandardError.ReadToEndAsync()

        let writeItem (id: string) (value: string) =
            child.StandardInput.WriteLine(JsonSerializer.Serialize {| id = id; code = sprintf "printfn \"%s\"" value |})
            child.StandardInput.Flush()

        let readLine () =
            let task = child.StandardOutput.ReadLineAsync()

            if not (task.Wait 60000) then failwith "fsion batch did not answer within the timeout"
            if isNull task.Result then failwith "fsion batch closed its stdout early"
            task.Result

        let assertItem (id: string) (value: string) =
            use doc = JsonDocument.Parse(readLine ())
            Assert.Equal(id, doc.RootElement.GetProperty("id").GetString())
            Assert.Equal(0, doc.RootElement.GetProperty("exitCode").GetInt32())
            Assert.Equal(value + nl, doc.RootElement.GetProperty("stdout").GetString())

        writeItem "first" "FIRST"
        assertItem "first" "FIRST"

        let stop = context.Run([ "daemon"; "stop" ], timeoutMs = 30000)
        Assert.True(stop.ExitCode = 0, stop.Stderr)

        // The held connection is dead now; the item must reconnect to a fresh
        // daemon instead of failing the rest of the stream.
        writeItem "second" "SECOND"
        assertItem "second" "SECOND"

        child.StandardInput.Close()
        Assert.True(child.WaitForExit 120000, "fsion batch did not exit after stdin EOF")
        Assert.Equal(0, child.ExitCode)
        Assert.Equal("", stderrTask.Result.Trim()))

[<Fact>]
let ``a stalled stream consumer cannot block timeout retirement or replacement`` () =
    withContext "stream-backpressure" (fun context directory ->
        let logPath = Path.Combine(directory, "backpressure.log")
        let logEnv = [ "FSIOND_LOG", logPath ]
        let warm = context.Run([ "warmup" ], timeoutMs = 120000, extraEnv = logEnv)
        Assert.True(warm.ExitCode = 0, warm.Stderr)
        let oldPid = context.DaemonPid(extraEnv = logEnv)
        Assert.True(oldPid.IsSome)

        use connection = connectEndpoint (endpointNameOf context)

        sendRequest
            connection
            (executeStreamingTimeout directory "while true do System.Console.Out.Write (System.String('x', 65536))" 800)

        // Never read from this connection: the server must bound its chunk
        // queue, enforce the timeout, retire the wedged generation, and remain
        // able to serve a replacement.
        let retirementDeadline = DateTime.UtcNow.AddSeconds 15.0
        let mutable retired = false

        while not retired && DateTime.UtcNow < retirementDeadline do
            let pid = context.DaemonPid(extraEnv = logEnv)
            retired <- pid <> oldPid
            if not retired then Thread.Sleep 250

        if not retired then
            let log = if File.Exists logPath then File.ReadAllText logPath else ""
            failwithf "the wedged generation was not replaced before the deadline\n%s" log

        let stopwatch = Stopwatch.StartNew()
        let recovered = context.Run([ "-e"; "printfn \"RECOVERED\"" ], timeoutMs = 60000, extraEnv = logEnv)
        stopwatch.Stop()

        if recovered.ExitCode <> 0 then
            let log = if File.Exists logPath then File.ReadAllText logPath else ""
            failwithf "recovery failed: %s\n%s" recovered.Stderr log

        Assert.Equal("RECOVERED", recovered.Stdout.Trim())
        Assert.True(stopwatch.Elapsed.TotalSeconds < 30.0, "recovery waited on a stalled stream"))

[<Fact>]
let ``stdin pull detach does not deadlock a stalled stream teardown`` () =
    withContext "stdin-stream-detach" (fun context directory ->
        let logPath = Path.Combine(directory, "detach.log")
        let logEnv = [ "FSIOND_LOG", logPath ]
        let warm = context.Run([ "warmup" ], timeoutMs = 120000, extraEnv = logEnv)
        Assert.True(warm.ExitCode = 0, warm.Stderr)
        let oldPid = context.DaemonPid(extraEnv = logEnv)
        Assert.True(oldPid.IsSome)

        use connection = connectEndpoint (endpointNameOf context)

        sendRequest
            connection
            (executeStreamingTimeout
                directory
                "let line = stdin.ReadLine()\nwhile true do System.Console.Out.Write(System.String('z', 65536))"
                800)

        let requestDeadline = DateTime.UtcNow.AddSeconds 30.0
        let mutable requested = false

        while not requested && DateTime.UtcNow < requestDeadline do
            match receiveWithTimeout connection 30000 with
            | Some payload ->
                match parseResponse payload with
                | StdinReadRequest _ -> requested <- true
                | _ -> ()
            | None -> failwith "daemon closed before requesting stdin"

        Assert.True(requested, "script did not reach stdin")
        sendRequest connection (StdinChunk(Encoding.UTF8.GetBytes "go\n", false))

        // Keep the connection open without reading. The script now produces
        // enough output to block the sender while the timeout retires the run.
        let retirementDeadline = DateTime.UtcNow.AddSeconds 15.0
        let mutable retired = false

        while not retired && DateTime.UtcNow < retirementDeadline do
            let pid = context.DaemonPid(extraEnv = logEnv)
            retired <- pid <> oldPid
            if not retired then Thread.Sleep 250

        if not retired then
            let log = if File.Exists logPath then File.ReadAllText logPath else ""
            failwithf "the stdin pull blocked stream teardown\n%s" log

        let stopwatch = Stopwatch.StartNew()
        let recovered = context.Run([ "-e"; "printfn \"RECOVERED\"" ], timeoutMs = 60000, extraEnv = logEnv)
        stopwatch.Stop()

        if recovered.ExitCode <> 0 then
            let log = if File.Exists logPath then File.ReadAllText logPath else ""
            failwithf "recovery failed: %s\n%s" recovered.Stderr log

        Assert.Equal("RECOVERED", recovered.Stdout.Trim())
        Assert.True(stopwatch.Elapsed.TotalSeconds < 30.0, "recovery waited on a detached stdin stream"))

[<Fact>]
let ``concurrent cold start spawns exactly one daemon through the autostart lock`` () =
    withContext "autostart-burst" (fun context directory ->
        let logPath = Path.Combine(directory, "daemon-burst.log")
        let logEnv = [ "FSIOND_LOG", logPath ]

        let runs =
            [ for index in 1..8 ->
                  Task.Run(fun () ->
                      let script = sprintf "printfn \"burst-%d\"" index
                      context.Run([ "--pool-size"; "0"; "-e"; script ], timeoutMs = 180000, extraEnv = logEnv)) ]

        let results = runs |> List.map (fun task -> task.GetAwaiter().GetResult())

        for result in results do
            Assert.True(result.ExitCode = 0, result.Stderr)

        let log = waitForLog logPath "listening on"
        Assert.Equal(1, countOf "listening on" log)
        Assert.Equal(0, countOf "another fsiond owns this endpoint" log))

[<Fact>]
let ``unclosed stdin pipe times out cleanly and tears down StdinPump without hanging`` () =
    withContext "stdin-pump-timeout-teardown" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 120000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        let startInfo = ProcessStartInfo(fsionBinary)
        startInfo.WorkingDirectory <- directory
        startInfo.UseShellExecute <- false
        startInfo.CreateNoWindow <- true
        startInfo.RedirectStandardInput <- true
        startInfo.RedirectStandardOutput <- true
        startInfo.RedirectStandardError <- true
        startInfo.StandardInputEncoding <- UTF8Encoding(false)
        startInfo.StandardOutputEncoding <- UTF8Encoding(false)
        startInfo.StandardErrorEncoding <- UTF8Encoding(false)
        startInfo.ArgumentList.Add "--timeout"
        startInfo.ArgumentList.Add "600"
        startInfo.ArgumentList.Add "-e"
        startInfo.ArgumentList.Add "let line = stdin.ReadLine() in if not (isNull line) then printfn \"unexpected:%s\" line"

        for key, value in context.Environment do
            if isNull value then
                startInfo.Environment.Remove key |> ignore
            else
                startInfo.Environment.[key] <- value

        let stopwatch = Stopwatch.StartNew()
        let startedChild = Process.Start startInfo
        Assert.True(not (isNull startedChild), "failed to start fsion")
        use child = startedChild

        let stdoutTask = child.StandardOutput.ReadToEndAsync()
        let stderrTask = child.StandardError.ReadToEndAsync()

        // Keep stdin open the entire time so the client is actively blocked in
        // stdin read (StdinPump on Windows, poll on POSIX) when --timeout fires.
        Assert.True(child.WaitForExit 15000, "fsion hung waiting on unclosed stdin after timeout")
        stopwatch.Stop()
        child.StandardInput.Close()

        Assert.Equal(TimeoutExitCode, child.ExitCode)
        Assert.Equal("", stdoutTask.GetAwaiter().GetResult())
        Assert.Contains("timed out", stderrTask.GetAwaiter().GetResult())
        Assert.True(stopwatch.Elapsed.TotalMilliseconds < 10000.0, "timeout teardown took " + string stopwatch.Elapsed.TotalMilliseconds + " ms")

        // Daemon remains healthy after timed-out stdin pull.
        let after = context.Run([ "-e"; "printfn \"alive-after-stdin-timeout\"" ], timeoutMs = 60000)
        Assert.Equal(0, after.ExitCode)
        Assert.Equal("alive-after-stdin-timeout" + nl, after.Stdout))

[<Fact>]
let ``fsion batch recovers cleanly after an item triggers wedged daemon retirement`` () =
    withContext "batch-wedge-recovery" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 120000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        let items =
            [ JsonSerializer.Serialize
                  {| id = "wedge-1"
                     code = "while true do ()"
                     timeoutMs = 500 |}
              JsonSerializer.Serialize
                  {| id = "after-2"
                     code = "printfn \"recovered-ok\"" |} ]

        let batch = context.Run([ "batch" ], stdin = String.Join("\n", items) + "\n", timeoutMs = 180000)
        Assert.True(batch.ExitCode = 0, batch.Stderr)

        let outLines = batch.Stdout.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
        Assert.Equal(2, outLines.Length)

        use firstDoc = JsonDocument.Parse outLines.[0]
        Assert.Equal("wedge-1", firstDoc.RootElement.GetProperty("id").GetString())
        Assert.Equal(TimeoutExitCode, firstDoc.RootElement.GetProperty("exitCode").GetInt32())
        Assert.True(firstDoc.RootElement.GetProperty("timedOut").GetBoolean())

        use secondDoc = JsonDocument.Parse outLines.[1]
        Assert.Equal("after-2", secondDoc.RootElement.GetProperty("id").GetString())
        Assert.Equal(0, secondDoc.RootElement.GetProperty("exitCode").GetInt32())
        Assert.Equal("recovered-ok" + nl, secondDoc.RootElement.GetProperty("stdout").GetString()))

[<Fact>]
let ``POSIX autostart rejects symlinked lockfile immediately without stalling`` () =
    if OperatingSystem.IsWindows() then
        ()
    else
        withContext "posix-symlink-autostart-lock" (fun context directory ->
            let runtimeDir = Path.Combine(directory, "xdg-runtime")
            Directory.CreateDirectory runtimeDir |> ignore
            let endpoint = endpointNameOf context
            let uid =
                let idRes = runProcess "id" [ "-u" ] directory [] None 10000
                Assert.Equal(0, idRes.ExitCode)
                idRes.Stdout.Trim()

            // Mirror Ipc.fs / posix.zig buildSocketLayout exactly (including
            // SHA-256 shortening and /tmp fallback when runtimeDir is long).
            let sanitized = sanitizeName endpoint
            let primaryDir = Path.Combine(runtimeDir.TrimEnd('/'), "fsion-" + uid)
            let directCandidate = primaryDir + "/" + sanitized + ".sock"
            let socketDir, lockBaseName =
                if Encoding.UTF8.GetByteCount directCandidate <= 100 then
                    primaryDir, sanitized
                else
                    let hash16 =
                        SHA256.HashData(Encoding.UTF8.GetBytes sanitized)
                        |> Convert.ToHexString
                        |> fun value -> value.Substring(0, 16).ToLowerInvariant()
                    let dir =
                        if Encoding.UTF8.GetByteCount primaryDir + 28 <= 100 then
                            primaryDir
                        else
                            "/tmp/fsion-" + uid
                    dir, "fsion-" + hash16

            Directory.CreateDirectory socketDir |> ignore
            File.SetUnixFileMode(
                socketDir,
                UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
            )

            let targetPath = Path.Combine(directory, "decoy-target")
            File.WriteAllText(targetPath, "decoy")
            let lockPath = Path.Combine(socketDir, "autostart-" + lockBaseName + ".lock")
            try File.Delete lockPath with :? FileNotFoundException | :? DirectoryNotFoundException -> ()
            File.CreateSymbolicLink(lockPath, targetPath) |> ignore
            try
                let stopwatch = Stopwatch.StartNew()
                let result =
                    context.Run(
                        [ "-e"; "printfn \"should-fail\"" ],
                        timeoutMs = 15000,
                        extraEnv = [ "XDG_RUNTIME_DIR", runtimeDir ]
                    )
                stopwatch.Stop()

                Assert.NotEqual(0, result.ExitCode)
                Assert.Contains("refused to connect to unsafe POSIX socket directory", result.Stderr)
                Assert.True(stopwatch.Elapsed.TotalSeconds < 10.0, "symlink rejection stalled for " + string stopwatch.Elapsed.TotalSeconds + " s")
            finally
                try File.Delete lockPath with _ -> ())

[<Fact>]
let ``client reports disconnect cleanly when server closes at frame boundary after StdinReadRequest`` () =
    withContext "disconnect-after-stdin-req" (fun context directory ->
        let endpoint = { Name = endpointNameOf context }
        use listener = Ipc.createListener endpoint
        // Start accepting before launching the client, and pass an invalid FSIOND_PATH
        // so the test can never accidentally autostart a real fsiond.
        let acceptTask = listener.Accept()
        let serverTask =
            Task.Run(fun () ->
                try
                    use conn = acceptTask.GetAwaiter().GetResult()
                    match tryReceiveFrame conn with
                    | Some _ ->
                        sendResponse conn (StdinReadRequest 4096)
                        conn.Flush()
                    | None -> ()
                with _ ->
                    ())

        try
            let stopwatch = Stopwatch.StartNew()
            let result =
                context.Run(
                    [ "-e"; "printfn \"never\"" ],
                    stdin = "",
                    timeoutMs = 15000,
                    extraEnv = [ "FSIOND_PATH", Path.Combine(directory, "missing-fsiond") ]
                )
            stopwatch.Stop()

            Assert.Equal(1, result.ExitCode)
            Assert.Contains("closed the connection without a response", result.Stderr)
            Assert.True(stopwatch.Elapsed.TotalSeconds < 10.0, "disconnect took " + string stopwatch.Elapsed.TotalSeconds + " s")
        finally
            listener.Stop()
            serverTask.Wait 5000 |> ignore)

let private executeStreamingWithTimeout (directory: string) (source: string) (timeoutMs: int) =
    Execute
        { Mode = "eval"
          Source = source
          WorkingDirectory = directory
          Args = [| "eval.fsx" |]
          Environment = environmentSnapshot ()
          IncludeDiagnostics = false
          SessionId = None
          Reset = false
          TimeoutMs = timeoutMs
          PreludePath = None
          NoPrelude = true
          Defines = [||]
          CheckOnly = false
          StreamOutput = true }

let private executeStreaming (directory: string) (source: string) =
    executeStreamingWithTimeout directory source 30000

let private collectStreamFrames (stream: Stream) (stdout: ResizeArray<byte[]>) (stderr: ResizeArray<byte[]>) (terminals: ResizeArray<ExecutionResult>) =
    let mutable running = true

    while running do
        match receiveWithTimeout stream 30000 with
        | None -> failwith "daemon closed the connection before the terminal frame"
        | Some payload ->
            match parseResponse payload with
            | StdoutChunk data -> stdout.Add data
            | StderrChunk data -> stderr.Add data
            | Executed result ->
                terminals.Add result
                running <- false
            | other -> failwithf "unexpected streaming response %A" other

[<Fact>]
let ``v8 streaming sends chunk frames before exactly one terminal frame`` () =
    withContext "stream-protocol-frames" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 240000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        use connection = connectEndpoint (endpointNameOf context)
        sendRequest connection (executeStreaming directory "printfn \"chunk-one\"\neprintfn \"err-one\"\nprintfn \"chunk-two\"")

        let stdout = ResizeArray<byte[]>()
        let stderr = ResizeArray<byte[]>()
        let terminals = ResizeArray<ExecutionResult>()
        collectStreamFrames connection stdout stderr terminals

        Assert.True(stdout.Count >= 1, "expected at least one StdoutChunk frame")
        Assert.True(stderr.Count >= 1, "expected at least one StderrChunk frame")
        Assert.Equal(1, terminals.Count)
        Assert.Equal(0, terminals.[0].ExitCode)
        Assert.Equal("", terminals.[0].StandardOut)
        Assert.Equal("", terminals.[0].StandardError)
        Assert.Equal("chunk-one" + nl + "chunk-two" + nl, Encoding.UTF8.GetString(Array.concat (Seq.toList stdout)))
        Assert.Equal("err-one" + nl, Encoding.UTF8.GetString(Array.concat (Seq.toList stderr))))

[<Fact>]
let ``a client disconnect after a chunk never fabricates a terminal frame and the daemon keeps serving`` () =
    withContext "stream-protocol-disconnect" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 240000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        let endpoint = endpointNameOf context
        let connection = connectEndpoint endpoint

        sendRequest
            connection
            (executeStreaming directory "printfn \"stream-start\"\nSystem.Threading.Thread.Sleep 300\nprintfn \"stream-end\"")

        let mutable sawChunk = false

        while not sawChunk do
            match receiveWithTimeout connection 30000 with
            | Some payload ->
                match parseResponse payload with
                | StdoutChunk _ -> sawChunk <- true
                | _ -> ()
            | None -> failwith "daemon closed before the first chunk"

        connection.Dispose()
        Thread.Sleep 1000

        use recovered = connectEndpoint endpoint
        sendRequest recovered (execute directory "printfn \"RECOVERED\"")
        expectExecuted (receiveWithTimeout recovered 60000) "RECOVERED")

[<Fact>]
let ``mid-stream disconnect of a wedged timeout retires the generation instead of skipping taint handling`` () =
    withContext "stream-disconnect-retire" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 240000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        let endpoint = endpointNameOf context
        let oldPid = context.DaemonPid()
        Assert.True(oldPid.IsSome, "the warmup daemon did not start")
        let connection = connectEndpoint endpoint

        sendRequest connection (executeStreamingWithTimeout directory "while true do eprintfn \"tick\"" 600)
        let mutable sawChunk = false

        while not sawChunk do
            match receiveWithTimeout connection 30000 with
            | Some payload ->
                match parseResponse payload with
                | StderrChunk _ -> sawChunk <- true
                | _ -> ()
            | None -> failwith "daemon closed before the first stderr chunk"

        connection.Dispose()

        let deadline = DateTime.UtcNow.AddSeconds 30.0
        let mutable newPid = context.DaemonPid()

        while (newPid.IsNone || newPid = oldPid) && DateTime.UtcNow < deadline do
            Thread.Sleep 100
            newPid <- context.DaemonPid()

        Assert.True(newPid.IsSome && newPid <> oldPid, "the wedged generation was not retired after the disconnect")

        let recovered = context.Run([ "-e"; "printfn \"RECOVERED-AFTER-RETIRE\"" ], timeoutMs = 120000)
        Assert.Equal(0, recovered.ExitCode)
        Assert.Equal("RECOVERED-AFTER-RETIRE" + nl, recovered.Stdout))
