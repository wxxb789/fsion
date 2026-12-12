namespace Fsion.Harness

module Cli =

    open System
    open System.IO

    type Command =
        | GateCommand of framework: string * filter: string * group: string option * asJson: bool
        | ListCommand of asJson: bool
        | ClientCommand of output: string * framework: string * runtime: string * protocolAssembly: string option
        | PackageCommand of framework: string * runtime: string * output: string * skipSmokeTest: bool
        | FormalCommand

    type ParseResult =
        | Parsed of Command
        | Help
        | UsageError of message: string option

    let usage (writer: TextWriter) : unit =
        writer.WriteLine "Usage:"
        writer.WriteLine "  dotnet fsi build.fsx -- gate [--framework all|net10.0|net11.0] [--filter <xunit-filter>] [--group <name>] [--json]"
        writer.WriteLine "  dotnet fsi build.fsx -- --list [--json]"
        writer.WriteLine "  dotnet fsi build.fsx -- client --output <dir> [--framework net10.0|net11.0] [--runtime <rid>] [--protocol-assembly <path>]"
        writer.WriteLine "  dotnet fsi build.fsx -- package [--framework net10.0|net11.0] [--runtime <rid>] [--output <dir>] [--skip-smoke-test]"
        writer.WriteLine "  dotnet fsi build.fsx -- formal"

    let private isSupportedFramework (framework: string) : bool =
        framework = "net10.0" || framework = "net11.0"

    let private isHelpCommand (command: string) : bool =
        command = "-h" || command = "--help" || command = "help"

    let parse (argv: string array) : ParseResult =
        let arguments =
            if argv.Length > 0 && argv.[0].EndsWith(".fsx", StringComparison.OrdinalIgnoreCase) then
                argv.[1..]
            else
                argv

        let arguments =
            if arguments.Length > 0 && arguments.[0] = "--" then arguments.[1..] else arguments

        if arguments.Length = 0 then
            UsageError None
        else
            let first = arguments.[0]
            let command = first.ToLowerInvariant()

            if isHelpCommand command then
                if arguments.Length = 1 then Help else UsageError(Some "help must be used alone")
            elif command = "--list" || command = "list" then
                match arguments |> Array.skip 1 with
                | [||] -> Parsed(ListCommand false)
                | [| "--json" |] -> Parsed(ListCommand true)
                | extra -> UsageError(Some("unknown option: " + extra.[0]))
            else
                let isGateLike = command = "gate" || command = "check"
                let mutable framework = if isGateLike then "all" else "net10.0"
                let mutable frameworkGiven = false
                let mutable filter = ""
                let mutable group: string option = None
                let mutable asJson = false
                let mutable listOnly = false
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
                        frameworkGiven <- true
                        index <- index + 2
                    | "--filter" when index + 1 < arguments.Length ->
                        filter <- arguments.[index + 1]
                        index <- index + 2
                    | "--group"
                    | "-g" when index + 1 < arguments.Length ->
                        group <- Some arguments.[index + 1]
                        index <- index + 2
                    | "--json" ->
                        asJson <- true
                        index <- index + 1
                    | "--list" ->
                        listOnly <- true
                        index <- index + 1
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
                    UsageError(Some "help must be used alone")
                else
                    match problem with
                    | Some message -> UsageError(Some message)
                    | None ->
                        match command with
                        | "gate"
                        | "check" ->
                            if listOnly then
                                Parsed(ListCommand asJson)
                            elif framework <> "all" && not (isSupportedFramework framework) then
                                UsageError(
                                    Some(sprintf "invalid --framework: %s (expected all, net10.0, or net11.0)" framework)
                                )
                            else
                                match Gate.selectChecks group with
                                | Error err -> UsageError(Some err)
                                | Ok _ -> Parsed(GateCommand(framework, filter, group, asJson))
                        | "client" ->
                            if asJson || listOnly || group.IsSome then
                                UsageError(Some "client does not accept --group, --list, or --json")
                            elif String.IsNullOrEmpty outputDirectory then
                                UsageError(Some "client requires --output <dir>")
                            elif not (isSupportedFramework framework) then
                                UsageError(
                                    Some(sprintf "invalid --framework: %s (expected net10.0 or net11.0)" framework)
                                )
                            else
                                Parsed(ClientCommand(outputDirectory, framework, runtime, protocolAssembly))
                        | "package" ->
                            if asJson || listOnly || group.IsSome then
                                UsageError(Some "package does not accept --group, --list, or --json")
                            elif not (isSupportedFramework framework) then
                                UsageError(
                                    Some(sprintf "invalid --framework: %s (expected net10.0 or net11.0)" framework)
                                )
                            else
                                Parsed(PackageCommand(framework, runtime, outputDirectory, skipSmokeTest))
                        | "formal" ->
                            if
                                asJson
                                || listOnly
                                || group.IsSome
                                || frameworkGiven
                                || not (String.IsNullOrEmpty filter)
                                || not (String.IsNullOrEmpty runtime)
                                || not (String.IsNullOrEmpty outputDirectory)
                                || protocolAssembly.IsSome
                                || skipSmokeTest
                            then
                                UsageError(Some "formal does not accept options")
                            else
                                Parsed FormalCommand
                        | other -> UsageError(Some("unknown command: " + other))

    let main (argv: string array) : int =
        match parse argv with
        | Help ->
            usage Console.Out
            0
        | UsageError message ->
            message |> Option.iter (fun text -> Console.Error.WriteLine("error: " + text))
            usage Console.Error
            2
        | Parsed command ->
            match command with
            | ListCommand asJson ->
                Gate.writeList Console.Out asJson
                0
            | GateCommand(framework, filter, group, asJson) ->
                Gate.runWithOptions (Repo.repoRoot ()) framework filter group asJson
            | ClientCommand(outputDirectory, framework, runtime, protocolAssembly) ->
                Client.buildClient (Repo.repoRoot ()) outputDirectory runtime framework protocolAssembly
                |> ignore

                0
            | PackageCommand(framework, runtime, outputDirectory, skipSmokeTest) ->
                Package.run (Repo.repoRoot ()) runtime framework outputDirectory skipSmokeTest
                0
            | FormalCommand -> Formal.run (Repo.repoRoot ())
