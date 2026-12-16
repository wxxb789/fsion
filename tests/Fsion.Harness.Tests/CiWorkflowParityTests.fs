module Fsion.Harness.Tests.CiWorkflowParityTests

// CI-parity proof: the workflow calls the harness entrypoint and never restates
// the checks the gate owns. Every assertion parses the real YAML with YamlDotNet;
// mutation fixtures prove the guards catch disabled jobs, disabled steps and
// continue-on-error entries.

open System
open System.IO
open System.Text.RegularExpressions
open Xunit
open YamlDotNet.RepresentationModel
open Fsion.Harness.Tests.Support

let private workflowPath = Path.Combine(repositoryRoot, ".github", "workflows", "ci.yml")
let private workflowsDirectory = Path.Combine(repositoryRoot, ".github", "workflows")
let private formalWorkflowPath = Path.Combine(workflowsDirectory, "formal.yml")
let private releaseWorkflowPath = Path.Combine(workflowsDirectory, "release.yml")
let private gateJobName = "build-test-package"
let private formalJobName = "formal"
let private shaPinRegex = Regex(@"^[^@]+@[0-9a-f]{40}$", RegexOptions.Compiled)

let private parseDocument (text: string) : YamlNode =
    let stream = YamlStream()
    use reader = new StringReader(text)
    stream.Load reader

    if stream.Documents.Count <> 1 then
        failwithf "expected exactly one YAML document, found %d" stream.Documents.Count

    stream.Documents.[0].RootNode

let private workflow () : YamlNode =
    parseDocument (File.ReadAllText workflowPath)

let private formalWorkflow () : YamlNode =
    parseDocument (File.ReadAllText formalWorkflowPath)

let private releaseWorkflow () : YamlNode =
    parseDocument (File.ReadAllText releaseWorkflowPath)

let private mapping (node: YamlNode) : YamlMappingNode =
    match node with
    | :? YamlMappingNode as map -> map
    | _ -> failwithf "expected a YAML mapping, found %s" (node.GetType().Name)

let private sequenceOf (node: YamlNode) : YamlNode list =
    match node with
    | :? YamlSequenceNode as sequence -> List.ofSeq sequence.Children
    | _ -> failwithf "expected a YAML sequence, found %s" (node.GetType().Name)

let private scalar (node: YamlNode) : string =
    match node with
    | :? YamlScalarNode as value ->
        match value.Value with
        | null -> ""
        | text -> text
    | _ -> failwithf "expected a YAML scalar, found %s" (node.GetType().Name)

let private child (key: string) (map: YamlMappingNode) : YamlNode option =
    map.Children
    |> Seq.tryPick (fun pair ->
        match pair.Key with
        | :? YamlScalarNode as name when name.Value = key -> Some pair.Value
        | _ -> None)

let private requiredChild (key: string) (map: YamlMappingNode) : YamlNode =
    match child key map with
    | Some node -> node
    | None -> failwithf "ci.yml is missing the YAML key '%s'" key

let private jobsOf (root: YamlNode) : YamlMappingNode =
    root |> mapping |> requiredChild "jobs" |> mapping

let private jobNames (root: YamlNode) : string list =
    jobsOf root |> fun jobs -> jobs.Children |> Seq.map (fun pair -> scalar pair.Key) |> List.ofSeq

let private jobNode (root: YamlNode) (name: string) : YamlMappingNode =
    jobsOf root |> requiredChild name |> mapping

let private matrixValues (root: YamlNode) (jobName: string) (axis: string) : string list =
    let matrix =
        jobNode root jobName
        |> requiredChild "strategy"
        |> mapping
        |> requiredChild "matrix"
        |> mapping

    matrix |> requiredChild axis |> sequenceOf |> List.map scalar

