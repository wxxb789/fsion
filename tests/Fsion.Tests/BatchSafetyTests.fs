module Fsion.Tests.BatchSafetyTests

open System
open System.IO
open System.Text.Json
open Xunit
open Fsion.Tests.TestInfra

let private crashCode (counter: string) =
    let escaped = counter.Replace("\\", "\\\\")
    "System.IO.File.AppendAllText(\"" + escaped + "\", \"x\")\n"
    + "System.Threading.Thread.Sleep 300\n"
    + "System.Diagnostics.Process.GetCurrentProcess().Kill()\n"

let private crashOnceCode (counter: string) =
    let escaped = counter.Replace("\\", "\\\\")
    "let path = \"" + escaped + "\"\n"
    + "let first = not (System.IO.File.Exists path)\n"
    + "System.IO.File.AppendAllText(path, \"x\")\n"
    + "if first then\n"
    + "    System.Threading.Thread.Sleep 300\n"
    + "    System.Diagnostics.Process.GetCurrentProcess().Kill()\n"
    + "printfn \"REPLAYED\"\n"

let private batchRun (context: FsionContext) (arguments: string list) (items: string list) =
    let stdin = String.Join("\n", items) + "\n"
    context.Run(arguments, stdin = stdin, timeoutMs = 240000)

let private documents (stdout: string) =
    stdout.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
    |> Array.map JsonDocument.Parse

let private errorCategory (document: JsonDocument) =
    let mutable error = Unchecked.defaultof<JsonElement>
    if document.RootElement.TryGetProperty("error", &error) then error.GetString() else null

let private assertNoError (document: JsonDocument) =
    Assert.True(isNull (errorCategory document), document.RootElement.GetRawText())

[<Fact>]
let ``a non-replayable item killed after dispatch reports outcomeUnknown and executes exactly once`` () =
    withContext "batch-outcome-unknown" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 240000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        let counter = Path.Combine(directory, "side-effect.count")
        let items =
            [ JsonSerializer.Serialize {| id = "prime"; code = "printfn \"PRIMED\"" |}
              JsonSerializer.Serialize
                  {| id = "crash"; code = crashCode counter; replayable = false |}
              JsonSerializer.Serialize {| id = "after"; code = "printfn \"CONTINUED\"" |} ]

        let batch = batchRun context [ "batch" ] items
        Assert.True(batch.ExitCode = 0, batch.Stderr)

        let results = documents batch.Stdout
        Assert.Equal(3, results.Length)

        Assert.Equal("PRIMED", results.[0].RootElement.GetProperty("stdout").GetString().Trim())
        Assert.Null(errorCategory results.[0])

        Assert.Equal("crash", results.[1].RootElement.GetProperty("id").GetString())
        Assert.Equal("outcomeUnknown", errorCategory results.[1])
        Assert.Equal(1, results.[1].RootElement.GetProperty("exitCode").GetInt32())
        Assert.Contains("not replayed", results.[1].RootElement.GetProperty("stderr").GetString())

        Assert.Equal("after", results.[2].RootElement.GetProperty("id").GetString())
        assertNoError results.[2]
        Assert.Equal("CONTINUED", results.[2].RootElement.GetProperty("stdout").GetString().Trim())

        Assert.Equal(1, (File.ReadAllText counter).Length))

[<Fact>]
let ``the replayable default keeps the retry path instead of outcomeUnknown`` () =
    withContext "batch-replayable" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 240000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        let counter = Path.Combine(directory, "replayed.count")
        let items =
            [ JsonSerializer.Serialize {| id = "prime"; code = "printfn \"PRIMED\"" |}
              JsonSerializer.Serialize {| id = "crash"; code = crashOnceCode counter |}
              JsonSerializer.Serialize {| id = "after"; code = "printfn \"CONTINUED\"" |} ]

        let batch = batchRun context [ "batch" ] items
        Assert.True(batch.ExitCode = 0, batch.Stderr)

        let results = documents batch.Stdout
        Assert.Equal(3, results.Length)
        Assert.True(isNull (errorCategory results.[1]))
        Assert.DoesNotContain("not replayed", results.[1].RootElement.GetProperty("stderr").GetString())
        Assert.Equal("REPLAYED", results.[1].RootElement.GetProperty("stdout").GetString().Trim())
        assertNoError results.[2]
        Assert.Equal("CONTINUED", results.[2].RootElement.GetProperty("stdout").GetString().Trim())

        let executions = (File.ReadAllText counter).Length
        Assert.Equal(2, executions))

