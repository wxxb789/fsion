namespace Fsion.Harness

module LineEndings =

    open System
    open System.IO
    open System.Text.RegularExpressions

    // Every tracked text file must be stored and checked out with LF. The index
    // and worktree columns of `git ls-files --eol` are checked, so a CRLF file
    // that git could normalize on the next checkout still fails here.

    let private trackedEolPattern = Regex(@"^i/(lf|none)\s+w/(lf|none)?\s", RegexOptions.Compiled)

    /// The `git ls-files --eol` lines whose index or worktree entry is not LF.
    let trackedEolProblems (lines: string seq) : string list =
        lines
        |> Seq.filter (fun line -> not (trackedEolPattern.IsMatch line))
        |> List.ofSeq

    /// Relative paths of text files that contain a CR byte; binary files (a NUL
    /// byte) are skipped because their line endings carry no text meaning.
    let crTextFiles (root: string) (relativePaths: string seq) : string list =
        [ for relativePath in relativePaths do
              let fullPath = Path.Combine(root, relativePath)
              if File.Exists fullPath then
                  let bytes = File.ReadAllBytes fullPath
                  let isBinary = Array.IndexOf(bytes, 0uy) >= 0
                  if not isBinary && Array.IndexOf(bytes, 13uy) >= 0 then
                      yield relativePath ]

    let assertLineEndings (repoRoot: string) : unit =
        let eol = Proc.runCaptureIn repoRoot "git" [ "ls-files"; "--eol" ]

        if eol.ExitCode <> 0 then
            failwithf "git ls-files --eol failed (%d): %s" eol.ExitCode eol.Stderr

        let eolLines = Output.nonEmptyLines eol.Stdout
        let badTracked = trackedEolProblems eolLines

        if not badTracked.IsEmpty then
            for line in badTracked do
                printfn "bad tracked eol: %s" line

            failwithf "git ls-files --eol reported %d non-LF entry/entries" badTracked.Length

        let files = Proc.runCaptureIn repoRoot "git" [ "ls-files"; "-co"; "--exclude-standard" ]

        if files.ExitCode <> 0 then
            failwithf "git ls-files -co failed (%d): %s" files.ExitCode files.Stderr

        let fileLines = Output.nonEmptyLines files.Stdout
        let badFiles = crTextFiles repoRoot fileLines

        if not badFiles.IsEmpty then
            for path in badFiles do
                printfn "CR byte in text file: %s" path

            failwithf "%d text file(s) contain CR bytes" badFiles.Length

        printfn "line endings: %d tracked and %d non-ignored files clean" eolLines.Length fileLines.Length
