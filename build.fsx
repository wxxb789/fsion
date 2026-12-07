#!/usr/bin/env -S dotnet fsi

open System
open System.Diagnostics
open System.IO
open System.IO.Compression
open System.Reflection.Metadata
open System.Reflection.PortableExecutable
open System.Runtime.InteropServices
open System.Text
open System.Text.RegularExpressions

let repoRoot = __SOURCE_DIRECTORY__
let isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
let isMacOS = RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
let isLinux = RuntimeInformation.IsOSPlatform(OSPlatform.Linux)
let utf8NoBom = UTF8Encoding(false)

let private runStreaming (fileName: string) (args: string list) (workingDirectory: string) =
    let psi = ProcessStartInfo(fileName)
    psi.WorkingDirectory <- workingDirectory
    psi.UseShellExecute <- false
    for arg in args do
        psi.ArgumentList.Add arg
    use proc = Process.Start(psi)
    if isNull proc then failwithf "failed to start %s" fileName
    proc.WaitForExit()
    proc.ExitCode

let private runCapture (fileName: string) (args: string list) (workingDirectory: string) (envOverrides: (string * string option) list) =
    let psi = ProcessStartInfo(fileName)
    psi.WorkingDirectory <- workingDirectory
    psi.UseShellExecute <- false
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    for arg in args do
        psi.ArgumentList.Add arg
    for key, valueOpt in envOverrides do
        match valueOpt with
        | Some value -> psi.Environment.[key] <- value
        | None -> psi.Environment.Remove(key) |> ignore
    use proc = Process.Start(psi)
    if isNull proc then failwithf "failed to start %s" fileName
    let outTask = proc.StandardOutput.ReadToEndAsync()
    let errTask = proc.StandardError.ReadToEndAsync()
    proc.WaitForExit()
    let stdout = outTask.GetAwaiter().GetResult()
    let stderr = errTask.GetAwaiter().GetResult()
    let combined =
        match stdout.TrimEnd(), stderr.TrimEnd() with
        | "", e -> e
        | o, "" -> o
        | o, e -> o + Environment.NewLine + e
    proc.ExitCode, stdout, stderr, combined

let private runChecked (label: string) (fileName: string) (args: string list) (workingDirectory: string) =
    printfn ""
    printfn "==> %s" label
    let code = runStreaming fileName args workingDirectory
    if code <> 0 then
        failwithf "%s exited with code %d" label code

let private getHostRuntimeIdentifier () =
    let arch =
        match RuntimeInformation.OSArchitecture with
        | Architecture.X64 -> "x64"
        | Architecture.Arm64 -> "arm64"
        | Architecture.X86 -> "x86"
        | other -> failwithf "unsupported host architecture: %O" other
    if isWindows then "win-" + arch
    elif isMacOS then "osx-" + arch
    elif isLinux then "linux-" + arch
    else failwith "unsupported host operating system"

let private assertHostRuntime (rid: string) =
    if not (Regex.IsMatch(rid, "^(win|linux|osx)-")) then
        failwithf "invalid runtime identifier: %s (expected e.g. win-x64, linux-x64, osx-arm64)" rid
    let hostOs = if isWindows then "win" elif isMacOS then "osx" else "linux"
    let targetOs = rid.Split('-').[0]
    if targetOs <> hostOs then
        failwithf "host packaging cannot cross-package ReadyToRun %s from %s; run build.fsx package on the target OS (the 3-OS CI matrix covers win-x64, linux-x64, and osx-arm64)" rid hostOs

