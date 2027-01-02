// SPDX-License-Identifier: Apache-2.0
module Legate.Tests.AgentBundlesTests

open System
open System.Collections.Generic
open System.IO
open System.IO.Compression
open System.Threading
open System.Threading.Tasks
open FsUnit.Xunit
open Legate
open Legate.Agents
open Legate.Storage.InMemory
open Legate.Testing
open Legate.Tests.TurnLoopTests
open Microsoft.Extensions.AI
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Logging.Abstractions
open Xunit

// ──────────────────────────────────────────────────────────────────────────
// Helpers

let private writeBundle (files: (string * string) list) : string =
    let root =
        Path.Combine(Path.GetTempPath(), "legate-bundle-tests", Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory root |> ignore

    for path, content in files do
        let file = Path.Combine(root, path)
        Directory.CreateDirectory(string (Path.GetDirectoryName file)) |> ignore
        File.WriteAllText(file, content)

    root

/// Writes a bundle from relative paths and contents, runs the test on its
/// folder, and deletes it.
let withBundle (files: (string * string) list) (test: string -> 'T) : 'T =
    let root = writeBundle files

    try
        test root
    finally
        Directory.Delete(root, true)

/// The same for a test that runs a session.
let private withBundleAsync (files: (string * string) list) (test: string -> Task<unit>) : Task =
    task {
        let root = writeBundle files

        try
            do! test root
        finally
            Directory.Delete(root, true)
    }

let private agentsFile = "AGENTS.md", "---\nname: support\n---\nHelp customers.\n"

let private load (root: string) =
    AgentBundles.load (BundleSource.at root ()) id

/// Loads a folder that is not a valid bundle and returns the error text.
let private problemOf (files: (string * string) list) : string =
    withBundle files (fun root -> Assert.Throws<ExecutionSetupException>(fun () -> load root |> ignore).Message)

/// Writes a zip file with these entries. A path that ends in '/' is a folder.
let private writeZip (file: string) (entries: (string * string) list) : unit =
    use target = new FileStream(file, FileMode.Create)
    use archive = new ZipArchive(target, ZipArchiveMode.Create)

    for path, content in entries do
        let entry = archive.CreateEntry path

        if not (path.EndsWith '/') then
            use writer = new StreamWriter(entry.Open())
            writer.Write content

/// Writes a zip file, runs the test on its path, and deletes it.
let private withZip (entries: (string * string) list) (test: string -> 'T) : 'T =
    withBundle [] (fun root ->
        let file = Path.Combine(root, "support.zip")
        writeZip file entries
        test file)

/// Loads a zip file that is not a valid bundle and returns the error text.
let private zipProblemOf (entries: (string * string) list) : string =
    withZip entries (fun file -> Assert.Throws<ExecutionSetupException>(fun () -> load file |> ignore).Message)

/// Collects what is logged.
type RecordingLogger() =
    let lines = ResizeArray<LogLevel * string>()

    member _.Lines = lines |> Seq.toList

    interface ILogger with
        member _.BeginScope _ = null
        member _.IsEnabled _ = true

        member _.Log(level, _, state, error, format) =
            lines.Add(level, format.Invoke(state, error))

// ──────────────────────────────────────────────────────────────────────────
// Loading

[<Fact>]
let ``A bundle loads its agent, skills and sub-agents`` () =
    withBundle
        [
            "AGENTS.md",
            "---\nname: support\nversion: 1.0.0\nauthor: Ada\ndescription: Answers customers\nmodel: openai/gpt-5\n---\n\n# Support\n\nHelp customers.\n"
            ".agents/skills/refunds/SKILL.md", "---\nname: refunds\ndescription: Handle a refund\n---\n# Refunds\n"
            ".agents/skills/refunds/limits.md", "Up to 100."
            ".agents/agents/billing/AGENT.md",
            "---\ndescription: Looks up invoices\nmodel: google/gemini-2.5-flash\ntools:\n  - read_file\n---\nFind invoices.\n"
            ".agents/agents/writer/AGENT.md", "---\nname: writer\ndescription: Writes replies\n---\nWrite.\n"
            "README.md", "Not part of the agent."
        ]
        (fun root ->
            let bundle = load root

            bundle.Agent.Name |> should equal "support"
            bundle.Agent.Description |> should equal "Answers customers"
            bundle.Agent.Model.Value |> should equal "openai/gpt-5"
            bundle.Agent.SystemPrompt |> should equal "# Support\n\nHelp customers."
            bundle.Agent.Tenant |> should equal TenantId.Default
            bundle.Agent.Enabled |> should equal true

            bundle.Skills
            |> List.map (fun skill -> skill.Name)
            |> should equal [ "refunds" ]

            let billing, writer = bundle.SubAgents[0], bundle.SubAgents[1]
            billing.Name |> should equal "billing"
            billing.Description |> should equal "Looks up invoices"
            billing.Model.Value |> should equal "google/gemini-2.5-flash"
            billing.SystemPrompt |> should equal "Find invoices."

            (nonNull billing.ToolSelection).BuiltIns
            |> Seq.toList
            |> should equal [ "read_file" ]

            writer.Name |> should equal "writer"
            writer.Model |> should equal AgentFileParser.defaultModel
            Assert.Null writer.ToolSelection)

[<Fact>]
let ``The template that the specification offers is a valid bundle`` () =
    let root = Path.Combine(AppContext.BaseDirectory, "AgentBundle")
    let bundle = load root

    bundle.Agent.Name |> should equal "support"

    bundle.Skills
    |> List.map (fun skill -> skill.Name)
    |> should equal [ "refunds" ]

    bundle.SubAgents
    |> List.map (fun agent -> agent.Name)
    |> should equal [ "reviewer" ]

    AgentBundles.ignoredFolders bundle.Source |> should be Empty

[<Fact>]
let ``Only AGENTS.md with a name is required`` () =
    withBundle [ agentsFile ] (fun root ->
        let bundle = load root

        bundle.Agent.SystemPrompt |> should equal "Help customers."
        bundle.Agent.Model |> should equal AgentFileParser.defaultModel
        Assert.Null bundle.Agent.Description
        bundle.Skills |> should be Empty
        bundle.SubAgents |> should be Empty)

[<Fact>]
let ``Windows line endings and a byte order mark load the same`` () =
    withBundle
        [
            "AGENTS.md", "\uFEFF---\r\nname: support\r\n---\r\nOne.\r\nTwo.\r\n"
        ]
        (fun root -> (load root).Agent.SystemPrompt |> should equal "One.\nTwo.")

[<Fact>]
let ``An empty tool list leaves a sub-agent without tools`` () =
    withBundle
        [
            agentsFile
            ".agents/agents/writer/AGENT.md", "---\ndescription: Writes\ntools: []\n---\nWrite.\n"
        ]
        (fun root ->
            let writer = (load root).SubAgents.Head
            (nonNull writer.ToolSelection).BuiltIns.Count |> should equal 0)

// ──────────────────────────────────────────────────────────────────────────
// IDs

[<Fact>]
let ``The ID comes from the name and is the same in another folder`` () =
    let idOf name =
        withBundle
            [
                "AGENTS.md", $"---\nname: {name}\n---\nHi.\n"
            ]
            (fun root -> (load root).Agent.Id)

    idOf "support" |> should equal (idOf "support")
    idOf "support" |> should not' (equal (idOf "billing"))

    // Stored sessions refer to this value, so it must never change.
    idOf "support" |> should equal (AgentId.Parse "7SYM948F7PEJ8WFFFPSNZPAQ87")

[<Fact>]
let ``An agent from code has the same ID as one from a folder with its name`` () =
    let services = ServiceCollection()
    services.AddLegate(fun builder -> builder.Agents.Add(" support ", ignore))
    use provider = services.BuildServiceProvider()

    let agents =
        provider.GetRequiredService<IAgentStore>().ListAgents(TenantId.Default, CancellationToken.None).Result

    let agent = Seq.exactlyOne agents
    agent.Name |> should equal "support"
    agent.Id |> should equal (AgentId.Parse "7SYM948F7PEJ8WFFFPSNZPAQ87")

[<Fact>]
let ``The host can change the settings of an agent from a folder`` () =
    let id = AgentId.New()

    withBundle [ agentsFile ] (fun root ->
        let services = ServiceCollection()

        services.AddLegate(fun builder ->
            builder.Agents.AddFromBundle(
                root,
                fun agent ->
                    agent.Id <- id
                    agent.Model <- ModelReference.Parse "anthropic/claude-sonnet"
                    agent.SystemPrompt <- agent.SystemPrompt + " Be brief."
            ))

        use provider = services.BuildServiceProvider()

        let agent =
            provider.GetRequiredService<IAgentStore>().GetAgent(TenantId.Default, id, CancellationToken.None).Result
            |> nonNull

        agent.Name |> should equal "support"
        agent.Model.Value |> should equal "anthropic/claude-sonnet"
        agent.SystemPrompt |> should equal "Help customers. Be brief.")

// ──────────────────────────────────────────────────────────────────────────
// Problems

[<Theory>]
[<InlineData("Help customers.", "must start with a '---' line")>]
[<InlineData("---\nname: support\nHelp customers.", "has no '---' line that ends its frontmatter")>]
[<InlineData("---\ndescription: Help\n---\nHi.", "has no 'name'")>]
[<InlineData("---\nname:\n---\nHi.", "has no 'name'")>]
[<InlineData("---\nname: [a]\n---\nHi.", "has a 'name' that is not plain text")>]
[<InlineData("---\njust text\n---\nHi.", "needs frontmatter with one 'key: value' on each line")>]
[<InlineData("---\nname: support\ndescription: Help: always\n---\nHi.", "has invalid YAML near line 3")>]
[<InlineData("---\nname: support\nmodel: gpt-5\n---\nHi.", "has the model 'gpt-5'. Write it as provider/model")>]
[<InlineData("---\nname: support\ntools: [read_file]\n---\nHi.", "has 'tools', which only works in the AGENT.md")>]
let ``A problem in AGENTS.md names the file and the fix`` (content: string, expected: string) =
    for problem in
        [
            problemOf [ "AGENTS.md", content ]
            zipProblemOf [ "AGENTS.md", content ]
        ] do
        problem |> should haveSubstring "AGENTS.md'"
        problem |> should haveSubstring expected

[<Theory>]
[<InlineData(".agents/agents/billing/AGENT.md", "---\ntools: [exec]\n---\nHi.", "has no 'description'")>]
[<InlineData(".agents/agents/billing/AGENT.md",
             "---\nname: other\ndescription: d\n---\nHi.",
             "has the name 'other', but its folder is 'billing'")>]
[<InlineData(".agents/agents/billing/AGENT.md",
             "---\ndescription: d\nmodel: gemini-2.5-flash\n---\nHi.",
             "has the model 'gemini-2.5-flash'")>]
[<InlineData(".agents/agents/billing/AGENT.md",
             "---\ndescription: d\ntools: read_file\n---\nHi.",
             "has 'tools' that are not a list")>]
[<InlineData(".agents/agents/billing/notes.md", "Hi.", "has no AGENT.md")>]
[<InlineData(".agents/skills/refunds/SKILL.md", "---\nname: refunds\n---\nHi.", "has no 'description'")>]
[<InlineData(".agents/skills/refunds/SKILL.md", "---\ndescription: d\n---\nHi.", "has no 'name'")>]
[<InlineData(".agents/skills/refunds/SKILL.md",
             "---\nname: other\ndescription: d\n---\nHi.",
             "has the name 'other', but its folder is 'refunds'")>]
[<InlineData(".agents/skills/refunds/skill.md", "---\nname: refunds\ndescription: d\n---\nHi.", "to 'SKILL.md'")>]
[<InlineData(".agents/skills/Refund_Policy/SKILL.md",
             "---\nname: refunds\ndescription: d\n---\nHi.",
             "Its name can have up to 64 lowercase letters, digits and single hyphens")>]
[<InlineData(".agents/skills/a--b/SKILL.md", "---\nname: a--b\ndescription: d\n---\nHi.", "single hyphens")>]
let ``A problem in a skill or sub-agent names the file and the fix`` (path: string, content: string, expected: string) =
    let files = [ agentsFile; path, content ]
    problemOf files |> should haveSubstring expected
    zipProblemOf files |> should haveSubstring expected

[<Fact>]
let ``A file over the limit is refused`` () =
    problemOf
        [
            "AGENTS.md", "---\nname: support\n---\n" + String('x', SkillDiscovery.MaxSkillFileBytes)
        ]
    |> should haveSubstring "is larger than 256 KB"

[<Fact>]
let ``A folder in the old format explains the new layout`` () =
    let problem =
        problemOf
            [
                "writer.md", "---\nname: writer\n---\nWrite.\n"
            ]

    problem
    |> should haveSubstring "no longer reads separate agent files such as 'writer.md'"

    problem |> should haveSubstring AgentBundles.SpecUrl

[<Fact>]
let ``A folder of bundles asks for one call for each agent`` () =
    problemOf [ "support/AGENTS.md", snd agentsFile ]
    |> should haveSubstring "the folder 'support' in it does"

[<Fact>]
let ``A folder that does not exist is named in full`` () =
    let root = Path.Combine(Path.GetTempPath(), "legate-no-such-bundle")

    Assert.Throws<ExecutionSetupException>(fun () -> load root |> ignore).Message
    |> should equal $"The agent bundle '{root}' does not exist."

// ──────────────────────────────────────────────────────────────────────────
// Zip files

let private zipFiles =
    [
        "AGENTS.md", "---\nname: support\nmodel: openai/gpt-5\n---\nHelp customers.\n"
        ".agents/skills/refunds/SKILL.md", "---\nname: refunds\ndescription: Handle a refund\n---\n# Refunds\n"
        ".agents/skills/refunds/reference/limits.md", "Up to 100."
        ".agents/agents/billing/AGENT.md", "---\ndescription: Looks up invoices\n---\nFind invoices.\n"
        "README.md", "Not part of the agent."
    ]

/// Everything that two forms of one bundle must have in common.
let private contentsOf (bundle: AgentBundle) =
    let tenant, id = bundle.Agent.Tenant, bundle.Agent.Id

    let listed =
        bundle.Files.ListFiles(tenant, id, BundleFiles.Version, ".agents/skills/refunds", CancellationToken.None).Result
        |> Seq.toList

    let texts =
        [
            for path in listed do
                use content =
                    bundle.Files.ReadFile(tenant, id, BundleFiles.Version, path, CancellationToken.None).Result
                    |> nonNull

                use reader = new StreamReader(content)
                path, reader.ReadToEnd()
        ]

    let agents =
        bundle.Agent :: bundle.SubAgents
        |> List.map (fun agent -> agent.Id, agent.Name, agent.Description, agent.Model, agent.SystemPrompt)

    agents, bundle.Skills, texts

[<Fact>]
let ``A zip file loads the same agent as its folder`` () =
    let fromFolder = withBundle zipFiles (load >> contentsOf)
    let fromZip = withZip zipFiles (load >> contentsOf)

    fromZip |> should equal fromFolder

    let _, _, texts = fromZip
    texts |> List.map fst |> should equal [ fst zipFiles[1]; fst zipFiles[2] ]
    snd texts[1] |> should equal "Up to 100."

[<Fact>]
let ``A zip file made from the folder itself loads too`` () =
    let expected = withZip zipFiles (load >> contentsOf)

    // macOS adds entries of its own.
    [
        for path, content in zipFiles do
            $"support/{path}", content

        "support/.agents/", ""
        "support/.DS_Store", "x"
        "__MACOSX/support/._AGENTS.md", "x"
    ]
    |> fun entries -> withZip entries (load >> contentsOf)
    |> should equal expected

    // Windows PowerShell 5.1 can write backslashes.
    [
        for path, content in zipFiles do
            $"support/{path}".Replace('/', '\\'), content
    ]
    |> fun entries -> withZip entries (load >> contentsOf)
    |> should equal expected

[<Fact>]
let ``A zip file without an agent, or with several, explains what to do`` () =
    let empty = zipProblemOf [ "notes.txt", "Hi." ]

    empty
    |> should haveSubstring "support.zip' has no AGENTS.md, so it is not an agent bundle"

    empty |> should haveSubstring AgentBundles.SpecUrl

    zipProblemOf
        [
            "billing/AGENTS.md", snd agentsFile
            "support/AGENTS.md", snd agentsFile
        ]
    |> should haveSubstring "Make one zip file for each agent"

    zipProblemOf
        [
            agentsFile
            ".agents/skills/refunds/", ""
        ]
    |> should haveSubstring "has no SKILL.md"

[<Fact>]
let ``A file that is not a zip file is refused`` () =
    withBundle [ "support.zip", "Hi." ] (fun root ->
        let file = Path.Combine(root, "support.zip")

        Assert.Throws<ExecutionSetupException>(fun () -> load file |> ignore).Message
        |> should startWith $"The agent bundle '{file}' is not a valid zip file:")

[<Fact>]
let ``Only large files of the agent itself are refused`` () =
    let large = String('0', int BundleSource.MaxUnpackedBytes + 1)

    withZip [ agentsFile; "video.raw", large ] load
    |> fun bundle -> bundle.Agent.Name |> should equal "support"

    zipProblemOf
        [
            agentsFile
            ".agents/skills/refunds/video.raw", large
        ]
    |> should haveSubstring "unpacks to more than 32 MB"

// ──────────────────────────────────────────────────────────────────────────
// Catalog

let private catalogOf (logger: ILogger) (roots: string list) =
    AgentBundleCatalog(
        roots |> List.map (fun root -> AgentBundleRegistration(root, id)),
        [],
        Path.GetTempPath(),
        logger
    )

[<Fact>]
let ``Two bundles with one name stop startup`` () =
    withBundle
        [
            "a/AGENTS.md", snd agentsFile
            "b/AGENTS.md", snd agentsFile
        ]
        (fun root ->
            let catalog =
                catalogOf
                    NullLogger.Instance
                    [
                        Path.Combine(root, "a")
                        Path.Combine(root, "b")
                    ]

            Assert.Throws<InvalidOperationException>(fun () -> catalog.Validate()).Message
            |> should haveSubstring "have the same name 'support'")

[<Fact>]
let ``Folders next to .agents that look like skills are reported`` () =
    withBundle
        [
            agentsFile
            "skills/refunds/SKILL.md", "---\nname: refunds\n---\n"
        ]
        (fun root ->
            let logger = RecordingLogger()
            (catalogOf logger [ root ]).Validate()

            let level, line = logger.Lines |> List.exactlyOne
            level |> should equal LogLevel.Warning
            line |> should haveSubstring "The folder skills of the agent bundle")

[<Fact>]
let ``An edit applies on the next read and a broken one keeps the last version`` () =
    withBundle [ agentsFile ] (fun root ->
        let logger = RecordingLogger()
        let catalog = catalogOf logger [ root ]

        let write (text: string) =
            File.WriteAllText(Path.Combine(root, "AGENTS.md"), text)

        let read () =
            (catalog.Read() |> List.exactlyOne).Agent

        let first = read ()

        write "---\nname: helpdesk\n---\nHelp everyone.\n"
        let edited = read ()
        edited.Name |> should equal "helpdesk"
        edited.SystemPrompt |> should equal "Help everyone."
        edited.Id |> should equal first.Id

        write "---\nname: helpdesk\n"
        (read ()).SystemPrompt |> should equal "Help everyone."
        (read ()).SystemPrompt |> should equal "Help everyone."

        let level, line = logger.Lines |> List.exactlyOne
        level |> should equal LogLevel.Error
        line |> should haveSubstring "has no '---' line that ends its frontmatter"

        write "---\nname: helpdesk\n---\nFixed.\n"
        (read ()).SystemPrompt |> should equal "Fixed.")

[<Fact>]
let ``A new zip file applies on the next read and a broken one keeps the last version`` () =
    withZip [ agentsFile ] (fun file ->
        let logger = RecordingLogger()
        let catalog = catalogOf logger [ file ]

        let prompt () =
            (catalog.Read() |> List.exactlyOne).Agent.SystemPrompt

        prompt () |> should equal "Help customers."

        writeZip
            file
            [
                "AGENTS.md", "---\nname: support\n---\nHelp everyone.\n"
            ]

        prompt () |> should equal "Help everyone."

        File.WriteAllText(file, "Half an upload")
        prompt () |> should equal "Help everyone."
        prompt () |> should equal "Help everyone."

        File.Delete file
        prompt () |> should equal "Help everyone."

        logger.Lines |> List.map fst |> should equal [ LogLevel.Error; LogLevel.Error ]
        snd logger.Lines[0] |> should haveSubstring "is not a valid zip file"
        snd logger.Lines[1] |> should haveSubstring "does not exist"

        writeZip
            file
            [
                "AGENTS.md", "---\nname: support\n---\nFixed.\n"
            ]

        prompt () |> should equal "Fixed.")

// ──────────────────────────────────────────────────────────────────────────
// Sessions

/// Records the messages and the tools of every model call. A scripted client
/// answers without streaming, so this is its only entry point.
type private RecordingClient(inner: IChatClient) =
    inherit DelegatingChatClient(inner)

    let calls = ResizeArray<ChatMessage list * AITool list>()

    member _.Calls = calls |> Seq.toList

    override _.GetResponseAsync(messages, options, token) =
        let tools =
            Option.ofObj options
            |> Option.bind (fun options -> Option.ofObj options.Tools)
            |> Option.map List.ofSeq
            |> Option.defaultValue []

        calls.Add(List.ofSeq messages, tools)
        base.GetResponseAsync(messages, options, token)

let private hostTool (name: string) : AITool =
    AIFunctionFactory.Create(Func<string>(fun () -> name), name)

/// Starts a host, runs the work with its client and a lookup of agents by
/// name, and returns the work's result with the model calls and the log.
let private withHost
    (configure: LegateBuilder -> unit)
    (steps: ScriptStep list)
    (work: SessionClient -> (string -> AgentId) -> Task<'T>)
    =
    task {
        let client = new RecordingClient(scripted steps)
        let database = InMemoryDatabase()
        let logger = RecordingLogger()
        let services = ServiceCollection()

        services.AddLegate(fun builder ->
            builder.Llm.AddProvider(BuilderTests.StubLlmProvider())
            builder.Workspace.UseRuntime(BuilderTests.StubWorkspaceRuntime())
            builder.Storage.UseSessionStore(InMemorySessionStore(database))
            builder.Tools.Add(hostTool "read_file")
            builder.Tools.Add(hostTool "send_email")
            configure builder)

        services.AddSingleton<ISessionEventStore>(InMemorySessionEventStore(database))
        |> ignore

        services.AddSingleton<IChatClient>(client) |> ignore

        services.AddSingleton<ILogger<SessionClient>>(
            { new ILogger<SessionClient> with
                member _.BeginScope state = (logger :> ILogger).BeginScope state
                member _.IsEnabled level = (logger :> ILogger).IsEnabled level

                member _.Log(level, id, state, error, format) =
                    (logger :> ILogger).Log(level, id, state, error, format)
            }
        )
        |> ignore

        use provider = services.BuildServiceProvider()

        let host =
            provider.GetServices<IHostedService>()
            |> Seq.pick (function
                | :? LocalActorSystemService as local -> Some(local :> IHostedService)
                | _ -> None)

        do! host.StartAsync CancellationToken.None

        try
            let legate = provider.GetRequiredService<SessionClient>()

            let! agents =
                provider.GetRequiredService<IAgentStore>().ListAgents(TenantId.Default, CancellationToken.None)

            let idOf name =
                (agents |> Seq.find (fun agent -> agent.Name = name)).Id

            let! result = work legate idOf
            return result, client.Calls, logger.Lines
        finally
            host.StopAsync(CancellationToken.None).Wait()
    }

let private prompt (legate: SessionClient) (session: Session) =
    task {
        let! result = legate.PromptAndWaitAsync(session.Id, UserMessage.Text "Go", CancellationToken.None)
        result.Status |> should equal TurnStatus.Completed
    }

/// Runs one prompt against the named agent and returns the model calls, the
/// journal and the log.
let private runTurn (configure: LegateBuilder -> unit) (agentName: string) (steps: ScriptStep list) =
    task {
        let! journal, calls, log =
            withHost configure steps (fun legate idOf ->
                task {
                    let! session = legate.OpenSessionAsync(idOf agentName, null, CancellationToken.None)
                    do! prompt legate session
                    return! legate.ReadEventsAsync(session.Id, 0L, 100, CancellationToken.None)
                })

        return calls, Seq.toList journal, log
    }

let private systemText (messages: ChatMessage list) =
    messages
    |> List.filter (fun message -> message.Role = ChatRole.System)
    |> List.map (fun message -> message.Text)

let private toolNames (tools: AITool list) =
    tools |> List.map (fun tool -> tool.Name) |> List.sort

let private lastResult (messages: ChatMessage list) =
    messages
    |> List.collect (fun message -> List.ofSeq message.Contents)
    |> List.choose (function
        | :? FunctionResultContent as result -> Some(string result.Result)
        | _ -> None)
    |> List.last

let private call (tool: string) (args: (string * string) list) =
    let values = Dictionary<string, obj>()

    for name, value in args do
        values[name] <- value

    ScriptStep.ToolCall(Guid.NewGuid().ToString("N"), tool, values)

let private supportBundle =
    [
        "AGENTS.md", "---\nname: support\ndescription: Answers customers\n---\nHelp customers.\n"
        ".agents/skills/refunds/SKILL.md", "---\nname: refunds\ndescription: Handle a refund\n---\n# Refund steps\n"
        ".agents/skills/refunds/reference/limits.md", "Up to 100."
        ".agents/agents/billing/AGENT.md",
        "---\ndescription: Looks up invoices\ntools:\n  - read_file\n  - skill\n  - turbo_laser\n---\nFind invoices.\n"
    ]

[<Fact>]
let ``A session sends the instructions and offers the bundle's skills and sub-agents`` () : Task =
    withBundleAsync supportBundle (fun root ->
        task {
            let! calls, _, log =
                runTurn
                    (fun builder ->
                        builder.Agents.AddFromBundle root
                        builder.Agents.Add("other", fun agent -> agent.Description <- "Another agent"))
                    "support"
                    [ ScriptStep.Text "Done" ]

            let messages, tools = List.exactlyOne calls
            let system = systemText messages |> List.exactlyOne

            system |> should startWith "Help customers."

            system
            |> should haveSubstring "<skill name=\"refunds\" description=\"Handle a refund\" />"

            toolNames tools
            |> should
                equal
                [
                    "read_file"
                    "send_email"
                    "skill"
                    "task"
                ]

            let task = tools |> List.find (fun tool -> tool.Name = "task")
            task.Description |> should haveSubstring "- billing: Looks up invoices"
            task.Description.Contains "other" |> should equal false
            task.Description.Contains "support" |> should equal false

            log
            |> List.filter (fun (level, _) -> level = LogLevel.Warning)
            |> List.map snd
            |> List.exactlyOne
            |> should haveSubstring "names the tool turbo_laser"
        })

[<Fact>]
let ``A session that changes its agent gets the new instructions, skills and sub-agents`` () : Task =
    withBundleAsync supportBundle (fun root ->
        task {
            let! _, calls, _ =
                withHost
                    (fun builder ->
                        builder.Agents.AddFromBundle root
                        builder.Agents.Add("writer", fun agent -> agent.SystemPrompt <- "Write poems."))
                    [
                        ScriptStep.Text "One"
                        ScriptStep.Text "Two"
                        ScriptStep.Text "Three"
                    ]
                    (fun legate idOf ->
                        task {
                            let! session = legate.OpenSessionAsync(idOf "writer", null, CancellationToken.None)
                            do! prompt legate session
                            let! _ = legate.SetAgentAsync(session.Id, idOf "support", CancellationToken.None)
                            do! prompt legate session
                            let! _ = legate.SetAgentAsync(session.Id, idOf "writer", CancellationToken.None)
                            do! prompt legate session
                        })

            let sent (index: int) =
                (fst calls[index]).Head.Text, toolNames (snd calls[index])

            fst (sent 0) |> should equal "Write poems."
            fst (sent 1) |> should startWith "Help customers."
            fst (sent 2) |> should equal "Write poems."

            snd (sent 1) |> should contain "skill"
            snd (sent 2) |> should not' (contain "skill")

            // Instructions are never kept in the conversation.
            let mentions (text: string) (index: int) =
                fst calls[index]
                |> List.filter (fun message -> message.Text.Contains text)
                |> List.length

            mentions "Write poems." 1 |> should equal 0
            mentions "Write poems." 2 |> should equal 1
            mentions "Help customers." 2 |> should equal 0
        })

[<Fact>]
let ``The skill tool reads a skill and its files`` () : Task =
    withBundleAsync supportBundle (fun root ->
        task {
            let! calls, journal, _ =
                runTurn
                    (fun builder -> builder.Agents.AddFromBundle root)
                    "support"
                    [
                        call "skill" [ "name", "refunds" ]
                        call
                            "skill"
                            [
                                "name", "refunds"
                                "file", "reference/limits.md"
                            ]
                        ScriptStep.Text "Done"
                    ]

            let skill = lastResult (fst calls[1])
            skill |> should haveSubstring "# Refund steps"
            skill |> should haveSubstring "- .agents/skills/refunds/reference/limits.md"
            lastResult (fst calls[2]) |> should equal "Up to 100."

            journal
            |> List.choose (function
                | :? SkillLoadedEvent as loaded -> Some loaded.SkillName
                | _ -> None)
            |> should equal [ "refunds" ]
        })

[<Fact>]
let ``An agent from a zip file is opened by name and reads its skill files`` () : Task =
    withBundleAsync [] (fun root ->
        task {
            let file = Path.Combine(root, "support.zip")
            writeZip file supportBundle

            let! _, calls, _ =
                withHost
                    (fun builder -> builder.Agents.AddFromBundle file)
                    [
                        call
                            "skill"
                            [
                                "name", "refunds"
                                "file", "reference/limits.md"
                            ]
                        ScriptStep.Text "Done"
                    ]
                    (fun legate _ ->
                        task {
                            let! session = legate.OpenSessionAsync "support"
                            do! prompt legate session
                        })

            systemText (fst calls[0])
            |> List.exactlyOne
            |> should startWith "Help customers."

            lastResult (fst calls[1]) |> should equal "Up to 100."
        })

[<Fact>]
let ``An agent from code that replaces a folder gets nothing from it`` () : Task =
    withBundleAsync supportBundle (fun root ->
        task {
            let! calls, _, _ =
                runTurn
                    (fun builder ->
                        builder.Agents.AddFromBundle root
                        builder.Agents.Add("support", fun agent -> agent.SystemPrompt <- "From code."))
                    "support"
                    [ ScriptStep.Text "Done" ]

            let messages, tools = List.exactlyOne calls
            systemText messages |> should equal [ "From code." ]
            toolNames tools |> should equal [ "read_file"; "send_email" ]
        })

[<Fact>]
let ``A long skill reaches the model whole`` () : Task =
    let body = String('x', TurnLoop.DefaultMaxToolResultChars * 3)

    withBundleAsync
        [
            agentsFile
            ".agents/skills/long/SKILL.md", $"---\nname: long\ndescription: d\n---\n{body}\n"
        ]
        (fun root ->
            task {
                let! calls, _, _ =
                    runTurn
                        (fun builder -> builder.Agents.AddFromBundle root)
                        "support"
                        [
                            call "skill" [ "name", "long" ]
                            ScriptStep.Text "Done"
                        ]

                lastResult (fst calls[1]) |> should haveSubstring body
            })

[<Fact>]
let ``A sub-agent runs with its own instructions, tools and the bundle's skills`` () : Task =
    withBundleAsync supportBundle (fun root ->
        task {
            let! calls, _, _ =
                runTurn
                    (fun builder -> builder.Agents.AddFromBundle root)
                    "support"
                    [
                        call
                            "task"
                            [
                                "subagent", "billing"
                                "task", "Find invoice 7"
                            ]
                        call "skill" [ "name", "refunds" ]
                        ScriptStep.Text "Invoice 7 is paid"
                        ScriptStep.Text "Done"
                    ]

            let messages, tools = calls[1]
            let system = systemText messages |> List.exactlyOne

            system |> should startWith "Find invoices."
            system |> should haveSubstring "<skill name=\"refunds\""
            toolNames tools |> should equal [ "read_file"; "skill" ]
            lastResult (fst calls[2]) |> should haveSubstring "# Refund steps"
            lastResult (fst calls[3]) |> should haveSubstring "Invoice 7 is paid"
        })

[<Fact>]
let ``A sub-agent's text is its tool result and never the calling agent's own text`` () : Task =
    withBundleAsync supportBundle (fun root ->
        task {
            let stream (chunks: AIContent list) = ScriptStep.Stream(ResizeArray chunks)

            let arguments = Dictionary<string, obj>()
            arguments["subagent"] <- "billing"
            arguments["task"] <- "Find invoice 7"

            let! _, journal, _ =
                runTurn
                    (fun builder -> builder.Agents.AddFromBundle root)
                    "support"
                    [
                        stream
                            [
                                TextContent "I will ask billing."
                                FunctionCallContent("c1", "task", arguments)
                            ]
                        stream
                            [
                                TextReasoningContent "Invoice 7?"
                                TextContent "Invoice 7 is paid"
                            ]
                        stream [ TextContent "It is paid." ]
                    ]

            journal
            |> List.choose (function
                | :? TextDeltaEvent as delta -> Some delta.Text
                | :? ReasoningDeltaEvent as delta -> Some delta.Text
                | :? ToolCallCompletedEvent as completed ->
                    completed.ResultText |> should haveSubstring "Invoice 7 is paid"
                    Some "tool"
                | _ -> None)
            |> should
                equal
                [
                    "I will ask billing."
                    "tool"
                    "It is paid."
                ]
        })

[<Fact>]
let ``An agent from code can call a bundle's agent, which brings its own skills`` () : Task =
    withBundleAsync supportBundle (fun root ->
        task {
            let! calls, journal, _ =
                runTurn
                    (fun builder ->
                        builder.Agents.AddFromBundle root
                        builder.Agents.Add("front", ignore))
                    "front"
                    [
                        call
                            "task"
                            [
                                "subagent", "support"
                                "task", "Refund order 7"
                            ]
                        call "skill" [ "name", "refunds" ]
                        ScriptStep.Text "Refunded"
                        ScriptStep.Text "Done"
                    ]

            toolNames (snd calls[0]) |> should equal [ "read_file"; "send_email"; "task" ]

            let offered = snd calls[0] |> List.find (fun tool -> tool.Name = "task")
            offered.Description |> should haveSubstring "- support: Answers customers"
            offered.Description.Contains "billing" |> should equal false

            let messages, tools = calls[1]
            systemText messages |> List.exactlyOne |> should startWith "Help customers."
            toolNames tools |> should equal [ "read_file"; "send_email"; "skill" ]
            lastResult (fst calls[2]) |> should haveSubstring "# Refund steps"

            journal
            |> List.exists (function
                | :? SkillLoadedEvent as loaded -> loaded.SkillName = "refunds"
                | _ -> false)
            |> should equal true
        })

[<Fact>]
let ``An invalid bundle stops startup with its message`` () : Task =
    withBundleAsync
        [
            "AGENTS.md", "---\nname: support\nmodel: gpt-5\n---\nHi.\n"
        ]
        (fun root ->
            task {
                let! error =
                    Assert.ThrowsAsync<InvalidOperationException>(fun () ->
                        runTurn (fun builder -> builder.Agents.AddFromBundle root) "support" [] :> Task)

                error.Message
                |> should haveSubstring "has the model 'gpt-5'. Write it as provider/model"
            })