let private effectiveMatrixLegs (root: YamlNode) (jobName: string) : (string * string) list =
    let matrix =
        jobNode root jobName
        |> requiredChild "strategy"
        |> mapping
        |> requiredChild "matrix"
        |> mapping

    let axisValues (name: string) : string list = matrix |> requiredChild name |> sequenceOf |> List.map scalar

    let excludes =
        match child "exclude" matrix with
        | Some node ->
            [ for entry in sequenceOf node do
                  let entryMap = mapping entry
                  yield (entryMap |> requiredChild "os" |> scalar), (entryMap |> requiredChild "tfm" |> scalar) ]
        | None -> []

    [ for os in axisValues "os" do
          for tfm in axisValues "tfm" do
              if not (List.contains (os, tfm) excludes) then
                  yield os, tfm ]

let private allSteps (root: YamlNode) : (string * YamlNode) list =
    [ for pair in (jobsOf root).Children do
          let jobName = scalar pair.Key
          let job = mapping pair.Value
          match child "steps" job with
          | Some stepsNode ->
              for step in sequenceOf stepsNode do
                  yield jobName, step
          | None -> () ]

let private stepLabel (step: YamlMappingNode) : string =
    child "name" step |> Option.map scalar |> Option.defaultValue "<unnamed step>"

let private runTexts (root: YamlNode) : string list =
    [ for _, step in allSteps root do
          match child "run" (mapping step) with
          | Some node -> yield scalar node
          | None -> () ]

let private harnessCalls (root: YamlNode) : string list =
    runTexts root
    |> List.filter (fun text -> text.Contains("dotnet fsi build.fsx", StringComparison.Ordinal))

let private normalized (value: string) : string =
    value.Trim().Trim([| '"'; '\'' |]).Replace(" ", "").Replace("\t", "").ToLowerInvariant()

let private isDisabled (value: string) : bool =
    match normalized value with
    | "false"
    | "${{false}}"
    | "0" -> true
    | _ -> false

let private isContinueOnError (value: string) : bool =
    match normalized value with
    | "true"
    | "${{true}}" -> true
    | _ -> false

let private stepProblems (jobName: string) (step: YamlNode) : string list =
    let problems = ResizeArray<string>()
    let stepMap = mapping step
    let label = stepLabel stepMap

    match child "if" stepMap with
    | Some node when isDisabled (scalar node) ->
        problems.Add(sprintf "job '%s' step '%s' is disabled by if: %s" jobName label (scalar node))
    | _ -> ()

    match child "continue-on-error" stepMap with
    | Some node when isContinueOnError (scalar node) ->
        problems.Add(sprintf "job '%s' step '%s' enables continue-on-error" jobName label)
    | _ -> ()

    List.ofSeq problems

let private unpinnedActionUses (root: YamlNode) : string list =
    [ for pair in (jobsOf root).Children do
          let jobName = scalar pair.Key
          let job = mapping pair.Value

          match child "uses" job with
          | Some node ->
              let target = scalar node
              if not (target.StartsWith("./", StringComparison.Ordinal)) && not (shaPinRegex.IsMatch target) then
                  yield sprintf "job '%s' uses unpinned action '%s'" jobName target
          | None -> ()

          match child "steps" job with
          | Some stepsNode ->
              for step in sequenceOf stepsNode do
                  let stepMap = mapping step
                  match child "uses" stepMap with
                  | Some node ->
                      let target = scalar node
                      if not (target.StartsWith("./", StringComparison.Ordinal)) && not (shaPinRegex.IsMatch target) then
                          yield sprintf "job '%s' step '%s' uses unpinned action '%s'" jobName (stepLabel stepMap) target
                  | None -> ()
          | None -> () ]

let private workflowViolations (root: YamlNode) : string list =
    [ for pair in (jobsOf root).Children do
          let jobName = scalar pair.Key
          let job = mapping pair.Value

          match child "if" job with
          | Some node when isDisabled (scalar node) ->
              yield sprintf "job '%s' is disabled by if: %s" jobName (scalar node)
          | _ -> ()

          match child "continue-on-error" job with
          | Some node when isContinueOnError (scalar node) ->
              yield sprintf "job '%s' enables continue-on-error" jobName
          | _ -> ()

          match child "steps" job with
          | Some stepsNode ->
              for step in sequenceOf stepsNode do
                  yield! stepProblems jobName step
          | None -> () ]

