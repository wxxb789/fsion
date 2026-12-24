module Fsion.Harness.Tests.InvocationTests

open System
open System.IO
open System.Text.Json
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
            Package.publishArguments repositoryRoot "net10.0" "win-x64" "stage" true
        )

    [<Fact>]
    member _.CrossArchitecturePublishDisablesReadyToRun() =
        let project = Path.Combine(repositoryRoot, "src", "fsiond", "fsiond.fsproj")

        Assert.Contains(
            "-p:PublishReadyToRun=false",
            Package.publishArguments repositoryRoot "net10.0" "win-arm64" "stage" false
        )

        Assert.Contains(
            project,
            Package.publishArguments repositoryRoot "net10.0" "win-arm64" "stage" false
        )

    [<Fact>]
    member _.ArchiveNamesUseCanonicalRuntimeIdentifiers() =
        Assert.Equal("fsion-win-x64-net10.0.zip", Package.archiveName "win-x64" "net10.0")
        Assert.Equal("fsion-win-arm64-net10.0.zip", Package.archiveName "win-arm64" "net10.0")
        Assert.Equal("fsion-linux-x64-net10.0.tar.gz", Package.archiveName "linux-x64" "net10.0")
        Assert.Equal("fsion-linux-arm64-net10.0.tar.gz", Package.archiveName "linux-arm64" "net10.0")
        Assert.Equal("fsion-osx-arm64-net10.0.tar.gz", Package.archiveName "osx-arm64" "net10.0")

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
        | Cli.Parsed(Cli.GateCommand("all", "", None, false)) -> ()
        | other -> failwithf "unexpected parse result: %A" other

    [<Fact>]
    member _.GateAcceptsAFrameworkAndFilter() =
        match Cli.parse [| "gate"; "--framework"; "net10.0"; "--filter"; "Category!=Perf" |] with
        | Cli.Parsed(Cli.GateCommand("net10.0", "Category!=Perf", None, false)) -> ()
        | other -> failwithf "unexpected parse result: %A" other

    [<Fact>]
    member _.GateAcceptsGroupAndJsonAndList() =
        match Cli.parse [| "gate"; "--group"; "hygiene"; "--json" |] with
        | Cli.Parsed(Cli.GateCommand("all", "", Some "hygiene", true)) -> ()
        | other -> failwithf "unexpected parse result: %A" other

        match Cli.parse [| "--list" |] with
        | Cli.Parsed(Cli.ListCommand false) -> ()
        | other -> failwithf "unexpected parse result: %A" other

        match Cli.parse [| "--list"; "--json" |] with
        | Cli.Parsed(Cli.ListCommand true) -> ()
        | other -> failwithf "unexpected parse result: %A" other

    [<Fact>]
    member _.UnknownGroupIsRejected() =
        match Cli.parse [| "gate"; "--group"; "nonexistent" |] with
        | Cli.UsageError(Some message) -> Assert.Contains("unknown group", message)
        | other -> failwithf "unexpected parse result: %A" other

    [<Fact>]
    member _.JsonReportSchemaAndRequiredRewritingWork() =
        let requiredSpec: Gate.CheckSpec =
            { Id = "build"; Title = "Build"; Group = "build"; Required = true }
        let secretsSpec: Gate.CheckSpec =
            { Id = "secrets"; Title = "Secrets"; Group = "hygiene"; Required = false }
        let skipRequired: Gate.CheckOutcome list =
            [ { Id = "build"; Title = "Build"; Status = Gate.Skip; Detail = "no tool"; Ms = 1L; Lines = [] } ]
        let reqReport = Gate.buildReport false [ requiredSpec ] skipRequired
        Assert.False reqReport.Ok
        Assert.Equal(Gate.Fail, reqReport.Checks.Head.Status)

        let skipSecrets: Gate.CheckOutcome list =
            [ { Id = "secrets"; Title = "Secrets"; Status = Gate.Skip; Detail = "missing"; Ms = 2L; Lines = [] } ]
        let localReport = Gate.buildReport false [ secretsSpec ] skipSecrets
        Assert.True localReport.Ok
        Assert.Equal<string list>([ "secrets" ], localReport.Partial)

        let ciReport = Gate.buildReport true [ secretsSpec ] skipSecrets
        Assert.False ciReport.Ok
        Assert.Equal(Gate.Fail, ciReport.Checks.Head.Status)

        let emptyReport = Gate.buildReport false [ requiredSpec ] []
        Assert.False emptyReport.Ok

        use doc = JsonDocument.Parse(Gate.formatJson localReport)
        Assert.Equal(1, doc.RootElement.GetProperty("schema_version").GetInt32())
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean())
        Assert.Equal("secrets", doc.RootElement.GetProperty("partial").[0].GetString())
        Assert.Equal("SKIP", doc.RootElement.GetProperty("checks").[0].GetProperty("status").GetString())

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

    [<Fact>]
    member _.FormalCommandAcceptsNoOptions() =
        match Cli.parse [| "formal" |] with
        | Cli.Parsed Cli.FormalCommand -> ()
        | other -> failwithf "unexpected parse result: %A" other

        match Cli.parse [| "formal"; "--framework"; "net10.0" |] with
        | Cli.UsageError(Some message) -> Assert.Contains("formal", message)
        | other -> failwithf "unexpected parse result: %A" other

