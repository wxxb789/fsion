namespace Fsion.Harness

module Package =

    open System
    open System.IO
    open System.IO.Compression

    let private utf8NoBom = Text.UTF8Encoding(false)
    let private smokeTimeout = TimeSpan.FromSeconds 300.0
    let private timeoutSeconds = 300

    let publishArguments (repoRoot: string) (framework: string) (runtime: string) (stage: string) : string list =
        [ "publish"; Path.Combine(repoRoot, "src", "fsiond", "fsiond.fsproj")
          "-c"; "Release"; "-f"; framework; "-r"; runtime
          "--self-contained"; "false"; "-p:PublishReadyToRun=true"; "-o"; stage ]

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

    let private copyDirectory (sourceDirectory: string) (destinationDirectory: string) : unit =
        Directory.CreateDirectory destinationDirectory |> ignore

        for file in Directory.GetFiles(sourceDirectory, "*", SearchOption.AllDirectories) do
            let relative = Path.GetRelativePath(sourceDirectory, file)
            let target = Path.Combine(destinationDirectory, relative)
            let parent = Path.GetDirectoryName target
            if not (String.IsNullOrEmpty parent) then
                Directory.CreateDirectory parent |> ignore
            File.Copy(file, target, true)

    let private runSmokeCommand
        (label: string)
        (executable: string)
        (arguments: string list)
        (workingDirectory: string)
        (environment: (string * string option) list)
        (expectedCodes: int list)
        : int * string =
        let result = Proc.runCapture workingDirectory environment (Some smokeTimeout) executable arguments
        let combined = Proc.combined result

        if not (List.contains result.ExitCode expectedCodes) then
            let expected = expectedCodes |> List.map string |> String.concat " or "
            failwithf "%s exited with code %d (expected %s): %s" label result.ExitCode expected combined

        printfn "    %s -> exit %d" label result.ExitCode
        if combined.Length > 0 then
            printfn "    %s" combined

        result.ExitCode, combined

    let private smokeTest (stage: string) (runtime: string) (framework: string) (clientName: string) (daemonName: string) : unit =
        let smokeRoot = Path.Combine(Path.GetTempPath(), "fsion-package-smoke-" + Guid.NewGuid().ToString("N"))
        let smokeBundle = Path.Combine(smokeRoot, "bundle")
        let smokeWork = Path.Combine(smokeRoot, "work")
        printfn "==> smoke test in %s" smokeRoot

        try
            Directory.CreateDirectory smokeBundle |> ignore
            Directory.CreateDirectory smokeWork |> ignore
            copyDirectory stage smokeBundle

            let smokeClient = Path.Combine(smokeBundle, clientName)
            let smokeDaemon = Path.Combine(smokeBundle, daemonName)

            if not (File.Exists smokeDaemon) then
                failwithf "the copied bundle is missing %s next to %s" daemonName clientName

            let smokeEnvironment: (string * string option) list =
                [ "FSION_PIPE", Some("fsion-pkg-" + Guid.NewGuid().ToString("N").Substring(0, 16))
                  "FSIOND_PATH", None
                  "FSION_PRELUDE", None
                  "FSION_CONFIG_DIR", Some(Path.Combine(smokeWork, ".fsion-config"))
                  "FSION_CACHE_DIR", Some(Path.Combine(smokeWork, ".fsion-cache")) ]

            let mutable daemonStarted = false

            try
                let _, warmOutput =
                    runSmokeCommand "warmup" smokeClient [ "warmup" ] smokeWork smokeEnvironment [ 0 ]

                daemonStarted <- true

                if not (warmOutput.Contains "fsiond ready") then
                    failwithf "warmup did not report a ready daemon: %s" warmOutput

                let scriptPath = Path.Combine(smokeWork, "smoke.fsx")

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

                File.WriteAllText(scriptPath, script, utf8NoBom)

                let _, scriptOutput =
                    runSmokeCommand "script file" smokeClient [ scriptPath ] smokeWork smokeEnvironment [ 0 ]

                if not (scriptOutput.Contains "total=6") then
                    failwithf "the packaged bundle did not compute the expected result: %s" scriptOutput

                let _, exitOutput =
                    runSmokeCommand
                        "exit code passthrough"
                        smokeClient
                        [ "-e"; "printfn \"before-exit\"; exit 7" ]
                        smokeWork
                        smokeEnvironment
                        [ 7 ]

                if not (exitOutput.Contains "before-exit") then
                    failwithf "exit passthrough did not run the script: %s" exitOutput

                let _, jsonOutput =
                    runSmokeCommand
                        "structured failure"
                        smokeClient
                        [ "--json"; "-e"; "let broken: int = \"nope\"" ]
                        smokeWork
                        smokeEnvironment
                        [ 1 ]

                if not (jsonOutput.Contains "FS0001") then
                    failwithf "structured diagnostics are missing from --json output: %s" jsonOutput

                runSmokeCommand "daemon stop" smokeClient [ "daemon"; "stop" ] smokeWork smokeEnvironment [ 0 ]
                |> ignore

                daemonStarted <- false

                runSmokeCommand "daemon status after stop" smokeClient [ "daemon"; "status" ] smokeWork smokeEnvironment [ 0 ]
                |> ignore

                printfn "smoke test passed"
            finally
                if daemonStarted then
                    try
                        runSmokeCommand "daemon stop (cleanup)" smokeClient [ "daemon"; "stop" ] smokeWork smokeEnvironment [ 0; 1 ]
                        |> ignore
                    with _ ->
                        ()
        finally
            try
                if Directory.Exists smokeRoot then
                    Directory.Delete(smokeRoot, true)
            with _ ->
                ()

    let run (repoRoot: string) (runtimeArgument: string) (framework: string) (outputDirectory: string) (skipSmokeTest: bool) : unit =
        let runtime =
            if String.IsNullOrEmpty runtimeArgument then
                Host.hostRuntimeIdentifier ()
            else
                runtimeArgument

        Host.assertHostRuntime runtime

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

        let publishArguments = publishArguments repoRoot framework runtime stage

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

        if not skipSmokeTest then
            smokeTest stage runtime framework clientName daemonName

        let archive =
            if OperatingSystem.IsWindows() then
                Path.Combine(packageRoot, packageName + ".zip")
            else
                Path.Combine(packageRoot, packageName + ".tar.gz")

        if File.Exists archive then
            File.Delete archive

        if OperatingSystem.IsWindows() then
            ZipFile.CreateFromDirectory(stage, archive, CompressionLevel.Optimal, false)
        else
            let code = Proc.runStreaming repoRoot "tar" [ "-czf"; archive; "-C"; stage; "." ]
            if code <> 0 then
                failwithf "archiving %s exited with code %d" archive code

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