[<Fact>]
let ``batch --no-retry makes every item non-replayable without a per-item field`` () =
    withContext "batch-no-retry" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 240000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        let counter = Path.Combine(directory, "flag.count")
        let items =
            [ JsonSerializer.Serialize {| id = "prime"; code = "printfn \"PRIMED\"" |}
              JsonSerializer.Serialize {| id = "crash"; code = crashCode counter |}
              JsonSerializer.Serialize {| id = "after"; code = "printfn \"CONTINUED\"" |} ]

        let batch = batchRun context [ "--no-retry"; "batch" ] items
        Assert.True(batch.ExitCode = 0, batch.Stderr)

        let results = documents batch.Stdout
        Assert.Equal("outcomeUnknown", errorCategory results.[1])
        assertNoError results.[2]
        Assert.Equal("CONTINUED", results.[2].RootElement.GetProperty("stdout").GetString().Trim())
        Assert.Equal(1, (File.ReadAllText counter).Length))

[<Fact>]
let ``batch accepts --no-retry after the subcommand`` () =
    withContext "batch-no-retry-after" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 240000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        let counter = Path.Combine(directory, "flag-after.count")
        let items =
            [ JsonSerializer.Serialize {| id = "prime"; code = "printfn \"PRIMED\"" |}
              JsonSerializer.Serialize {| id = "crash"; code = crashCode counter |}
              JsonSerializer.Serialize {| id = "after"; code = "printfn \"CONTINUED\"" |} ]

        let batch = batchRun context [ "batch"; "--no-retry" ] items
        Assert.True(batch.ExitCode = 0, batch.Stderr)

        let results = documents batch.Stdout
        Assert.Equal("outcomeUnknown", errorCategory results.[1])
        assertNoError results.[2]
        Assert.Equal("CONTINUED", results.[2].RootElement.GetProperty("stdout").GetString().Trim())
        Assert.Equal(1, (File.ReadAllText counter).Length))

[<Fact>]
let ``batch rejects unknown trailing flags and item fields`` () =
    withContext "batch-reject-unknown" (fun context directory ->
        let rejected = context.Run([ "batch"; "--bogus" ], stdin = "", timeoutMs = 60000)
        Assert.NotEqual(0, rejected.ExitCode)
        Assert.Contains("unknown option: --bogus", rejected.Stderr)

        let misspelled =
            JsonSerializer.Serialize
                {| id = "bad"; code = "printfn \"never\""; replayble = false |}

        let batch = batchRun context [ "batch" ] [ misspelled ]
        Assert.Equal(0, batch.ExitCode)
        use document = JsonDocument.Parse(batch.Stdout.Trim())
        Assert.Contains("unknown batch field: replayble", document.RootElement.GetProperty("stderr").GetString()))

[<Fact>]
let ``a single NDJSON line larger than 1 MiB is framed exactly once`` () =
    withContext "batch-large-line" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 240000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        let padding = String('z', 1_100_000)
        let item =
            JsonSerializer.Serialize
                {| id = "large-line"
                   code = "// " + padding + "\nprintfn \"LARGE-LINE-OK\"" |}

        Assert.True(item.Length > 1_000_000)
        let binding = batchRun context [ "batch" ] [ item ]
        Assert.True(binding.ExitCode = 0, binding.Stderr)

        let results = documents binding.Stdout
        Assert.Equal(1, results.Length)
        Assert.Equal("LARGE-LINE-OK", results.[0].RootElement.GetProperty("stdout").GetString().Trim())
        Assert.Equal(0, results.[0].RootElement.GetProperty("exitCode").GetInt32()))

[<Fact>]
let ``a final NDJSON line without a trailing newline is still framed`` () =
    withContext "batch-unterminated-line" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 240000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        let item = JsonSerializer.Serialize {| id = "last"; code = "printfn \"NO-NEWLINE\"" |}
        let batch = context.Run([ "batch" ], stdin = item, timeoutMs = 180000)
        Assert.Equal(0, batch.ExitCode)

        use document = JsonDocument.Parse(batch.Stdout.Trim())
        Assert.Equal("NO-NEWLINE", document.RootElement.GetProperty("stdout").GetString().Trim()))

[<Fact>]
let ``replayable must be a boolean and --no-retry is batch-only`` () =
    withContext "batch-policy-schema" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 240000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        let invalid = JsonSerializer.Serialize {| id = "bad"; code = "printfn \"x\""; replayable = "yes" |}
        let batch = batchRun context [ "batch" ] [ invalid ]
        Assert.Equal(0, batch.ExitCode)

        use document = JsonDocument.Parse(batch.Stdout.Trim())
        Assert.Contains("replayable", document.RootElement.GetProperty("stderr").GetString())

        let rejected = context.Run([ "--no-retry"; "-e"; "printfn \"x\"" ], timeoutMs = 60000)
        Assert.NotEqual(0, rejected.ExitCode)
        Assert.Contains("--no-retry", rejected.Stderr))
