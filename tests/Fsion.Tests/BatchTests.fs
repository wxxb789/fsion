module Fsion.Tests.BatchTests

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open Xunit
open Fsion.Tests.TestInfra

[<Fact>]
let ``fsion batch streams NDJSON eval, file, args, cwd, session, diagnostics, malformed JSON, and stdin EOF cleanly`` () =
    withContext "batch-v1" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 120000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        let subDir = Path.Combine(directory, "sub-cwd")
        Directory.CreateDirectory subDir |> ignore
        writeFile directory "echo_args.fsx" "printfn \"args=%s\" (String.concat \"|\" fsi.CommandLineArgs)\n"
        writeFile subDir "rel_script.fsx" "printfn \"rel-ok:%s\" (System.IO.Path.GetFileName(System.IO.Directory.GetCurrentDirectory()))\n"

        let scriptPath = Path.Combine(directory, "echo_args.fsx")
        let reqLines =
            [ JsonSerializer.Serialize {| id = "eval-1"; code = "printfn \"hello-%d\" (20 + 22)" |}
              JsonSerializer.Serialize {| id = "file-1"; file = scriptPath; args = [| "a"; "b" |] |}
              JsonSerializer.Serialize {| id = "cwd-1"; code = "System.Console.Write(System.IO.Directory.GetCurrentDirectory())"; cwd = subDir |}
              JsonSerializer.Serialize {| id = "rel-cwd-file"; cwd = "sub-cwd"; file = "rel_script.fsx" |}
              JsonSerializer.Serialize {| id = "sess-1"; session = "batch-alpha"; code = "let v = 100\nprintfn \"%d\" v" |}
              JsonSerializer.Serialize {| id = "sess-2"; session = "batch-alpha"; code = "printfn \"%d\" (v + 23)" |}
              JsonSerializer.Serialize {| id = "sess-3"; session = "batch-alpha"; reset = true; code = "let v = 7\nprintfn \"%d\" v" |}
              JsonSerializer.Serialize {| id = "diag-1"; code = "let x: int = \"bad\"" |}
              "{not valid json"
              // Script reading Console.In must immediately observe EOF without stealing the next NDJSON line!
              JsonSerializer.Serialize {| id = "stdin-eof"; code = "let line = System.Console.ReadLine()\nprintfn \"eof=%b\" (isNull line)" |}
              JsonSerializer.Serialize {| id = "after-eof"; code = "printfn \"SURVIVED\"" |} ]
        let stdinPayload = String.Join("\n", reqLines) + "\n"
        let batch = context.Run([ "batch" ], stdin = stdinPayload, timeoutMs = 120000)
        Assert.True(batch.ExitCode = 0, "batch failed: " + batch.Stderr)

        let outLines =
            batch.Stdout.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)

        Assert.Equal(reqLines.Length, outLines.Length)

        let parse (idx: int) = JsonDocument.Parse(outLines.[idx])

        use r0 = parse 0
        Assert.Equal("eval-1", r0.RootElement.GetProperty("id").GetString())
        Assert.Equal(0, r0.RootElement.GetProperty("exitCode").GetInt32())
        Assert.Equal("hello-42" + Environment.NewLine, r0.RootElement.GetProperty("stdout").GetString())

        use r1 = parse 1
        Assert.Equal("file-1", r1.RootElement.GetProperty("id").GetString())
        Assert.Equal(0, r1.RootElement.GetProperty("exitCode").GetInt32())
        Assert.Equal("args=" + scriptPath + "|a|b" + Environment.NewLine, r1.RootElement.GetProperty("stdout").GetString())

        use r2 = parse 2
        Assert.Equal("cwd-1", r2.RootElement.GetProperty("id").GetString())
        Assert.Equal(0, r2.RootElement.GetProperty("exitCode").GetInt32())
        let normalize (p: string) = p.TrimEnd('\\', '/').Replace('/', '\\').ToLowerInvariant()
        Assert.Equal(normalize subDir, normalize (r2.RootElement.GetProperty("stdout").GetString()))

        use rRel = parse 3
        Assert.Equal("rel-cwd-file", rRel.RootElement.GetProperty("id").GetString())
        Assert.Equal(0, rRel.RootElement.GetProperty("exitCode").GetInt32())
        Assert.Equal("rel-ok:sub-cwd" + Environment.NewLine, rRel.RootElement.GetProperty("stdout").GetString())

        use r3 = parse 4
        Assert.Equal("sess-1", r3.RootElement.GetProperty("id").GetString())
        Assert.Equal(0, r3.RootElement.GetProperty("exitCode").GetInt32())
        Assert.Equal("100" + Environment.NewLine, r3.RootElement.GetProperty("stdout").GetString())

        use r4 = parse 5
        Assert.Equal("sess-2", r4.RootElement.GetProperty("id").GetString())
        Assert.Equal(0, r4.RootElement.GetProperty("exitCode").GetInt32())
        Assert.Equal("123" + Environment.NewLine, r4.RootElement.GetProperty("stdout").GetString())

        use r5 = parse 6
        Assert.Equal("sess-3", r5.RootElement.GetProperty("id").GetString())
        Assert.Equal(0, r5.RootElement.GetProperty("exitCode").GetInt32())
        Assert.Equal("7" + Environment.NewLine, r5.RootElement.GetProperty("stdout").GetString())

        use r6 = parse 7
        Assert.Equal("diag-1", r6.RootElement.GetProperty("id").GetString())
        Assert.NotEqual(0, r6.RootElement.GetProperty("exitCode").GetInt32())
        let diags = r6.RootElement.GetProperty("diagnostics")
        Assert.True(diags.GetArrayLength() > 0, "expected FS0001 diagnostics in batch output")
        Assert.Equal("FS0001", diags.[0].GetProperty("code").GetString())

        use r7 = parse 8
        Assert.Equal(1, r7.RootElement.GetProperty("exitCode").GetInt32())
        Assert.Contains("fsion:", r7.RootElement.GetProperty("stderr").GetString())

        use r8 = parse 9
        Assert.Equal("stdin-eof", r8.RootElement.GetProperty("id").GetString())
        Assert.Equal(0, r8.RootElement.GetProperty("exitCode").GetInt32())
        Assert.Equal("eof=true" + Environment.NewLine, r8.RootElement.GetProperty("stdout").GetString())

        use r9 = parse 10
        Assert.Equal("after-eof", r9.RootElement.GetProperty("id").GetString())
        Assert.Equal(0, r9.RootElement.GetProperty("exitCode").GetInt32())
        Assert.Equal("SURVIVED" + Environment.NewLine, r9.RootElement.GetProperty("stdout").GetString()))

