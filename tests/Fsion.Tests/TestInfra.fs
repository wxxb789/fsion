module Fsion.Tests.TestInfra

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Text.RegularExpressions
open System.Threading
open Fsion
open Fsion.Protocol

[<assembly: Xunit.CollectionBehavior(MaxParallelThreads = 3)>]
do ()

[<Xunit.CollectionDefinition("Serial", DisableParallelization = true)>]
type SerialCollection() = class end

let isWindows = OperatingSystem.IsWindows()

let private findRepoRoot () =
    let rec walk (directory: DirectoryInfo) =
        if isNull directory then
            failwith "could not locate the fsion repository root"
        elif File.Exists(Path.Combine(directory.FullName, "fsion.slnx")) then
            directory.FullName
        else
            walk directory.Parent

    walk (DirectoryInfo AppContext.BaseDirectory)

let repoRoot = findRepoRoot ()

let configuration =
    let baseDirectory = AppContext.BaseDirectory
    let separator = Path.DirectorySeparatorChar

    if baseDirectory.Contains(string separator + "Release" + string separator) then
        "Release"
    else
        "Debug"

let targetFramework =
    let version = Environment.Version
    "net" + string version.Major + "." + string version.Minor

let fsionBinary =
    match Environment.GetEnvironmentVariable "FSION_BINARY" with
    | null | "" ->
        Path.Combine(
            repoRoot,
            "artifacts",
            "publish",
            "fsion",
            targetFramework,
            if isWindows then "fsion.exe" else "fsion"
        )
    | value -> value

let fsiondBinary =
    Path.Combine(
        repoRoot,
        "src",
        "fsiond",
        "bin",
        configuration,
        targetFramework,
        if isWindows then "fsiond.exe" else "fsiond"
    )

type ProcessResult =
    { ExitCode: int
      Stdout: string
      Stderr: string
      DurationMs: float }

let runProcess
    (fileName: string)
    (arguments: string list)
    (workingDirectory: string)
    (environment: (string * string) list)
    (stdin: string option)
    (timeoutMs: int)
    : ProcessResult =
    let startInfo = ProcessStartInfo(fileName)
    startInfo.WorkingDirectory <- workingDirectory
    startInfo.UseShellExecute <- false
    startInfo.CreateNoWindow <- true
    startInfo.RedirectStandardOutput <- true
    startInfo.RedirectStandardError <- true
    startInfo.RedirectStandardInput <- true
    startInfo.StandardInputEncoding <- UTF8Encoding(false)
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
    use childProcess = Process.Start startInfo

    if isNull childProcess then
        failwith ("failed to start " + fileName)

    let stdoutTask = childProcess.StandardOutput.ReadToEndAsync()
    let stderrTask = childProcess.StandardError.ReadToEndAsync()

    match stdin with
    | Some text -> childProcess.StandardInput.Write text
    | None -> ()

    childProcess.StandardInput.Close()

    if not (childProcess.WaitForExit timeoutMs) then
        childProcess.Kill true
        childProcess.WaitForExit()
        failwith ("process timed out: " + fileName + " " + String.Join(" ", arguments))

    childProcess.WaitForExit()
    stopwatch.Stop()

    { ExitCode = childProcess.ExitCode
      Stdout = stdoutTask.GetAwaiter().GetResult()
      Stderr = stderrTask.GetAwaiter().GetResult()
      DurationMs = stopwatch.Elapsed.TotalMilliseconds }

let runFsi (workingDirectory: string) (arguments: string list) (stdin: string option) : ProcessResult =
    runProcess "dotnet" ([ "fsi"; "--nologo" ] @ arguments) workingDirectory [] stdin 180000

