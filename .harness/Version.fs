namespace Fsion.Harness

module Version =

    open System
    open System.IO
    open System.Text.RegularExpressions

    let SourcePath = Path.Combine("src", "fsion-client", "common.zig")

    let private versionLine =
        Regex(@"^pub const VERSION_STR = ""(\d+)\.(\d+)\.(\d+)"";$", RegexOptions.Multiline)

    let isLevel (level: string) : bool =
        level = "patch" || level = "minor" || level = "major"

    let bumpVersion (level: string) (major: int, minor: int, patch: int) : int * int * int =
        match level with
        | "patch" -> major, minor, patch + 1
        | "minor" -> major, minor + 1, 0
        | "major" -> major + 1, 0, 0
        | other -> failwithf "unsupported bump: %s" other

    /// Rewrites the single `VERSION_STR` line and returns the updated text with the new version.
    let bumpSource (level: string) (text: string) : string * string =
        let matches = versionLine.Matches text

        if matches.Count <> 1 then
            failwithf "expected exactly one semver VERSION_STR in %s, found %d" SourcePath matches.Count

        let groups = matches.[0].Groups
        let major, minor, patch = bumpVersion level (int groups.[1].Value, int groups.[2].Value, int groups.[3].Value)
        let version = sprintf "%d.%d.%d" major minor patch
        let line = sprintf "pub const VERSION_STR = \"%s\";" version
        text.Substring(0, matches.[0].Index) + line + text.Substring(matches.[0].Index + matches.[0].Length), version

    /// Bumps `VERSION_STR` in place, keeping LF endings, and appends `version`/`tag` to `$GITHUB_OUTPUT` when set.
    let run (repoRoot: string) (level: string) : int =
        let path = Path.Combine(repoRoot, SourcePath)
        let updated, version = bumpSource level (File.ReadAllText path)

        if updated.Contains '\r' then
            failwithf "%s must stay LF-only" SourcePath

        File.WriteAllText(path, updated, Text.UTF8Encoding(false))

        match Environment.GetEnvironmentVariable "GITHUB_OUTPUT" with
        | null
        | "" -> ()
        | output -> File.AppendAllText(output, sprintf "version=%s\ntag=v%s\n" version version)

        Console.WriteLine("Bumped VERSION_STR to " + version)
        0
