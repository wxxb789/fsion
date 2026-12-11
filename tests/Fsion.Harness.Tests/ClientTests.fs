module Fsion.Harness.Tests.ClientTests

open System
open System.IO
open Xunit
open Fsion.Harness
open Fsion.Harness.Tests.Support

type ZigResolutionTests() =
    [<Fact>]
    member _.WindowsTriesEveryExecutableExtension() =
        Assert.Equal<string list>([ "zig.exe"; "zig.cmd"; "zig" ], Client.zigExecutableNames true)

    [<Fact>]
    member _.PosixTriesTheBareNameOnly() =
        Assert.Equal<string list>([ "zig" ], Client.zigExecutableNames false)

    [<Fact>]
    member _.PathCandidatesUseThePlatformSeparator() =
        let pathValue = String.Join(string Path.PathSeparator, [| "first"; "second" |])

        Assert.Equal<string list>(
            [ Path.Combine("first", "zig.exe")
              Path.Combine("first", "zig.cmd")
              Path.Combine("first", "zig")
              Path.Combine("second", "zig.exe")
              Path.Combine("second", "zig.cmd")
              Path.Combine("second", "zig") ],
            Client.zigPathCandidates pathValue true
        )

    [<Fact>]
    member _.EmptyPathEntriesAreIgnored() =
        let pathValue = String.Join(string Path.PathSeparator, [| "only"; "" |])
        Assert.Equal<string list>([ Path.Combine("only", "zig") ], Client.zigPathCandidates pathValue false)

    [<Fact>]
    member _.MiseRootsFollowTheDocumentedFallbackOrder() =
        let environment = Map.ofList [ "MISE_DATA_DIR", "mise-data"; "LOCALAPPDATA", "local-app-data" ]

        Assert.Equal<string list>(
            [ "mise-data"
              Path.Combine("home", ".local", "share", "mise")
              Path.Combine("local-app-data", "mise")
              "Q:/.tools/mise/data" ],
            Client.miseRootsFor true environment "home"
        )

    [<Fact>]
    member _.MiseRootsFallBackToTheProfileAndTheLocalToolDrive() =
        Assert.Equal<string list>(
            [ Path.Combine("home", ".local", "share", "mise"); "Q:/.tools/mise/data" ],
            Client.miseRootsFor true Map.empty "home"
        )

        Assert.Equal<string list>(
            [ Path.Combine("home", ".local", "share", "mise") ],
            Client.miseRootsFor false Map.empty "home"
        )

    [<Fact>]
    member _.EmptyMiseOverridesAreSkipped() =
        let environment = Map.ofList [ "MISE_DATA_DIR", ""; "LOCALAPPDATA", "" ]

        Assert.Equal<string list>(
            [ Path.Combine("home", ".local", "share", "mise"); "Q:/.tools/mise/data" ],
            Client.miseRootsFor true environment "home"
        )

    [<Fact>]
    member _.WindowsEnvironmentLookupIsCaseInsensitive() =
        let environment = Map.ofList [ "mise_data_dir", "mise-data"; "LocalAppData", "local-app-data" ]

        Assert.Equal<string list>(
            [ "mise-data"
              Path.Combine("home", ".local", "share", "mise")
              Path.Combine("local-app-data", "mise")
              "Q:/.tools/mise/data" ],
            Client.miseRootsFor true environment "home"
        )

    [<Fact>]
    member _.PosixEnvironmentLookupKeepsExactCase() =
        let environment = Map.ofList [ "mise_data_dir", "mise-data"; "LocalAppData", "local-app-data" ]

        Assert.Equal<string list>(
            [ Path.Combine("home", ".local", "share", "mise") ],
            Client.miseRootsFor false environment "home"
        )

    [<Fact>]
    member _.ExactCaseWinsAndTheLastInsensitiveMatchIsUsed() =
        let environment = Map.ofList [ "LOCALAPPDATA", "exact"; "LocalAppData", "other" ]
        Assert.Equal<string option>(Some "exact", Client.tryFindEnvironment true environment "LOCALAPPDATA")
        Assert.Equal<string option>(Some "other", Client.tryFindEnvironment true environment "localappdata")
        Assert.Equal<string option>(None, Client.tryFindEnvironment false environment "localappdata")

    [<Fact>]
    member _.MiseZigCandidatesUseThePinnedVersion() =
        Assert.Equal<string list>(
            [ Path.Combine("root", "installs", "zig", "0.17.1", "zig.exe")
              Path.Combine("root", "installs", "zig", "0.17.1", "zig") ],
            Client.zigMiseCandidates "root"
        )

