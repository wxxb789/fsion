module Fsion.Tests.StreamingTests

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Xunit
open Fsion.Tests.TestInfra
open Fsiond.StreamSink

let private startFsion (context: FsionContext) (directory: string) (arguments: string list) =
    let info = ProcessStartInfo(fsionBinary)
    info.WorkingDirectory <- directory
    info.UseShellExecute <- false
    info.CreateNoWindow <- true
    info.RedirectStandardInput <- true
    info.RedirectStandardOutput <- true
    info.RedirectStandardError <- true
    info.StandardOutputEncoding <- UTF8Encoding(false)
    info.StandardErrorEncoding <- UTF8Encoding(false)

    for argument in arguments do
        info.ArgumentList.Add argument

    for key, value in context.Environment do
        if isNull value then
            info.Environment.Remove key |> ignore
        else
            info.Environment.[key] <- value

    let started = Process.Start info
    Assert.True(not (isNull started), "failed to start fsion")
    started

let private readLineWithin (reader: TextReader) (timeoutMs: int) (label: string) =
    let task = reader.ReadLineAsync()

    if not (task.Wait timeoutMs) then
        failwith ("streaming did not deliver " + label + " within " + string timeoutMs + " ms")

    if isNull task.Result then failwith ("stdout closed before " + label)
    task.Result

let private readExactWithin (reader: TextReader) (expected: string) (timeoutMs: int) (label: string) =
    let buffer = Array.zeroCreate<char> expected.Length
    let mutable offset = 0

    while offset < expected.Length do
        let task = reader.ReadAsync(buffer, offset, expected.Length - offset)
        let completed = try task.Wait timeoutMs with ex -> failwith (label + ": " + ex.ToString())

        if not completed then
            failwith ("streaming did not deliver " + label + " within " + string timeoutMs + " ms")

        let read = task.Result

        if read <= 0 then
            failwith ("stdout closed before " + label)

        offset <- offset + read

    let actual = String(buffer)

    if actual <> expected then
        failwith ("streamed " + label + " did not match: expected " + expected + ", got " + actual)

[<Fact>]
let ``default lane streams stdout before a blocked script continues`` () =
    withContext "stream-live" (fun context directory ->
        // A warm session is required for the proof to be about streaming rather
        // than the cold-pool ~5s prelude creation.
        let warm = context.Run([ "warmup" ], timeoutMs = 240000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        writeFile
            directory
            "stream.fsx"
            ("printfn \"line-1\"\n"
             + "let deadline = System.DateTime.UtcNow.AddSeconds 30.0\n"
             + "while not (System.IO.File.Exists \"sync.flag\") && System.DateTime.UtcNow < deadline do\n"
             + "    System.Threading.Thread.Sleep 20\n"
             + "printfn \"line-2\"\n")

        use child = startFsion context directory [ "stream.fsx" ]
        let stderrTask = child.StandardError.ReadToEndAsync()

        let first = readLineWithin child.StandardOutput 20000 "line-1"
        Assert.Equal("line-1", first)
        Assert.False(File.Exists(Path.Combine(directory, "sync.flag")), "line-2 was unblocked too early")

        writeFile directory "sync.flag" "go"
        let second = readLineWithin child.StandardOutput 20000 "line-2"
        Assert.Equal("line-2", second)

        Assert.True(child.WaitForExit 60000, "fsion did not exit after the script finished")
        Assert.Equal("", child.StandardOutput.ReadToEnd())
        Assert.Equal(0, child.ExitCode)
        Assert.Equal("", stderrTask.Result))

[<Fact>]
let ``partial stdout prompt is flushed before stdin is requested`` () =
    withContext "stream-prompt-stdin" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 240000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        writeFile
            directory
            "prompt.fsx"
            ("printf \"PROMPT:\"\n"
             + "let line = System.Console.ReadLine()\n"
             + "printfn \"GOT:%s\" line\n")

        use child = startFsion context directory [ "prompt.fsx" ]
        let stderrTask = child.StandardError.ReadToEndAsync()

        readExactWithin child.StandardOutput "PROMPT:" 30000 "PROMPT:"
        child.StandardInput.WriteLine "hello"
        child.StandardInput.Flush()

        Assert.Equal("GOT:hello", readLineWithin child.StandardOutput 30000 "GOT:hello")
        Assert.True(child.WaitForExit 60000, "fsion did not exit after stdin was supplied")
        Assert.Equal(0, child.ExitCode)
        Assert.Equal("", stderrTask.Result))