let private resolveZigBinary () =
    let probe (candidate: string) =
        try
            let code, _, _, _ = runCapture candidate [ "version" ] repoRoot []
            code = 0
        with _ -> false

    let pathEnv = Environment.GetEnvironmentVariable("PATH") |> Option.ofObj |> Option.defaultValue ""
    let exeNames = if isWindows then [ "zig.exe"; "zig.cmd"; "zig" ] else [ "zig" ]
    let fromPath =
        pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        |> Seq.collect (fun dir -> exeNames |> Seq.map (fun name -> Path.Combine(dir, name)))
        |> Seq.tryFind (fun p -> File.Exists p && probe p)

    match fromPath with
    | Some found -> found
    | None ->
        let miseRoots = ResizeArray<string>()
        match Environment.GetEnvironmentVariable("MISE_DATA_DIR") with
        | null | "" -> ()
        | d -> miseRoots.Add d
        let home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        if not (String.IsNullOrEmpty home) then
            miseRoots.Add(Path.Combine(home, ".local", "share", "mise"))
        match Environment.GetEnvironmentVariable("LOCALAPPDATA") with
        | null | "" -> ()
        | d -> miseRoots.Add(Path.Combine(d, "mise"))
        miseRoots.Add("Q:/.tools/mise/data")

        let fromMise =
            miseRoots
            |> Seq.collect (fun root ->
                [ "zig.exe"; "zig" ]
                |> Seq.map (fun name -> Path.Combine(root, "installs", "zig", "0.17.1", name)))
            |> Seq.tryFind File.Exists

        match fromMise with
        | Some found -> found
        | None -> failwith "zig compiler not found on PATH (install zig 0.17.1 or run 'mise use zig@0.17.1')"

type private ZigSpec = { Target: string; LinkLibc: bool; IsWin: bool }

let private getZigTarget (rid: string) =
    if String.IsNullOrEmpty rid then
        let arch =
            match RuntimeInformation.OSArchitecture with
            | Architecture.X64 -> "x86_64"
            | Architecture.Arm64 -> "aarch64"
            | other -> failwithf "unsupported architecture: %O" other
        if isWindows then { Target = arch + "-windows"; LinkLibc = false; IsWin = true }
        elif isMacOS then { Target = arch + "-macos"; LinkLibc = true; IsWin = false }
        else { Target = arch + "-linux"; LinkLibc = false; IsWin = false }
    else
        match rid with
        | "win-x64" -> { Target = "x86_64-windows"; LinkLibc = false; IsWin = true }
        | "win-arm64" -> { Target = "aarch64-windows"; LinkLibc = false; IsWin = true }
        | "linux-x64" -> { Target = "x86_64-linux"; LinkLibc = false; IsWin = false }
        | "linux-arm64" -> { Target = "aarch64-linux"; LinkLibc = false; IsWin = false }
        | "osx-x64" -> { Target = "x86_64-macos"; LinkLibc = true; IsWin = false }
        | "osx-arm64" -> { Target = "aarch64-macos"; LinkLibc = true; IsWin = false }
        | _ -> failwithf "unsupported RID for Zig client: %s" rid

let private readProtocolMvidHex (assemblyPath: string) =
    use fs = File.OpenRead(assemblyPath)
    use pe = new PEReader(fs)
    let mr = pe.GetMetadataReader()
    let mvidGuid = mr.GetGuid(mr.GetModuleDefinition().Mvid)
    mvidGuid.ToString("N").Substring(0, 8)

