module Fsion.Harness.Tests.InvocationTests

open System
open System.IO
open Xunit
open Fsion.Harness
open Fsion.Harness.Tests.Support

type GateArgumentTests() =
    [<Fact>]
    member _.AllFrameworksBuildsTheSolutionOnce() =
        Assert.Equal<string list>([ "build"; "fsion.slnx"; "-c"; "Release" ], Gate.buildArguments "all")

    [<Fact>]
    member _.NarrowFrameworkPinsTargetFrameworks() =
        Assert.Equal<string list>(
            [ "build"; "fsion.slnx"; "-c"; "Release"; "-p:TargetFrameworks=net10.0" ],
            Gate.buildArguments "net10.0"
        )

    [<Fact>]
    member _.TestArgumentsUseReleaseNoBuildAndAnOptionalFilter() =
        Assert.Equal<string list>(
            [ "test"; Test.Project; "-c"; "Release"; "-f"; "net11.0"; "--no-build"; "--filter"; "Category!=Perf" ],
            Gate.testArguments "net11.0" "Category!=Perf"
        )

        Assert.Equal<string list>(
            [ "test"; Test.Project; "-c"; "Release"; "-f"; "net11.0"; "--no-build" ],
            Gate.testArguments "net11.0" ""
        )

    [<Fact>]
    member _.HarnessTestsRunWithoutAPerformanceFilter() =
        Assert.Equal<string list>(
            [ "test"; Test.HarnessProject; "-c"; "Release"; "-f"; "net10.0"; "--no-build" ],
            Gate.harnessTestArguments "net10.0"
        )

    [<Fact>]
    member _.FrameworkSetsCoverBothTargetFrameworks() =
        Assert.Equal<string list>([ "net10.0"; "net11.0" ], Gate.frameworks "all")
        Assert.Equal<string list>([ "net11.0" ], Gate.frameworks "net11.0")

type PackageArgumentTests() =
    [<Fact>]
    member _.PublishArgumentsAreFrameworkDependentReadyToRunIntoTheStage() =
        let project = Path.Combine(repositoryRoot, "src", "fsiond", "fsiond.fsproj")

        Assert.Equal<string list>(
            [ "publish"
              project
              "-c"; "Release"
              "-f"; "net10.0"
              "-r"; "win-x64"
              "--self-contained"; "false"
              "-p:PublishReadyToRun=true"
              "-o"; "stage" ],
            Package.publishArguments repositoryRoot "net10.0" "win-x64" "stage"
        )

    [<Fact>]
    member _.BundleReadmeNamesBothBinariesAndTheRuntime() =
        let text = Package.readme "win-x64" "net10.0" "fsion.exe" "fsiond.exe"
        Assert.Contains("fsion.exe   Zero-CRT native Zig thin client", text)
        Assert.Contains("fsiond.exe   fsiond daemon", text)
        Assert.Contains("fsion.exe path\\to\\script.fsx", text)

    [<Fact>]
    member _.CleanBundleHasNoHarnessArtifacts() =
        use temp = new TempDirectory()
        Support.writeText (Path.Combine(temp.Path, "fsiond.exe")) "stub"
        Support.writeText (Path.Combine(temp.Path, "README.txt")) "stub"
        Assert.Empty(Package.harnessArtifacts temp.Path)

    [<Fact>]
    member _.HarnessDirectoryInTheBundleIsRejected() =
        use temp = new TempDirectory()
        Support.writeText (Path.Combine(temp.Path, ".harness", "README.md")) "leak"

        let error = Assert.Throws<Exception>(fun () -> Package.assertNoHarnessInBundle temp.Path)
        Assert.Contains("packaged bundle contains harness files", error.Message)

type CliParseTests() =
    [<Fact>]
    member _.GateDefaultsToAllFrameworks() =
        match Cli.parse [| "gate" |] with
        | Cli.Parsed(Cli.GateCommand("all", "")) -> ()
        | other -> failwithf "unexpected parse result: %A" other

    [<Fact>]
    member _.GateAcceptsAFrameworkAndFilter() =
        match Cli.parse [| "gate"; "--framework"; "net10.0"; "--filter"; "Category!=Perf" |] with
        | Cli.Parsed(Cli.GateCommand("net10.0", "Category!=Perf")) -> ()
        | other -> failwithf "unexpected parse result: %A" other

    [<Fact>]
    member _.ClientRequiresAnOutputDirectory() =
        match Cli.parse [| "client" |] with
        | Cli.UsageError(Some message) -> Assert.Equal("client requires --output <dir>", message)
        | other -> failwithf "unexpected parse result: %A" other

    [<Fact>]
    member _.UnsupportedFrameworkIsRejected() =
        match Cli.parse [| "gate"; "--framework"; "net9.0" |] with
        | Cli.UsageError(Some message) -> Assert.Contains("invalid --framework: net9.0", message)
        | other -> failwithf "unexpected parse result: %A" other

    [<Fact>]
    member _.UnknownOptionIsRejected() =
        match Cli.parse [| "gate"; "--nope" |] with
        | Cli.UsageError(Some message) -> Assert.Equal("unknown option: --nope", message)
        | other -> failwithf "unexpected parse result: %A" other

    [<Fact>]
    member _.MissingCommandIsAUsageError() =
        match Cli.parse [||] with
        | Cli.UsageError None -> ()
        | other -> failwithf "unexpected parse result: %A" other

    [<Fact>]
    member _.ExplicitHelpSucceeds() =
        match Cli.parse [| "build.fsx"; "--"; "--help" |] with
        | Cli.Help -> ()
        | other -> failwithf "unexpected parse result: %A" other

    [<Fact>]
    member _.HelpCombinedWithOtherArgumentsIsAUsageError() =
        for argv in
            [ [| "gate"; "--help" |]
              [| "--help"; "--bogus" |]
              [| "help"; "gate" |] ] do
            match Cli.parse argv with
            | Cli.UsageError(Some message) -> Assert.Contains("help", message)
            | other -> failwithf "unexpected parse result for %A: %A" argv other

    [<Fact>]
    member _.PackageDefaultsToNet10() =
        match Cli.parse [| "package" |] with
        | Cli.Parsed(Cli.PackageCommand("net10.0", "", "", false)) -> ()
        | other -> failwithf "unexpected parse result: %A" other
