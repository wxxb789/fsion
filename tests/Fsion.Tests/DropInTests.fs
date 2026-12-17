module Fsion.Tests.DropInTests

open System
open System.IO
open System.Text.Json
open Xunit
open Fsion.Tests.TestInfra

let private nl = Environment.NewLine

let private endpointOf (context: FsionContext) =
    context.Environment |> List.pick (fun (key, value) -> if key = "FSION_PIPE" then Some value else None)

let private parseJson (text: string) : JsonDocument =
    let document = JsonDocument.Parse text
    JsonDocument.Parse(document.RootElement.GetRawText())

let private argumentProbe = "printfn \"%s\" (String.concat \"|\" fsi.CommandLineArgs)\n"

type DotnetFsiDropInTests() =
    [<Fact>]
    member _.``double dash before the script path ends option parsing``() =
        withContext "dash-before" (fun context directory ->
            writeFile directory "args.fsx" argumentProbe
            let result = context.Run([ "--"; "args.fsx"; "a"; "b" ])
            Assert.True(result.ExitCode = 0, result.Stderr)
            Assert.Equal("args.fsx|a|b" + nl, result.Stdout))

    [<Fact>]
    member _.``double dash after the script path is stripped before fsi args``() =
        withContext "dash-after" (fun context directory ->
            writeFile directory "args.fsx" argumentProbe
            let result = context.Run([ "args.fsx"; "--"; "x"; "y" ])
            Assert.True(result.ExitCode = 0, result.Stderr)
            Assert.Equal("args.fsx|x|y" + nl, result.Stdout))

    [<Fact>]
    member _.``dotnet fsi no-op flags are accepted``() =
        withContext "fsi-flags" (fun context directory ->
            writeFile directory "flags.fsx" "printfn \"flags-ok\"\n"

            let result =
                context.Run([ "--exec"; "--quiet"; "--nologo"; "flags.fsx" ])

            Assert.True(result.ExitCode = 0, result.Stderr)
            Assert.Equal("flags-ok" + nl, result.Stdout))

    [<Fact>]
    member _.``defines select if branches in execution and --check``() =
        withContext "defines" (fun context directory ->
            writeFile
                directory
                "define.fsx"
                ("#if MY_SYM\nprintfn \"define=yes\"\n#else\nprintfn \"define=no\"\n#endif\n")

            let withDefine = context.Run([ "-d:MY_SYM"; "define.fsx" ])
            Assert.True(withDefine.ExitCode = 0, withDefine.Stderr)
            Assert.Equal("define=yes" + nl, withDefine.Stdout)

            let longForm = context.Run([ "--define:MY_SYM"; "define.fsx" ])
            Assert.True(longForm.ExitCode = 0, longForm.Stderr)
            Assert.Equal("define=yes" + nl, longForm.Stdout)

            let withoutDefine = context.Run([ "define.fsx" ])
            Assert.True(withoutDefine.ExitCode = 0, withoutDefine.Stderr)
            Assert.Equal("define=no" + nl, withoutDefine.Stdout)

            writeFile
                directory
                "define-check.fsx"
                ("#if MY_SYM\nlet value: int = 1\n#else\nlet value: int = \"wrong\"\n#endif\nprintfn \"%d\" value\n")

            let checkedWith = context.Run([ "--check"; "-d:MY_SYM"; "define-check.fsx" ])
            Assert.True(checkedWith.ExitCode = 0, checkedWith.Stderr)
            Assert.Equal("", checkedWith.Stdout)

            let checkedWithout = context.Run([ "--check"; "define-check.fsx" ])
            Assert.True(checkedWithout.ExitCode = 1, checkedWithout.Stdout + checkedWithout.Stderr)
            Assert.Contains("FS0001", checkedWithout.Stderr))

    [<Fact>]
    member _.``repeatable defines all reach the compiler``() =
        withContext "defines-repeat" (fun context directory ->
            writeFile
                directory
                "repeat.fsx"
                ("#if FIRST\n#if SECOND\nprintfn \"both\"\n#else\nprintfn \"first\"\n#endif\n#endif\n")

            let result = context.Run([ "-d:FIRST"; "-d:SECOND"; "repeat.fsx" ])
            Assert.True(result.ExitCode = 0, result.Stderr)
            Assert.Equal("both" + nl, result.Stdout))

    [<Fact>]
    member _.``invalid define symbols are rejected``() =
        withContext "defines-invalid" (fun context directory ->
            writeFile directory "define.fsx" "printfn \"ok\"\n"
            let result = context.Run([ "-d:1bad"; "define.fsx" ])
            Assert.NotEqual(0, result.ExitCode)
            Assert.Contains("invalid conditional compilation symbol", result.Stderr))

    [<Fact>]
    member _.``define-activated ;; splits interactions like dotnet fsi``() =
        withContext "define-split" (fun context directory ->
            writeFile
                directory
                "ifrun.fsx"
                "#if MY_SYM\nprintfn \"in-if\"\n;;\n#endif\nprintfn \"after %d\" 1\n"

            let oracle = runFsi directory [ "-d:MY_SYM"; "ifrun.fsx" ] None
            let actual = context.Run([ "-d:MY_SYM"; "ifrun.fsx" ])
            Assert.Equal(oracle.ExitCode, actual.ExitCode)
            Assert.Equal(oracle.Stdout, actual.Stdout)
            Assert.Contains("after 1", actual.Stdout)

            let checkedWith = context.Run([ "--check"; "-d:MY_SYM"; "ifrun.fsx" ])
            Assert.True(checkedWith.ExitCode = 0, checkedWith.Stderr)
            Assert.Equal("", checkedWith.Stdout))

    [<Fact>]
    member _.``code and errors after a define-activated ;; match dotnet fsi``() =
        withContext "define-split-errors" (fun context directory ->
            writeFile
                directory
                "iferror.fsx"
                "#if MY_SYM\nprintfn \"in-if\"\n;;\n#endif\nlet broken: int = \"nope\"\n"

            let oracle = runFsi directory [ "-d:MY_SYM"; "iferror.fsx" ] None
            Assert.NotEqual(0, oracle.ExitCode)

            let actual = context.Run([ "-d:MY_SYM"; "iferror.fsx" ])
            Assert.Equal(oracle.ExitCode, actual.ExitCode)
            Assert.Contains("FS0001", actual.Stderr)

            let checkedRun = context.Run([ "--check"; "-d:MY_SYM"; "iferror.fsx" ])
            Assert.Equal(1, checkedRun.ExitCode)
            Assert.Contains("FS0001", checkedRun.Stderr))

    [<Fact>]
    member _.``double dash placement matches the dotnet fsi oracle``() =
        withContext "dash-oracle" (fun context directory ->
            writeFile directory "args.fsx" argumentProbe

            let cases =
                [ [ "args.fsx"; "a"; "--"; "b" ]
                  [ "args.fsx"; "--"; "x"; "y" ]
                  [ "--"; "args.fsx"; "a"; "b" ]
                  [ "args.fsx"; "--"; "--"; "z" ] ]

            for arguments in cases do
                let oracle = runFsi directory arguments None
                let actual = context.Run arguments
                Assert.Equal(oracle.ExitCode, actual.ExitCode)
                Assert.Equal(oracle.Stdout, actual.Stdout))