let private buildClient (outputDirectory: string) (runtime: string) (framework: string) (protocolAssemblyOpt: string option) =
    let zig = resolveZigBinary ()
    let spec = getZigTarget runtime
    let clientName = if spec.IsWin then "fsion.exe" else "fsion"
    let outDir = Path.GetFullPath(outputDirectory)
    Directory.CreateDirectory(outDir) |> ignore
    let clientPath = Path.Combine(outDir, clientName)
    let shimSource = Path.Combine(repoRoot, "src", "fsion-client", "main.zig")

    let protocolAssembly =
        match protocolAssemblyOpt with
        | Some p when not (String.IsNullOrEmpty p) -> p
        | _ ->
            [ Path.Combine(outDir, "Fsion.Protocol.dll")
              Path.Combine(repoRoot, "src", "Fsion.Protocol", "bin", "Release", framework, "Fsion.Protocol.dll") ]
            |> List.tryFind File.Exists
            |> Option.defaultWith (fun () ->
                failwithf "Fsion.Protocol.dll not found for %s (looked in output dir and src/Fsion.Protocol/bin/Release/%s)" framework framework)

    if not (File.Exists protocolAssembly) then
        failwithf "Fsion.Protocol.dll not found: %s" protocolAssembly

    let mvidHex = readProtocolMvidHex protocolAssembly
    let fingerprint = sprintf "p7-%s-%s" framework mvidHex
    let buildInfoPath = Path.Combine(outDir, "build_info.zig")
    File.WriteAllText(buildInfoPath, sprintf "pub const BUILD_FINGERPRINT = \"%s\";\n" fingerprint, utf8NoBom)

    if File.Exists clientPath then
        File.Delete clientPath

    let zigArgs =
        [ "build-exe"
          "-OReleaseSmall"
          "-fstrip"
          "-target"; spec.Target
          "--dep"; "build_info"
          sprintf "-Mroot=%s" shimSource
          sprintf "-Mbuild_info=%s" buildInfoPath
          sprintf "-femit-bin=%s" clientPath ]
        @ (if spec.LinkLibc then [ "-lc" ] else [])

    let exitCode =
        try
            runStreaming zig zigArgs repoRoot
        finally
            try if File.Exists buildInfoPath then File.Delete buildInfoPath with _ -> ()

    if exitCode <> 0 then
        failwithf "zig build-exe failed with exit code %d" exitCode

    if not (File.Exists clientPath) then
        failwithf "Zig client output missing: %s" clientPath

    let size = FileInfo(clientPath).Length
    printfn "zig client ready: %s (%d bytes; zero fallback)" clientPath size
    clientPath

let private assertLineEndings () =
    let code1, eolOut, eolErr, _ = runCapture "git" [ "ls-files"; "--eol" ] repoRoot []
    if code1 <> 0 then
        failwithf "git ls-files --eol failed (%d): %s" code1 eolErr
    let eolLines = eolOut.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
    let badTracked =
        eolLines
        |> Array.filter (fun line -> not (Regex.IsMatch(line, @"^i/(lf|none)\s+w/(lf|none)?\s")))
    if badTracked.Length > 0 then
        for line in badTracked do printfn "bad tracked eol: %s" line
        failwithf "git ls-files --eol reported %d non-LF entry/entries" badTracked.Length

    let code2, filesOut, filesErr, _ = runCapture "git" [ "ls-files"; "-co"; "--exclude-standard" ] repoRoot []
    if code2 <> 0 then
        failwithf "git ls-files -co failed (%d): %s" code2 filesErr
    let files = filesOut.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
    let badFiles = ResizeArray<string>()
    for relPath in files do
        let full = Path.Combine(repoRoot, relPath)
        if File.Exists full then
            let bytes = File.ReadAllBytes(full)
            let isBinary = Array.IndexOf(bytes, 0uy) >= 0
            if not isBinary && Array.IndexOf(bytes, 13uy) >= 0 then
                badFiles.Add relPath

    if badFiles.Count > 0 then
        for p in badFiles do printfn "CR byte in text file: %s" p
        failwithf "%d text file(s) contain CR bytes" badFiles.Count

    printfn "line endings: %d tracked and %d non-ignored files clean" eolLines.Length files.Length

let private runGate (framework: string) (filter: string) =
    let frameworks = if framework = "all" then [ "net10.0"; "net11.0" ] else [ framework ]
    let frameworkArgs = if framework <> "all" then [ sprintf "-p:TargetFrameworks=%s" framework ] else []
    let filterArgs = if not (String.IsNullOrEmpty filter) then [ "--filter"; filter ] else []

    let buildArgs = [ "build"; "fsion.slnx"; "-c"; "Release" ] @ frameworkArgs
    runChecked ("dotnet " + String.Join(" ", buildArgs)) "dotnet" buildArgs repoRoot

    for tfm in frameworks do
        printfn ""
        printfn "==> build unified Zig client (%s)" tfm
        let publishDir = Path.Combine(repoRoot, "artifacts", "publish", "fsion", tfm)
        let nativePath = buildClient publishDir "" tfm None
        printfn "native client built: %s" nativePath

    for tfm in frameworks do
        let testArgs = [ "test"; "tests/Fsion.Tests/Fsion.Tests.fsproj"; "-c"; "Release"; "-f"; tfm; "--no-build" ] @ filterArgs
        runChecked ("dotnet " + String.Join(" ", testArgs)) "dotnet" testArgs repoRoot

    assertLineEndings ()
    printfn ""
    printfn "GATE PASSED"

