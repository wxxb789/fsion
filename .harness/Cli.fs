namespace Fsion.Harness

module Cli =

    open System

    type Command =
        | GateCommand of framework: string * filter: string
        | ClientCommand of output: string * framework: string * runtime: string * protocolAssembly: string option
        | PackageCommand of framework: string * runtime: string * output: string * skipSmokeTest: bool
        | HelpCommand

    type ParseResult =
        | Parsed of Command
        | PrintUsage of exitCode: int
        | Invalid of message: string

    let usage () : unit =
        printfn "Usage:"
        printfn "  dotnet fsi build.fsx -- gate [--framework all|net10.0|net11.0] [--filter <xunit-filter>]"
        printfn "  dotnet fsi build.fsx -- client --output <dir> [--framework net10.0|net11.0] [--runtime <rid>] [--protocol-assembly <path>]"
        printfn "  dotnet fsi build.fsx -- package [--framework net10.0|net11.0] [--runtime <rid>] [--output <dir>] [--skip-smoke-test]"

    let private isSupportedFramework (framework: string) : bool =
        framework = "net10.0" || framework = "net11.0"

    let parse (argv: string array) : ParseResult =
        let arguments =
            if argv.Length > 0 && argv.[0].EndsWith(".fsx", StringComparison.OrdinalIgnoreCase) then
                argv.[1..]
            else
                argv

        let arguments =
            if arguments.Length > 0 && arguments.[0] = "--" then arguments.[1..] else arguments

        if arguments.Length = 0 then
            PrintUsage 1
        else
            let command = arguments.[0].ToLowerInvariant()
            let mutable framework = if command = "gate" then "all" else "net10.0"
            let mutable filter = ""
            let mutable runtime = ""
            let mutable outputDirectory = ""
            let mutable protocolAssembly: string option = None
            let mutable skipSmokeTest = false
            let mutable problem: string option = None
            let mutable showHelp = false
            let mutable index = 1

            while problem.IsNone && not showHelp && index < arguments.Length do
                match arguments.[index] with
                | "--framework"
                | "-f" when index + 1 < arguments.Length ->
                    framework <- arguments.[index + 1]
                    index <- index + 2
                | "--filter" when index + 1 < arguments.Length ->
                    filter <- arguments.[index + 1]
                    index <- index + 2
                | "--runtime"
                | "-r" when index + 1 < arguments.Length ->
                    runtime <- arguments.[index + 1]
                    index <- index + 2
                | "--output"
                | "-o" when index + 1 < arguments.Length ->
                    outputDirectory <- arguments.[index + 1]
                    index <- index + 2
                | "--protocol-assembly" when index + 1 < arguments.Length ->
                    protocolAssembly <- Some arguments.[index + 1]
                    index <- index + 2
                | "--skip-smoke-test" ->
                    skipSmokeTest <- true
                    index <- index + 1
                | "-h"
                | "--help" -> showHelp <- true
                | other -> problem <- Some("unknown option: " + other)

            if showHelp then
                PrintUsage 0
            else
                match problem with
                | Some message -> Invalid message
                | None ->
                    match command with
                    | "gate" ->
                        if framework <> "all" && not (isSupportedFramework framework) then
                            Invalid(sprintf "invalid --framework: %s (expected all, net10.0, or net11.0)" framework)
                        else
                            Parsed(GateCommand(framework, filter))
                    | "client" ->
                        if String.IsNullOrEmpty outputDirectory then
                            Invalid "client requires --output <dir>"
                        elif not (isSupportedFramework framework) then
                            Invalid(sprintf "invalid --framework: %s (expected net10.0 or net11.0)" framework)
                        else
                            Parsed(ClientCommand(outputDirectory, framework, runtime, protocolAssembly))
                    | "package" ->
                        if not (isSupportedFramework framework) then
                            Invalid(sprintf "invalid --framework: %s (expected net10.0 or net11.0)" framework)
                        else
                            Parsed(PackageCommand(framework, runtime, outputDirectory, skipSmokeTest))
                    | "-h"
                    | "--help"
                    | "help" -> PrintUsage 0
                    | other -> Invalid("unknown command: " + other)

    let main (argv: string array) : int =
        match parse argv with
        | PrintUsage exitCode ->
            usage ()
            exitCode
        | Invalid message -> failwith message
        | Parsed command ->
            match command with
            | HelpCommand ->
                usage ()
                0
            | GateCommand(framework, filter) ->
                Gate.run (Repo.repoRoot ()) framework filter
                0
            | ClientCommand(outputDirectory, framework, runtime, protocolAssembly) ->
                Client.buildClient (Repo.repoRoot ()) outputDirectory runtime framework protocolAssembly
                |> ignore

                0
            | PackageCommand(framework, runtime, outputDirectory, skipSmokeTest) ->
                Package.run (Repo.repoRoot ()) runtime framework outputDirectory skipSmokeTest
                0
