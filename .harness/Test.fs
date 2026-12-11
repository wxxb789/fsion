namespace Fsion.Harness

module Test =

    open System

    [<Literal>]
    let Project = "tests/Fsion.Tests/Fsion.Tests.fsproj"

    [<Literal>]
    let HarnessProject = "tests/Fsion.Harness.Tests/Fsion.Harness.Tests.fsproj"

    /// `dotnet test` arguments for one framework; --no-build keeps the gate from
    /// rebuilding what the solution build already produced.
    let arguments (project: string) (framework: string) (filter: string) : string list =
        [ "test"; project; "-c"; "Release"; "-f"; framework; "--no-build" ]
        @ (if String.IsNullOrEmpty filter then [] else [ "--filter"; filter ])

    let run (repoRoot: string) (project: string) (framework: string) (filter: string) : unit =
        let arguments = arguments project framework filter
        Proc.runChecked ("dotnet " + String.Join(" ", arguments)) repoRoot "dotnet" arguments