let private copyDirectory (sourceDir: string) (destDir: string) =
    Directory.CreateDirectory(destDir) |> ignore
    for file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories) do
        let rel = Path.GetRelativePath(sourceDir, file)
        let target = Path.Combine(destDir, rel)
        let parent = Path.GetDirectoryName(target)
        if not (String.IsNullOrEmpty parent) then Directory.CreateDirectory(parent) |> ignore
        File.Copy(file, target, true)

let private runSmokeCommand (label: string) (executable: string) (args: string list) (workDir: string) (env: (string * string option) list) (expectedCodes: int list) =
    let exitCode, _, _, combined = runCapture executable args workDir env
    if not (List.contains exitCode expectedCodes) then
        let expStr = expectedCodes |> List.map string |> String.concat " or "
        failwithf "%s exited with code %d (expected %s): %s" label exitCode expStr combined
    printfn "    %s -> exit %d" label exitCode
    if combined.Length > 0 then
        printfn "    %s" combined
    exitCode, combined

let private runPackage (runtimeArg: string) (framework: string) (outputDirectory: string) (skipSmokeTest: bool) =
    let runtime = if String.IsNullOrEmpty runtimeArg then getHostRuntimeIdentifier () else runtimeArg
    assertHostRuntime runtime

    let packageName = sprintf "fsion-%s-%s" runtime framework
    let packageRoot =
        if not (String.IsNullOrEmpty outputDirectory) then Path.GetFullPath(outputDirectory)
        else Path.Combine(repoRoot, "artifacts", "package")
    let stage = Path.Combine(packageRoot, packageName)
    let clientName = if runtime.StartsWith("win-") then "fsion.exe" else "fsion"
    let daemonName = if runtime.StartsWith("win-") then "fsiond.exe" else "fsiond"

    printfn "runtime: %s" runtime
    printfn "framework: %s" framework
    printfn "bundle: %s" stage

    if Directory.Exists stage then Directory.Delete(stage, true)
    Directory.CreateDirectory(stage) |> ignore

    runChecked
        (sprintf "dotnet publish src/fsiond -c Release -f %s -r %s (framework-dependent ReadyToRun)" framework runtime)
        "dotnet"
        [ "publish"; Path.Combine(repoRoot, "src", "fsiond", "fsiond.fsproj")
          "-c"; "Release"; "-f"; framework; "-r"; runtime
          "--self-contained"; "false"; "-p:PublishReadyToRun=true"; "-o"; stage ]
        repoRoot

    printfn "==> build unified Zig client (%s)" runtime
    buildClient stage runtime framework (Some(Path.Combine(stage, "Fsion.Protocol.dll"))) |> ignore

    for pdb in Directory.GetFiles(stage, "*.pdb") do
        File.Delete(pdb)

    File.Copy(Path.Combine(repoRoot, "LICENSE"), Path.Combine(stage, "LICENSE"), true)

    let clientPath = Path.Combine(stage, clientName)
    let daemonPath = Path.Combine(stage, daemonName)
    if not (File.Exists clientPath) then failwithf "packaged client is missing: %s" clientPath
    if not (File.Exists daemonPath) then failwithf "packaged daemon is missing: %s" daemonPath
    if not (File.Exists(Path.Combine(stage, "LICENSE"))) then failwithf "packaged LICENSE is missing"

    let sep = if runtime.StartsWith("win-") then "\\" else "/"
    let prefix = if runtime.StartsWith("win-") then clientName else "./" + clientName
    let bundleReadme =
        String.concat "\n" [
            sprintf "fsion %s for %s" framework runtime
            "============================="
            ""
            sprintf "  %s   Zero-CRT native Zig thin client (no .NET runtime required)" clientName
            sprintf "  %s   fsiond daemon (framework-dependent; requires the %s runtime)" daemonName framework
            ""
            "Run a script from this directory:"
            ""
            sprintf "  %s path%sto%sscript.fsx" prefix sep sep
            sprintf "  %s -e 'printfn \"hello\"'" prefix
            ""
            sprintf "fsion finds %s next to itself and auto-starts it on first use." daemonName
            ""
        ]
    File.WriteAllText(Path.Combine(stage, "README.txt"), bundleReadme, utf8NoBom)

    if not skipSmokeTest then
        let smokeRoot = Path.Combine(Path.GetTempPath(), "fsion-package-smoke-" + Guid.NewGuid().ToString("N"))
        let smokeBundle = Path.Combine(smokeRoot, "bundle")
        let smokeWork = Path.Combine(smokeRoot, "work")
        printfn "==> smoke test in %s" smokeRoot
        try
            Directory.CreateDirectory(smokeBundle) |> ignore
            Directory.CreateDirectory(smokeWork) |> ignore
            copyDirectory stage smokeBundle

            let smokeClient = Path.Combine(smokeBundle, clientName)
            let smokeDaemon = Path.Combine(smokeBundle, daemonName)
            if not (File.Exists smokeDaemon) then
                failwithf "the copied bundle is missing %s next to %s" daemonName clientName

            let smokeEnv : (string * string option) list =
                [ "FSION_PIPE", Some("fsion-pkg-" + Guid.NewGuid().ToString("N").Substring(0, 16))
                  "FSIOND_PATH", None
                  "FSION_PRELUDE", None
                  "FSION_CONFIG_DIR", Some(Path.Combine(smokeWork, ".fsion-config"))
                  "FSION_CACHE_DIR", Some(Path.Combine(smokeWork, ".fsion-cache")) ]

            let mutable daemonStarted = false
            try
                let _, warmOut = runSmokeCommand "warmup" smokeClient [ "warmup" ] smokeWork smokeEnv [ 0 ]
                daemonStarted <- true
                if not (warmOut.Contains("fsiond ready")) then
                    failwithf "warmup did not report a ready daemon: %s" warmOut

                let scriptPath = Path.Combine(smokeWork, "smoke.fsx")
                let script =
                    String.concat "\n" [
                        "open System"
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
                        ""
                    ]
                File.WriteAllText(scriptPath, script, utf8NoBom)

                let _, runOut = runSmokeCommand "script file" smokeClient [ scriptPath ] smokeWork smokeEnv [ 0 ]
                if not (runOut.Contains("total=6")) then
                    failwithf "the packaged bundle did not compute the expected result: %s" runOut

                let _, exitOut = runSmokeCommand "exit code passthrough" smokeClient [ "-e"; "printfn \"before-exit\"; exit 7" ] smokeWork smokeEnv [ 7 ]
                if not (exitOut.Contains("before-exit")) then
                    failwithf "exit passthrough did not run the script: %s" exitOut

                let _, jsonOut = runSmokeCommand "structured failure" smokeClient [ "--json"; "-e"; "let broken: int = \"nope\"" ] smokeWork smokeEnv [ 1 ]
                if not (jsonOut.Contains("FS0001")) then
                    failwithf "structured diagnostics are missing from --json output: %s" jsonOut

                runSmokeCommand "daemon stop" smokeClient [ "daemon"; "stop" ] smokeWork smokeEnv [ 0 ] |> ignore
                daemonStarted <- false
                runSmokeCommand "daemon status after stop" smokeClient [ "daemon"; "status" ] smokeWork smokeEnv [ 0 ] |> ignore
                printfn "smoke test passed"
            finally
                if daemonStarted then
                    try runSmokeCommand "daemon stop (cleanup)" smokeClient [ "daemon"; "stop" ] smokeWork smokeEnv [ 0; 1 ] |> ignore with _ -> ()
        finally
            try if Directory.Exists smokeRoot then Directory.Delete(smokeRoot, true) with _ -> ()

    let archive =
        if isWindows then Path.Combine(packageRoot, packageName + ".zip")
        else Path.Combine(packageRoot, packageName + ".tar.gz")
    if File.Exists archive then File.Delete(archive)

    if isWindows then
        ZipFile.CreateFromDirectory(stage, archive, CompressionLevel.Optimal, false)
    else
        let code = runStreaming "tar" [ "-czf"; archive; "-C"; stage; "." ] repoRoot
        if code <> 0 then failwithf "archiving %s exited with code %d" archive code

    let bundleBytes =
        Directory.GetFiles(stage, "*", SearchOption.AllDirectories)
        |> Array.sumBy (fun f -> FileInfo(f).Length)
    let archiveBytes = FileInfo(archive).Length
    printfn ""
    printfn "bundle ready: %s" stage
    printfn "bundle size: %.1f MB; archive: %s (%.1f MB)" (float bundleBytes / 1048576.0) archive (float archiveBytes / 1048576.0)
    printfn "PACKAGE OK"

