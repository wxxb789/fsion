module Fsion.Harness.Tests.RepoTests

open System
open System.IO
open System.Text.Json
open Xunit
open Fsion.Harness
open Fsion.Harness.Tests.Support

let private assertHelpFrom (workingDirectory: string) : unit =
    let script = Path.Combine(repositoryRoot, "build.fsx")
    let result = Support.run workingDirectory "dotnet" [ "fsi"; script; "--"; "--help" ]
    Assert.True(result.ExitCode = 0, "build.fsx -- --help failed: " + result.Stderr)
    Assert.Contains("dotnet fsi build.fsx -- gate", result.Stdout)

let private createDirLinkOrJunction (linkPath: string) (targetDir: string) : unit =
    let created =
        try
            Directory.CreateSymbolicLink(linkPath, targetDir) |> ignore
            true
        with
        | :? UnauthorizedAccessException -> false
        | :? IOException -> false

    if not created then
        let parent = Path.GetDirectoryName linkPath
        let mklink = Support.run parent "cmd.exe" [ "/c"; "mklink"; "/J"; linkPath; targetDir ]
        Assert.True(mklink.ExitCode = 0, mklink.Stderr)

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
    member _.CanonicalPathResolvesNestedSymlinksIdempotentlyAndPreservesContainment() =
        use temp = new TempDirectory()
        let realBase = Path.Combine(temp.Path, "real-base")
        let realRepo = Path.Combine(realBase, "real-repo")
        Directory.CreateDirectory realRepo |> ignore
        Support.writeText (Path.Combine(realRepo, "hello.txt")) "clean\n"

        // Mimic macOS `/var -> /private/var`: baseAlias -> realBase, and
        // repoAlias -> baseAlias/real-repo (target itself passes through symlinked ancestor).
        let baseAlias = Path.Combine(temp.Path, "base-alias")
        createDirLinkOrJunction baseAlias realBase
        let repoAlias = Path.Combine(temp.Path, "repo-alias")
        createDirLinkOrJunction repoAlias (Path.Combine(baseAlias, "real-repo"))

        let expectedCanonical = Repo.canonicalPath realRepo
        let resolvedOnce = Repo.canonicalPath repoAlias
        let resolvedTwice = Repo.canonicalPath resolvedOnce

        assertSamePath expectedCanonical resolvedOnce
        Assert.Equal(resolvedOnce, resolvedTwice)

        match Secrets.tryResolveContainedRegularFile repoAlias "hello.txt" with
        | Ok(Some resolvedFile) -> assertSamePath (Path.Combine(realRepo, "hello.txt")) resolvedFile
        | other -> failwithf "expected contained regular file through nested symlink root, got %A" other

        let stageDir = Path.Combine(temp.Path, "stage")

        match Secrets.stageFiles repoAlias [ "hello.txt" ] stageDir with
        | Ok count -> Assert.Equal(1, count)
        | Error err -> failwithf "expected staging through nested symlink root to succeed, got %s" err

    [<Fact>]
    member _.CanonicalPathFailsClosedOnSymlinkLoop() =
        use temp = new TempDirectory()
        let linkA = Path.Combine(temp.Path, "loop-a")
        let linkB = Path.Combine(temp.Path, "loop-b")

        let created =
            try
                Directory.CreateSymbolicLink(linkA, linkB) |> ignore
                Directory.CreateSymbolicLink(linkB, linkA) |> ignore
                true
            with
            | :? UnauthorizedAccessException -> false
            | :? IOException -> false

        if created then
            let ex = Assert.Throws<Exception>(fun () -> Repo.canonicalPath linkA |> ignore)
            Assert.Contains("symlink resolution exceeded max depth", ex.Message)

    [<Fact>]
    member _.BuildScriptKeepsTheThinDispatcherShape() =
        let lines = File.ReadAllLines(Path.Combine(repositoryRoot, "build.fsx"))
        Assert.True(lines.Length <= 30, sprintf "build.fsx has %d lines; the dispatcher cap is 30" lines.Length)
        Assert.True(
            lines |> Array.exists (fun line -> line.StartsWith("#load \".harness/", StringComparison.Ordinal)),
            "build.fsx must load its modules from .harness/"
        )

        let loadedModules =
            lines
            |> Array.choose (fun line ->
                if line.StartsWith("#load \".harness/", StringComparison.Ordinal) && line.EndsWith("\"", StringComparison.Ordinal) then
                    Some(line.Substring("#load \".harness/".Length, line.Length - "#load \".harness/".Length - 1))
                else
                    None)
            |> Set.ofArray

        let actualModules =
            Directory.GetFiles(Path.Combine(repositoryRoot, ".harness"), "*.fs")
            |> Array.map Path.GetFileName
            |> Set.ofArray

        Assert.Equal<Set<string>>(actualModules, loadedModules)

        let fsproj = System.Xml.Linq.XDocument.Load(Path.Combine(repositoryRoot, ".harness", "Fsion.Harness.fsproj"))

        let compiledModules =
            fsproj.Descendants()
            |> Seq.filter (fun el -> el.Name.LocalName = "Compile")
            |> Seq.choose (fun el ->
                match el.Attribute(System.Xml.Linq.XName.Get "Include") with
                | null -> None
                | attr -> Some(Path.GetFileName attr.Value))
            |> Set.ofSeq

        Assert.Equal<Set<string>>(actualModules, compiledModules)

    [<Fact>]
    member _.HarnessReadmeAndSourcesRespectSizeCaps() =
        let readmeLines = File.ReadAllLines(Path.Combine(repositoryRoot, ".harness", "README.md"))
        Assert.True(readmeLines.Length <= 80, sprintf ".harness/README.md has %d lines; cap is 80" readmeLines.Length)

        for source in Directory.GetFiles(Path.Combine(repositoryRoot, ".harness"), "*.fs") do
            let count = (File.ReadAllLines source).Length
            Assert.True(count < 1000, sprintf "%s has %d LOC; cap is < 1000" (Path.GetFileName source) count)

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

    [<Fact>]
    member _.ListJsonAndInvalidFlagWorkFromTempDirectory() =
        use temp = new TempDirectory()
        let script = Path.Combine(repositoryRoot, "build.fsx")

        let listRes = Support.run temp.Path "dotnet" [ "fsi"; script; "--"; "--list"; "--json" ]
        Assert.True(listRes.ExitCode = 0, listRes.Stderr)
        use listDoc = JsonDocument.Parse listRes.Stdout
        Assert.Equal(1, listDoc.RootElement.GetProperty("schema_version").GetInt32())
        Assert.True(listDoc.RootElement.GetProperty("checks").GetArrayLength() >= 6)

        let hygieneRes = Support.run temp.Path "dotnet" [ "fsi"; script; "--"; "gate"; "--group"; "hygiene"; "--json" ]
        Assert.True(hygieneRes.ExitCode = 0, Proc.combined hygieneRes)
        use hygieneDoc = JsonDocument.Parse hygieneRes.Stdout
        Assert.Equal(1, hygieneDoc.RootElement.GetProperty("schema_version").GetInt32())
        Assert.True(hygieneDoc.RootElement.GetProperty("ok").GetBoolean())

        let badRes = Support.run temp.Path "dotnet" [ "fsi"; script; "--"; "gate"; "--bogus-flag" ]
        Assert.Equal(2, badRes.ExitCode)

    [<Fact>]
    member _.QuietClientBuildAndJsonGateEmitPureStdout() =
        let protocolDll =
            Path.Combine(repositoryRoot, "src", "Fsion.Protocol", "bin", "Release", "net10.0", "Fsion.Protocol.dll")

        if File.Exists protocolDll then
            use temp = new TempDirectory()
            let probeScript = Path.Combine(temp.Path, "probe_json_client.fsx")
            let outDir = Path.Combine(temp.Path, "client-out")

            let scriptBody =
                String.concat
                    "\n"
                    [ sprintf "#load \"%s\"" (Path.Combine(repositoryRoot, ".harness", "Output.fs").Replace("\\", "\\\\"))
                      sprintf "#load \"%s\"" (Path.Combine(repositoryRoot, ".harness", "MsBuild.fs").Replace("\\", "\\\\"))
                      sprintf "#load \"%s\"" (Path.Combine(repositoryRoot, ".harness", "Proc.fs").Replace("\\", "\\\\"))
                      sprintf "#load \"%s\"" (Path.Combine(repositoryRoot, ".harness", "Repo.fs").Replace("\\", "\\\\"))
                      sprintf "#load \"%s\"" (Path.Combine(repositoryRoot, ".harness", "Host.fs").Replace("\\", "\\\\"))
                      sprintf "#load \"%s\"" (Path.Combine(repositoryRoot, ".harness", "Client.fs").Replace("\\", "\\\\"))
                      sprintf "#load \"%s\"" (Path.Combine(repositoryRoot, ".harness", "LineEndings.fs").Replace("\\", "\\\\"))
                      sprintf "#load \"%s\"" (Path.Combine(repositoryRoot, ".harness", "Secrets.fs").Replace("\\", "\\\\"))
                      sprintf "#load \"%s\"" (Path.Combine(repositoryRoot, ".harness", "LockfileHygiene.fs").Replace("\\", "\\\\"))
                      sprintf "#load \"%s\"" (Path.Combine(repositoryRoot, ".harness", "LocGuard.fs").Replace("\\", "\\\\"))
                      sprintf "#load \"%s\"" (Path.Combine(repositoryRoot, ".harness", "Test.fs").Replace("\\", "\\\\"))
                      sprintf "#load \"%s\"" (Path.Combine(repositoryRoot, ".harness", "Gate.fs").Replace("\\", "\\\\"))
                      "open Fsion.Harness"
                      sprintf
                          "let built = Client.buildClientWithOptions true \"%s\" \"%s\" \"\" \"net10.0\" (Some \"%s\")"
                          (repositoryRoot.Replace("\\", "\\\\"))
                          (outDir.Replace("\\", "\\\\"))
                          (protocolDll.Replace("\\", "\\\\"))
                      "let spec : Gate.CheckSpec = { Id = \"zig-client\"; Title = \"Build unified Zig native client\"; Group = \"build\"; Required = true }"
                      "let outcome : Gate.CheckOutcome = { Id = spec.Id; Title = spec.Title; Status = Gate.Pass; Detail = built; Ms = 1L; Lines = [] }"
                      "let report = Gate.buildReport false [ spec ] [ outcome ]"
                      "System.Console.Out.WriteLine(Gate.formatJson report)" ]

            Support.writeText probeScript scriptBody
            let res = Support.run temp.Path "dotnet" [ "fsi"; probeScript ]
            Assert.True(res.ExitCode = 0, Proc.combined res)
            Assert.DoesNotContain("zig client ready:", res.Stdout)
            use doc = JsonDocument.Parse res.Stdout
            Assert.Equal(1, doc.RootElement.GetProperty("schema_version").GetInt32())
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean())
