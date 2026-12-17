module Fsiond.NugetCache

open System
open System.IO
open System.Runtime.InteropServices
open System.Text.Json
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.DependencyManager
open FSharp.Compiler.Interactive.Shell
open FSharp.Compiler.Syntax
open FSharp.Compiler.Text
open Fsion.PreludeConfig

type Plan =
    { ReferencedAssemblies: string list
      IncludeDirectories: string list
      RewrittenSource: string }

[<NoComparison>]
type private Directive =
    { Package: string
      Normalized: string
      Range: range }

let private normalizePackage (text: string) =
    text.Split(',')
    |> Array.map (fun part -> part.Trim())
    |> Array.filter (fun part -> part.Length > 0)
    |> String.concat ", "
    |> fun value -> value.ToLowerInvariant()

let private parsingOptions (scriptName: string) (defines: string array) =
    { FSharpParsingOptions.Default with
        SourceFiles = [| scriptName |]
        ConditionalDefines = "INTERACTIVE" :: List.ofArray defines
        IsInteractive = true
        IsExe = true }

// Only a leading, unconditional run of plain `#r "nuget:"` directives is rewritten.
// Anything after another directive or a declaration keeps FSI's own resolution order.
let private leadingPackageDirectives
    (checker: FSharpChecker)
    (scriptName: string)
    (defines: string array)
    (source: string)
    : Directive list option =
    let parsed =
        checker.ParseFile(scriptName, SourceText.ofString source, parsingOptions scriptName defines)
        |> Async.RunSynchronously

    if parsed.ParseHadErrors then
        None
    else
        match parsed.ParseTree with
        | ParsedInput.ImplFile(ParsedImplFileInput(_, _, _, _, contents, _, _, _)) ->
            let directives = ResizeArray<Directive>()
            let mutable leading = true

            for moduleOrNamespace in contents do
                let (SynModuleOrNamespace(_, _, kind, declarations, _, _, _, _, _)) = moduleOrNamespace

                // Named modules cannot contain top-level directives: hoisting or blanking
                // there would move the compiler's own diagnostic line.
                if kind = SynModuleOrNamespaceKind.AnonModule then
                    for declaration in declarations do
                        match declaration with
                        | SynModuleDecl.HashDirective(ParsedHashDirective(ident, [ ParsedHashDirectiveArgument.String(value, _, _) ], range), _) when
                            String.Equals(ident, "r", StringComparison.Ordinal)
                            && value.StartsWith("nuget:", StringComparison.Ordinal)
                            ->
                            if leading then
                                let package = value.Substring("nuget:".Length).Trim()

                                if package.Length > 0 then
                                    directives.Add
                                        { Package = package
                                          Normalized = normalizePackage package
                                          Range = range }
                        | _ -> leading <- false

            if directives.Count > 0 then Some(List.ofSeq directives) else None
        | _ -> None

let private blankRanges (source: string) (directives: Directive list) =
    let lineStarts = ResizeArray<int>()
    lineStarts.Add 0

    for index in 0 .. source.Length - 1 do
        if source.[index] = '\n' then
            lineStarts.Add(index + 1)

    let characters = source.ToCharArray()

    for directive in directives do
        let directiveRange = directive.Range
        let start = lineStarts.[directiveRange.StartLine - 1] + directiveRange.StartColumn
        let finish = lineStarts.[directiveRange.EndLine - 1] + directiveRange.EndColumn

        for index in start .. finish - 1 do
            if characters.[index] <> '\r' && characters.[index] <> '\n' then
                characters.[index] <- ' '

    String(characters)

let private targetFramework () =
    let version = Environment.Version
    "net" + string version.Major + "." + string version.Minor