let private restatedFragments =
    [ "dotnet build"
      "dotnet test"
      "dotnet publish"
      "git ls-files --eol"
      "build-exe"
      "zig build-exe" ]

let private restatedChecks (root: YamlNode) : string list =
    [ for jobName, step in allSteps root do
          let stepMap = mapping step

          match child "run" stepMap with
          | Some node ->
              let text = scalar node

              for fragment in restatedFragments do
                  if text.Contains(fragment, StringComparison.Ordinal) then
                      yield sprintf "job '%s' step '%s' restates '%s'" jobName (stepLabel stepMap) fragment
          | None -> () ]

let private workflowFilesIn (directory: string) : string list =
    [ yield! Directory.GetFiles(directory, "*.yml")
      yield! Directory.GetFiles(directory, "*.yaml") ]
    |> List.distinct
    |> List.sort

let private timeoutProblems (root: YamlNode) : string list =
    [ for pair in (jobsOf root).Children do
          let jobName = scalar pair.Key
          let job = mapping pair.Value

          match child "uses" job with
          | Some _ -> ()
          | None ->
              match child "timeout-minutes" job with
              | Some node ->
                  match Int32.TryParse(scalar node) with
                  | true, minutes when minutes > 0 -> ()
                  | _ -> yield sprintf "job '%s' has invalid timeout-minutes '%s'" jobName (scalar node)
              | None -> yield sprintf "job '%s' has no timeout-minutes" jobName ]

let private timeoutProblemsIn (file: string) : string list =
    let name = Path.GetFileName file
    timeoutProblems (parseDocument (File.ReadAllText file))
    |> List.map (fun problem -> name + ": " + problem)

let private unpinnedViolationsInDirectory (directory: string) : string list =
    [ for file in workflowFilesIn directory do
          let root = parseDocument (File.ReadAllText file)
          for issue in unpinnedActionUses root do
              yield sprintf "%s: %s" (Path.GetFileName file) issue ]

