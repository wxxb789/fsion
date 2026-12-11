module Fsion.Harness.Tests.MsBuildTests

open System
open System.IO
open Xunit
open Fsion.Harness.MsBuild

type MsBuildGuardTests() =
    [<Theory>]
    [<InlineData("build")>]
    [<InlineData("publish")>]
    [<InlineData("pack")>]
    member _.CapturedDotnetVerbsCarryBothGuards(verb: string) =
        Assert.Equal<string list>(
            [ verb; NodeReuseArgument; SharedCompilationArgument; "fsion.slnx" ],
            argumentsFor "dotnet" [ verb; "fsion.slnx" ]
        )

    [<Fact>]
    member _.ResolvedDotnetExecutableStillCarriesGuards() =
        let executable =
            Path.Combine("Program Files", "dotnet", if OperatingSystem.IsWindows() then "dotnet.exe" else "dotnet")

        Assert.Equal<string list>(
            [ "build"; NodeReuseArgument; SharedCompilationArgument; "fsion.slnx" ],
            argumentsFor executable [ "build"; "fsion.slnx" ]
        )

    [<Theory>]
    [<InlineData("restore")>]
    [<InlineData("format")>]
    [<InlineData("run")>]
    [<InlineData("clean")>]
    member _.OtherDotnetVerbsAreLeftAlone(verb: string) =
        Assert.Equal<string list>([ verb; "fsion.slnx" ], argumentsFor "dotnet" [ verb; "fsion.slnx" ])

    [<Fact>]
    member _.NonDotnetExecutablesAreLeftAlone() =
        Assert.Equal<string list>([ "build"; "fsion.slnx" ], argumentsFor "git" [ "build"; "fsion.slnx" ])

    [<Fact>]
    member _.DotnetTestWithNoBuildKeepsItsArgumentsBecauseTheRunnerForwardsUnknownSwitches() =
        let arguments = [ "test"; "tests/Fsion.Tests/Fsion.Tests.fsproj"; "--no-build"; "--filter"; "Category!=Perf" ]
        Assert.Equal<string list>(arguments, argumentsFor "dotnet" arguments)

    [<Fact>]
    member _.DotnetTestWithoutNoBuildCarriesOnlyTheSharedCompilationSwitch() =
        Assert.Equal<string list>(
            [ "test"; SharedCompilationArgument; "fsion.slnx"; "--no-restore" ],
            argumentsFor "dotnet" [ "test"; "fsion.slnx"; "--no-restore" ]
        )

    [<Fact>]
    member _.CallerSuppliedGuardsAreNotDuplicated() =
        let arguments = [ "build"; NodeReuseArgument; "/p:UseSharedCompilation=false"; "fsion.slnx" ]
        Assert.Equal<string list>(arguments, argumentsFor "dotnet" arguments)

    [<Fact>]
    member _.EnvironmentGuardAppliesToEveryGuardedDotnetVerb() =
        let guarded = environmentFor "dotnet" [ "test"; "fsion.slnx" ] Map.empty
        Assert.Equal<string option>(Some "1", Map.tryFind NodeReuseEnvironmentVariable guarded)
        Assert.Equal<string option>(Some "1", Map.tryFind ServerEnvironmentVariable guarded)
        Assert.True(environmentFor "dotnet" [ "restore"; "fsion.slnx" ] Map.empty |> Map.isEmpty)
        Assert.True(environmentFor "git" [ "build" ] Map.empty |> Map.isEmpty)

    [<Fact>]
    member _.OrderedEnvironmentCarriesBothGuardsForRunners() =
        let listed =
            listEnvironmentFor "dotnet" [ "test"; "fsion.slnx" ] [ "DOTNET_CLI_UI_LANGUAGE", "en" ]

        Assert.Equal<string option>(
            Some "1",
            listed |> List.tryFind (fun (key, _) -> key = NodeReuseEnvironmentVariable) |> Option.map snd
        )

        Assert.Equal<string option>(
            Some "1",
            listed |> List.tryFind (fun (key, _) -> key = ServerEnvironmentVariable) |> Option.map snd
        )

        Assert.Equal(3, List.length listed)