let createTempDir (prefix: string) =
    let rawBase =
        if OperatingSystem.IsMacOS() then
            let tempPath = Path.GetTempPath()

            if tempPath.StartsWith("/var/", StringComparison.Ordinal) && Directory.Exists("/private" + tempPath) then
                "/private" + tempPath
            else
                tempPath
        else
            Path.GetTempPath()

    let directory =
        Path.Combine(rawBase, "fsion-tests", prefix + "-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory directory |> ignore
    directory
let tryDeleteDirectory (directory: string) =
    try
        if Directory.Exists directory then
            Directory.Delete(directory, true)
    with _ ->
        ()

let tryDeleteEndpointTombstones (endpointName: string) =
    try
        tryDeleteDirectory (Fsiond.SessionLifecycle.endpointTombstoneDirectory endpointName)
    with _ ->
        ()

let writeFile (directory: string) (name: string) (content: string) =
    let path = Path.Combine(directory, name)
    let parent = Path.GetDirectoryName path

    if not (String.IsNullOrEmpty parent) then
        Directory.CreateDirectory parent |> ignore

    File.WriteAllText(path, content, UTF8Encoding(false))

let normalizeGeneratedNames (text: string) =
    let withoutModules = Regex.Replace(text, @"FSI_\d+(_[A-Za-z0-9_$]+)?", "FSI_X")
    Regex.Replace(withoutModules, @" in [^\r\n]+:line \d+", "")

type FsionContext(workingDirectory: string) =
    let endpoint = "fsion-test-" + Guid.NewGuid().ToString("N")

    let baseEnvironment =
        [ "FSION_PIPE", endpoint
          "FSIOND_PATH", fsiondBinary
          "FSION_PRELUDE", null
          "FSION_WARM_DEPTH", null
          "FSION_MAX_WARM_DEPTH", null
          "FSION_WARM_DECAY_MS", null
          "FSION_POOL_SIZE", null
          "FSION_CONFIG_DIR", Path.Combine(workingDirectory, ".fsion-config")
          "FSION_CACHE_DIR", Path.Combine(workingDirectory, ".fsion-cache") ]

    let mutable disposed = false

    member _.Run(args: string list, ?stdin: string, ?timeoutMs: int, ?extraEnv: (string * string) list) =
        let environment = baseEnvironment @ (defaultArg extraEnv [])
        runProcess fsionBinary args workingDirectory environment stdin (defaultArg timeoutMs 90000)

    member _.Environment = baseEnvironment

    member _.Metrics(timeoutMs: int) : MetricsInfo option =
        match Ipc.tryConnect { Name = endpoint } (TimeSpan.FromMilliseconds(float timeoutMs)) with
        | None -> None
        | Some stream ->
            use connection = stream
            sendRequest connection GetMetrics

            match tryReceiveFrame connection with
            | Some payload ->
                match parseResponse payload with
                | Metrics metrics -> Some metrics
                | _ -> None
            | None -> None

    member this.MetricsOrFail(?timeoutMs: int) : MetricsInfo =
        this.Metrics(defaultArg timeoutMs 30000)
        |> Option.defaultWith (fun () -> failwith "fsiond did not answer GetMetrics")

    member _.DaemonPid(?extraEnv: (string * string) list) : int option =
        let environment = baseEnvironment @ (defaultArg extraEnv [])
        let result = runProcess fsionBinary [ "daemon"; "status" ] workingDirectory environment None 30000
        let matched = Regex.Match(result.Stdout, "pid=(\\d+)")

        if matched.Success then
            Some(int matched.Groups.[1].Value)
        else
            None

    member this.StopOwnDaemon(?extraEnv: (string * string) list) =
        if not disposed then
            disposed <- true
            let environment = baseEnvironment @ (defaultArg extraEnv [])
            let pid = this.DaemonPid(?extraEnv = extraEnv)

            match pid with
            | None -> ()
            | Some daemonPid ->
                runProcess fsionBinary [ "daemon"; "stop" ] workingDirectory environment None 20000
                |> ignore

                let deadline = DateTime.UtcNow.AddSeconds 10.0
                let mutable alive = true

                while alive && DateTime.UtcNow < deadline do
                    alive <- this.DaemonPid(?extraEnv = extraEnv).IsSome

                    if alive then
                        Thread.Sleep 100

                if alive then
                    try
                        let daemon = Process.GetProcessById daemonPid
                        daemon.Kill true
                        daemon.WaitForExit 5000 |> ignore
                    with _ ->
                        ()

    interface IDisposable with
        member this.Dispose() =
            this.StopOwnDaemon()
            tryDeleteEndpointTombstones endpoint

let withContext (prefix: string) (body: FsionContext -> string -> unit) =
    let workingDirectory = createTempDir prefix
    let context = new FsionContext(workingDirectory)

    try
        body context workingDirectory
    finally
        (context :> IDisposable).Dispose()
        tryDeleteDirectory workingDirectory

let uniquePackageId (prefix: string) =
    prefix + Guid.NewGuid().ToString("N").Substring(0, 12)

let writeNugetConfig (directory: string) (feed: string) =
    writeFile
        directory
        "nuget.config"
        ("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n"
         + "<configuration>\n"
         + "  <packageSources>\n"
         + "    <clear />\n"
         + "    <add key=\"fsiontests\" value=\""
         + feed
         + "\" />\n"
         + "  </packageSources>\n"
         + "</configuration>\n")

let createTinyPackage (directory: string) (packageId: string) : string =
    let sourceDirectory = Path.Combine(directory, "package-source")
    Directory.CreateDirectory sourceDirectory |> ignore

    writeFile
        sourceDirectory
        (packageId + ".csproj")
        ("<Project Sdk=\"Microsoft.NET.Sdk\">\n"
         + "  <PropertyGroup>\n"
         + "    <TargetFramework>net10.0</TargetFramework>\n"
         + "    <PackageId>"
         + packageId
         + "</PackageId>\n"
         + "    <Version>1.0.0</Version>\n"
         + "  </PropertyGroup>\n"
         + "</Project>\n")

    writeFile
        sourceDirectory
        "Tiny.cs"
        ("namespace FsionTinyPkgNs;\n\n"
         + "public static class Greeter\n"
         + "{\n"
         + "    public static string Hello() => \"tiny-package-ok\";\n"
         + "}\n")

    let feed = Path.Combine(directory, "nuget-feed")

    let pack =
        runProcess
            "dotnet"
            [ "pack"; Path.Combine(sourceDirectory, packageId + ".csproj"); "-c"; "Release"; "-o"; feed ]
            directory
            []
            None
            180000

    if pack.ExitCode <> 0 then
        failwith ("dotnet pack failed: " + pack.Stdout + pack.Stderr)

    feed

/// Pack a managed package containing runtimes/<rid>/native assets plus a managed
/// helper that reports the native asset path from its installed location.
let createNativeProbePackage
    (directory: string)
    (packageId: string)
    (runtimeIdentifier: string)
    (nativeSource: string option)
    : string =
    let sourceDirectory = Path.Combine(directory, "native-package-source")
    Directory.CreateDirectory sourceDirectory |> ignore

    let nativeDirectory = Path.Combine(sourceDirectory, "native")
    Directory.CreateDirectory nativeDirectory |> ignore

    match nativeSource with
    | Some source -> File.Copy(source, Path.Combine(nativeDirectory, Path.GetFileName source), true)
    | None -> writeFile nativeDirectory "fsion-native-probe.txt" "fsion-native-probe"

    writeFile
        sourceDirectory
        (packageId + ".csproj")
        ("<Project Sdk=\"Microsoft.NET.Sdk\">\n"
         + "  <PropertyGroup>\n"
         + "    <TargetFramework>net10.0</TargetFramework>\n"
         + "    <PackageId>"
         + packageId
         + "</PackageId>\n"
         + "    <Version>1.0.0</Version>\n"
         + "    <NativeRid Condition=\"'$(NativeRid)' == ''\">"
         + runtimeIdentifier
         + "</NativeRid>\n"
         + "    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>\n"
         + "  </PropertyGroup>\n"
         + "  <ItemGroup>\n"
         + "    <Compile Include=\"NativeProbe.cs\" />\n"
         + "    <None Include=\"native/**\" Pack=\"true\" PackagePath=\"runtimes/$(NativeRid)/native/\" />\n"
         + "  </ItemGroup>\n"
         + "</Project>\n")

    writeFile
        sourceDirectory
        "NativeProbe.cs"
        ("using System;\n"
         + "using System.IO;\n"
         + "using System.Runtime.InteropServices;\n\n"
         + "namespace FsionNativePkgNs;\n\n"
         + "public static class NativeProbe\n"
         + "{\n"
         + "    public static string NativeAssetPath()\n"
         + "    {\n"
         + "        var assemblyDirectory = Path.GetDirectoryName(typeof(NativeProbe).Assembly.Location);\n"
         + "        var packageRoot = Path.GetFullPath(Path.Combine(assemblyDirectory, \"..\", \"..\"));\n"
         + "        var nativeDirectory = Path.Combine(packageRoot, \"runtimes\", RuntimeInformation.RuntimeIdentifier, \"native\");\n"
         + "        if (Directory.Exists(nativeDirectory))\n"
         + "        {\n"
         + "            foreach (var candidate in Directory.GetFiles(nativeDirectory))\n"
         + "            {\n"
         + "                return candidate;\n"
         + "            }\n"
         + "        }\n"
         + "        return Path.Combine(nativeDirectory, \"missing\");\n"
         + "    }\n"
         + "}\n")

    let feed = Path.Combine(directory, "native-nuget-feed")

    let pack =
        runProcess
            "dotnet"
            [ "pack"
              Path.Combine(sourceDirectory, packageId + ".csproj")
              "-c"
              "Release"
              "-o"
              feed
              "-p:NativeRid=" + runtimeIdentifier ]
            directory
            []
            None
            240000

    if pack.ExitCode <> 0 then
        failwith ("dotnet pack (native probe) failed: " + pack.Stdout + pack.Stderr)

    feed

let purgeDependencyManagerCache (packageId: string) =
    let cacheDirectory =
        Path.Combine(Environment.GetFolderPath Environment.SpecialFolder.UserProfile, ".packagemanagement", "nuget", "Cache")

    if Directory.Exists cacheDirectory then
        for file in Directory.EnumerateFiles cacheDirectory do
            try
                if File.ReadAllText(file).IndexOf(packageId, StringComparison.OrdinalIgnoreCase) >= 0 then
                    File.Delete file
            with _ ->
                ()