type CiWorkflowParityTests() =
    [<Fact>]
    member _.CiWorkflowDeclaresOnlyTheFastGateJob() =
        Assert.Equal<string list>([ gateJobName ], jobNames (workflow ()))

    [<Fact>]
    member _.FormalWorkflowIsManualAndReusableAndWiredIntoRelease() =
        let formal = formalWorkflow ()
        Assert.Equal<string list>([ formalJobName ], jobNames formal)
        let triggers = formal |> mapping |> requiredChild "on" |> mapping
        Assert.True((child "workflow_dispatch" triggers).IsSome, "formal.yml must be manually dispatchable")
        Assert.True((child "workflow_call" triggers).IsSome, "formal.yml must be reusable from release.yml")

        let release = releaseWorkflow ()
        let formalJob = jobNode release formalJobName
        Assert.Equal("./.github/workflows/formal.yml", formalJob |> requiredChild "uses" |> scalar)
        let withInputs = formalJob |> requiredChild "with" |> mapping
        Assert.Equal("${{ inputs.tag || github.ref_name }}", withInputs |> requiredChild "ref" |> scalar)

        let publish = jobNode release "publish"
        let needs = publish |> requiredChild "needs" |> sequenceOf |> List.map scalar
        Assert.Contains(formalJobName, needs)
        Assert.Contains("build", needs)

    [<Fact>]
    member _.MatrixCoversThreeOperatingSystemsAndTwoFrameworks() =
        let root = workflow ()

        Assert.Equal<string list>(
            [ "macos-latest"; "ubuntu-latest"; "windows-latest" ],
            matrixValues root gateJobName "os" |> List.sort
        )

        Assert.Equal<string list>([ "net10.0"; "net11.0" ], matrixValues root gateJobName "tfm")

    [<Fact>]
    member _.MatrixRunsFiveLegsAfterExcludingMacNet11() =
        let legs =
            effectiveMatrixLegs (workflow ()) gateJobName
            |> List.map (fun (os, tfm) -> os + " / " + tfm)
            |> List.sort

        Assert.Equal<string list>(
            [ "macos-latest / net10.0"
              "ubuntu-latest / net10.0"
              "ubuntu-latest / net11.0"
              "windows-latest / net10.0"
              "windows-latest / net11.0" ],
            legs
        )

    [<Fact>]
    member _.WorkflowGrantsOnlyContentsRead() =
        let workflowFiles = workflowFilesIn workflowsDirectory
        Assert.NotEmpty workflowFiles

        let problems =
            [ for file in workflowFiles do
                  let name = Path.GetFileName file
                  let permissions = parseDocument (File.ReadAllText file) |> mapping |> child "permissions"

                  match permissions with
                  | None -> yield sprintf "%s: no top-level permissions" name
                  | Some node ->
                      let entries = mapping node
                      let keys = entries.Children |> Seq.map (fun pair -> scalar pair.Key) |> List.ofSeq

                      let contents =
                          match child "contents" entries with
                          | Some value -> scalar value
                          | None -> ""

                      if keys <> [ "contents" ] || contents <> "read" then
                          yield sprintf "%s: top-level permissions are not exactly contents: read" name ]

        Assert.Empty problems

    [<Fact>]
    member _.ConcurrencyCancelsOnlyPullRequests() =
        let concurrency =
            workflow ()
            |> mapping
            |> requiredChild "concurrency"
            |> mapping

        Assert.Equal(
            "ci-${{ github.event.pull_request.number || github.ref }}",
            concurrency |> requiredChild "group" |> scalar
        )

        Assert.Equal(
            "${{ github.event_name == 'pull_request' }}",
            concurrency |> requiredChild "cancel-in-progress" |> scalar
        )

    [<Fact>]
    member _.FormalWorkflowDeclaresTopLevelConcurrency() =
        let concurrency =
            formalWorkflow ()
            |> mapping
            |> requiredChild "concurrency"
            |> mapping

        Assert.Equal(
            "formal-${{ inputs.ref || github.ref }}",
            concurrency |> requiredChild "group" |> scalar
        )

        Assert.Equal("false", concurrency |> requiredChild "cancel-in-progress" |> scalar)

    [<Fact>]
    member _.EveryJobOutsideReusableCallsDeclaresTimeout() =
        let workflowFiles = workflowFilesIn workflowsDirectory
        Assert.NotEmpty workflowFiles
        Assert.Empty(workflowFiles |> List.collect timeoutProblemsIn)

    [<Fact>]
    member _.GateStepCallsTheRepositoryGateWithTheMatrixFramework() =
        let calls = harnessCalls (workflow ())
        Assert.Equal(2, List.length calls)
        let gateCalls = calls |> List.filter (fun text -> text.Contains(" -- gate ", StringComparison.Ordinal))
        Assert.Equal(1, List.length gateCalls)
        let gate = List.head gateCalls
        Assert.Contains("--framework ${{ matrix.tfm }}", gate)
        Assert.Contains("--filter \"Category!=Perf\"", gate)

    [<Fact>]
    member _.FormalJobPinsQuintAndJdk25OutsideTheGateMatrix() =
        let root = formalWorkflow ()
        let formal = jobNode root formalJobName
        Assert.Equal("ubuntu-latest", formal |> requiredChild "runs-on" |> scalar)
        Assert.Equal(45, formal |> requiredChild "timeout-minutes" |> scalar |> int)
        Assert.True((child "strategy" formal).IsNone, "the formal job must not join the gate matrix")

        let calls =
            harnessCalls root
            |> List.filter (fun text -> text.Contains(" -- formal", StringComparison.Ordinal))

        Assert.Equal(1, List.length calls)
        Assert.Equal("dotnet fsi build.fsx -- formal", List.head calls |> fun text -> text.Trim())

        let steps =
            match child "steps" formal with
            | Some node -> sequenceOf node |> List.map mapping
            | None -> failwith "the formal job has no steps"

        let usesOf (name: string) =
            steps |> List.filter (fun step -> child "uses" step |> Option.map scalar = Some name)

        let setupJava = usesOf "actions/setup-java@d1374f8ac74474200d16ef8ecee22c7ae7a51880"
        Assert.Equal(1, List.length setupJava)

        let javaWith =
            match child "with" (List.head setupJava) with
            | Some node -> mapping node
            | None -> failwith "setup-java has no inputs"

        Assert.Equal("temurin", javaWith |> requiredChild "distribution" |> scalar)
        Assert.Equal(Fsion.Harness.Formal.JavaMajor, javaWith |> requiredChild "java-version" |> scalar)

        let node = usesOf "actions/setup-node@8fccf151e3ba8038c300f83b40c8fd1e94f9c5ce"
        Assert.Equal(1, List.length node)

        let setupZig = usesOf "mlugg/setup-zig@d1434d08867e3ee9daa34448df10607b98908d29"
        Assert.Equal(1, List.length setupZig)
        let zigWith =
            match child "with" (List.head setupZig) with
            | Some node -> mapping node
            | None -> failwith "setup-zig has no inputs"
        Assert.Equal("0.17.1", zigWith |> requiredChild "version" |> scalar)

        let expectedQuintPin = "@informalsystems/quint@" + Fsion.Harness.Formal.QuintVersion

        let quintInstalls =
            steps
            |> List.filter (fun step ->
                child "run" step
                |> Option.map (scalar >> fun text -> text.Contains(expectedQuintPin, StringComparison.Ordinal))
                |> Option.defaultValue false)

        Assert.Equal(1, List.length quintInstalls)

        let jdk21 =
            steps
            |> List.filter (fun step ->
                child "with" step
                |> Option.map (mapping >> child "java-version" >> Option.map scalar)
                |> Option.flatten
                |> Option.exists (fun version -> version.Trim([| '\''; '"' |]) = "21"))

        Assert.Empty jdk21

        let gateSteps =
            match child "steps" (jobNode (workflow ()) gateJobName) with
            | Some node -> sequenceOf node |> List.map mapping
            | None -> failwith "the gate job has no steps"

        let gateFormalTools =
            gateSteps
            |> List.filter (fun step ->
                let uses = child "uses" step |> Option.map scalar |> Option.defaultValue ""
                let run = child "run" step |> Option.map scalar |> Option.defaultValue ""

                uses.Contains("setup-java", StringComparison.Ordinal)
                || uses.Contains("setup-node", StringComparison.Ordinal)
                || run.Contains("quint", StringComparison.Ordinal))

        Assert.Empty gateFormalTools

        // The formal job builds and tests both target frameworks, so its setup-dotnet inputs
        // must match the gate job exactly (10.0.x + 11.0.x, no extra knobs).
        let dotnetSha = "actions/setup-dotnet@0f4a354dd5547a28c70b7853dbd95d5b67886e73"

        let setupDotnetOf (jobSteps: YamlMappingNode list) =
            let matches =
                jobSteps
                |> List.filter (fun step -> child "uses" step |> Option.map scalar = Some dotnetSha)

            match matches with
            | [ step ] ->
                match child "with" step with
                | Some node ->
                    (mapping node).Children
                    |> Seq.map (fun pair -> scalar pair.Key, scalar pair.Value)
                    |> Seq.sortBy fst
                    |> List.ofSeq
                | None -> failwith "setup-dotnet has no inputs"
            | other -> failwithf "expected one setup-dotnet step, found %d" other.Length

        let formalDotnet = setupDotnetOf steps
        let gateDotnet = setupDotnetOf gateSteps

        Assert.True(
            (gateDotnet = formalDotnet),
            sprintf "formal setup-dotnet must match the gate job: gate=%A formal=%A" gateDotnet formalDotnet
        )

        let versions = formalDotnet |> List.find (fun (key, _) -> key = "dotnet-version") |> snd
        Assert.Contains("10.0.x", versions)
        Assert.Contains("11.0.x", versions)

    [<Fact>]
    member _.PackageStepCallsThePackageCommandOnNet10() =
        let calls = harnessCalls (workflow ())
        let packageCalls = calls |> List.filter (fun text -> text.Contains(" -- package ", StringComparison.Ordinal))
        Assert.Equal(1, List.length packageCalls)
        Assert.Contains("--framework net10.0", List.head packageCalls)

    [<Fact>]
    member _.WorkflowNeverRestatesIndividualChecks() =
        Assert.Empty(restatedChecks (workflow ()))

    [<Fact>]
    member _.EveryJobAndStepIsEnabled() =
        let problems =
            [ for file in workflowFilesIn workflowsDirectory do
                  for issue in workflowViolations (parseDocument (File.ReadAllText file)) do
                      yield sprintf "%s: %s" (Path.GetFileName file) issue ]

        Assert.Empty problems

    [<Fact>]
    member _.AllWorkflowActionsAreShaPinned() =
        let workflowFiles = workflowFilesIn workflowsDirectory
        Assert.NotEmpty workflowFiles
        Assert.Empty(unpinnedViolationsInDirectory workflowsDirectory)

    [<Fact>]
    member _.WorkflowScannerCoversBothYmlAndYamlExtensions() =
        use temp = new TempDirectory()

        let unpinnedYaml =
            String.concat
                "\n"
                [ "name: yaml-unpinned"
                  "on:"
                  "  pull_request:"
                  "jobs:"
                  "  check:"
                  "    runs-on: ubuntu-latest"
                  "    steps:"
                  "      - uses: actions/checkout@v7" ]

        let pinnedYml =
            String.concat
                "\n"
                [ "name: yml-pinned"
                  "on:"
                  "  pull_request:"
                  "jobs:"
                  "  check:"
                  "    runs-on: ubuntu-latest"
                  "    steps:"
                  "      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1" ]

        Support.writeText (Path.Combine(temp.Path, "a.yml")) pinnedYml
        Support.writeText (Path.Combine(temp.Path, "b.yaml")) unpinnedYaml
        let violations = unpinnedViolationsInDirectory temp.Path
        Assert.Single violations |> ignore
        Assert.Contains("b.yaml", violations.Head)
        Assert.Contains("actions/checkout@v7", violations.Head)

    [<Fact>]
    member _.CiWorkflowInstallsGitleaksAction() =
        let usesList =
            [ for _, step in allSteps (workflow ()) do
                  match child "uses" (mapping step) with
                  | Some node -> yield scalar node
                  | None -> () ]

        Assert.Contains("./.github/actions/install-gitleaks", usesList)

    [<Fact>]
    member _.UnpinnedActionMutationIsRejected() =
        let unpinned =
            String.concat
                "\n"
                [ "name: unpinned"
                  "on:"
                  "  pull_request:"
                  "jobs:"
                  "  test:"
                  "    runs-on: ubuntu-latest"
                  "    steps:"
                  "      - uses: actions/checkout@v7" ]

        let issues = unpinnedActionUses (parseDocument unpinned)
        Assert.True(issues |> List.exists (fun s -> s.Contains "actions/checkout@v7"), String.Join("; ", issues))

