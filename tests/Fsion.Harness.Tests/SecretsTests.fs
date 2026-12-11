module Fsion.Harness.Tests.SecretsTests

open System
open System.IO
open Xunit
open Fsion.Harness
open Fsion.Harness.Tests.Support

let private initGitRepo (dir: string) =
    let r1 = Support.run dir "git" [ "init"; "-q" ]
    Assert.True(r1.ExitCode = 0, r1.Stderr)
    let r2 = Support.run dir "git" [ "config"; "user.email"; "test@example.com" ]
    Assert.True(r2.ExitCode = 0, r2.Stderr)
    let r3 = Support.run dir "git" [ "config"; "user.name"; "test" ]
    Assert.True(r3.ExitCode = 0, r3.Stderr)

let private syntheticToken () =
    // Assembled dynamically so the test file itself does not match secret rules.
    "ghp" + "_" + "A1b2C3d4E5f6G7h8I9j0K1l2M3n4O5p6Q7r8"

type SecretsStagingTests() =
    [<Fact>]
    member _.MissingGitleaksConfigFailsClosed() =
        use temp = new TempDirectory()
        initGitRepo temp.Path
        Support.writeText (Path.Combine(temp.Path, "hello.txt")) "clean\n"

        match Secrets.runWithExecutable (Some "gitleaks") temp.Path with
        | Secrets.Fail(detail, _) -> Assert.Contains(Secrets.ConfigFileName, detail)
        | other -> failwithf "expected Fail on missing .gitleaks.toml, got %A" other

    [<Fact>]
    member _.ZeroStagedFilesFailsClosed() =
        use temp = new TempDirectory()
        let stageDir = Path.Combine(temp.Path, "stage")

        match Secrets.stageFiles temp.Path [] stageDir with
        | Error err -> Assert.Contains("0 files staged", err)
        | Ok count -> failwithf "expected vacuous stage error, got %d" count

    [<Fact>]
    member _.TraversalAndRootedPathsAreRejected() =
        use temp = new TempDirectory()
        let stageDir = Path.Combine(temp.Path, "stage")

        match Secrets.stageFiles temp.Path [ "../escape.txt" ] stageDir with
        | Error err -> Assert.Contains("escapes repository root", err)
        | Ok _ -> failwith "expected path traversal rejection"

        let rooted = Path.Combine(temp.Path, "rooted.txt")
        Support.writeText rooted "x"

        match Secrets.stageFiles temp.Path [ rooted ] stageDir with
        | Error err -> Assert.Contains("escapes repository root", err)
        | Ok _ -> failwith "expected rooted path rejection"

    [<Fact>]
    member _.SymlinkEscapeIsRejected() =
        use temp = new TempDirectory()
        let repoDir = Path.Combine(temp.Path, "repo")
        let outsideFile = Path.Combine(temp.Path, "outside.txt")
        let stageDir = Path.Combine(temp.Path, "stage")
        Directory.CreateDirectory repoDir |> ignore
        Support.writeText outsideFile "outside-secret"
        let linkPath = Path.Combine(repoDir, "escape-link.txt")

        let created =
            try
                File.CreateSymbolicLink(linkPath, outsideFile) |> ignore
                true
            with
            | :? UnauthorizedAccessException -> false
            | :? IOException -> false

        if created then
            match Secrets.stageFiles repoDir [ "escape-link.txt" ] stageDir with
            | Error err -> Assert.Contains("symlink or reparse point rejected", err)
            | Ok _ -> failwith "expected symlink escape rejection"
        else
            // Fallback on unprivileged Windows hosts without Developer Mode:
            // NTFS directory junctions do not require elevation and carry ReparsePoint.
            let outsideDir = Path.Combine(temp.Path, "outside-dir")
            Directory.CreateDirectory outsideDir |> ignore
            Support.writeText (Path.Combine(outsideDir, "secret.txt")) "outside"
            let junctionPath = Path.Combine(repoDir, "escape-dir")
            let mklink = Support.run repoDir "cmd.exe" [ "/c"; "mklink"; "/J"; junctionPath; outsideDir ]
            Assert.True(mklink.ExitCode = 0, mklink.Stderr)

            match Secrets.stageFiles repoDir [ Path.Combine("escape-dir", "secret.txt") ] stageDir with
            | Error err -> Assert.Contains("symlink or reparse point rejected", err)
            | Ok _ -> failwith "expected junction reparse point rejection"

    [<Fact>]
    member _.GitleaksCatchesSyntheticSecretAndIgnoresGitignoredSecret() =
        match Secrets.tryResolveGitleaks () with
        | None -> ()
        | Some gitleaks ->
            use temp = new TempDirectory()
            initGitRepo temp.Path
            let config = File.ReadAllText(Path.Combine(repositoryRoot, ".gitleaks.toml"))
            Support.writeText (Path.Combine(temp.Path, ".gitleaks.toml")) config
            Support.writeText (Path.Combine(temp.Path, ".gitignore")) "ignored.env\n"
            Support.writeText (Path.Combine(temp.Path, "clean.txt")) "hello world\n"
            Support.writeText (Path.Combine(temp.Path, "ignored.env")) ("TOKEN=" + syntheticToken () + "\n")

            match Secrets.runWithExecutable (Some gitleaks) temp.Path with
            | Secrets.Pass detail -> Assert.Contains("clean", detail)
            | other -> failwithf "expected Pass when secret is gitignored, got %A" other

            Support.writeText (Path.Combine(temp.Path, "leaked.txt")) ("TOKEN=" + syntheticToken () + "\n")

            match Secrets.runWithExecutable (Some gitleaks) temp.Path with
            | Secrets.Fail(detail, lines) ->
                Assert.Contains("gitleaks reported findings", detail)
                let joined = String.concat "\n" lines
                Assert.DoesNotContain(syntheticToken (), joined)
            | other -> failwithf "expected Fail on synthetic secret, got %A" other

    [<Fact>]
    member _.RepositoryPassesSecretScan() =
        match Secrets.run repositoryRoot with
        | Secrets.Pass _ -> ()
        | Secrets.Skip _ -> ()
        | Secrets.Fail(detail, lines) -> failwithf "repository secret scan failed: %s\n%s" detail (String.concat "\n" lines)
