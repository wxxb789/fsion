module Fsion.Tests.SeamDTests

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
          NoPrelude = true }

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
let ``concurrent cold start spawns exactly one daemon through the autostart lock`` () =
    if OperatingSystem.IsWindows() then
        ()
    else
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
