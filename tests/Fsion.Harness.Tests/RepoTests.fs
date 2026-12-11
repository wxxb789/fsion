module Fsion.Harness.Tests.RepoTests

open System
open System.IO
open Xunit
open Fsion.Harness
open Fsion.Harness.Tests.Support

let private assertHelpFrom (workingDirectory: string) : unit =
    let script = Path.Combine(repositoryRoot, "build.fsx")
    let result = Support.run workingDirectory "dotnet" [ "fsi"; script; "--"; "--help" ]
    Assert.True(result.ExitCode = 0, "build.fsx -- --help failed: " + result.Stderr)
    Assert.Contains("dotnet fsi build.fsx -- gate", result.Stdout)

type RootResolutionTests() =
    [<Fact>]
    member _.RepositoryRootHoldsTheSolutionMarker() =
        Assert.True(
            File.Exists(Path.Combine(repositoryRoot, Repo.SolutionFileName)),
            "the resolved root does not contain " + Repo.SolutionFileName
        )

    [<Fact>]
    member _.NestedDirectoryResolvesToTheRepositoryRoot() =
        let nested = Path.Combine(repositoryRoot, "tests", "Fsion.Harness.Tests", "bin", "Release")

        match Repo.tryFindRootFrom nested with
        | Some root -> assertSamePath repositoryRoot root
        | None -> failwith "root resolution failed from a nested repository directory"

    [<Fact>]
    member _.HarnessLocationResolvesToTheRepositoryRoot() =
        match Repo.tryFindRootFromHarnessLocation () with
        | Some root -> assertSamePath repositoryRoot root
        | None -> failwith "root resolution failed from the harness location"

    [<Fact>]
    member _.ShortPathFormsCanonicalizeToTheSameRoot() =
        let shortRoot = Support.shortPath repositoryRoot
        assertSamePath repositoryRoot shortRoot

        match Repo.tryFindRootFrom shortRoot with
        | Some root -> assertSamePath repositoryRoot root
        | None -> failwith "root resolution failed from the short path form"

    [<Fact>]
    member _.CanonicalPathCollapsesWindowsShortSegments() =
        let shortRoot = Support.shortPath repositoryRoot

        if shortRoot <> repositoryRoot then
            Assert.True(
                String.Equals(Repo.canonicalPath repositoryRoot, Repo.canonicalPath shortRoot, StringComparison.OrdinalIgnoreCase),
                sprintf "canonicalPath did not expand '%s' to '%s'" shortRoot repositoryRoot
            )

    [<Fact>]
    member _.TemporaryDirectoryIsOutsideAnyRepository() =
        let temporary = Path.Combine(Path.GetTempPath(), "fsion-harness-absent-" + Guid.NewGuid().ToString("N"))
        Assert.Equal<string option>(None, Repo.tryFindRootFrom temporary)

    [<Fact>]
    member _.BuildScriptKeepsTheThinDispatcherShape() =
        let lines = File.ReadAllLines(Path.Combine(repositoryRoot, "build.fsx"))
        Assert.True(lines.Length <= 40, sprintf "build.fsx has %d lines; the dispatcher cap is 40" lines.Length)
        Assert.True(
            lines |> Array.exists (fun line -> line.StartsWith("#load \".harness/", StringComparison.Ordinal)),
            "build.fsx must load its modules from .harness/"
        )

    [<Fact>]
    member _.DispatcherRunsFromTheRepositoryRoot() =
        assertHelpFrom repositoryRoot

    [<Fact>]
    member _.DispatcherRunsFromARepositorySubdirectory() =
        assertHelpFrom (Path.Combine(repositoryRoot, "tests"))

    [<Fact>]
    member _.DispatcherRunsFromTheTempDirectory() =
        use temp = new TempDirectory()
        assertHelpFrom temp.Path
