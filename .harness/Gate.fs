namespace Fsion.Harness

module Gate =

    open System
    open System.IO

    let frameworks (framework: string) : string list =
        if framework = "all" then [ "net10.0"; "net11.0" ] else [ framework ]

    let frameworkArguments (framework: string) : string list =
        if framework = "all" then [] else [ sprintf "-p:TargetFrameworks=%s" framework ]

    let buildArguments (framework: string) : string list =
        [ "build"; "fsion.slnx"; "-c"; "Release" ] @ frameworkArguments framework

    let testArguments (framework: string) (filter: string) : string list =
        Test.arguments Test.Project framework filter

    let harnessTestArguments (framework: string) : string list =
        Test.arguments Test.HarnessProject framework ""

    let run (repoRoot: string) (framework: string) (filter: string) : unit =
        let targetFrameworks = frameworks framework
        let arguments = buildArguments framework
        Proc.runChecked ("dotnet " + String.Join(" ", arguments)) repoRoot "dotnet" arguments

        for targetFramework in targetFrameworks do
            printfn ""
            printfn "==> build unified Zig client (%s)" targetFramework
            let publishDirectory = Path.Combine(repoRoot, "artifacts", "publish", "fsion", targetFramework)
            let nativePath = Client.buildClient repoRoot publishDirectory "" targetFramework None
            printfn "native client built: %s" nativePath

        for targetFramework in targetFrameworks do
            Test.run repoRoot Test.Project targetFramework filter

        for targetFramework in targetFrameworks do
            Test.run repoRoot Test.HarnessProject targetFramework ""

        LineEndings.assertLineEndings repoRoot
        printfn ""
        printfn "GATE PASSED"