[<Fact>]
let ``large output streams without the 64 MiB single-frame limit or truncation`` () =
    withContext "stream-large" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 240000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        let text = String('x', 2_500_000)
        writeFile
            directory
            "big.fsx"
            ("System.Console.Out.Write (System.String('x', 2500000))\n"
             + "printfn \"\"\n")

        let result = context.Run([ "big.fsx" ], timeoutMs = 180000)
        Assert.Equal(0, result.ExitCode)
        Assert.Equal(text.Length + Environment.NewLine.Length, result.Stdout.Length)
        Assert.StartsWith(text, result.Stdout)
        Assert.Equal("", result.Stderr))

[<Fact>]
let ``streamed short scripts match dotnet fsi byte for byte and preserve exit codes`` () =
    withContext "stream-parity" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 240000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        writeFile
            directory
            "parity.fsx"
            ("printfn \"out-1\"\n"
             + "eprintfn \"err-1\"\n"
             + "printfn \"out-2\"\n"
             + "exit 7\n")

        let fsionRun = context.Run([ "parity.fsx" ], timeoutMs = 180000)
        let fsiRun = runFsi directory [ "parity.fsx" ] None

        Assert.Equal(fsiRun.ExitCode, fsionRun.ExitCode)
        Assert.Equal(fsiRun.Stdout, fsionRun.Stdout)
        Assert.Equal(fsiRun.Stderr, fsionRun.Stderr)
        Assert.DoesNotContain("FSION-EXIT", fsionRun.Stdout + fsionRun.Stderr))

[<Fact>]
let ``streamed partial stderr before exit matches dotnet fsi and json`` () =
    withContext "stream-exit-partial" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 240000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        writeFile
            directory
            "exit-partial.fsx"
            ("eprintf \"bye\"\n"
             + "exit 2\n")

        let fsionRun = context.Run([ "exit-partial.fsx" ], timeoutMs = 180000)
        let fsiRun = runFsi directory [ "exit-partial.fsx" ] None
        let jsonRun = context.Run([ "--json"; "exit-partial.fsx" ], timeoutMs = 180000)
        use document = JsonDocument.Parse jsonRun.Stdout
        let jsonError = document.RootElement.GetProperty("stderr").GetString()

        Assert.Equal(2, fsionRun.ExitCode)
        Assert.Equal(fsiRun.ExitCode, fsionRun.ExitCode)
        Assert.Equal("bye", fsionRun.Stderr)
        Assert.Equal(fsiRun.Stderr, fsionRun.Stderr)
        Assert.Equal(jsonError, fsionRun.Stderr)
        Assert.DoesNotContain("FSION-EXIT", fsionRun.Stdout + fsionRun.Stderr))

[<Fact>]
let ``explicit stderr flush emits the pending normalized line before waiting`` () =
    withContext "stream-stderr-flush" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 240000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        writeFile
            directory
            "stderr-flush.fsx"
            ("eprintf \"ERR-PROMPT:\"\n"
             + "System.Console.Error.Flush()\n"
             + "let deadline = System.DateTime.UtcNow.AddSeconds 10.0\n"
             + "while not (System.IO.File.Exists \"release-stderr\") && System.DateTime.UtcNow < deadline do\n"
             + "    System.Threading.Thread.Sleep 20\n")

        use child = startFsion context directory [ "stderr-flush.fsx" ]

        readExactWithin child.StandardError "ERR-PROMPT:" 5000 "ERR-PROMPT:"
        writeFile directory "release-stderr" "go"

        Assert.True(child.WaitForExit 60000, "fsion did not exit after stderr was flushed")
        Assert.Equal(0, child.ExitCode)
        Assert.Equal("", child.StandardError.ReadToEnd()))

[<Fact>]
let ``large newline-free stderr streams through the normalizer without truncation`` () =
    withContext "stream-stderr-large" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 240000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        writeFile
            directory
            "stderr-large.fsx"
            ("for _ in 1 .. 1000 do\n"
             + "    System.Console.Error.Write(System.String('e', 100))\n")

        let result = context.Run([ "stderr-large.fsx" ], timeoutMs = 180000)
        let expected = String('e', 100_000)

        Assert.Equal(0, result.ExitCode)
        Assert.Equal("", result.Stdout)
        Assert.Equal(expected, result.Stderr))

[<Fact>]
let ``streaming preserves a surrogate pair split across writes`` () =
    withContext "stream-surrogate" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 240000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        writeFile
            directory
            "surrogate.fsx"
            ("System.Console.Out.Write('\\uD83D')\n"
             + "System.Console.Out.Write('\\uDE00')\n")

        let fsionRun = context.Run([ "surrogate.fsx" ], timeoutMs = 180000)
        let fsiRun = runFsi directory [ "surrogate.fsx" ] None
        let jsonRun = context.Run([ "--json"; "surrogate.fsx" ], timeoutMs = 180000)
        use document = JsonDocument.Parse jsonRun.Stdout
        let jsonOut = document.RootElement.GetProperty("stdout").GetString()

        Assert.Equal(0, fsionRun.ExitCode)
        Assert.Equal("😀", fsionRun.Stdout)
        Assert.Equal(fsiRun.Stdout, fsionRun.Stdout)
        Assert.Equal(jsonOut, fsionRun.Stdout))