type ZigTargetTests() =
    [<Theory>]
    [<InlineData("win-x64", "x86_64-windows", false, true)>]
    [<InlineData("win-arm64", "aarch64-windows", false, true)>]
    [<InlineData("linux-x64", "x86_64-linux", false, false)>]
    [<InlineData("linux-arm64", "aarch64-linux", false, false)>]
    [<InlineData("osx-x64", "x86_64-macos", true, false)>]
    [<InlineData("osx-arm64", "aarch64-macos", true, false)>]
    member _.RuntimeIdentifiersMapToZigTargets(runtimeIdentifier: string, target: string, linkLibc: bool, isWindows: bool) =
        let spec = Client.zigSpecFor runtimeIdentifier
        Assert.Equal(target, spec.Target)
        Assert.Equal(linkLibc, spec.LinkLibc)
        Assert.Equal(isWindows, spec.IsWin)

    [<Fact>]
    member _.UnsupportedRuntimeIdentifierFails() =
        let error = Assert.Throws<Exception>(fun () -> Client.zigSpecFor "freebsd-x64" |> ignore)
        Assert.Contains("unsupported RID for Zig client", error.Message)

type ProtocolAssemblyProbeTests() =
    [<Fact>]
    member _.ProbePrefersTheOutputDirectoryThenTheBuildOutput() =
        let candidates = Client.protocolAssemblyCandidates "repo" "out" "net10.0"
        Assert.Equal(2, List.length candidates)
        Assert.Equal(Path.Combine("out", "Fsion.Protocol.dll"), List.head candidates)

        Assert.Equal(
            Path.Combine("repo", "src", "Fsion.Protocol", "bin", "Release", "net10.0", "Fsion.Protocol.dll"),
            List.last candidates
        )

    [<Fact>]
    member _.ProbeFindsTheRestoredBuildOutput() =
        use temp = new TempDirectory()
        let repository = Path.Combine(temp.Path, "repo")
        let framework = "net10.0"

        let builtAssembly =
            Path.Combine(repository, "src", "Fsion.Protocol", "bin", "Release", framework, "Fsion.Protocol.dll")

        Support.writeText builtAssembly "stub"
        let outputDirectory = Path.Combine(temp.Path, "out")
        Directory.CreateDirectory outputDirectory |> ignore

        Assert.Equal(builtAssembly, Client.findProtocolAssembly repository outputDirectory framework None)

    [<Fact>]
    member _.ProbeUsesAnExplicitAssemblyPathWhenGiven() =
        use temp = new TempDirectory()
        let explicitPath = Path.Combine(temp.Path, "explicit", "Fsion.Protocol.dll")
        Support.writeText explicitPath "stub"

        Assert.Equal(
            explicitPath,
            Client.findProtocolAssembly temp.Path (Path.Combine(temp.Path, "out")) "net10.0" (Some explicitPath)
        )

    [<Fact>]
    member _.ProbeFailsWithoutABuiltAssembly() =
        use temp = new TempDirectory()

        let error =
            Assert.Throws<Exception>(fun () ->
                Client.findProtocolAssembly temp.Path (Path.Combine(temp.Path, "out")) "net10.0" None |> ignore)

        Assert.Contains("Fsion.Protocol.dll not found for net10.0", error.Message)

type FingerprintTests() =
    [<Fact>]
    member _.FingerprintNamesTheFrameworkAndTheProtocolMvid() =
        Assert.Equal("p7-net10.0-abcd1234", Client.fingerprint "net10.0" "abcd1234")