type CheckCommandTests() =
    [<Fact>]
    member _.``clean --check exits zero without executing side effects or stdout``() =
        withContext "check-clean" (fun context directory ->
            let marker = Path.Combine(directory, "check-marker.txt")

            writeFile
                directory
                "clean.fsx"
                (sprintf "System.IO.File.WriteAllText(@\"%s\", \"ran\")\nprintfn \"never\"\nlet value: int = 41 + 1\n" marker)

            let result = context.Run([ "--check"; "clean.fsx" ])
            Assert.True(result.ExitCode = 0, result.Stderr)
            Assert.Equal("", result.Stdout)
            Assert.False(File.Exists marker, "--check executed the script body (marker file appeared)"))

    [<Fact>]
    member _.``type error --check reports the exact line and code in plain and JSON modes``() =
        withContext "check-error" (fun context directory ->
            writeFile directory "broken.fsx" "let value: int = \"nope\"\n"

            let plain = context.Run([ "--check"; "broken.fsx" ])
            Assert.Equal(1, plain.ExitCode)
            let oracle = runFsi directory [ "--typecheck-only"; "broken.fsx" ] None
            Assert.Contains("broken.fsx(1,18)", oracle.Stderr)
            Assert.Contains("broken.fsx(1,18)", plain.Stderr)
            Assert.Contains("error FS0001", plain.Stderr)
            Assert.Equal("", plain.Stdout)

            let json = context.Run([ "--check"; "--json"; "broken.fsx" ])
            Assert.Equal(1, json.ExitCode)
            use document = parseJson json.Stdout
            Assert.Equal(1, document.RootElement.GetProperty("exitCode").GetInt32())
            let diagnostics = document.RootElement.GetProperty("diagnostics")
            Assert.True(diagnostics.GetArrayLength() > 0)

            let first = diagnostics.[0]
            Assert.Equal("FS0001", first.GetProperty("code").GetString())
            Assert.Equal(1, first.GetProperty("startLine").GetInt32())
            Assert.Equal(17, first.GetProperty("startColumn").GetInt32())
            Assert.Equal(1, first.GetProperty("endLine").GetInt32())
            Assert.Equal("error", first.GetProperty("severity").GetString())
            Assert.Contains("broken.fsx", first.GetProperty("file").GetString()))

    [<Fact>]
    member _.``--check accepts -e code and rejects non-script inputs``() =
        withContext "check-eval" (fun context _ ->
            let clean = context.Run([ "--check"; "-e"; "let x: int = 1" ])
            Assert.True(clean.ExitCode = 0, clean.Stderr)
            Assert.Equal("", clean.Stdout)

            let broken = context.Run([ "--check"; "-e"; "let x: int = \"s\"" ])
            Assert.Equal(1, broken.ExitCode)
            Assert.Contains("FS0001", broken.Stderr)

            let rejected = context.Run([ "--check"; "warmup" ])
            Assert.NotEqual(0, rejected.ExitCode)
            Assert.Contains("--check requires a script file or -e <code>", rejected.Stderr))

    [<Fact>]
    member _.``--check rejects --reset``() =
        withContext "check-reset" (fun context directory ->
            writeFile directory "clean.fsx" "let value: int = 1\n"
            let rejected = context.Run([ "--check"; "--session"; "check-reset"; "--reset"; "clean.fsx" ])
            Assert.NotEqual(0, rejected.ExitCode)
            Assert.Contains("--check cannot be combined with --reset", rejected.Stderr))

    [<Fact>]
    member _.``--check does not disturb a later execution on the same warm session``() =
        withContext "check-then-run" (fun context directory ->
            writeFile directory "same.fsx" "let sideEffect = System.DateTime.UtcNow\nprintfn \"ran\"\n"

            let checkedRun = context.Run([ "--check"; "same.fsx" ])
            Assert.True(checkedRun.ExitCode = 0, checkedRun.Stderr)

            let executed = context.Run([ "same.fsx" ])
            Assert.True(executed.ExitCode = 0, executed.Stderr)
            Assert.Equal("ran" + nl, executed.Stdout))

    [<Fact>]
    member _.``--check reports a missing script as a compile error``() =
        withContext "check-missing" (fun context _ ->
            let result = context.Run([ "--check"; "missing.fsx" ])
            Assert.Equal(1, result.ExitCode)
            Assert.Contains("FS0078", result.Stderr))