[<Fact>]
let ``json and batch keep one complete buffered result after v8 streaming`` () =
    withContext "stream-json" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 240000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        let json = context.Run([ "--json"; "-e"; "printfn \"json-live\"; eprintfn \"json-err\"" ], timeoutMs = 180000)
        Assert.Equal(0, json.ExitCode)

        use document = JsonDocument.Parse json.Stdout
        Assert.Equal("json-live" + Environment.NewLine, document.RootElement.GetProperty("stdout").GetString())
        Assert.Equal("json-err" + Environment.NewLine, document.RootElement.GetProperty("stderr").GetString())

        let item = JsonSerializer.Serialize {| id = "batch-live"; code = "printfn \"batch-live\"" |}
        let batch = context.Run([ "batch" ], stdin = item + "\n", timeoutMs = 180000)
        Assert.Equal(0, batch.ExitCode)

        use batchDocument = JsonDocument.Parse(batch.Stdout.Trim())
        Assert.Equal("batch-live" + Environment.NewLine, batchDocument.RootElement.GetProperty("stdout").GetString()))

[<Fact>]
let ``streaming timeout prints the timeout message exactly once`` () =
    withContext "stream-timeout" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 240000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        let code = "eprintf \"working...\"; while true do ()"

        let result =
            context.Run(
                [ "--timeout"; "1500"; "-e"; code ],
                timeoutMs = 60000
            )

        let jsonRun =
            context.Run(
                [ "--timeout"; "1500"; "--json"; "-e"; code ],
                timeoutMs = 60000
            )

        use document = JsonDocument.Parse jsonRun.Stdout
        let jsonError = document.RootElement.GetProperty("stderr").GetString()

        Assert.Equal(124, result.ExitCode)
        Assert.Equal(124, jsonRun.ExitCode)
        let count = result.Stderr.Split("script timed out", StringSplitOptions.None).Length - 1
        Assert.Equal(1, count)
        Assert.Contains("fsion: script timed out after 1500 ms", result.Stderr)
        Assert.Equal(jsonError, result.Stderr)
        Assert.DoesNotContain("working...\r\n\r\nfsion:", result.Stderr))

[<Fact>]
let ``streamed check stderr matches the buffered json stderr including the full path`` () =
    withContext "stream-check-parity" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 240000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        writeFile directory "check-parity.fsx" "let value: int = \"not-an-int\"\n"

        let plain = context.Run([ "--check"; "check-parity.fsx" ], timeoutMs = 120000)
        let json = context.Run([ "--check"; "--json"; "check-parity.fsx" ], timeoutMs = 120000)
        Assert.Equal(1, plain.ExitCode)
        Assert.Equal(1, json.ExitCode)

        use document = JsonDocument.Parse json.Stdout
        let jsonError = document.RootElement.GetProperty("stderr").GetString()
        Assert.Equal(plain.Stderr, jsonError)
        Assert.Contains(Path.Combine(directory, "check-parity.fsx"), plain.Stderr))

[<Fact>]
let ``stdout and stderr stay interleaved in program order`` () =
    withContext "stream-interleave" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 240000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        writeFile
            directory
            "interleave.fsx"
            ("printfn \"out-1\"\n"
             + "System.Threading.Thread.Sleep 400\n"
             + "eprintfn \"err-1\"\n"
             + "System.Threading.Thread.Sleep 400\n"
             + "printfn \"out-2\"\n")

        use child = startFsion context directory [ "interleave.fsx" ]

        Assert.Equal("out-1", readLineWithin child.StandardOutput 20000 "out-1")
        Assert.Equal("err-1", readLineWithin child.StandardError 20000 "err-1")
        Assert.Equal("out-2", readLineWithin child.StandardOutput 20000 "out-2")
        Assert.True(child.WaitForExit 60000, "fsion did not exit after the script finished")
        Assert.Equal("", child.StandardError.ReadToEnd())
        Assert.Equal(0, child.ExitCode))

