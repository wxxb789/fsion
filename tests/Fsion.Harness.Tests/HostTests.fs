module Fsion.Harness.Tests.HostTests

open System
open System.Runtime.InteropServices
open Xunit
open Fsion.Harness

type RuntimeIdentifierTests() =
    [<Fact>]
    member _.MatchingHostRuntimeIdentifiersAreAccepted() =
        Assert.Equal<string option>(None, Host.hostRuntimeProblem Host.Windows "win-x64")
        Assert.Equal<string option>(None, Host.hostRuntimeProblem Host.Windows "win-arm64")
        Assert.Equal<string option>(None, Host.hostRuntimeProblem Host.Linux "linux-x64")
        Assert.Equal<string option>(None, Host.hostRuntimeProblem Host.MacOS "osx-arm64")

    [<Fact>]
    member _.CrossOperatingSystemPackagingIsRejected() =
        match Host.hostRuntimeProblem Host.Windows "linux-x64" with
        | Some problem -> Assert.Contains("cannot cross-package ReadyToRun linux-x64 from win", problem)
        | None -> failwith "expected a cross-packaging problem"

    [<Theory>]
    [<InlineData("")>]
    [<InlineData("win")>]
    [<InlineData("windows-x64")>]
    [<InlineData("win-x64-extra")>]
    [<InlineData("win-")>]
    member _.MalformedRuntimeIdentifiersAreRejected(runtimeIdentifier: string) =
        match Host.runtimeIdentifierProblem runtimeIdentifier with
        | Some problem -> Assert.Contains("invalid runtime identifier", problem)
        | None -> failwith "expected an invalid runtime identifier problem"

    [<Fact>]
    member _.KnownArchitecturesMapToRuntimeArchitectures() =
        Assert.Equal<string option>(Some "x64", Host.architectureName Architecture.X64)
        Assert.Equal<string option>(Some "arm64", Host.architectureName Architecture.Arm64)
        Assert.Equal<string option>(Some "x86", Host.architectureName Architecture.X86)
        Assert.Equal<string option>(None, Host.architectureName Architecture.Wasm)
        Assert.Equal("win-x64", Host.hostRuntimeIdentifierFor Host.Windows Architecture.X64)
        Assert.Equal("osx-arm64", Host.hostRuntimeIdentifierFor Host.MacOS Architecture.Arm64)
        Assert.Equal("linux-x86", Host.hostRuntimeIdentifierFor Host.Linux Architecture.X86)

    [<Fact>]
    member _.UnknownArchitectureFails() =
        Assert.Throws<Exception>(fun () -> Host.hostRuntimeIdentifierFor Host.Linux Architecture.Wasm |> ignore)
        |> ignore

    [<Fact>]
    member _.TheCurrentHostHasARuntimeIdentifier() =
        Assert.True((Host.currentOperatingSystem ()).IsSome)
        Assert.Contains("-", Host.hostRuntimeIdentifier ())