type DaemonIntrospectionTests() =
    [<Fact>]
    member _.``daemon status --json reports structured live state``() =
        withContext "status-json" (fun context _ ->
            let warm = context.Run([ "warmup" ], timeoutMs = 120000)
            Assert.True(warm.ExitCode = 0, warm.Stderr)

            let status = context.Run([ "daemon"; "status"; "--json" ])
            Assert.True(status.ExitCode = 0, status.Stderr)
            use document = parseJson status.Stdout
            let root = document.RootElement
            Assert.True(root.GetProperty("running").GetBoolean())
            Assert.Equal(endpointOf context, root.GetProperty("endpoint").GetString())
            Assert.Equal(Fsion.Protocol.ProtocolVersion, root.GetProperty("protocolVersion").GetInt32())
            Assert.True(root.GetProperty("warm").GetBoolean())
            Assert.True(root.GetProperty("generationId").GetString().Length > 0)
            Assert.True(root.GetProperty("pid").GetInt32() > 0))

    [<Fact>]
    member _.``daemon status --json reports a stopped daemon without error``() =
        withContext "status-stopped" (fun context _ ->
            let status = context.Run([ "daemon"; "status"; "--json" ])
            Assert.True(status.ExitCode = 0, status.Stderr)
            use document = parseJson status.Stdout
            Assert.False(document.RootElement.GetProperty("running").GetBoolean())
            Assert.Equal(endpointOf context, document.RootElement.GetProperty("endpoint").GetString()))

    [<Fact>]
    member _.``--check does not increment the executed counter``() =
        withContext "check-executed" (fun context directory ->
            writeFile directory "clean.fsx" "let value: int = 1\n"
            let warm = context.Run([ "warmup" ], timeoutMs = 120000)
            Assert.True(warm.ExitCode = 0, warm.Stderr)

            let before = context.Run([ "daemon"; "status"; "--json" ])
            Assert.True(before.ExitCode = 0, before.Stderr)
            use beforeDoc = parseJson before.Stdout
            let executedBefore = beforeDoc.RootElement.GetProperty("executed").GetInt64()

            let checkedRun = context.Run([ "--check"; "clean.fsx" ])
            Assert.True(checkedRun.ExitCode = 0, checkedRun.Stderr)

            let after = context.Run([ "daemon"; "status"; "--json" ])
            Assert.True(after.ExitCode = 0, after.Stderr)
            use afterDoc = parseJson after.Stdout
            Assert.Equal(executedBefore, afterDoc.RootElement.GetProperty("executed").GetInt64()))

    [<Fact>]
    member _.``daemon doctor reports real paths runtimeconfig and prelude without leaking env``() =
        withContext "doctor" (fun context directory ->
            let bundle = Path.Combine(directory, "bundle")
            Directory.CreateDirectory bundle |> ignore
            File.Copy(fsionBinary, Path.Combine(bundle, if isWindows then "fsion.exe" else "fsion"))

            let daemonName = if isWindows then "fsiond.exe" else "fsiond"

            if not isWindows then
                File.SetUnixFileMode(
                    Path.Combine(bundle, "fsion"),
                    UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                )

            File.WriteAllText(Path.Combine(bundle, daemonName), "stub")
            File.Copy(
                Path.Combine(Path.GetDirectoryName fsiondBinary, "fsiond.runtimeconfig.json"),
                Path.Combine(bundle, "fsiond.runtimeconfig.json")
            )

            let client = Path.Combine(bundle, if isWindows then "fsion.exe" else "fsion")

            let environment =
                context.Environment
                @ [ "FSIOND_PATH", null
                    "FSION_CONFIG_DIR", ".fsion-config"
                    "FSION_TEST_SECRET", "sentinel-value-that-must-not-leak" ]

            let result =
                runProcess client [ "daemon"; "doctor"; "--json" ] directory environment None 60000

            Assert.True(result.ExitCode = 0, result.Stdout + result.Stderr)
            Assert.DoesNotContain("sentinel-value-that-must-not-leak", result.Stdout + result.Stderr)

            use document = parseJson result.Stdout
            let root = document.RootElement
            let daemonInfo = root.GetProperty("fsiond")
            Assert.Equal("sibling", daemonInfo.GetProperty("source").GetString())
            Assert.True(daemonInfo.GetProperty("exists").GetBoolean())
            Assert.EndsWith((if isWindows then "fsiond.exe" else "fsiond"), daemonInfo.GetProperty("path").GetString())
            Assert.Equal(endpointOf context, root.GetProperty("endpoint").GetString())
            Assert.False(root.GetProperty("daemon").GetProperty("running").GetBoolean())
            Assert.Equal("Major", root.GetProperty("runtime").GetProperty("rollForward").GetString())
            Assert.Equal(
                Path.Combine(directory, ".fsion-config"),
                root.GetProperty("prelude").GetProperty("configDir").GetString()
            )
            Assert.True(root.GetProperty("cacheDir").GetString().Length > 0)

            let plain = runProcess client [ "daemon"; "doctor" ] directory environment None 60000
            Assert.True(plain.ExitCode = 0, plain.Stdout + plain.Stderr)
            Assert.Contains("fsiond binary:", plain.Stdout)
            Assert.Contains("runtimeconfig:", plain.Stdout)
            Assert.DoesNotContain("sentinel-value-that-must-not-leak", plain.Stdout))