[<Fact>]
let ``byte budget backpressure waits for a slow consumer to drain`` () =
    use consumerGate = new ManualResetEventSlim(false)
    use received = new MemoryStream()

    let writeChunk (_: byte) (segment: ArraySegment<byte>) =
        consumerGate.Wait()
        lock received (fun () -> received.Write(segment.Array, segment.Offset, segment.Count))

    let sender =
        new StreamSender(Stream.Null, writeChunk, 1024, 64 * 1024, CancellationToken.None, fun _ -> ())

    try
        let expected = String('x', 300_000)
        let submit = Task.Run(fun () -> sender.Submit(18uy, expected))
        Thread.Sleep 300
        Assert.False(submit.IsCompleted, "Submit failed instead of waiting for byte-budget capacity")

        consumerGate.Set()
        Assert.True(submit.Wait 10000, "Submit did not resume after the consumer drained")
        Assert.True(submit.Result)
        let mutable terminalWritten = false
        Assert.True(sender.Complete(fun () -> terminalWritten <- true))
        Assert.True(terminalWritten, "the terminal frame was not written after the stream drained")

        let bytes = lock received (fun () -> received.ToArray())
        Assert.Equal(expected.Length, bytes.Length)
        Assert.Equal(expected, Encoding.UTF8.GetString bytes)
    finally
        consumerGate.Set()
        sender.Abort()

[<Fact>]
let ``byte budget backpressure aborts when the run is cancelled`` () =
    use consumerGate = new ManualResetEventSlim(false)
    use cancellation = new CancellationTokenSource()

    let writeChunk (_: byte) (_: ArraySegment<byte>) = consumerGate.Wait()

    let sender =
        new StreamSender(Stream.Null, writeChunk, 1024, 64 * 1024, cancellation.Token, fun _ -> ())

    try
        let submit = Task.Run(fun () -> sender.Submit(18uy, String('y', 300_000)))
        Thread.Sleep 300
        Assert.False(submit.IsCompleted, "Submit failed instead of waiting for byte-budget capacity")

        cancellation.Cancel()
        Assert.True(submit.Wait 5000, "Submit did not observe run cancellation")
        Assert.False(submit.Result)
    finally
        consumerGate.Set()
        sender.Abort()

[<Fact>]
let ``completion waits while a slow consumer keeps draining`` () =
    use received = new MemoryStream()
    let mutable terminalOffset = -1

    let writeChunk (_: byte) (segment: ArraySegment<byte>) =
        Thread.Sleep 50
        lock received (fun () -> received.Write(segment.Array, segment.Offset, segment.Count))

    let sender =
        new StreamSender(
            Stream.Null,
            writeChunk,
            1024,
            32 * 1024 * 1024,
            CancellationToken.None,
            (fun _ -> ()),
            noProgressTimeoutMs = 150
        )

    try
        let expected = String('z', 300_000)
        let stopwatch = Stopwatch.StartNew()
        let submit = Task.Run(fun () -> sender.Submit(18uy, expected))
        Assert.True(submit.Wait 10000, "Submit did not enqueue before completion")
        Assert.True(submit.Result)

        let completed =
            sender.Complete(fun () ->
                terminalOffset <- lock received (fun () -> int received.Length))

        stopwatch.Stop()
        Assert.True(completed, "completion aborted while the slow consumer was making progress")
        Assert.True(stopwatch.ElapsedMilliseconds >= 400L, "the test consumer did not drain long enough")

        let bytes = lock received (fun () -> received.ToArray())
        Assert.Equal(expected.Length, bytes.Length)
        Assert.Equal(expected, Encoding.UTF8.GetString bytes)
        Assert.Equal(expected.Length, terminalOffset)
    finally
        sender.Abort()

[<Fact>]
let ``completion aborts when a consumer stalls past the no-progress window`` () =
    use consumerGate = new ManualResetEventSlim(false)
    let mutable terminalWritten = false

    let writeChunk (_: byte) (_: ArraySegment<byte>) = consumerGate.Wait()

    let sender =
        new StreamSender(
            Stream.Null,
            writeChunk,
            1024,
            32 * 1024 * 1024,
            CancellationToken.None,
            (fun _ -> ()),
            noProgressTimeoutMs = 150
        )

    try
        let submit = Task.Run(fun () -> sender.Submit(18uy, "stalled\n"))
        Assert.True(submit.Wait 5000, "Submit did not enqueue before completion")
        Assert.True(submit.Result)

        let stopwatch = Stopwatch.StartNew()

        let completed =
            sender.Complete(fun () ->
                terminalWritten <- true)

        stopwatch.Stop()
        Assert.False(completed, "completion succeeded despite a stalled consumer")
        Assert.False(terminalWritten, "the terminal callback ran after the completion aborted")
        Assert.True(stopwatch.ElapsedMilliseconds < 3000L, "completion did not abort within the no-progress window")
    finally
        consumerGate.Set()
        sender.Abort()
