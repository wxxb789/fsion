namespace Fsion.Harness

module Repo =

    // The repository root is the nearest ancestor holding fsion.slnx. Resolution
    // starts at the harness location (the .harness source directory while FSI
    // loads these files, the assembly directory once compiled) and only then
    // falls back to the caller's current directory.

    open System
    open System.IO

    [<Literal>]
    let SolutionFileName = "fsion.slnx"

    let tryFindRootFrom (startDirectory: string) : string option =
        let rec walk (directory: string) =
            if File.Exists(Path.Combine(directory, SolutionFileName)) then
                Some directory
            else
                match Directory.GetParent directory with
                | null -> None
                | parent -> walk parent.FullName

        walk (Path.GetFullPath startDirectory)

    let tryFindRoot () : string option =
        tryFindRootFrom Environment.CurrentDirectory

    let harnessLocation () : string =
        let sourceDirectory = Path.GetFullPath __SOURCE_DIRECTORY__
        if Directory.Exists sourceDirectory then sourceDirectory else AppContext.BaseDirectory

    let tryFindRootFromHarnessLocation () : string option =
        match tryFindRootFrom (harnessLocation ()) with
        | Some root -> Some root
        | None -> tryFindRoot ()

    let repoRoot () : string =
        match tryFindRootFromHarnessLocation () with
        | Some root -> root
        | None ->
            failwithf "could not locate '%s' above '%s'" SolutionFileName (harnessLocation ())