let private usage () =
    printfn "Usage:"
    printfn "  dotnet fsi build.fsx -- gate [--framework all|net10.0|net11.0] [--filter <xunit-filter>]"
    printfn "  dotnet fsi build.fsx -- client --output <dir> [--framework net10.0|net11.0] [--runtime <rid>] [--protocol-assembly <path>]"
    printfn "  dotnet fsi build.fsx -- package [--framework net10.0|net11.0] [--runtime <rid>] [--output <dir>] [--skip-smoke-test]"

let private parseArgs (argv: string[]) =
    let args =
        if argv.Length > 0 && argv.[0].EndsWith(".fsx", StringComparison.OrdinalIgnoreCase) then argv.[1..]
        else argv
    let args = if args.Length > 0 && args.[0] = "--" then args.[1..] else args
    if args.Length = 0 then
        usage ()
        1
    else
        let cmd = args.[0].ToLowerInvariant()
        let mutable framework = if cmd = "gate" then "all" else "net10.0"
        let mutable filter = ""
        let mutable runtime = ""
        let mutable outputDir = ""
        let mutable protocolAsm : string option = None
        let mutable skipSmoke = false
        let mutable i = 1
        while i < args.Length do
            match args.[i] with
            | "--framework" | "-f" when i + 1 < args.Length ->
                framework <- args.[i + 1]
                i <- i + 2
            | "--filter" when i + 1 < args.Length ->
                filter <- args.[i + 1]
                i <- i + 2
            | "--runtime" | "-r" when i + 1 < args.Length ->
                runtime <- args.[i + 1]
                i <- i + 2
            | "--output" | "-o" when i + 1 < args.Length ->
                outputDir <- args.[i + 1]
                i <- i + 2
            | "--protocol-assembly" when i + 1 < args.Length ->
                protocolAsm <- Some args.[i + 1]
                i <- i + 2
            | "--skip-smoke-test" ->
                skipSmoke <- true
                i <- i + 1
            | "-h" | "--help" ->
                usage ()
                exit 0
            | other ->
                failwithf "unknown option: %s" other

        match cmd with
        | "gate" ->
            if framework <> "all" && framework <> "net10.0" && framework <> "net11.0" then
                failwithf "invalid --framework: %s (expected all, net10.0, or net11.0)" framework
            runGate framework filter
            0
        | "client" ->
            if String.IsNullOrEmpty outputDir then failwith "client requires --output <dir>"
            if framework <> "net10.0" && framework <> "net11.0" then
                failwithf "invalid --framework: %s (expected net10.0 or net11.0)" framework
            buildClient outputDir runtime framework protocolAsm |> ignore
            0
        | "package" ->
            if framework <> "net10.0" && framework <> "net11.0" then
                failwithf "invalid --framework: %s (expected net10.0 or net11.0)" framework
            runPackage runtime framework outputDir skipSmoke
            0
        | "-h" | "--help" | "help" ->
            usage ()
            0
        | _ ->
            failwithf "unknown command: %s" cmd

try
    let code = parseArgs fsi.CommandLineArgs
    exit code
with ex ->
    Console.Error.WriteLine()
    Console.Error.WriteLine("BUILD FAILED: " + ex.Message)
    exit 1