type FormalHarnessTests() =
    [<Fact>]
    member _.QuintVersionPinRequiresExactMatch() =
        Assert.True(Formal.isExpectedQuintVersion "0.35.0")
        Assert.True(Formal.isExpectedQuintVersion " 0.35.0\n")
        Assert.False(Formal.isExpectedQuintVersion "0.35.0-beta.1")
        Assert.False(Formal.isExpectedQuintVersion "10.35.0")

    [<Fact>]
    member _.JavaMajorParserRequiresMajor25() =
        Assert.Equal(Some "25", Formal.parseJavaMajor "openjdk version \"25.0.5.1\" 2026-11-17 LTS")
        Assert.Equal(Some "21", Formal.parseJavaMajor "openjdk version \"21.0.5\" 2024-10-15 LTS")
        Assert.Equal(None, Formal.parseJavaMajor "no version here")

    [<Fact>]
    member _.ApplyMutationFailsClosedOnMissingOrDuplicateAnchors() =
        let spec = "  x == 0, // mutant:demo\n  y == 1,\n"
        let mutated = Formal.applyMutation spec "demo" "true, // mutant:demo"
        Assert.Equal("  true, // mutant:demo\n  y == 1,\n", mutated)

        Assert.Throws<Exception>(fun () -> Formal.applyMutation spec "missing" "true" |> ignore)
        |> ignore

        let dup = spec + spec
        Assert.Throws<Exception>(fun () -> Formal.applyMutation dup "demo" "true" |> ignore)
        |> ignore

type VersionBumpTests() =
    [<Theory>]
    [<InlineData("patch", "1.4.10")>]
    [<InlineData("minor", "1.5.0")>]
    [<InlineData("major", "2.0.0")>]
    member _.BumpRewritesOnlyTheVersionLine(level: string, expected: string) =
        let source = "const std = @import(\"std\");\npub const VERSION_STR = \"1.4.9\";\npub const OTHER = 1;\n"
        let updated, version = Version.bumpSource level source
        Assert.Equal(expected, version)
        Assert.Equal(source.Replace("1.4.9", expected), updated)

    [<Fact>]
    member _.BumpRejectsMissingOrDuplicateVersionLines() =
        Assert.ThrowsAny<Exception>(fun () -> Version.bumpSource "patch" "pub const X = 1;\n" |> ignore) |> ignore
        let twice = "pub const VERSION_STR = \"1.0.0\";\npub const VERSION_STR = \"1.0.0\";\n"
        Assert.ThrowsAny<Exception>(fun () -> Version.bumpSource "patch" twice |> ignore) |> ignore

    [<Fact>]
    member _.RepositoryVersionLineIsBumpable() =
        let source = File.ReadAllText(Path.Combine(repositoryRoot, Version.SourcePath))
        let _, version = Version.bumpSource "patch" source
        Assert.Matches(@"^\d+\.\d+\.\d+$", version)

    [<Fact>]
    member _.BumpVersionCommandRequiresOneKnownLevel() =
        match Cli.parse [| "bump-version"; "minor" |] with
        | Cli.Parsed(Cli.BumpVersionCommand "minor") -> ()
        | other -> failwithf "unexpected parse result: %A" other

        for argv in [ [| "bump-version" |]; [| "bump-version"; "huge" |]; [| "bump-version"; "patch"; "minor" |] ] do
            match Cli.parse argv with
            | Cli.UsageError(Some message) -> Assert.Contains("bump-version", message)
            | other -> failwithf "unexpected parse result for %A: %A" argv other

type ScriptPolicyTests() =
    [<Fact>]
    member _.PythonSourcesAreDetectedCaseInsensitively() =
        Assert.Equal<string list>(
            [ "bench/run.py"; "tools/X.PY" ],
            Gate.pythonSources [ "bench/run.py"; "bench/run-bench.fsx"; "tools/X.PY"; "py/readme.md"; "a.pyc.txt" ]
        )

    [<Fact>]
    member _.BenchTypecheckRunsTheEntrypointWithoutExecutingIt() =
        Assert.Equal<string list>([ "fsi"; "--typecheck-only"; "bench/run-bench.fsx" ], Gate.benchTypecheckArguments)
        Assert.True(File.Exists(Path.Combine(repositoryRoot, Gate.BenchEntrypoint)))

    [<Fact>]
    member _.RepositoryHasNoPythonSources() =
        let files = Support.run repositoryRoot "git" [ "ls-files"; "-co"; "--exclude-standard" ]
        Assert.Equal(0, files.ExitCode)
        Assert.Empty(Gate.pythonSources (Output.nonEmptyLines files.Stdout))
