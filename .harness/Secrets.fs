namespace Fsion.Harness

module Secrets =

    // Secret scanning stages tracked and untracked-non-ignored regular files into
    // a temporary directory with strict root-containment and symlink/reparse
    // rejection, then runs `gitleaks dir -v --redact=100` against the stage.

    open System
    open System.IO

    [<Literal>]
    let ConfigFileName = ".gitleaks.toml"

    type ScanStatus =
        | Pass of detail: string
        | Skip of reason: string
        | Fail of detail: string * lines: string list

    let private pathComparison =
        if OperatingSystem.IsWindows() then
            StringComparison.OrdinalIgnoreCase
        else
            StringComparison.Ordinal

    let private isReparseOrLink (path: string) : bool =
        try
            let attrs = File.GetAttributes path

            if (attrs &&& FileAttributes.ReparsePoint) <> enum 0 then
                true
            else
                let fi = FileInfo path
                not (isNull fi.LinkTarget)
        with _ ->
            try
                let di = DirectoryInfo path
                not (isNull di.LinkTarget)
            with _ ->
                false

    let private isInsideRoot (canonicalRoot: string) (candidate: string) : bool =
        let rootWithSep =
            if canonicalRoot.EndsWith(Path.DirectorySeparatorChar) then
                canonicalRoot
            else
                canonicalRoot + string Path.DirectorySeparatorChar

        candidate.StartsWith(rootWithSep, pathComparison)

    /// Validate that `relativePath` resolves strictly inside `repoRoot` with no
    /// directory traversal or symlink/reparse-point hop escaping the root.
    let tryResolveContainedRegularFile (repoRoot: string) (relativePath: string) : Result<string option, string> =
        if String.IsNullOrWhiteSpace relativePath then
            Ok None
        elif Path.IsPathRooted relativePath then
            Error(sprintf "staged path escapes repository root (rooted path): %s" relativePath)
        else
            let canonicalRoot = Repo.canonicalPath repoRoot
            let candidate = Path.GetFullPath(Path.Combine(canonicalRoot, relativePath))

            if not (isInsideRoot canonicalRoot candidate) then
                Error(sprintf "staged path escapes repository root: %s" relativePath)
            else
                // Walk every path segment under canonicalRoot FIRST so symlinked
                // directories, NTFS junctions, and dangling links are caught before
                // any File.Exists / Directory.Exists classification.
                let segments =
                    relativePath.Split([| '/'; '\\' |], StringSplitOptions.RemoveEmptyEntries)

                let mutable current = canonicalRoot
                let mutable linkProblem: string option = None
                let mutable idx = 0

                while linkProblem.IsNone && idx < segments.Length do
                    current <- Path.Combine(current, segments.[idx])

                    if isReparseOrLink current then
                        linkProblem <- Some(sprintf "symlink or reparse point rejected in secret scan: %s" relativePath)

                    idx <- idx + 1

                match linkProblem with
                | Some err -> Error err
                | None ->
                    if isReparseOrLink candidate then
                        Error(sprintf "symlink or reparse point rejected in secret scan: %s" relativePath)
                    elif Directory.Exists candidate then
                        Ok None
                    elif not (File.Exists candidate) then
                        Ok None
                    else
                        let canonicalCandidate = Repo.canonicalPath candidate

                        if not (isInsideRoot canonicalRoot canonicalCandidate) then
                            Error(sprintf "canonical path escapes repository root: %s" relativePath)
                        else
                            let info = FileInfo canonicalCandidate

                            if not (isNull info.LinkTarget) || (info.Attributes &&& FileAttributes.ReparsePoint) <> enum 0 then
                                Error(sprintf "symlink rejected in secret scan: %s" relativePath)
                            elif (info.Attributes &&& FileAttributes.Directory) <> enum 0 then
                                Ok None
                            else
                                Ok(Some canonicalCandidate)

    let listWorkingTreeFiles (repoRoot: string) : Result<string list, string> =
        let result =
            Proc.runCaptureIn repoRoot "git" [ "ls-files"; "-z"; "--cached"; "--others"; "--exclude-standard" ]

        if result.ExitCode <> 0 then
            Error(sprintf "git ls-files -z failed (%d): %s" result.ExitCode (Proc.combined result))
        elif result.Truncated then
            Error(sprintf "git ls-files -z output exceeded %d bytes; refusing partial secret scan" Proc.MaxCaptureBytes)
        else
            result.Stdout.Split([| '\000' |], StringSplitOptions.RemoveEmptyEntries)
            |> Array.toList
            |> Ok

    /// Stage regular working-tree files into `stageDir` with path-escape and symlink guards.
    let stageFiles (repoRoot: string) (relativePaths: string list) (stageDir: string) : Result<int, string> =
        Directory.CreateDirectory stageDir |> ignore
        let canonicalStageRoot = Repo.canonicalPath stageDir
        let mutable count = 0
        let mutable failure: string option = None

        for relativePath in relativePaths do
            if failure.IsNone then
                match tryResolveContainedRegularFile repoRoot relativePath with
                | Error err -> failure <- Some err
                | Ok None -> ()
                | Ok(Some sourcePath) ->
                    let destination = Path.GetFullPath(Path.Combine(canonicalStageRoot, relativePath))

                    if not (isInsideRoot canonicalStageRoot destination) then
                        failure <- Some(sprintf "staged destination escapes temp root: %s" relativePath)
                    else
                        let parent = Path.GetDirectoryName destination

                        if not (String.IsNullOrEmpty parent) then
                            Directory.CreateDirectory parent |> ignore

                        File.Copy(sourcePath, destination, true)
                        count <- count + 1

        match failure with
        | Some err -> Error err
        | None when count = 0 -> Error "0 files staged for secret scan; refusing vacuous pass"
        | None -> Ok count

    let gitleaksExecutableNames (isWindows: bool) : string list =
        if isWindows then [ "gitleaks.exe"; "gitleaks" ] else [ "gitleaks" ]

    let tryResolveGitleaks () : string option =
        let isWindows = OperatingSystem.IsWindows()
        let pathValue = Environment.GetEnvironmentVariable "PATH" |> Option.ofObj |> Option.defaultValue ""

        let fromPath =
            pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            |> Array.collect (fun directory ->
                gitleaksExecutableNames isWindows
                |> Array.ofList
                |> Array.map (fun name -> Path.Combine(directory, name)))
            |> Array.tryFind File.Exists

        match fromPath with
        | Some found -> Some found
        | None ->
            let userProfile = Environment.GetFolderPath Environment.SpecialFolder.UserProfile

            let roots =
                [ match Environment.GetEnvironmentVariable "MISE_DATA_DIR" |> Option.ofObj with
                  | Some dir when not (String.IsNullOrEmpty dir) -> yield dir
                  | _ -> ()
                  if not (String.IsNullOrEmpty userProfile) then
                      yield Path.Combine(userProfile, ".local", "share", "mise")
                  match Environment.GetEnvironmentVariable "LOCALAPPDATA" |> Option.ofObj with
                  | Some dir when not (String.IsNullOrEmpty dir) -> yield Path.Combine(dir, "mise")
                  | _ -> () ]

            roots
            |> List.tryPick (fun root ->
                let installsDir = Path.Combine(root, "installs", "gitleaks")

                if Directory.Exists installsDir then
                    Directory.GetDirectories installsDir
                    |> Array.sortDescending
                    |> Array.collect (fun verDir ->
                        gitleaksExecutableNames isWindows
                        |> Array.ofList
                        |> Array.map (fun name -> Path.Combine(verDir, name)))
                    |> Array.tryFind File.Exists
                else
                    None)

    let private isCi () : bool =
        let value = Environment.GetEnvironmentVariable "CI" |> Option.ofObj |> Option.defaultValue ""
        String.Equals(value, "true", StringComparison.OrdinalIgnoreCase) || value = "1"

    let runWithExecutable (gitleaksPath: string option) (repoRoot: string) : ScanStatus =
        let configPath = Path.Combine(repoRoot, ConfigFileName)

        if not (File.Exists configPath) then
            Fail(sprintf "missing required %s in %s" ConfigFileName repoRoot, [])
        else
            match gitleaksPath with
            | None ->
                let reason = "gitleaks not found on PATH (install gitleaks 8.30.1)"
                if isCi () then Fail(reason, []) else Skip reason
            | Some executable ->
                match listWorkingTreeFiles repoRoot with
                | Error err -> Fail(err, [])
                | Ok relativePaths ->
                    let stageDir =
                        Path.Combine(Path.GetTempPath(), "fsion-secrets-stage-" + Guid.NewGuid().ToString("N"))

                    try
                        match stageFiles repoRoot relativePaths stageDir with
                        | Error err -> Fail(err, [])
                        | Ok stagedCount ->
                            let canonicalStage = Repo.canonicalPath stageDir

                            let args =
                                [ "dir"
                                  canonicalStage
                                  "--config"
                                  configPath
                                  "-v"
                                  "--redact=100"
                                  "--no-banner" ]

                            let result = Proc.runCaptureIn repoRoot executable args

                            if result.ExitCode = 0 then
                                Pass(sprintf "%d staged files clean" stagedCount)
                            else
                                let lines =
                                    Proc.combined result
                                    |> Output.nonEmptyLines
                                    |> Array.truncate 40
                                    |> Array.toList

                                Fail(
                                    sprintf "gitleaks reported findings across %d staged files (exit %d)" stagedCount result.ExitCode,
                                    lines
                                )
                    finally
                        try
                            if Directory.Exists stageDir then
                                Directory.Delete(stageDir, true)
                        with _ ->
                            ()

    let run (repoRoot: string) : ScanStatus =
        runWithExecutable (tryResolveGitleaks ()) repoRoot

    let assertClean (repoRoot: string) : unit =
        match run repoRoot with
        | Pass detail -> printfn "secrets: %s" detail
        | Skip reason -> printfn "secrets: SKIP (%s)" reason
        | Fail(detail, lines) ->
            for line in lines do
                printfn "  %s" line

            failwithf "secret scan failed: %s" detail
