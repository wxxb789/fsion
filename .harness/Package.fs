namespace Fsion.Harness

module Package =

    open System
    open System.IO
    open System.IO.Compression
    open System.Text.Json

    let private utf8NoBom = Text.UTF8Encoding(false)
    let private smokeTimeout = TimeSpan.FromSeconds 300.0

    let publishArguments (repoRoot: string) (framework: string) (runtime: string) (stage: string) (readyToRun: bool) : string list =
        [ "publish"; Path.Combine(repoRoot, "src", "fsiond", "fsiond.fsproj")
          "-c"; "Release"; "-f"; framework; "-r"; runtime
          "--self-contained"; "false"
          (if readyToRun then "-p:PublishReadyToRun=true" else "-p:PublishReadyToRun=false")
          "-o"; stage ]

    let archiveName (runtime: string) (framework: string) : string =
        let extension = if runtime.StartsWith("win-", StringComparison.Ordinal) then ".zip" else ".tar.gz"
        sprintf "fsion-%s-%s%s" runtime framework extension

    let harnessArtifacts (stage: string) : string list =
        if Directory.Exists stage then
            Directory.GetFileSystemEntries(stage, ".harness", SearchOption.AllDirectories) |> Array.toList
        else
            []

    /// The bundle must never carry harness sources; publishing is the shipped
    /// surface and a stray .harness would leak the development tooling.
    let assertNoHarnessInBundle (stage: string) : unit =
        match harnessArtifacts stage with
        | [] -> ()
        | found -> failwithf "packaged bundle contains harness files: %s" (String.Join(", ", found))

    let assertRollForward (bundle: string) : unit =
        let runtimeConfig = Path.Combine(bundle, "fsiond.runtimeconfig.json")

        if not (File.Exists runtimeConfig) then
            failwithf "packaged bundle is missing fsiond.runtimeconfig.json: %s" runtimeConfig

        use document = JsonDocument.Parse(File.ReadAllText runtimeConfig)
        let mutable runtimeOptions = Unchecked.defaultof<JsonElement>

        if not (document.RootElement.TryGetProperty("runtimeOptions", &runtimeOptions)) then
            failwith "fsiond.runtimeconfig.json has no runtimeOptions"

        let mutable rollForward = Unchecked.defaultof<JsonElement>

        if
            not (runtimeOptions.TryGetProperty("rollForward", &rollForward))
            || rollForward.GetString() <> "Major"
        then
            failwith "fsiond.runtimeconfig.json does not declare \"rollForward\": \"Major\""

    let readme (runtime: string) (framework: string) (clientName: string) (daemonName: string) : string =
        let separator = if runtime.StartsWith "win-" then "\\" else "/"
        let prefix = if runtime.StartsWith "win-" then clientName else "./" + clientName

        String.concat
            "\n"
            [ sprintf "fsion %s for %s" framework runtime
              "============================="
              ""
              sprintf "  %s   Zero-CRT native Zig thin client (no .NET runtime required)" clientName
              sprintf "  %s   fsiond daemon (framework-dependent; requires the %s runtime)" daemonName framework
              ""
              "Run a script from this directory:"
              ""
              sprintf "  %s path%sto%sscript.fsx" prefix separator separator
              sprintf "  %s -e 'printfn \"hello\"'" prefix
              ""
              sprintf "fsion finds %s next to itself and auto-starts it on first use." daemonName
              "" ]

    let private extractArchive (archive: string) (destination: string) : unit =
        Directory.CreateDirectory destination |> ignore

        if archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) then
            ZipFile.ExtractToDirectory(archive, destination, true)
        else
            let code = Proc.runStreaming (Path.GetDirectoryName archive) "tar" [ "-xzf"; archive; "-C"; destination ]

            if code <> 0 then
                failwithf "extracting %s exited with code %d" archive code

    let private runSmokeCommand
        (label: string)
        (executable: string)
        (arguments: string list)
        (workingDirectory: string)
        (environment: (string * string option) list)
        (expectedCodes: int list)
        : Proc.ProcessResult =
        let result = Proc.runCapture workingDirectory environment (Some smokeTimeout) executable arguments
        let combined = Proc.combined result

        if not (List.contains result.ExitCode expectedCodes) then
            let expected = expectedCodes |> List.map string |> String.concat " or "
            failwithf "%s exited with code %d (expected %s): %s" label result.ExitCode expected combined

        printfn "    %s -> exit %d" label result.ExitCode

        if combined.Length > 0 then
            printfn "    %s" combined

        result

    let private assertTrue (label: string) (condition: bool) (detail: string) : unit =
        if not condition then
            failwithf "%s: %s" label detail

    let private canonicalTempBase () : string =
        let tempPath = Path.GetTempPath()

        if
            OperatingSystem.IsMacOS()
            && tempPath.StartsWith("/var/", StringComparison.Ordinal)
            && Directory.Exists("/private" + tempPath)
        then
            "/private" + tempPath
        else
            tempPath

    let private runtimeSmoke
        (bundle: string)
        (work: string)
        (clientName: string)
        (daemonName: string)
        (environment: (string * string option) list)
        (script: string)
        : unit =
        let client = Path.Combine(bundle, clientName)
        let daemon = Path.Combine(bundle, daemonName)

        assertTrue "bundle layout" (File.Exists daemon) ("the extracted archive is missing " + daemonName)
        assertRollForward bundle

        let warm = runSmokeCommand "warmup" client [ "warmup" ] work environment [ 0 ]
        assertTrue "warmup" (warm.Stdout.Contains "fsiond ready") ("warmup did not report a ready daemon: " + warm.Stdout)

        let scriptPath = Path.Combine(work, "smoke.fsx")
        File.WriteAllText(scriptPath, script, utf8NoBom)

        let file = runSmokeCommand "script file" client [ scriptPath ] work environment [ 0 ]
        assertTrue "script output" (file.Stdout.Contains "total=6") ("the packaged bundle did not compute the expected result: " + file.Stdout)
        assertTrue "script cwd" (file.Stdout.Contains("cwd=" + work)) ("Fsion.cwd did not match the unrelated cwd: " + file.Stdout)

        let exitRun =
            runSmokeCommand
                "exit code passthrough"
                client
                [ "-e"; "printfn \"before-exit\"; exit 7" ]
                work
                environment
                [ 7 ]

        assertTrue "exit passthrough" (exitRun.Stdout.Contains "before-exit") ("exit passthrough did not run the script: " + exitRun.Stdout)

        let json =
            runSmokeCommand
                "structured failure"
                client
                [ "--json"; "-e"; "let broken: int = \"nope\"" ]
                work
                environment
                [ 1 ]

        assertTrue "structured diagnostics" (json.Stdout.Contains "FS0001") ("structured diagnostics are missing from --json output: " + json.Stdout)

        let checkScript = Path.Combine(work, "check-clean.fsx")
        let marker = Path.Combine(work, "check-marker.txt")

        File.WriteAllText(
            checkScript,
            String.concat
                "\n"
                [ sprintf "System.IO.File.WriteAllText(@\"%s\", \"ran\")" marker
                  "let value: int = 41 + 1"
                  "printfn \"never prints during --check\"" ],
            utf8NoBom
        )

        let checkClean = runSmokeCommand "--check clean" client [ "--check"; checkScript ] work environment [ 0 ]
        assertTrue "--check side effects" (not (File.Exists marker)) "--check executed script code (marker file was written)"
        assertTrue "--check stdout" (checkClean.Stdout.Length = 0) ("--check emitted script stdout: " + checkClean.Stdout)

        let brokenPath = Path.Combine(work, "check-broken.fsx")
        File.WriteAllText(brokenPath, "let value: int = \"nope\"\n", utf8NoBom)

        let checkBroken = runSmokeCommand "--check type error" client [ "--check"; brokenPath ] work environment [ 1 ]
        assertTrue "--check diagnostic" (checkBroken.Stderr.Contains "FS0001") ("--check did not report FS0001: " + checkBroken.Stderr)

        let checkJson = runSmokeCommand "--check --json" client [ "--check"; "--json"; brokenPath ] work environment [ 1 ]

        use checkDoc = JsonDocument.Parse(checkJson.Stdout)
        assertTrue "--check json exit" (checkDoc.RootElement.GetProperty("exitCode").GetInt32() = 1) "check JSON exitCode was not 1"

        let diagnostics = checkDoc.RootElement.GetProperty("diagnostics")

        assertTrue "--check json diagnostics" (diagnostics.GetArrayLength() > 0) "check JSON diagnostics were empty"
        assertTrue "--check json code" (diagnostics.[0].GetProperty("code").GetString() = "FS0001") "check JSON code was not FS0001"

        let status = runSmokeCommand "daemon status --json" client [ "daemon"; "status"; "--json" ] work environment [ 0 ]
        use statusDoc = JsonDocument.Parse(status.Stdout)
        assertTrue "status running" (statusDoc.RootElement.GetProperty("running").GetBoolean()) "daemon status did not report running"
        assertTrue "status endpoint" (statusDoc.RootElement.GetProperty("endpoint").GetString().Length > 0) "daemon status endpoint was empty"

        let doctor = runSmokeCommand "daemon doctor --json" client [ "daemon"; "doctor"; "--json" ] work environment [ 0 ]
        use doctorDoc = JsonDocument.Parse(doctor.Stdout)
        let daemonInfo = doctorDoc.RootElement.GetProperty("fsiond")
        assertTrue "doctor daemon" (daemonInfo.GetProperty("exists").GetBoolean()) "doctor did not find fsiond"
        assertTrue "doctor daemon path" (daemonInfo.GetProperty("path").GetString().EndsWith(daemonName, StringComparison.Ordinal)) "doctor resolved the wrong fsiond"
        assertTrue "doctor endpoint" (doctorDoc.RootElement.GetProperty("endpoint").GetString().Length > 0) "doctor endpoint was empty"
        assertTrue "doctor runtimeconfig" (doctorDoc.RootElement.GetProperty("runtime").GetProperty("rollForward").GetString() = "Major") "doctor did not report Major roll-forward"

        match Environment.GetEnvironmentVariable "FSION_PACKAGE_NUGET_SMOKE" with
        | "1" ->
            let nuget = Path.Combine(work, "nuget-smoke.fsx")

            File.WriteAllText(
                nuget,
                "#r \"nuget: Newtonsoft.Json, 13.0.3\"\nopen Newtonsoft.Json\nprintfn \"json=%s\" (JsonConvert.SerializeObject [| 1; 2 |])\n",
                utf8NoBom
            )

            let nugetRun = runSmokeCommand "nuget package (cold #r)" client [ nuget ] work environment [ 0 ]
            assertTrue "nuget output" (nugetRun.Stdout.Contains "json=[1,2]") ("cold #r nuget did not resolve: " + nugetRun.Stdout)
        | _ -> printfn "    nuget package smoke skipped (set FSION_PACKAGE_NUGET_SMOKE=1 to opt in)"

        runSmokeCommand "daemon stop" client [ "daemon"; "stop" ] work environment [ 0 ] |> ignore
        runSmokeCommand "daemon status after stop" client [ "daemon"; "status" ] work environment [ 0 ] |> ignore

    let private smokeTest (archive: string) (runtime: string) (framework: string) (clientName: string) (daemonName: string) : unit =
        let smokeRoot =
            Path.Combine(canonicalTempBase (), "fsion-package-smoke-" + Guid.NewGuid().ToString("N"))
        let smokeBundle = Path.Combine(smokeRoot, "bundle")
        let smokeWork = Path.Combine(smokeRoot, "work")
        printfn "==> smoke test from the produced archive in %s" smokeRoot

        let smokeEnvironment: (string * string option) list =
            [ "FSION_PIPE", Some("fsion-pkg-" + Guid.NewGuid().ToString("N").Substring(0, 16))
              "FSIOND_PATH", None
              "FSION_PRELUDE", None
              "FSION_CONFIG_DIR", Some(Path.Combine(smokeWork, ".fsion-config"))
              "FSION_CACHE_DIR", Some(Path.Combine(smokeWork, ".fsion-cache")) ]

        let smokeClient = Path.Combine(smokeBundle, clientName)
        let mutable smokeDaemonStopped = false

        try
            Directory.CreateDirectory smokeBundle |> ignore
            Directory.CreateDirectory smokeWork |> ignore
            extractArchive archive smokeBundle

            let script =
                String.concat
                    "\n"
                    [ "open System"
                      "open System.Text.Json"
                      ""
                      "let payload = \"\"\"{\"name\":\"packaged\",\"values\":[3,1,2]}\"\"\""
                      "let document = JsonDocument.Parse payload"
                      "let values ="
                      "    [ for element in document.RootElement.GetProperty(\"values\").EnumerateArray() -> element.GetInt32() ]"
                      "let total = values |> List.sort |> List.sum"
                      "printfn \"total=%d\" total"
                      "printfn \"name=%s\" (document.RootElement.GetProperty(\"name\").GetString())"
                      "printfn \"helper=%s\" (Fsion.envOr \"FSION_SMOKE_HELPER\" \"fallback\")"
                      "printfn \"cwd=%s\" (Fsion.cwd())"
                      "" ]

            runtimeSmoke smokeBundle smokeWork clientName daemonName smokeEnvironment script
            smokeDaemonStopped <- true
            printfn "smoke test passed (archive extract, no FSIOND_PATH, unrelated cwd)"
        finally
            if not smokeDaemonStopped then
                try
                    if File.Exists smokeClient then
                        runSmokeCommand "daemon stop (cleanup)" smokeClient [ "daemon"; "stop" ] smokeWork smokeEnvironment [ 0 ]
                        |> ignore
                with _ ->
                    ()

            try
                if Directory.Exists smokeRoot then
                    Directory.Delete(smokeRoot, true)
            with _ ->
                ()

    let run (repoRoot: string) (runtimeArgument: string) (framework: string) (outputDirectory: string) (skipSmokeTest: bool) : unit =
        let hostRuntime = Host.hostRuntimeIdentifier ()
        let runtime = if String.IsNullOrEmpty runtimeArgument then hostRuntime else runtimeArgument

        match Host.runtimeIdentifierProblem runtime with
        | Some problem -> failwith problem
        | None -> ()

        Host.assertHostRuntime runtime

        let crossArchitecture = hostRuntime <> runtime

        if crossArchitecture && not skipSmokeTest then
            failwithf
                "cannot execute a %s bundle on %s; pass --skip-smoke-test for cross-architecture packaging"
                runtime
                hostRuntime

        let packageName = sprintf "fsion-%s-%s" runtime framework

        let packageRoot =
            if not (String.IsNullOrEmpty outputDirectory) then
                Path.GetFullPath outputDirectory
            else
                Path.Combine(repoRoot, "artifacts", "package")

        let stage = Path.Combine(packageRoot, packageName)
        let clientName = if runtime.StartsWith "win-" then "fsion.exe" else "fsion"
        let daemonName = if runtime.StartsWith "win-" then "fsiond.exe" else "fsiond"

        printfn "runtime: %s" runtime
        printfn "framework: %s" framework
        printfn "bundle: %s" stage

        if Directory.Exists stage then
            Directory.Delete(stage, true)

        Directory.CreateDirectory stage |> ignore

        let publishArguments = publishArguments repoRoot framework runtime stage (not crossArchitecture)

        Proc.runChecked
            (sprintf "dotnet %s" (String.Join(" ", publishArguments)))
            repoRoot
            "dotnet"
            publishArguments

        printfn "==> build unified Zig client (%s)" runtime
        Client.buildClient repoRoot stage runtime framework (Some(Path.Combine(stage, "Fsion.Protocol.dll")))
        |> ignore

        for debugSymbols in Directory.GetFiles(stage, "*.pdb") do
            File.Delete debugSymbols

        File.Copy(Path.Combine(repoRoot, "LICENSE"), Path.Combine(stage, "LICENSE"), true)

        let clientPath = Path.Combine(stage, clientName)
        let daemonPath = Path.Combine(stage, daemonName)

        if not (File.Exists clientPath) then
            failwithf "packaged client is missing: %s" clientPath

        if not (File.Exists daemonPath) then
            failwithf "packaged daemon is missing: %s" daemonPath

        if not (File.Exists(Path.Combine(stage, "LICENSE"))) then
            failwithf "packaged LICENSE is missing"

        File.WriteAllText(Path.Combine(stage, "README.txt"), readme runtime framework clientName daemonName, utf8NoBom)
        assertNoHarnessInBundle stage
        assertRollForward stage

        let archive = Path.Combine(packageRoot, archiveName runtime framework)

        if File.Exists archive then
            File.Delete archive

        if archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) then
            ZipFile.CreateFromDirectory(stage, archive, CompressionLevel.Optimal, false)
        else
            let code = Proc.runStreaming (Path.GetDirectoryName archive) "tar" [ "-czf"; archive; "-C"; stage; "." ]

            if code <> 0 then
                failwithf "archiving %s exited with code %d" archive code

        if skipSmokeTest then
            printfn ""
            printfn "smoke test skipped (--skip-smoke-test%s)" (if crossArchitecture then "; cross-architecture bundle" else "")
        else
            smokeTest archive runtime framework clientName daemonName

        let bundleBytes =
            Directory.GetFiles(stage, "*", SearchOption.AllDirectories)
            |> Array.sumBy (fun file -> FileInfo(file).Length)

        let archiveBytes = FileInfo(archive).Length
        printfn ""
        printfn "bundle ready: %s" stage

        printfn
            "bundle size: %.1f MB; archive: %s (%.1f MB)"
            (float bundleBytes / 1048576.0)
            archive
            (float archiveBytes / 1048576.0)

        printfn "PACKAGE OK"