let private configFingerprint (startDirectory: string) =
    let paths = ResizeArray<string>()
    let mutable directory = try Some(DirectoryInfo(Path.GetFullPath startDirectory)) with _ -> None

    while directory.IsSome do
        let current = directory.Value

        try
            if OperatingSystem.IsWindows() then
                let candidate = Path.Combine(current.FullName, "nuget.config")

                if File.Exists candidate then
                    paths.Add candidate
            else
                for name in [ "nuget.config"; "NuGet.Config"; "NuGet.config" ] do
                    let candidate = Path.Combine(current.FullName, name)

                    if File.Exists candidate then
                        paths.Add candidate
        with _ ->
            ()

        directory <- if isNull current.Parent then None else Some current.Parent
    let userConfig =
        Path.Combine(Environment.GetFolderPath Environment.SpecialFolder.ApplicationData, "NuGet", "NuGet.Config")

    if File.Exists userConfig then
        paths.Add userConfig

    if not (OperatingSystem.IsWindows()) then
        let homeDir = Environment.GetFolderPath Environment.SpecialFolder.UserProfile
        if not (String.IsNullOrEmpty homeDir) then
            let unixUserConfig = Path.Combine(homeDir, ".nuget", "NuGet", "NuGet.Config")
            if File.Exists unixUserConfig then
                paths.Add unixUserConfig
    let machineConfigDirectories =
        if OperatingSystem.IsWindows() then
            [ Path.Combine(Environment.GetFolderPath Environment.SpecialFolder.CommonApplicationData, "NuGet")
              Path.Combine(Environment.GetFolderPath Environment.SpecialFolder.ProgramFilesX86, "NuGet") ]
        else
            [ "/etc/opt/NuGet" ]

    for machineDir in machineConfigDirectories do
        for candidate in [ Path.Combine(machineDir, "NuGetDefaults.Config"); Path.Combine(machineDir, "Config") ] do
            if File.Exists candidate then
                paths.Add candidate
            elif Directory.Exists candidate then
                try
                    for file in Directory.EnumerateFiles(candidate, "*.config") do
                        paths.Add file
                with _ ->
                    ()
    paths
    |> Seq.distinct
    |> Seq.map (fun path ->
        path
        + "="
        + (match Fsiond.Prelude.hashFile path with
           | Some hash -> hash
           | None -> "missing"))
    |> String.concat "\n"

let private cacheKey (tfm: string) (rid: string) (packages: string list) (fingerprint: string) (graphFingerprint: string) =
    Fsiond.Prelude.hashText (
        String.concat "\n" ("fsion-nuget-cache-v2" :: tfm :: rid :: (packages @ [ fingerprint; graphFingerprint ]))
    )
let private tryReadEntry (cachePath: string) : (string list * string list) option =
    try
        use document = JsonDocument.Parse(File.ReadAllText cachePath)
        let root = document.RootElement

        if root.GetProperty("version").GetInt32() <> 1 then
            None
        else
            let references = [ for element in root.GetProperty("references").EnumerateArray() -> element.GetString() ]
            let roots = [ for element in root.GetProperty("roots").EnumerateArray() -> element.GetString() ]

            if references.Length > 0 && references |> List.forall File.Exists then
                Some(references, roots)
            else
                None
    with _ ->
        None

let private writeEntry
    (logPath: string option)
    (cachePath: string)
    (tfm: string)
    (rid: string)
    (packages: string list)
    (fingerprint: string)
    (references: string list)
    (roots: string list)
    =
    try
        let directory = Path.GetDirectoryName cachePath

        if not (String.IsNullOrEmpty directory) then
            Directory.CreateDirectory directory |> ignore

        use stream = new MemoryStream()

        do
            use writer = new Utf8JsonWriter(stream)
            writer.WriteStartObject()
            writer.WriteNumber("version", 1)
            writer.WriteString("tfm", tfm)
            writer.WriteString("rid", rid)
            writer.WriteStartArray("directives")

            for package in packages do
                writer.WriteStringValue package

            writer.WriteEndArray()
            writer.WriteString("fingerprint", fingerprint)
            writer.WriteStartArray("references")

            for reference in references do
                writer.WriteStringValue reference

            writer.WriteEndArray()
            writer.WriteStartArray("roots")

            for root in roots do
                writer.WriteStringValue root

            writer.WriteEndArray()
            writer.WriteEndObject()
            writer.Flush()

        let temporaryPath = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp"
        File.WriteAllBytes(temporaryPath, stream.ToArray())
        File.Move(temporaryPath, cachePath, true)
    with ex ->
        Log.error logPath ("nuget cache write failed: " + ex.Message)

