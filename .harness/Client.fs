namespace Fsion.Harness

module Client =

    open System
    open System.Collections
    open System.IO
    open System.Reflection.Metadata
    open System.Reflection.PortableExecutable
    open System.Runtime.InteropServices

    type ZigSpec =
        { Target: string
          LinkLibc: bool
          IsWin: bool }

    [<Literal>]
    let ZigVersion = "0.17.1"

    /// Executable names tried for a zig install, in PATHEXT order on Windows.
    let zigExecutableNames (isWindows: bool) : string list =
        if isWindows then [ "zig.exe"; "zig.cmd"; "zig" ] else [ "zig" ]

    let zigPathCandidates (pathValue: string) (isWindows: bool) : string list =
        pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        |> Array.collect (fun directory ->
            zigExecutableNames isWindows
            |> Array.ofList
            |> Array.map (fun name -> Path.Combine(directory, name)))
        |> Array.toList

    /// Exact-case lookup first, then the last case-insensitive match when the
    /// platform treats environment variable names case-insensitively.
    let tryFindEnvironment (caseInsensitive: bool) (environment: Map<string, string>) (name: string) : string option =
        match environment.TryFind name with
        | Some value -> Some value
        | None when caseInsensitive ->
            environment
            |> Map.toList
            |> List.filter (fun (key, _) -> String.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            |> List.tryLast
            |> Option.map snd
        | None -> None

    /// Roots searched for a mise-installed zig, in order: MISE_DATA_DIR, the
    /// user profile default, LOCALAPPDATA, then the local tool drive on Windows.
    let miseRootsFor (isWindows: bool) (environment: Map<string, string>) (userProfile: string) : string list =
        let roots = ResizeArray<string>()

        let add (key: string) (project: string -> string) =
            match tryFindEnvironment isWindows environment key with
            | Some directory when not (String.IsNullOrEmpty directory) -> roots.Add(project directory)
            | _ -> ()

        add "MISE_DATA_DIR" id
        if not (String.IsNullOrEmpty userProfile) then
            roots.Add(Path.Combine(userProfile, ".local", "share", "mise"))
        add "LOCALAPPDATA" (fun directory -> Path.Combine(directory, "mise"))
        if isWindows then
            roots.Add "Q:/.tools/mise/data"
        List.ofSeq roots

    let miseRoots (environment: Map<string, string>) (userProfile: string) : string list =
        miseRootsFor (OperatingSystem.IsWindows()) environment userProfile

    let zigMiseCandidates (root: string) : string list =
        [ "zig.exe"; "zig" ]
        |> List.map (fun name -> Path.Combine(root, "installs", "zig", ZigVersion, name))

    let private environmentVariables () : Map<string, string> =
        Environment.GetEnvironmentVariables()
        |> Seq.cast<DictionaryEntry>
        |> Seq.map (fun entry -> string entry.Key, string entry.Value)
        |> Map.ofSeq

    let private probeZig (workingDirectory: string) (candidate: string) : bool =
        try
            let result = Proc.runCaptureIn workingDirectory candidate [ "version" ]
            result.ExitCode = 0
        with _ ->
            false

    let resolveZigBinary (workingDirectory: string) : string =
        let isWindows = OperatingSystem.IsWindows()
        let pathValue = Environment.GetEnvironmentVariable "PATH" |> Option.ofObj |> Option.defaultValue ""

        let fromPath =
            zigPathCandidates pathValue isWindows
            |> List.tryFind (fun candidate -> File.Exists candidate && probeZig workingDirectory candidate)

        match fromPath with
        | Some found -> found
        | None ->
            let userProfile = Environment.GetFolderPath Environment.SpecialFolder.UserProfile

            let fromMise =
                miseRoots (environmentVariables ()) userProfile
                |> List.collect zigMiseCandidates
                |> List.tryFind File.Exists

            match fromMise with
            | Some found -> found
            | None ->
                failwith "zig compiler not found on PATH (install zig 0.17.1 or run 'mise use zig@0.17.1')"

    let private hostZigSpec () : ZigSpec =
        let targetArchitecture =
            match RuntimeInformation.OSArchitecture with
            | Architecture.X64 -> "x86_64"
            | Architecture.Arm64 -> "aarch64"
            | other -> failwithf "unsupported architecture: %O" other

        if OperatingSystem.IsWindows() then
            { Target = targetArchitecture + "-windows"; LinkLibc = false; IsWin = true }
        elif OperatingSystem.IsMacOS() then
            { Target = targetArchitecture + "-macos"; LinkLibc = true; IsWin = false }
        elif OperatingSystem.IsLinux() then
            { Target = targetArchitecture + "-linux"; LinkLibc = false; IsWin = false }
        else
            failwith "unsupported host operating system"

    let zigSpecFor (runtimeIdentifier: string) : ZigSpec =
        if String.IsNullOrEmpty runtimeIdentifier then
            hostZigSpec ()
        else
            match runtimeIdentifier with
            | "win-x64" -> { Target = "x86_64-windows"; LinkLibc = false; IsWin = true }
            | "win-arm64" -> { Target = "aarch64-windows"; LinkLibc = false; IsWin = true }
            | "linux-x64" -> { Target = "x86_64-linux"; LinkLibc = false; IsWin = false }
            | "linux-arm64" -> { Target = "aarch64-linux"; LinkLibc = false; IsWin = false }
            | "osx-x64" -> { Target = "x86_64-macos"; LinkLibc = true; IsWin = false }
            | "osx-arm64" -> { Target = "aarch64-macos"; LinkLibc = true; IsWin = false }
            | _ -> failwithf "unsupported RID for Zig client: %s" runtimeIdentifier

    let readProtocolMvidHex (assemblyPath: string) : string =
        use stream = File.OpenRead assemblyPath
        use reader = new PEReader(stream)
        let metadata = reader.GetMetadataReader()
        let mvid = metadata.GetGuid(metadata.GetModuleDefinition().Mvid)
        mvid.ToString("N").Substring(0, 8)

    /// Build fingerprint embedded in the Zig client; it names the protocol MVID
    /// so a stale daemon is rejected instead of serving a mismatched wire schema.
    let fingerprint (framework: string) (mvidHex: string) : string =
        sprintf "p8-%s-%s" framework mvidHex

    /// Places a pre-built Fsion.Protocol assembly is looked for, in order.
    let protocolAssemblyCandidates (repoRoot: string) (outputDirectory: string) (framework: string) : string list =
        [ Path.Combine(outputDirectory, "Fsion.Protocol.dll")
          Path.Combine(repoRoot, "src", "Fsion.Protocol", "bin", "Release", framework, "Fsion.Protocol.dll") ]

    let findProtocolAssembly
        (repoRoot: string)
        (outputDirectory: string)
        (framework: string)
        (explicitPath: string option)
        : string =
        match explicitPath with
        | Some path when not (String.IsNullOrEmpty path) -> path
        | _ ->
            match protocolAssemblyCandidates repoRoot outputDirectory framework |> List.tryFind File.Exists with
            | Some found -> found
            | None ->
                failwithf
                    "Fsion.Protocol.dll not found for %s (looked in output dir and src/Fsion.Protocol/bin/Release/%s)"
                    framework
                    framework

    let buildClientWithOptions
        (quiet: bool)
        (repoRoot: string)
        (outputDirectory: string)
        (runtimeIdentifier: string)
        (framework: string)
        (protocolAssembly: string option)
        : string =
        let zig = resolveZigBinary repoRoot
        let spec = zigSpecFor runtimeIdentifier
        let clientName = if spec.IsWin then "fsion.exe" else "fsion"
        let outputDirectory = Path.GetFullPath outputDirectory
        Directory.CreateDirectory outputDirectory |> ignore
        let clientPath = Path.Combine(outputDirectory, clientName)
        let shimSource = Path.Combine(repoRoot, "src", "fsion-client", "main.zig")

        let protocolAssemblyPath = findProtocolAssembly repoRoot outputDirectory framework protocolAssembly

        if not (File.Exists protocolAssemblyPath) then
            failwithf "Fsion.Protocol.dll not found: %s" protocolAssemblyPath

        let mvidHex = readProtocolMvidHex protocolAssemblyPath
        let buildInfoPath = Path.Combine(outputDirectory, "build_info.zig")
        let buildInfo = sprintf "pub const BUILD_FINGERPRINT = \"%s\";\n" (fingerprint framework mvidHex)
        File.WriteAllText(buildInfoPath, buildInfo, Text.UTF8Encoding(false))

        if File.Exists clientPath then
            File.Delete clientPath

        let zigArguments =
            [ "build-exe"
              "-OReleaseSmall"
              "-fstrip"
              "-target"; spec.Target
              "--dep"; "build_info"
              sprintf "-Mroot=%s" shimSource
              sprintf "-Mbuild_info=%s" buildInfoPath
              sprintf "-femit-bin=%s" clientPath ]
            @ (if spec.LinkLibc then [ "-lc" ] else [])

        let exitCode, failureDetail =
            try
                if quiet then
                    let res = Proc.runCapture repoRoot [] (Some(TimeSpan.FromMinutes 5.0)) zig zigArguments
                    let detail = Proc.combined res
                    res.ExitCode, detail
                else
                    Proc.runStreaming repoRoot zig zigArguments, ""
            finally
                try if File.Exists buildInfoPath then File.Delete buildInfoPath with _ -> ()

        if exitCode <> 0 then
            let suffix = if String.IsNullOrWhiteSpace failureDetail then "" else ": " + failureDetail
            failwithf "zig build-exe failed with exit code %d%s" exitCode suffix

        if not (File.Exists clientPath) then
            failwithf "Zig client output missing: %s" clientPath

        let size = FileInfo(clientPath).Length
        if not quiet then
            printfn "zig client ready: %s (%d bytes; zero fallback)" clientPath size
        clientPath

    let buildClient
        (repoRoot: string)
        (outputDirectory: string)
        (runtimeIdentifier: string)
        (framework: string)
        (protocolAssembly: string option)
        : string =
        buildClientWithOptions false repoRoot outputDirectory runtimeIdentifier framework protocolAssembly

    let testProtocol (repoRoot: string) (quiet: bool) : string =
        let zig = resolveZigBinary repoRoot
        let source = Path.Combine(repoRoot, "src", "fsion-client", "protocol.zig")
        let result = Proc.runCapture repoRoot [] (Some(TimeSpan.FromMinutes(2.0))) zig [ "test"; source ]

        if result.ExitCode <> 0 then
            failwithf "zig protocol tests failed with exit code %d: %s" result.ExitCode (Proc.combined result)

        if not quiet then
            printfn "zig protocol tests passed: protocol.zig"

        "protocol.zig"
