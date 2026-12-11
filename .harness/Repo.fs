namespace Fsion.Harness

module Repo =

    // The repository root is the nearest ancestor holding fsion.slnx. Resolution
    // starts at the harness location (the .harness source directory while FSI
    // loads these files, the assembly directory once compiled) and only then
    // falls back to the caller's current directory.

    open System
    open System.IO
    open System.Runtime.InteropServices
    open System.Text

    [<Literal>]
    let SolutionFileName = "fsion.slnx"

    [<DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)>]
    extern uint32 GetLongPathNameW(string shortPath, StringBuilder longPath, uint32 bufferLength)

    let private windowsLongPath (path: string) : string =
        try
            let buffer = StringBuilder(1024)
            let length = GetLongPathNameW(path, buffer, uint32 buffer.Capacity)

            if length = 0u then
                path
            elif int length < buffer.Capacity then
                buffer.ToString()
            else
                let exact = StringBuilder(int length + 1)
                let exactLength = GetLongPathNameW(path, exact, uint32 exact.Capacity)
                if exactLength > 0u then exact.ToString() else path
        with _ ->
            path

    let private tryResolveLink (path: string) : string option =
        try
            let info: FileSystemInfo =
                if Directory.Exists path then
                    DirectoryInfo path :> FileSystemInfo
                elif File.Exists path then
                    FileInfo path :> FileSystemInfo
                else
                    FileInfo path :> FileSystemInfo

            match info.ResolveLinkTarget(true) with
            | null -> None
            | target -> Some(Path.GetFullPath target.FullName)
        with _ ->
            None

    /// Resolve symlink/reparse hops across existing ancestor segments and the
    /// path itself (cross-platform, handling macOS `/var -> /private/var`,
    /// symlinked roots, and non-existent leaf paths under symlinked parents).
    let private resolveRealPath (fullPath: string) : string =
        let root = Path.GetPathRoot fullPath

        if String.IsNullOrEmpty root then
            fullPath
        else
            let relative = fullPath.Substring root.Length

            let segments =
                relative.Split([| Path.DirectorySeparatorChar; Path.AltDirectorySeparatorChar |], StringSplitOptions.RemoveEmptyEntries)

            let mutable current = root

            for segment in segments do
                let combined = Path.Combine(current, segment)

                current <-
                    match tryResolveLink combined with
                    | Some resolved -> resolved
                    | None -> combined

            Path.GetFullPath current

    /// Absolute path with symlinks resolved cross-platform and Windows 8.3 short
    /// segments expanded to their long form.
    let canonicalPath (path: string) : string =
        let full = Path.GetFullPath path
        let resolved = resolveRealPath full
        if OperatingSystem.IsWindows() then windowsLongPath resolved else resolved

    let tryFindRootFrom (startDirectory: string) : string option =
        let rec walk (directory: string) =
            if File.Exists(Path.Combine(directory, SolutionFileName)) then
                Some(canonicalPath directory)
            else
                match Directory.GetParent directory with
                | null -> None
                | parent -> walk parent.FullName

        walk (canonicalPath startDirectory)

    let tryFindRoot () : string option =
        tryFindRootFrom Environment.CurrentDirectory

    let harnessLocation () : string =
        let sourceDirectory = canonicalPath __SOURCE_DIRECTORY__
        if Directory.Exists sourceDirectory then sourceDirectory else canonicalPath AppContext.BaseDirectory

    let tryFindRootFromHarnessLocation () : string option =
        match tryFindRootFrom (harnessLocation ()) with
        | Some root -> Some root
        | None -> tryFindRoot ()

    let repoRoot () : string =
        match tryFindRootFromHarnessLocation () with
        | Some root -> root
        | None ->
            failwithf "could not locate '%s' above '%s'" SolutionFileName (harnessLocation ())