let private resolveGate = obj ()
let private providerInstance = lazy (new DependencyProvider())
let mutable private cachedManager : IDependencyManagerProvider option = None

let private resolveWithOfficialProvider
    (logPath: string option)
    (tfm: string)
    (rid: string)
    (originalDirectives: string list)
    (includeDirectory: string)
    (scriptName: string)
    : (string list * string list) option =
    lock resolveGate (fun () ->
        try
            let provider = providerInstance.Value

            let manager =
                match cachedManager with
                | Some manager -> manager
                | None ->
                    let compilerTools =
                        match Path.GetDirectoryName(typeof<FsiEvaluationSession>.Assembly.Location) with
                        | null | "" -> [| AppContext.BaseDirectory |]
                        | directory -> [| directory |]

                    let found = provider.TryFindDependencyManagerByKey(compilerTools, "", None, (fun _ _ _ -> ()), "nuget")
                    cachedManager <- Some found
                    found

            let errors = ResizeArray<string>()
            let report (kind: ErrorReportType) (number: int) (message: string) = errors.Add message
            let lines = originalDirectives |> List.map (fun package -> Tuple.Create("nuget", package))

            let directory =
                if Directory.Exists includeDirectory then
                    includeDirectory
                else
                    AppContext.BaseDirectory

            let result = provider.Resolve(manager, ".fsx", lines, report, tfm, rid, directory, scriptName, scriptName, 120000)

            if result.Success then
                let hasCustomSourceFiles =
                    result.SourceFiles
                    |> Seq.exists (fun path ->
                        not (String.IsNullOrWhiteSpace path)
                        && not (Path.GetFileName(path).EndsWith(".fsx", StringComparison.OrdinalIgnoreCase)
                                && path.IndexOf("nuget", StringComparison.OrdinalIgnoreCase) >= 0))
                if hasCustomSourceFiles then
                    None
                else
                    Some(result.Resolutions |> Seq.toList, result.Roots |> Seq.toList)
            else
                Log.error logPath ("nuget resolution failed: " + String.concat "; " (Seq.append errors result.StdError))
                None
        with ex ->
            Log.error logPath ("nuget resolution error: " + ex.Message)
            None)

let prepare
    (checker: FSharpChecker)
    (logPath: string option)
    (source: string)
    (includeDirectory: string)
    (scriptName: string)
    (defines: string array)
    (graphFingerprint: string)
    : Plan option =
    if source.IndexOf("nuget:", StringComparison.OrdinalIgnoreCase) < 0 then
        None
    else
        match leadingPackageDirectives checker scriptName defines source with
        | None -> None
        | Some directives ->
            let packages = directives |> List.map (fun directive -> directive.Normalized) |> List.distinct
            let originals = directives |> List.map (fun directive -> directive.Package) |> List.distinct
            let tfm = targetFramework ()
            let rid = RuntimeInformation.RuntimeIdentifier
            let fingerprint = configFingerprint includeDirectory
            let cachePath =
                Path.Combine(cacheDirectory (), cacheKey tfm rid packages fingerprint graphFingerprint + ".json")

            let resolved =
                match tryReadEntry cachePath with
                | Some entry -> Some entry
                | None ->
                    match resolveWithOfficialProvider logPath tfm rid originals includeDirectory scriptName with
                    | Some (references, roots) ->
                        writeEntry logPath cachePath tfm rid packages fingerprint references roots
                        Some(references, roots)
                    | None -> None

            match resolved with
            | Some (references, roots) ->
                Some
                    { ReferencedAssemblies = references
                      IncludeDirectories = roots |> List.filter Directory.Exists
                      RewrittenSource = blankRanges source directives }
            | None -> None

let referenceBlock (plan: Plan) =
    let references =
        plan.ReferencedAssemblies
        |> List.map (fun reference -> "#r @\"" + Fsiond.Prelude.escapeVerbatim reference + "\"")

    let includes =
        plan.IncludeDirectories
        |> List.map (fun directory -> "#I @\"" + Fsiond.Prelude.escapeVerbatim directory + "\"")

    String.concat "\n" (references @ includes)