[<Fact>]
let ``fsion batch rejects --no-daemon and handles per-item timeout without aborting the stream`` () =
    withContext "batch-timeout" (fun context _ ->
        let bad = context.Run([ "--no-daemon"; "batch" ], stdin = "", timeoutMs = 30000)
        Assert.NotEqual(0, bad.ExitCode)
        Assert.Contains("--no-daemon", bad.Stderr)

        let warm = context.Run([ "warmup" ], timeoutMs = 120000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        let reqLines =
            [ JsonSerializer.Serialize {| id = "slow"; timeoutMs = 300; code = "while not fsionFsiState.CancellationToken.IsCancellationRequested do System.Threading.Thread.Sleep 20" |}
              JsonSerializer.Serialize {| id = "after-slow"; code = "printfn \"STILL_ALIVE\"" |} ]

        let batch = context.Run([ "batch" ], stdin = String.Join("\n", reqLines) + "\n", timeoutMs = 120000)
        Assert.True(batch.ExitCode = 0, "batch failed: " + batch.Stderr)
        let outLines = batch.Stdout.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
        Assert.Equal(2, outLines.Length)

        use r0 = JsonDocument.Parse(outLines.[0])
        Assert.Equal("slow", r0.RootElement.GetProperty("id").GetString())
        Assert.Equal(124, r0.RootElement.GetProperty("exitCode").GetInt32())
        Assert.True(r0.RootElement.GetProperty("timedOut").GetBoolean())

        use r1 = JsonDocument.Parse(outLines.[1])
        Assert.Equal("after-slow", r1.RootElement.GetProperty("id").GetString())
        Assert.Equal(0, r1.RootElement.GetProperty("exitCode").GetInt32())
        Assert.Equal("STILL_ALIVE" + Environment.NewLine, r1.RootElement.GetProperty("stdout").GetString()))
