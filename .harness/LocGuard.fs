namespace Fsion.Harness

module LocGuard =

    // Enforces a 1,000 LOC hard cap on hand-written source files while skipping
    // build outputs, generated artifacts, vendored trees, and binary files.

    open System
    open System.IO
    open System.Text

    [<Literal>]
    let HardCap = 1000

    type LocFinding =
        { Path: string
          LineCount: int }

    let private sourceExtensions =
        Set.ofList
            [ ".fs"
              ".fsi"
              ".fsx"
              ".cs"
              ".zig"
              ".py"
              ".qnt"
              ".ts"
              ".js"
              ".sh"
              ".ps1" ]

    let private excludedDirectorySegments =
        [ "obj/"
          "bin/"
          "artifacts/"
          ".git/"
          "node_modules/"
          "TestResults/"
          "vendor/"
          "third_party/"
          "bench/.work/"
          ".zig-cache/"
          "zig-out/" ]
        |> List.map (fun prefix -> prefix, "/" + prefix)

    let private generatedSuffixes =
        [ ".g.cs"
          ".g.fs"
          ".g.i.cs"
          ".designer.cs"
          ".designer.fs" ]

    let private normalizeRelativePath (relativePath: string) : string =
        relativePath.Replace('\\', '/').TrimStart('/')

    let isExcludedPath (relativePath: string) : bool =
        let normalized = normalizeRelativePath relativePath
        let fileName = Path.GetFileName normalized

        let inExcludedDir =
            excludedDirectorySegments
            |> List.exists (fun (prefix, segment) ->
                normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                || normalized.Contains(segment, StringComparison.OrdinalIgnoreCase))

        let isGeneratedName =
            generatedSuffixes
            |> List.exists (fun suffix -> fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            || fileName.Contains(".generated.", StringComparison.OrdinalIgnoreCase)

        inExcludedDir || isGeneratedName

    let isHandWrittenSource (relativePath: string) : bool =
        if isExcludedPath relativePath then
            false
        else
            let ext = Path.GetExtension relativePath
            sourceExtensions.Contains(ext.ToLowerInvariant())

    let tryCountTextLines (fullPath: string) : int option =
        let bytes = File.ReadAllBytes fullPath

        if Array.IndexOf(bytes, 0uy) >= 0 then
            None
        else
            let text = Encoding.UTF8.GetString bytes
            let mutable count = 0

            for ch in text do
                if ch = '\n' then
                    count <- count + 1

            let total =
                if text.Length > 0 && not (text.EndsWith('\n')) then
                    count + 1
                else
                    count

            Some total

    let formatFinding (finding: LocFinding) : string =
        sprintf "%s: %d lines (cap %d)" finding.Path finding.LineCount HardCap

    let scanFiles (repoRoot: string) (relativePaths: string list) : Result<int * LocFinding list, string> =
        if relativePaths.IsEmpty then
            Error "0 tracked files found; refusing vacuous LOC guard pass"
        else
            let mutable scanned = 0
            let findings = ResizeArray<LocFinding>()

            for rawPath in relativePaths do
                let relativePath = normalizeRelativePath rawPath

                if isHandWrittenSource relativePath then
                    let fullPath = Path.Combine(repoRoot, relativePath)

                    if File.Exists fullPath then
                        match tryCountTextLines fullPath with
                        | None -> ()
                        | Some lineCount ->
                            scanned <- scanned + 1

                            if lineCount > HardCap then
                                findings.Add { Path = relativePath; LineCount = lineCount }

            let sorted =
                findings
                |> Seq.sortBy (fun f -> f.Path)
                |> Seq.toList

            Ok(scanned, sorted)

    let scanDirectory (root: string) : int * LocFinding list =
        let relativePaths =
            Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            |> Seq.map (fun fullPath -> Path.GetRelativePath(root, fullPath) |> normalizeRelativePath)
            |> Seq.sort
            |> Seq.toList

        if relativePaths.IsEmpty then
            0, []
        else
            match scanFiles root relativePaths with
            | Ok result -> result
            | Error _ -> 0, []

    let scanRepository (repoRoot: string) : Result<int * LocFinding list, string> =
        let result = Proc.runCaptureIn repoRoot "git" [ "ls-files"; "-z"; "--cached"; "--others"; "--exclude-standard" ]

        if result.ExitCode <> 0 then
            Error(sprintf "git ls-files -z failed (%d): %s" result.ExitCode (Proc.combined result))
        elif result.Truncated then
            Error(sprintf "git ls-files -z output exceeded %d bytes; refusing partial LOC scan" Proc.MaxCaptureBytes)
        else
            let paths =
                result.Stdout.Split([| '\000' |], StringSplitOptions.RemoveEmptyEntries)
                |> Array.toList

            scanFiles repoRoot paths