let private mutationWorkflow (jobExtra: string) (stepExtra: string) : string =
    String.concat
        "\n"
        [ "name: mutation"
          "on:"
          "  pull_request:"
          "jobs:"
          "  build-test-package:"
          "    runs-on: ubuntu-latest"
          jobExtra
          "    steps:"
          "      - run: dotnet fsi build.fsx -- gate --framework net10.0"
          stepExtra ]

type GateMutationTests() =
    [<Theory>]
    [<InlineData("    if: false")>]
    [<InlineData("    if: ${{ false }}")>]
    [<InlineData("    if: 0")>]
    [<InlineData("    if: FALSE")>]
    member _.DisabledJobIsRejected(extra: string) =
        let violations = workflowViolations (parseDocument (mutationWorkflow extra ""))

        Assert.True(
            violations |> List.exists (fun violation -> violation.Contains "job 'build-test-package' is disabled"),
            String.Join("; ", violations)
        )

    [<Theory>]
    [<InlineData("        if: false")>]
    [<InlineData("        if: ${{ false }}")>]
    [<InlineData("        if: '0'")>]
    [<InlineData("        if: False")>]
    member _.DisabledStepIsRejected(extra: string) =
        let violations = workflowViolations (parseDocument (mutationWorkflow "" extra))

        Assert.True(
            violations |> List.exists (fun violation -> violation.Contains "step '<unnamed step>' is disabled"),
            String.Join("; ", violations)
        )

    [<Theory>]
    [<InlineData("    continue-on-error: true")>]
    [<InlineData("    continue-on-error: 'true'")>]
    [<InlineData("    continue-on-error: ${{ true }}")>]
    [<InlineData("    continue-on-error: TRUE")>]
    member _.ContinueOnErrorJobIsRejected(extra: string) =
        let violations = workflowViolations (parseDocument (mutationWorkflow extra ""))

        Assert.True(
            violations |> List.exists (fun violation -> violation.Contains "job 'build-test-package' enables continue-on-error"),
            String.Join("; ", violations)
        )

    [<Theory>]
    [<InlineData("        continue-on-error: true")>]
    [<InlineData("        continue-on-error: 'true'")>]
    [<InlineData("        continue-on-error: ${{ true }}")>]
    member _.ContinueOnErrorStepIsRejected(extra: string) =
        let violations = workflowViolations (parseDocument (mutationWorkflow "" extra))

        Assert.True(
            violations |> List.exists (fun violation -> violation.Contains "step '<unnamed step>' enables continue-on-error"),
            String.Join("; ", violations)
        )

    [<Fact>]
    member _.ARealConditionalIsNotTreatedAsDisabled() =
        let text = mutationWorkflow "" "        if: matrix.tfm == 'net10.0'"
        Assert.Empty(workflowViolations (parseDocument text))

    [<Fact>]
    member _.AWorkflowRestatingACheckIsRejected() =
        let text = mutationWorkflow "" "      - run: dotnet build fsion.slnx -c Release"
        let problems = restatedChecks (parseDocument text)
        Assert.True(problems |> List.exists (fun problem -> problem.Contains "dotnet build"), String.Join("; ", problems))

