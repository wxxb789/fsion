namespace Fsion.Harness

module Host =

    open System
    open System.Runtime.InteropServices

    type HostOperatingSystem =
        | Windows
        | MacOS
        | Linux

    let currentOperatingSystem () : HostOperatingSystem option =
        if OperatingSystem.IsWindows() then Some Windows
        elif OperatingSystem.IsMacOS() then Some MacOS
        elif OperatingSystem.IsLinux() then Some Linux
        else None

    let operatingSystemPrefix (host: HostOperatingSystem) : string =
        match host with
        | Windows -> "win"
        | MacOS -> "osx"
        | Linux -> "linux"

    let architectureName (architecture: Architecture) : string option =
        match architecture with
        | Architecture.X64 -> Some "x64"
        | Architecture.Arm64 -> Some "arm64"
        | Architecture.X86 -> Some "x86"
        | _ -> None

    let hostRuntimeIdentifierFor (host: HostOperatingSystem) (architecture: Architecture) : string =
        match architectureName architecture with
        | Some name -> operatingSystemPrefix host + "-" + name
        | None -> failwithf "unsupported host architecture: %O" architecture

    let hostRuntimeIdentifier () : string =
        match currentOperatingSystem () with
        | None -> failwith "unsupported host operating system"
        | Some host -> hostRuntimeIdentifierFor host RuntimeInformation.OSArchitecture

    let private knownOperatingSystems = [ "win"; "linux"; "osx" ]

    /// Error text when the RID cannot name a host bundle, else None.
    let runtimeIdentifierProblem (runtimeIdentifier: string) : string option =
        let invalid =
            sprintf "invalid runtime identifier: %s (expected e.g. win-x64, linux-x64, osx-arm64)" runtimeIdentifier

        if String.IsNullOrWhiteSpace runtimeIdentifier then
            Some invalid
        else
            match runtimeIdentifier.Split '-' with
            | [| operatingSystem; architecture |] when architecture <> "" && List.contains operatingSystem knownOperatingSystems -> None
            | _ -> Some invalid

    /// Error text when the RID targets another operating system, else None.
    let hostRuntimeProblem (host: HostOperatingSystem) (runtimeIdentifier: string) : string option =
        match runtimeIdentifierProblem runtimeIdentifier with
        | Some problem -> Some problem
        | None ->
            let prefix = operatingSystemPrefix host
            let targetOs = runtimeIdentifier.Split('-').[0]
            if targetOs = prefix then
                None
            else
                Some(
                    sprintf
                        "host packaging cannot cross-package ReadyToRun %s from %s; run build.fsx package on the target OS (the 3-OS CI matrix covers win-x64, linux-x64, and osx-arm64)"
                        runtimeIdentifier
                        prefix
                )

    let assertHostRuntime (runtimeIdentifier: string) : unit =
        match currentOperatingSystem () with
        | None -> failwith "unsupported host operating system"
        | Some host ->
            match hostRuntimeProblem host runtimeIdentifier with
            | Some problem -> failwith problem
            | None -> ()