type InstallationTests() =
    [<Fact>]
    member _.``symlinked fsion finds sibling fsiond through its real path``() =
        if isWindows then
            // Creating symlinks on Windows needs Developer Mode or elevation; junctions never
            // required path resolution to find a sibling in the same directory.
            ()
        else
            withContext "symlink" (fun context directory ->
                let webRoot = Path.Combine(directory, "web-root")
                let linkRoot = Path.Combine(directory, "link-root")
                let daemonDirectory = Path.GetDirectoryName fsiondBinary
                Directory.CreateDirectory webRoot |> ignore
                Directory.CreateDirectory linkRoot |> ignore

                File.Copy(fsionBinary, Path.Combine(webRoot, "fsion"))
                File.SetUnixFileMode(
                    Path.Combine(webRoot, "fsion"),
                    UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                )

                for file in Directory.GetFiles daemonDirectory do
                    File.CreateSymbolicLink(Path.Combine(webRoot, Path.GetFileName file), file)
                    |> ignore

                let linked = Path.Combine(linkRoot, "fsion")
                File.CreateSymbolicLink(linked, Path.Combine(webRoot, "fsion")) |> ignore

                let environment =
                    [ "FSION_PIPE", "fsion-symlink-" + Guid.NewGuid().ToString("N")
                      "FSIOND_PATH", null
                      "FSION_PRELUDE", null
                      "FSION_CONFIG_DIR", Path.Combine(directory, ".fsion-config")
                      "FSION_CACHE_DIR", Path.Combine(directory, ".fsion-cache") ]

                let result =
                    runProcess linked [ "-e"; "printfn \"symlink-ok\"" ] directory environment None 120000

                Assert.True(result.ExitCode = 0, result.Stdout + result.Stderr)
                Assert.Equal("symlink-ok" + nl, result.Stdout)

                runProcess linked [ "daemon"; "stop" ] directory environment None 30000
                |> ignore)

    [<Fact>]
    member _.``fsiond runtimeconfig requests Major roll-forward``() =
        let runtimeConfig =
            Path.Combine(Path.GetDirectoryName fsiondBinary, "fsiond.runtimeconfig.json")

        Assert.True(File.Exists runtimeConfig, "missing " + runtimeConfig)
        use document = JsonDocument.Parse(File.ReadAllText runtimeConfig)
        let mutable runtimeOptions = Unchecked.defaultof<JsonElement>
        Assert.True(document.RootElement.TryGetProperty("runtimeOptions", &runtimeOptions))
        let mutable rollForward = Unchecked.defaultof<JsonElement>
        Assert.True(runtimeOptions.TryGetProperty("rollForward", &rollForward))
        Assert.Equal("Major", rollForward.GetString())

    [<Fact>]
    member _.``fsiond runs on the test host runtime major``() =
        withContext "runtime-major" (fun context _ ->
            let expected = Environment.Version.Major
            let result = context.Run([ "-e"; "printfn \"runtime=%d\" System.Environment.Version.Major" ])
            Assert.True(result.ExitCode = 0, result.Stderr)
            Assert.Equal(sprintf "runtime=%d" expected, result.Stdout.Trim()))

    [<Fact>]
    member _.``doctor fails closed when the sibling fsiond is missing``() =
        withContext "doctor-missing" (fun context directory ->
            let isolated = Path.Combine(directory, "isolated")
            Directory.CreateDirectory isolated |> ignore
            let client = Path.Combine(isolated, if isWindows then "fsion.exe" else "fsion")
            File.Copy(fsionBinary, client)

            if not isWindows then
                File.SetUnixFileMode(
                    client,
                    UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                )

            let environment = context.Environment @ [ "FSIOND_PATH", null ]
            let result = runProcess client [ "daemon"; "doctor"; "--json" ] directory environment None 60000
            Assert.Equal(1, result.ExitCode)
            use document = parseJson result.Stdout
            let daemonInfo = document.RootElement.GetProperty("fsiond")
            Assert.False(daemonInfo.GetProperty("exists").GetBoolean())
            Assert.Equal("missing", daemonInfo.GetProperty("source").GetString()))