let private timeoutWorkflow (jobs: string list) : string =
    String.concat "\n" ([ "name: timeout-mutations"; "on:"; "  pull_request:"; "jobs:" ] @ jobs)

type TimeoutMutationTests() =
    [<Fact>]
    member _.MissingAndNonPositiveTimeoutsAreRejected() =
        let text =
            timeoutWorkflow
                [ "  missing:"
                  "    runs-on: ubuntu-latest"
                  "    steps:"
                  "      - run: echo missing"
                  "  zero:"
                  "    runs-on: ubuntu-latest"
                  "    timeout-minutes: 0"
                  "    steps:"
                  "      - run: echo zero" ]

        let problems = timeoutProblems (parseDocument text)
        Assert.Equal(2, List.length problems)
        Assert.Contains("job 'missing' has no timeout-minutes", problems)
        Assert.Contains("job 'zero' has invalid timeout-minutes '0'", problems)

    [<Fact>]
    member _.ReusableWorkflowCallNeedsNoTimeout() =
        let text =
            timeoutWorkflow
                [ "  build:"
                  "    runs-on: ubuntu-latest"
                  "    timeout-minutes: 10"
                  "    steps:"
                  "      - run: echo build"
                  "  release:"
                  "    uses: ./.github/workflows/release.yml" ]

        Assert.Empty(timeoutProblems (parseDocument text))

type CompositeActionTests() =
    [<Fact>]
    member _.SetupFsionActionIsACompositeThatExportsItsInstallDirectory() =
        let path =
            Path.Combine(repositoryRoot, ".github", "actions", "setup-fsion", "action.yml")

        let root = File.ReadAllText path |> parseDocument |> mapping
        let runs = root |> requiredChild "runs" |> mapping
        Assert.Equal("composite", runs |> requiredChild "using" |> scalar)

        let steps = runs |> requiredChild "steps" |> sequenceOf
        Assert.NotEmpty steps

        let mutable exported = false

        for step in steps do
            let stepMap = mapping step
            Assert.True((child "shell" stepMap).IsSome, "composite run steps require a shell")

            match child "run" stepMap with
            | Some node when (scalar node).Contains("GITHUB_PATH", StringComparison.Ordinal) -> exported <- true
            | Some _ -> ()
            | None -> failwith "setup-fsion steps must run commands"

        Assert.True(exported, "setup-fsion must append its install directory to GITHUB_PATH")
