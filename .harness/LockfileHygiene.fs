namespace Fsion.Harness

module LockfileHygiene =

    // Guards tracked lockfiles and package-source manifests against leaked
    // corporate mirrors, non-public registries, and legacy SHA-1 integrity hashes.

    open System
    open System.IO
    open System.Text
    open System.Text.RegularExpressions
    open System.Xml.Linq

    let private lockfileNames =
        Set.ofList
            [ "packages.lock.json"
              "uv.lock"
              "package-lock.json"
              "pnpm-lock.yaml"
              "bun.lock"
              "yarn.lock"
              "Cargo.lock" ]

    let private manifestNames =
        Set.ofList
            [ "nuget.config"
              "pyproject.toml"
              "package.json"
              "cargo.toml"
              "requirements.txt"
              ".npmrc"
              ".yarnrc"
              ".yarnrc.yml"
              "pip.conf"
              "uv.toml" ]

    let private allowedPublicNugetHosts =
        Set.ofList [ "api.nuget.org"; "www.nuget.org"; "nuget.org" ]

    let private corporateHostPattern =
        Regex(
            @"(?<![a-z0-9_.-])(?:[a-z0-9_-]+\.)*(?:pkgs\.dev\.azure\.com|artifacts\.dev\.azure\.com|dev\.azure\.com|visualstudio\.com|microsoft\.io|[a-z0-9_-]*packagefeedproxy[a-z0-9_-]*(?:\.[a-z0-9_-]+)*|[a-z0-9_-]*ms-feed[a-z0-9_-]*(?:\.[a-z0-9_-]+)*)(?![a-z0-9_-]|\.[a-z0-9_-])",
            RegexOptions.Compiled ||| RegexOptions.IgnoreCase
        )

    let private sha1Pattern =
        Regex(@"sha1-[A-Za-z0-9+/=_-]{8,}", RegexOptions.Compiled ||| RegexOptions.IgnoreCase)

    let private urlPattern =
        Regex(@"https?://[^\s""'<>]+", RegexOptions.Compiled ||| RegexOptions.IgnoreCase)

    let private manifestRegistryContextPattern =
        Regex(
            @"(?i)(?:index-url|extra-index-url|registry|index\s*=|url\s*=|source\s*=|tarball|resolved|npmRegistryServer|--index-url|--extra-index-url)",
            RegexOptions.Compiled
        )

    let private allowedPublicRegistryHosts =
        Set.ofList
            [ "api.nuget.org"
              "www.nuget.org"
              "nuget.org"
              "registry.npmjs.org"
              "registry.yarnpkg.com"
              "pypi.org"
              "files.pythonhosted.org"
              "crates.io"
              "static.crates.io"
              "index.crates.io"
              "github.com" ]

    let isTargetLockfile (fileName: string) : bool =
        lockfileNames |> Set.exists (fun name -> String.Equals(name, fileName, StringComparison.OrdinalIgnoreCase))

    let isTargetManifest (fileName: string) : bool =
        manifestNames |> Set.exists (fun name -> String.Equals(name, fileName, StringComparison.OrdinalIgnoreCase))

    let private isNugetConfig (fileName: string) : bool =
        String.Equals(fileName, "nuget.config", StringComparison.OrdinalIgnoreCase)

    let private isAllowedPublicHost (host: string) (allowed: Set<string>) : bool =
        let lower = host.ToLowerInvariant()
        allowed.Contains lower

    let private lineNumberOf (el: XElement) : int =
        let lineInfo = el :> System.Xml.IXmlLineInfo
        if lineInfo.HasLineInfo() then lineInfo.LineNumber else 1

    let private scanNugetConfig (relativePath: string) (content: string) : string list =
        let findings = ResizeArray<string>()

        try
            let doc = XDocument.Parse(content, LoadOptions.SetLineInfo)

            let packageSources =
                doc.Descendants()
                |> Seq.filter (fun el -> String.Equals(el.Name.LocalName, "packageSources", StringComparison.OrdinalIgnoreCase))
                |> Seq.toList

            for sources in packageSources do
                let mutable hasClear = false
                let mutable activeAddCount = 0

                for child in sources.Elements() do
                    let localName = child.Name.LocalName

                    if String.Equals(localName, "clear", StringComparison.OrdinalIgnoreCase) then
                        hasClear <- true
                        activeAddCount <- 0
                    elif String.Equals(localName, "add", StringComparison.OrdinalIgnoreCase) then
                        activeAddCount <- activeAddCount + 1

                        let valueAttr =
                            child.Attributes()
                            |> Seq.tryFind (fun a -> String.Equals(a.Name.LocalName, "value", StringComparison.OrdinalIgnoreCase))

                        let lineNo = lineNumberOf child

                        match valueAttr with
                        | None ->
                            findings.Add(sprintf "%s:%d: NuGet packageSource <add> is missing value attribute" relativePath lineNo)
                        | Some attr ->
                            let value = attr.Value.Trim()

                            if String.IsNullOrEmpty value then
                                findings.Add(sprintf "%s:%d: NuGet packageSource <add> has empty value" relativePath lineNo)
                            else
                                match Uri.TryCreate(value, UriKind.Absolute) with
                                | true, uri when uri.Scheme = "http" || uri.Scheme = "https" ->
                                    if not (isAllowedPublicHost uri.Host allowedPublicNugetHosts) then
                                        findings.Add(sprintf "%s:%d: non-public NuGet package source '%s'" relativePath lineNo value)
                                    elif uri.Scheme = "http" then
                                        findings.Add(sprintf "%s:%d: insecure HTTP NuGet package source '%s'" relativePath lineNo value)
                                | _ ->
                                    findings.Add(sprintf "%s:%d: non-public local/UNC NuGet package source '%s'" relativePath lineNo value)

                if not hasClear then
                    findings.Add(
                        sprintf
                            "%s:%d: <packageSources> is missing <clear /> (machine-level corporate feeds would be inherited)"
                            relativePath
                            (lineNumberOf sources)
                    )

                if activeAddCount = 0 then
                    findings.Add(
                        sprintf
                            "%s:%d: <packageSources> declares no active public NuGet source after <clear />"
                            relativePath
                            (lineNumberOf sources)
                    )
        with ex ->
            findings.Add(sprintf "%s:1: failed to parse NuGet.config XML: %s" relativePath ex.Message)

        List.ofSeq findings

    /// Scan one lockfile or dependency manifest for corporate mirrors, SHA-1
    /// integrity hashes, and non-public registries.
    let scanContent (relativePath: string) (content: string) : string list =
        let fileName = Path.GetFileName relativePath
        let isLockfile = isTargetLockfile fileName
        let isNuget = isNugetConfig fileName
        let isOtherManifest = isTargetManifest fileName && not isNuget
        let findings = ResizeArray<string>()
        let normalized = content.Replace("\r\n", "\n").Replace("\r", "\n")
        let lines = normalized.Split '\n'

        for index = 0 to lines.Length - 1 do
            let lineNo = index + 1
            let line = lines.[index]

            for m in corporateHostPattern.Matches line do
                findings.Add(sprintf "%s:%d: corporate mirror host '%s'" relativePath lineNo m.Value)

            if isLockfile || isOtherManifest then
                for m in sha1Pattern.Matches line do
                    findings.Add(sprintf "%s:%d: legacy SHA-1 integrity '%s'" relativePath lineNo m.Value)

            if isLockfile || (isOtherManifest && manifestRegistryContextPattern.IsMatch line) then
                for m in urlPattern.Matches line do
                    match Uri.TryCreate(m.Value.TrimEnd([| ','; ';'; ')'; ']'; '}' |]), UriKind.Absolute) with
                    | true, uri when not (isAllowedPublicHost uri.Host allowedPublicRegistryHosts) ->
                        findings.Add(sprintf "%s:%d: non-public registry URL '%s'" relativePath lineNo uri.Host)
                    | _ -> ()

        if isNuget then
            for finding in scanNugetConfig relativePath content do
                findings.Add finding

        findings |> Seq.distinct |> Seq.toList

    let scanFiles (repoRoot: string) (relativePaths: string list) : Result<int * string list, string> =
        if relativePaths.IsEmpty then
            Error "0 tracked files found; refusing vacuous lockfile hygiene pass"
        else
            let mutable scanned = 0
            let findings = ResizeArray<string>()

            for relativePath in relativePaths do
                let fileName = Path.GetFileName relativePath

                if isTargetLockfile fileName || isTargetManifest fileName then
                    let fullPath = Path.Combine(repoRoot, relativePath)

                    if File.Exists fullPath then
                        scanned <- scanned + 1

                        try
                            let text = File.ReadAllText(fullPath, Encoding.UTF8)

                            for finding in scanContent relativePath text do
                                findings.Add finding
                        with ex ->
                            findings.Add(sprintf "%s:1: unreadable (%s)" relativePath ex.Message)

            Ok(scanned, List.ofSeq findings)

    let scanRepository (repoRoot: string) : Result<int * string list, string> =
        let result = Proc.runCaptureIn repoRoot "git" [ "ls-files"; "-z"; "--cached"; "--others"; "--exclude-standard" ]

        if result.ExitCode <> 0 then
            Error(sprintf "git ls-files -z failed (%d): %s" result.ExitCode (Proc.combined result))
        elif result.Truncated then
            Error(sprintf "git ls-files -z output exceeded %d bytes; refusing partial hygiene scan" Proc.MaxCaptureBytes)
        else
            let paths =
                result.Stdout.Split([| '\000' |], StringSplitOptions.RemoveEmptyEntries)
                |> Array.toList

            scanFiles repoRoot paths

    let assertClean (repoRoot: string) : unit =
        match scanRepository repoRoot with
        | Error err -> failwithf "lockfile hygiene failed: %s" err
        | Ok(scanned, []) -> printfn "lockfile hygiene: %d manifest/lockfile(s) clean" scanned
        | Ok(_, findings) ->
            for finding in findings do
                printfn "  %s" finding

            failwithf "lockfile hygiene reported %d violation(s)" findings.Length
