// SPDX-License-Identifier: Apache-2.0
module Legate.Tests.SessionClientFacadeTests

open System
open System.Collections.Generic
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Akka.Actor
open FsUnit.Xunit
open Legate
open Legate.Storage.InMemory
open Legate.Testing
open Microsoft.Extensions.AI
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open Xunit

// Session client facade (issue 96): the DI-registered SessionClient over
// the suspendable router wiring, driven through the public
// SessionClientOperations. Every test owns its container, stores, actor
// system, and scripted transports: no live keys, no external services.
// Waits are event-driven with a ten-second bound, never sleeps.

// ──────────────────────────────────────────────────────────────────────────
// Helpers

let private waitBound = TimeSpan.FromSeconds 10.0

let private awaitWhat (work: Task<'T>) (what: string) : Task<'T> =
    task {
        try
            return! work.WaitAsync(waitBound, CancellationToken.None)
        with :? TimeoutException ->
            return raise (TimeoutException($"The test timed out waiting for {what}."))
    }

let private scripted (steps: ScriptStep list) : ScriptedChatClient =
    new ScriptedChatClient(ResizeArray<ScriptStep>(steps) :> IReadOnlyList<ScriptStep>)

let private sourced (tools: AITool list) : StaticToolSource =
    new StaticToolSource(ResizeArray<AITool>(tools) :> IReadOnlyList<AITool>)

let private tool (name: string) (result: string) (invocations: string list ref) : AITool =
    let method =
        Func<string>(fun () ->
            invocations.Value <- invocations.Value @ [ name ]
            result)

    AIFunctionFactory.Create(method, name, Unchecked.defaultof<string>, Unchecked.defaultof<JsonSerializerOptions>)
    :> AITool

/// A tool that signals entry, then blocks until released: keeps a turn
/// Running so Inject/Abort/Compact meet it mid-flight. Async-gated, so the
/// actor thread stays free to answer while the turn parks: a sync block
/// would pin the actor thread through the synchronous turn invocation.
let private blockingTool
    (name: string)
    (entered: ManualResetEventSlim)
    (release: TaskCompletionSource<string>)
    : AITool =
    let method =
        Func<Task<string>>(fun () ->
            entered.Set() |> ignore
            release.Task)

    AIFunctionFactory.Create(method, name, Unchecked.defaultof<string>, Unchecked.defaultof<JsonSerializerOptions>)
    :> AITool

/// Permission policy asking once for the gated tool, allowing the rest.
type private AskPolicy(gated: string) =
    interface IPermissionPolicy with
        member _.Evaluate(request) =
            if request.ToolName = gated then
                PermissionVerdict.Ask
            else
                PermissionVerdict.Allow

/// Builds a container with the facade registered: in-memory stores over
/// one database, the scripted chat client opted in, and the static tool
/// source. The caller registers anything else (policies, options) on the
/// returned collection before building the provider.
let private createServices (chatClient: ScriptedChatClient) (tools: StaticToolSource) : IServiceCollection =
    let database = InMemoryDatabase()

    let services = ServiceCollection() :> IServiceCollection

    LegateServiceCollectionExtensions.AddLegate(
        services,
        (fun (builder: LegateBuilder) ->
            builder.Llm.AddProvider(BuilderTests.StubLlmProvider())
            builder.Storage.UseSessionStore(InMemorySessionStore(database))
            builder.Workspace.UseRuntime(BuilderTests.StubWorkspaceRuntime())
            builder.Tools.AddSource(tools))
    )

    services.AddSingleton<ISessionEventStore>(InMemorySessionEventStore(database))
    |> ignore

    services.AddSingleton<IChatClient>(chatClient) |> ignore
    services

let private actorServiceOf (provider: IServiceProvider) : LocalActorSystemService =
    provider.GetServices<IHostedService>()
    |> Seq.pick (fun service ->
        match service with
        | :? LocalActorSystemService as local -> Some local
        | _ -> None)

/// Stops the local actor system, swallowing teardown noise.
let private stopQuietly (service: LocalActorSystemService) : Task =
    task {
        try
            do! (service :> IHostedService).StopAsync(CancellationToken.None)
        with _ ->
            ()
    }

/// Starts the local actor system (which initializes the immutable host
/// context), resolves the client, runs the work, then stops the system.
let private withClient (provider: IServiceProvider) (work: SessionClient -> Task<'T>) : Task<'T> =
    task {
        let service = actorServiceOf provider
        do! (service :> IHostedService).StartAsync(CancellationToken.None)
        let client = provider.GetRequiredService<SessionClient>()

        try
            let! outcome = work client
            do! stopQuietly service
            return outcome
        with ex ->
            do! stopQuietly service
            return raise ex
    }

let private openSession (client: SessionClient) : Task<Session> =
    SessionClientOperations.OpenSessionAsync(client, AgentId.New(), null, CancellationToken.None)

let private settleWaiter (sessionId: SessionId) : TaskCompletionSource<TurnResult> =
    PromptWaitHubs.GetOrAdd(sessionId).EnqueueSettle()

let private settledOf (sessionId: SessionId) : IReadOnlyList<TurnResult> =
    PromptWaitHubs.GetOrAdd(sessionId).Settled

/// Reads the stored session row. Tests only read rows they created, so a
/// missing row is a test bug.
let private storedOf (client: SessionClient) (sessionId: SessionId) : Task<Session> =
    task {
        let! found = client.Store.GetSession(client.Tenant, sessionId, CancellationToken.None)

        match found with
        | null -> return raise (InvalidOperationException("Expected the session row to exist."))
        | session -> return session
    }

let private collectStream
    (client: SessionClient)
    (sessionId: SessionId)
    (fromSequence: int64)
    (take: int)
    : Task<SessionEvent list> =
    task {
        let collected = ResizeArray<SessionEvent>()

        let stream =
            SessionClientOperations.Subscribe(client, sessionId, fromSequence, CancellationToken.None)

        let enumerator = stream.GetAsyncEnumerator(CancellationToken.None)

        try
            let mutable remaining = take

            while remaining > 0 do
                let! has = awaitWhat (enumerator.MoveNextAsync().AsTask()) "the subscribed event"
                Assert.True(has)
                collected.Add(enumerator.Current)
                remaining <- remaining - 1

            return List.ofSeq collected
        finally
            enumerator.DisposeAsync().AsTask() |> ignore
    }

// ──────────────────────────────────────────────────────────────────────────
// Open

type private SwitchingProvider(first: IChatClient, second: IChatClient) =
    interface ILlmProvider with
        member _.Id = "switch-test"
        member _.DefaultModel = "first"

        member _.Capabilities =
            {
                Streaming = false
                Reasoning = false
                ToolCalling = true
            }

        member _.CreateChatClient(model, _) =
            if model.Model = "second" then second else first

[<Fact>]
let ``SetAgent switches the actual provider client on the next prompt`` () : Task =
    task {
        let first = scripted [ ScriptStep.Text "first model" ]
        let second = scripted [ ScriptStep.Text "second model" ]
        let database = InMemoryDatabase()
        let services = ServiceCollection()

        services.AddLegate(
            Action<LegateBuilder>(fun builder ->
                builder.Llm.AddProvider(BuilderTests.StubLlmProvider())
                builder.Workspace.UseRuntime(BuilderTests.StubWorkspaceRuntime())
                builder.Storage.UseSessionStore(InMemorySessionStore(database))

                builder.Agents.Add("first", fun agent -> agent.Model <- ModelReference.Parse("switch-test/first"))

                builder.Agents.Add("second", fun agent -> agent.Model <- ModelReference.Parse("switch-test/second")))
        )

        services.AddSingleton<ISessionEventStore>(InMemorySessionEventStore(database))
        |> ignore

        services.AddSingleton<IChatClient>(first) |> ignore
        services.AddSingleton<ILlmProvider>(SwitchingProvider(first, second)) |> ignore

        services.AddSingleton<Func<ModelReference, IChatClient>>(
            Func<ModelReference, IChatClient>(fun model -> if model.Model = "second" then second else first)
        )
        |> ignore

        use provider = services.BuildServiceProvider()
        let! agents = provider.GetRequiredService<IAgentStore>().ListAgents(TenantId.Default, CancellationToken.None)

        let agent name =
            agents |> Seq.find (fun agent -> agent.Name = name)

        do!
            withClient provider (fun client ->
                task {
                    let! session =
                        SessionClientOperations.OpenSessionAsync(
                            client,
                            (agent "first").Id,
                            null,
                            CancellationToken.None
                        )

                    let! result =
                        SessionClientExtensions.PromptAndWaitAsync(
                            client,
                            session.Id,
                            UserMessage.Text "hi",
                            CancellationToken.None
                        )

                    result.AssistantText |> should equal "first model"

                    let! _ =
                        SessionClientOperations.SetAgentAsync(
                            client,
                            session.Id,
                            (agent "second").Id,
                            CancellationToken.None
                        )

                    let! changed =
                        SessionClientExtensions.PromptAndWaitAsync(
                            client,
                            session.Id,
                            UserMessage.Text "hi again",
                            CancellationToken.None
                        )

                    changed.AssistantText |> should equal "second model"
                })
    }

[<Fact>]
let ``Registered providers do not bypass the host chat pipeline without opt-in`` () : Task =
    task {
        let hostClient =
            scripted
                [
                    ScriptStep.Text "host middleware pipeline"
                ]

        let rawClient = scripted [ ScriptStep.Text "raw provider" ]
        let database = InMemoryDatabase()
        let services = ServiceCollection()

        services.AddLegate(
            Action<LegateBuilder>(fun builder ->
                builder.Llm.AddProvider(BuilderTests.StubLlmProvider())
                builder.Workspace.UseRuntime(BuilderTests.StubWorkspaceRuntime())
                builder.Storage.UseSessionStore(InMemorySessionStore(database))

                builder.Agents.Add("host", fun agent -> agent.Model <- ModelReference.Parse("switch-test/first")))
        )

        services.AddSingleton<ISessionEventStore>(InMemorySessionEventStore(database))
        |> ignore

        services.AddSingleton<IChatClient>(hostClient) |> ignore

        services.AddSingleton<ILlmProvider>(SwitchingProvider(rawClient, rawClient))
        |> ignore

        use provider = services.BuildServiceProvider()
        let! agents = provider.GetRequiredService<IAgentStore>().ListAgents(TenantId.Default, CancellationToken.None)

        do!
            withClient provider (fun client ->
                task {
                    let! session =
                        SessionClientOperations.OpenSessionAsync(client, agents[0].Id, null, CancellationToken.None)

                    let! result =
                        SessionClientExtensions.PromptAndWaitAsync(
                            client,
                            session.Id,
                            UserMessage.Text "hi",
                            CancellationToken.None
                        )

                    result.AssistantText |> should equal "host middleware pipeline"
                    rawClient.Calls |> should equal 0
                })
    }

/// A provider whose clients answer with the model they were created for, or
/// with the given steps on the models that have them.
type private NamingProvider(id: string, scripts: Map<string, ScriptStep list>) =
    let created = ResizeArray<string>()

    /// The models the runtime asked for, in order.
    member _.Created = List.ofSeq created

    interface ILlmProvider with
        member _.Id = id
        member _.DefaultModel = "default"

        member _.Capabilities =
            {
                Streaming = false
                Reasoning = false
                ToolCalling = true
            }

        member _.CreateChatClient(model, _) =
            created.Add model.Value

            scripts
            |> Map.tryFind model.Model
            |> Option.defaultValue
                [
                    for _ in 1..3 -> ScriptStep.Text $"from {model}"
                ]
            |> scripted
            :> IChatClient

/// Builds a host that registers providers and agents but no chat client.
let private providerHost (configure: LegateBuilder -> unit) : ServiceProvider =
    let database = InMemoryDatabase()
    let services = ServiceCollection()

    services.AddLegate(fun builder ->
        builder.Workspace.UseRuntime(BuilderTests.StubWorkspaceRuntime())
        builder.Storage.UseSessionStore(InMemorySessionStore(database))
        configure builder)

    services.AddSingleton<ISessionEventStore>(InMemorySessionEventStore(database))
    |> ignore

    services.BuildServiceProvider()

/// Prompts a new session of the named agent and returns the result.
let private promptAgent (client: SessionClient) (name: string) : Task<TurnResult> =
    task {
        let! session = client.OpenSessionAsync name
        return! client.PromptAndWaitAsync(session.Id, "hi")
    }

[<Fact>]
let ``An agent's model picks the provider and model when the host registers no client`` () : Task =
    task {
        let openai = NamingProvider("openai", Map.empty)
        let anthropic = NamingProvider("anthropic", Map.empty)

        use provider =
            providerHost (fun builder ->
                builder.Llm.AddProvider(openai)
                builder.Llm.AddProvider(anthropic)

                builder.Services.AddSingleton(SessionClientOptions(DefaultModel = "openai/default"))
                |> ignore

                builder.Agents.Add("plain", ignore)
                builder.Agents.Add("same", fun agent -> agent.Model <- ModelReference.Parse "openai/default")
                builder.Agents.Add("large", fun agent -> agent.Model <- ModelReference.Parse "openai/large")
                builder.Agents.Add("other", fun agent -> agent.Model <- ModelReference.Parse "anthropic/claude"))

        do!
            withClient provider (fun client ->
                task {
                    for name, expected in
                        [
                            "plain", "from openai/default"
                            "same", "from openai/default"
                            "large", "from openai/large"
                            "other", "from anthropic/claude"
                            "large", "from openai/large"
                        ] do
                        let! result = promptAgent client name
                        result.AssistantText |> should equal expected
                })

        openai.Created |> should equal [ "openai/default"; "openai/large" ]
        anthropic.Created |> should equal [ "anthropic/claude" ]
    }

[<Fact>]
let ``A model without a registered provider fails the turn and names the provider`` () : Task =
    task {
        use provider =
            providerHost (fun builder ->
                builder.Llm.AddProvider(NamingProvider("openai", Map.empty))
                builder.Agents.Add("other", fun agent -> agent.Model <- ModelReference.Parse "anthropic/claude"))

        do!
            withClient provider (fun client ->
                task {
                    let! result = promptAgent client "other"
                    result.Status |> should equal TurnStatus.Failed

                    match result.Outcome with
                    | :? TurnFailed as failed ->
                        failed.Reason.Contains("the provider 'anthropic', which is not registered")
                        |> should equal true
                    | other -> failwith $"Expected a failed turn, got {other}."
                })
    }

[<Fact>]
let ``A sub-agent runs on its own model and the caller cannot pick another`` () : Task =
    task {
        let arguments = Dictionary<string, obj>()
        arguments["subagent"] <- "reviewer"
        arguments["task"] <- "look"
        arguments["model"] <- "openai/expensive"

        let scripts =
            Map
                [
                    "default",
                    [
                        ScriptStep.ToolCall("call", TurnLoop.TaskToolName, arguments)
                        ScriptStep.Text "done"
                    ]
                ]

        let openai = NamingProvider("openai", scripts)

        use provider =
            providerHost (fun builder ->
                builder.Llm.AddProvider(openai)
                builder.Agents.Add("caller", ignore)

                builder.Agents.Add(
                    "reviewer",
                    fun agent ->
                        agent.Description <- "Reviews."
                        agent.Model <- ModelReference.Parse "openai/careful"
                ))

        do!
            withClient provider (fun client ->
                task {
                    let! result = promptAgent client "caller"
                    result.AssistantText |> should equal "done"
                })

        openai.Created |> should equal [ "openai/default"; "openai/careful" ]
    }

[<Fact>]
let ``An agent without a model keeps the registered client next to a client function`` () : Task =
    task {
        let registered = scripted [ ScriptStep.Text "registered client" ]

        use provider =
            providerHost (fun builder ->
                builder.Llm.AddProvider(BuilderTests.StubLlmProvider())
                builder.Services.AddSingleton<IChatClient>(registered) |> ignore

                builder.Services.AddSingleton<Func<ModelReference, IChatClient>>(
                    Func<ModelReference, IChatClient>(fun model -> failwith $"Asked for {model}.")
                )
                |> ignore

                builder.Agents.Add("plain", ignore))

        do!
            withClient provider (fun client ->
                task {
                    let! result = promptAgent client "plain"
                    result.AssistantText |> should equal "registered client"
                })
    }

[<Fact>]
let ``A client function also serves agents without a model when the host registers no client`` () : Task =
    task {
        let openai = NamingProvider("openai", Map.empty)
        let asked = ResizeArray<string>()

        use provider =
            providerHost (fun builder ->
                builder.Llm.AddProvider(openai)

                builder.Services.AddSingleton<Func<ModelReference, IChatClient>>(
                    Func<ModelReference, IChatClient>(fun model ->
                        asked.Add model.Value
                        scripted [ ScriptStep.Text $"wrapped {model}" ])
                )
                |> ignore

                builder.Agents.Add("plain", ignore)
                builder.Agents.Add("large", fun agent -> agent.Model <- ModelReference.Parse "openai/large"))

        do!
            withClient provider (fun client ->
                task {
                    let! plain = promptAgent client "plain"
                    plain.AssistantText |> should equal "wrapped openai/default"
                    let! large = promptAgent client "large"
                    large.AssistantText |> should equal "wrapped openai/large"
                })

        List.ofSeq asked |> should equal [ "openai/default"; "openai/large" ]
    }

[<Fact>]
let ``Catalog lookup propagates cancellation and abandons an unresponsive store`` () : Task =
    task {
        use cts = new CancellationTokenSource()

        let never =
            TaskCompletionSource<IReadOnlyList<Agent>>(TaskCreationOptions.RunContinuationsAsynchronously)

        let mutable received = CancellationToken.None

        let store =
            { new IAgentStore with
                member _.ListAgents(_, token) =
                    received <- token
                    never.Task

                member _.GetAgent(_, _, _) = failwith "unused"
                member _.UpdateIfUnchanged(_, _, _, _) = failwith "unused"
                member _.DeleteAgent(_, _, _) = failwith "unused"
                member _.ListAgentsWithEnabledSchedules(_, _) = failwith "unused"
                member _.TryConsumeScheduleOccurrence(_, _, _, _, _) = failwith "unused"
            }

        let pending =
            SessionClientWiring.agentsForEntryAsync store TenantId.Default cts.Token

        received |> should equal cts.Token
        cts.Cancel()
        let! _ = Assert.ThrowsAnyAsync<OperationCanceledException>(Func<Task>(fun () -> pending :> Task))
        never.TrySetResult(Array.empty<Agent>) |> ignore
    }

[<Fact>]
let ``Facade runs a delegated sub-agent and returns to its parent`` () : Task =
    task {
        let args = Dictionary<string, obj>()
        args["subagent"] <- "explore"
        args["task"] <- "inspect the workspace"

        let chat =
            scripted
                [
                    ScriptStep.ToolCall("delegate", "task", args)
                    ScriptStep.Text "nested findings"
                    ScriptStep.Text "parent summary"
                ]

        let database = InMemoryDatabase()
        let services = ServiceCollection()

        services.AddLegate(
            Action<LegateBuilder>(fun builder ->
                builder.Llm.AddProvider(BuilderTests.StubLlmProvider())
                builder.Workspace.UseRuntime(BuilderTests.StubWorkspaceRuntime())
                builder.Storage.UseSessionStore(InMemorySessionStore(database))
                builder.Agents.Add("parent", ignore)

                builder.Agents.Add(
                    "explore",
                    fun agent ->
                        agent.Description <- "Read-only explorer"
                        agent.SystemPrompt <- "Report findings."
                ))
        )

        services.AddSingleton<ISessionEventStore>(InMemorySessionEventStore(database))
        |> ignore

        services.AddSingleton<IChatClient>(chat) |> ignore
        use provider = services.BuildServiceProvider()
        let! agents = provider.GetRequiredService<IAgentStore>().ListAgents(TenantId.Default, CancellationToken.None)

        do!
            withClient provider (fun client ->
                task {
                    let parent = agents |> Seq.find (fun agent -> agent.Name = "parent")

                    let! session =
                        SessionClientOperations.OpenSessionAsync(client, parent.Id, null, CancellationToken.None)

                    let! result =
                        SessionClientExtensions.PromptAndWaitAsync(
                            client,
                            session.Id,
                            UserMessage.Text "delegate",
                            CancellationToken.None
                        )

                    result.Status |> should equal TurnStatus.Completed
                    result.AssistantText |> should equal "parent summary"
                    chat.Calls |> should equal 3

                    let nestedResult =
                        chat.ReceivedMessages
                        |> Seq.collect (fun message -> message.Contents)
                        |> Seq.choose (function
                            | :? FunctionResultContent as result -> Some(string result.Result)
                            | _ -> None)
                        |> String.concat "\n"

                    nestedResult.Contains("nested findings") |> should equal true
                })
    }

[<Fact>]
let ``Open creates an Idle session row with the agent and title`` () : Task =
    task {
        use provider =
            (createServices (scripted [ ScriptStep.Text "done" ]) (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let agent = AgentId.New()
                    let options = SessionOptions()
                    options.Title <- "cli"

                    let! created =
                        SessionClientOperations.OpenSessionAsync(client, agent, options, CancellationToken.None)

                    created.State |> should equal SessionState.Idle
                    created.AgentId |> should equal agent
                    created.Title |> should equal "cli"
                    created.Tenant |> should equal TenantId.Default

                    let! stored = storedOf client created.Id
                    stored.Id |> should equal created.Id
                })
    }

[<Fact>]
let ``Open without options takes interactive defaults`` () : Task =
    task {
        use provider =
            (createServices (scripted [ ScriptStep.Text "done" ]) (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let! created = openSession client
                    created.State |> should equal SessionState.Idle
                    created.Title |> should equal ""
                })
    }

// ──────────────────────────────────────────────────────────────────────────
// Prompt

[<Fact>]
let ``Prompt queues and settles through the DI runner`` () : Task =
    task {
        let chat = scripted [ ScriptStep.Text "hello back" ]

        use provider = (createServices chat (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let! created = openSession client
                    let waiter = settleWaiter created.Id

                    let! entry =
                        SessionClientOperations.PromptAsync(
                            client,
                            created.Id,
                            UserMessage.Text "hello",
                            DeliveryMode.Queue,
                            CancellationToken.None
                        )

                    entry.Kind |> should equal OperationKind.Queue
                    entry.SessionId |> should equal created.Id

                    let! result = awaitWhat waiter.Task "the turn to settle"
                    result.Status |> should equal TurnStatus.Completed
                    result.AssistantText |> should equal "hello back"
                })
    }

[<Fact>]
let ``A settled turn can be prompted again without restarting the host`` () : Task =
    task {
        let chat =
            scripted
                [
                    ScriptStep.Text "first"
                    ScriptStep.Text "second"
                ]

        use provider = (createServices chat (sourced [])).BuildServiceProvider()
        let service = actorServiceOf provider
        do! (service :> IHostedService).StartAsync(CancellationToken.None)
        let client = provider.GetRequiredService<SessionClient>()

        try
            let! created = openSession client
            let firstWaiter = settleWaiter created.Id

            let! _ =
                awaitWhat
                    (SessionClientOperations.PromptAsync(
                        client,
                        created.Id,
                        UserMessage.Text "one",
                        DeliveryMode.Queue,
                        CancellationToken.None
                    ))
                    "the first prompt to land"

            let! first = awaitWhat firstWaiter.Task "the first turn to settle"
            first.Status |> should equal TurnStatus.Completed
            first.AssistantText |> should equal "first"

            // Settle barrier: the snapshot round-trips the mailbox after
            // the finish handling completed, making the following row read
            // exact without polling.
            let! actor = client.Resolve(created.Id, CancellationToken.None)
            let! _ = SessionActor.getSuspendSnapshotAsync actor CancellationToken.None

            // The Completed-to-Idle settle released the live claim, so the
            // respawn below claims anew instead of falling back to a dead
            // token against the still-live lease.
            let! stored = storedOf client created.Id
            stored.CurrentTurnId.HasValue |> should equal false

            let secondWaiter = settleWaiter created.Id

            let! _ =
                awaitWhat
                    (SessionClientOperations.PromptAsync(
                        client,
                        created.Id,
                        UserMessage.Text "two",
                        DeliveryMode.Queue,
                        CancellationToken.None
                    ))
                    "the follow-up prompt to land"

            let! second = awaitWhat secondWaiter.Task "the resumed turn to settle"
            second.Status |> should equal TurnStatus.Completed
            second.AssistantText |> should equal "second"

            (settledOf created.Id).Count |> should equal 2
        finally
            stopQuietly service |> fun shutdown -> shutdown.GetAwaiter().GetResult()
    }

[<Fact>]
let ``Prompt with Inject folds into the running turn`` () : Task =
    task {
        let entered = new ManualResetEventSlim(false)
        let release = new TaskCompletionSource<string>()

        let chat =
            scripted
                [
                    ScriptStep.ToolCall("c1", "blocker")
                    ScriptStep.Text "done"
                ]

        let tools =
            sourced
                [
                    blockingTool "blocker" entered release
                ]

        use provider = (createServices chat tools).BuildServiceProvider()

        try
            return!
                withClient provider (fun client ->
                    task {
                        let! created = openSession client
                        let waiter = settleWaiter created.Id

                        let prompt =
                            SessionClientOperations.PromptAsync(
                                client,
                                created.Id,
                                UserMessage.Text "start",
                                DeliveryMode.Queue,
                                CancellationToken.None
                            )

                        let! _ = awaitWhat prompt "the prompt to land"
                        Assert.True(entered.Wait(waitBound))

                        let! injected =
                            SessionClientOperations.PromptAsync(
                                client,
                                created.Id,
                                UserMessage.Text "steer this",
                                DeliveryMode.Inject,
                                CancellationToken.None
                            )

                        injected.Kind |> should equal OperationKind.Inject

                        release.TrySetResult("unblocked") |> ignore
                        let! result = awaitWhat waiter.Task "the turn to settle"
                        result.Status |> should equal TurnStatus.Completed

                        // The fold lands in the second provider call, never
                        // the first: the first history predates the inject.
                        let received = chat.ReceivedMessages
                        Assert.True(received.Count >= 2)
                        (received[0].Text.Contains("steer this")) |> should equal false

                        received
                        |> Seq.exists (fun message ->
                            message.Role = ChatRole.User && message.Text.Contains("steer this"))
                        |> should equal true

                        let! pending = client.Store.ReadPendingInbox(client.Tenant, created.Id, CancellationToken.None)

                        pending
                        |> Seq.exists (fun entry -> entry.Position = injected.Position)
                        |> should equal false
                    })
        finally
            entered.Dispose()
    }

/// Asserts the pre-empted turn settled Aborted for the interrupt.
/// Pure so the resumable test stays a straight-line await plus a return.
let private checkPreemptedOutcome (outcome: TurnOutcome | null) =
    match outcome with
    | :? TurnAborted as aborted ->
        aborted.Cause |> should equal StopCause.ExplicitAbort
        aborted.Reason |> should equal SessionActor.InterruptReason
    | _ -> failwith "Expected the pre-empted turn to settle Aborted."

/// Asserts the aborted turn carries the explicit-abort stop cause.
/// Pure so the resumable test stays a straight-line await plus a return.
let private checkAbortedOutcome (outcome: TurnOutcome | null) =
    match outcome with
    | :? TurnAborted as outcome ->
        outcome.Cause |> should equal StopCause.ExplicitAbort
        outcome.Reason |> should equal "test-abort"
    | _ -> failwith "Expected the aborted turn to carry the stop cause."

/// Asserts the fork carried the source metadata and options over. Pure
/// so the resumable test stays a straight-line await plus a return.
let private checkForkedMetadata (options: SessionOptions) (sourceId: SessionId) =
    match Option.ofObj options.Metadata with
    | None -> failwith "Expected the fork to carry metadata."
    | Some forkedMetadata ->
        options.MaxIterations |> should equal 7
        forkedMetadata["ForkedFrom"] |> should equal (sourceId.ToString())
        forkedMetadata["lane"] |> should equal "evening"

[<Fact>]
let ``Prompt with Interrupt pre-empts and drains first`` () : Task =
    task {
        let entered = new ManualResetEventSlim(false)
        let release = new TaskCompletionSource<string>()

        let chat =
            scripted
                [
                    ScriptStep.ToolCall("c1", "blocker")
                    ScriptStep.Text "tail"
                    ScriptStep.Text "second"
                ]

        let tools =
            sourced
                [
                    blockingTool "blocker" entered release
                ]

        use provider = (createServices chat tools).BuildServiceProvider()

        try
            return!
                withClient provider (fun client ->
                    task {
                        let! created = openSession client
                        let waiter = settleWaiter created.Id

                        let prompt =
                            SessionClientOperations.PromptAsync(
                                client,
                                created.Id,
                                UserMessage.Text "start",
                                DeliveryMode.Queue,
                                CancellationToken.None
                            )

                        let! _ = awaitWhat prompt "the prompt to land"
                        Assert.True(entered.Wait(waitBound))

                        let! interrupted =
                            SessionClientOperations.PromptAsync(
                                client,
                                created.Id,
                                UserMessage.Text "stop that",
                                DeliveryMode.Interrupt,
                                CancellationToken.None
                            )

                        interrupted.Kind |> should equal OperationKind.Interrupt

                        // Queue the second waiter before releasing the blocker:
                        // the hub is FIFO with no replay, so a waiter enqueued
                        // after the interrupt turn settles would hang to its
                        // bound (see WaitForSettleAsync docs).
                        let secondWaiter = settleWaiter created.Id
                        release.TrySetResult("unblocked") |> ignore
                        let! first = awaitWhat waiter.Task "the pre-empted turn to settle"
                        first.Status |> should equal TurnStatus.Aborted

                        checkPreemptedOutcome first.Outcome

                        let! second = awaitWhat secondWaiter.Task "the interrupt turn to settle"
                        second.Status |> should equal TurnStatus.Completed
                        second.AssistantText |> should equal "second"

                        (settledOf created.Id).Count |> should equal 2
                    })
        finally
            entered.Dispose()
    }

[<Fact>]
let ``Prompt on unknown and closed sessions throws`` () : Task =
    task {
        use provider =
            (createServices (scripted [ ScriptStep.Text "done" ]) (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let! unknown =
                        Assert.ThrowsAsync<SessionNotFoundException>(fun () ->
                            SessionClientOperations.PromptAsync(
                                client,
                                SessionId.New(),
                                UserMessage.Text "hello",
                                DeliveryMode.Queue,
                                CancellationToken.None
                            ))

                    (isNull (box unknown)) |> should equal false

                    let! created = openSession client

                    let! _ = client.Store.CloseSession(client.Tenant, created.Id, CancellationToken.None)

                    let! closed =
                        Assert.ThrowsAsync<InvalidSessionStateException>(fun () ->
                            SessionClientOperations.PromptAsync(
                                client,
                                created.Id,
                                UserMessage.Text "hello",
                                DeliveryMode.Queue,
                                CancellationToken.None
                            ))

                    (isNull (box closed)) |> should equal false
                })
    }

// ──────────────────────────────────────────────────────────────────────────
// Reply and Subscribe

[<Fact>]
let ``Reply resumes a suspended turn and Subscribe streams the lifecycle`` () : Task =
    task {
        let invocations = ref []

        let chat =
            scripted
                [
                    ScriptStep.ToolCall("c1", "gated")
                    ScriptStep.Text "resumed"
                ]

        let tools = sourced [ tool "gated" "ok" invocations ]

        let services = createServices chat tools
        services.AddSingleton<IPermissionPolicy>(AskPolicy("gated")) |> ignore

        use provider = services.BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let! created = openSession client
                    let waiter = settleWaiter created.Id
                    let stream = collectStream client created.Id 0L 3

                    let prompt =
                        SessionClientOperations.PromptAsync(
                            client,
                            created.Id,
                            UserMessage.Text "run it",
                            DeliveryMode.Queue,
                            CancellationToken.None
                        )

                    let! _ = awaitWhat prompt "the prompt to land"
                    let! events = awaitWhat stream "the suspend lifecycle"

                    let asked =
                        events
                        |> List.pick (fun event ->
                            match event with
                            | :? PermissionRequestedEvent as asked when not (isNull (box asked)) -> Some asked
                            | _ -> None)

                    asked.ToolName |> should equal "gated"

                    let! replyEntry =
                        SessionClientOperations.ReplyAsync(
                            client,
                            created.Id,
                            PermissionDecision(asked.RequestId, PermissionDecisionKind.AllowOnce),
                            CancellationToken.None
                        )

                    (isNull (box replyEntry)) |> should equal false

                    let! result = awaitWhat waiter.Task "the resumed turn to settle"
                    result.Status |> should equal TurnStatus.Completed
                    result.AssistantText |> should equal "resumed"
                    invocations.Value |> should equal [ "gated" ]

                    // The resolve streams live after the replay cursor.
                    let! live = collectStream client created.Id asked.Sequence.Value 1

                    live
                    |> List.exists (fun event -> event :? PermissionResolvedEvent)
                    |> should equal true
                })
    }

[<Fact>]
let ``Reply with an unknown request id throws ReplyMismatch`` () : Task =
    task {
        use provider =
            (createServices (scripted [ ScriptStep.Text "done" ]) (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let! created = openSession client

                    let! error =
                        Assert.ThrowsAsync<ReplyMismatchException>(fun () ->
                            SessionClientOperations.ReplyAsync(
                                client,
                                created.Id,
                                PermissionDecision("no-such-request", PermissionDecisionKind.AllowOnce),
                                CancellationToken.None
                            ))

                    (isNull (box error)) |> should equal false
                })
    }

// ──────────────────────────────────────────────────────────────────────────
// Abort

[<Fact>]
let ``Abort on Idle reports NoCurrentTurn`` () : Task =
    task {
        use provider =
            (createServices (scripted [ ScriptStep.Text "done" ]) (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let! created = openSession client

                    let! receipt =
                        SessionClientOperations.AbortAsync(
                            client,
                            created.Id,
                            TurnId.New(),
                            StopCause.ExplicitAbort,
                            "nothing runs",
                            CancellationToken.None
                        )

                    receipt.Outcome |> should equal HostAbortOutcome.NoCurrentTurn

                    let! stored = storedOf client created.Id
                    stored.State |> should equal SessionState.Idle
                    (settledOf created.Id).Count |> should equal 0
                })
    }

[<Fact>]
let ``Abort while Running settles Aborted with zero loser effects`` () : Task =
    task {
        let entered = new ManualResetEventSlim(false)
        let release = new TaskCompletionSource<string>()

        let chat =
            scripted
                [
                    ScriptStep.ToolCall("c1", "blocker")
                    ScriptStep.Text "done"
                ]

        let tools =
            sourced
                [
                    blockingTool "blocker" entered release
                ]

        use provider = (createServices chat tools).BuildServiceProvider()

        try
            return!
                withClient provider (fun client ->
                    task {
                        let! created = openSession client
                        let waiter = settleWaiter created.Id

                        let prompt =
                            SessionClientOperations.PromptAsync(
                                client,
                                created.Id,
                                UserMessage.Text "start",
                                DeliveryMode.Queue,
                                CancellationToken.None
                            )

                        let! _ = awaitWhat prompt "the prompt to land"
                        Assert.True(entered.Wait(waitBound))

                        let! current =
                            SessionClientOperations.ReadAbortTargetAsync(client, created.Id, CancellationToken.None)

                        let target =
                            match current with
                            | null -> failwith "No current control target."
                            | target -> target

                        let! receipt =
                            SessionClientOperations.AbortAsync(
                                client,
                                created.Id,
                                target.TurnId,
                                StopCause.ExplicitAbort,
                                "test-abort",
                                CancellationToken.None
                            )

                        receipt.Outcome |> should equal HostAbortOutcome.Accepted

                        // The loser reports back after the release, and the
                        // recorded stop maps its finish to Aborted.
                        release.TrySetResult("unblocked") |> ignore

                        let! aborted = awaitWhat waiter.Task "the aborted turn to settle"
                        aborted.Status |> should equal TurnStatus.Aborted

                        checkAbortedOutcome aborted.Outcome

                        // The settle already won: the loser's late report
                        // takes zero further effects.
                        let! actor = awaitWhat (client.Resolve(created.Id, CancellationToken.None)) "the resolve"

                        let! snapshot = SessionActor.getSuspendSnapshotAsync actor CancellationToken.None

                        snapshot.State |> should equal SessionState.Idle
                        (settledOf created.Id).Count |> should equal 1

                        let! pending = client.Store.ReadPendingInbox(client.Tenant, created.Id, CancellationToken.None)

                        pending.Count |> should equal 0
                    })
        finally
            entered.Dispose()
    }

[<Fact>]
let ``Abort while WaitingForInput refuses and Reply still resumes`` () : Task =
    task {
        let chat =
            scripted
                [
                    ScriptStep.ToolCall("c1", "gated")
                    ScriptStep.Text "resumed"
                ]

        let tools = sourced [ tool "gated" "ok" (ref []) ]

        let services = createServices chat tools
        services.AddSingleton<IPermissionPolicy>(AskPolicy("gated")) |> ignore

        use provider = services.BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let! created = openSession client
                    let waiter = settleWaiter created.Id

                    let prompt =
                        SessionClientOperations.PromptAsync(
                            client,
                            created.Id,
                            UserMessage.Text "run it",
                            DeliveryMode.Queue,
                            CancellationToken.None
                        )

                    let! _ = awaitWhat prompt "the prompt to land"
                    let! events = awaitWhat (collectStream client created.Id 0L 3) "the suspension"

                    let asked =
                        events
                        |> List.pick (fun event ->
                            match event with
                            | :? PermissionRequestedEvent as asked when not (isNull (box asked)) -> Some asked
                            | _ -> None)

                    let! current =
                        SessionClientOperations.ReadAbortTargetAsync(client, created.Id, CancellationToken.None)

                    let target =
                        match current with
                        | null -> failwith "No suspended control target."
                        | target -> target

                    let! _ =
                        Assert.ThrowsAsync<InvalidSessionStateException>(fun () ->
                            SessionClientOperations.AbortAsync(
                                client,
                                created.Id,
                                target.TurnId,
                                StopCause.ExplicitAbort,
                                "suspended",
                                CancellationToken.None
                            ))

                    let! stored = storedOf client created.Id
                    stored.State |> should equal SessionState.WaitingForInput

                    let! _ =
                        SessionClientOperations.ReplyAsync(
                            client,
                            created.Id,
                            PermissionDecision(asked.RequestId, PermissionDecisionKind.AllowOnce),
                            CancellationToken.None
                        )

                    let! result = awaitWhat waiter.Task "the resumed turn to settle"
                    result.Status |> should equal TurnStatus.Completed
                })
    }

[<Fact>]
let ``Abort validates the session and the cause`` () : Task =
    task {
        use provider =
            (createServices (scripted [ ScriptStep.Text "done" ]) (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let! missing =
                        Assert.ThrowsAsync<SessionNotFoundException>(fun () ->
                            SessionClientOperations.AbortAsync(
                                client,
                                SessionId.New(),
                                TurnId.New(),
                                StopCause.ExplicitAbort,
                                "gone",
                                CancellationToken.None
                            ))

                    (isNull (box missing)) |> should equal false

                    let! created = openSession client

                    let! cause =
                        Assert.ThrowsAsync<ArgumentOutOfRangeException>(fun () ->
                            SessionClientOperations.AbortAsync(
                                client,
                                created.Id,
                                TurnId.New(),
                                StopCause.Deadline,
                                "not abort-family",
                                CancellationToken.None
                            ))

                    (isNull (box cause)) |> should equal false
                })
    }

// ──────────────────────────────────────────────────────────────────────────
// Compact

[<Fact>]
let ``Compact on Idle answers NotNeeded under threshold`` () : Task =
    task {
        let chat = scripted [ ScriptStep.Text "done" ]

        use provider = (createServices chat (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let! created = openSession client
                    let waiter = settleWaiter created.Id

                    let! _ =
                        SessionClientOperations.PromptAsync(
                            client,
                            created.Id,
                            UserMessage.Text "hello",
                            DeliveryMode.Queue,
                            CancellationToken.None
                        )

                    let! _ = awaitWhat waiter.Task "the turn to settle"

                    let! outcome = SessionClientOperations.CompactAsync(client, created.Id, CancellationToken.None)

                    (outcome :? SessionCompactNotNeeded) |> should equal true
                })
    }

[<Fact>]
let ``Compact while Running defers`` () : Task =
    task {
        let entered = new ManualResetEventSlim(false)
        let release = new TaskCompletionSource<string>()

        let chat =
            scripted
                [
                    ScriptStep.ToolCall("c1", "blocker")
                    ScriptStep.Text "done"
                ]

        let tools =
            sourced
                [
                    blockingTool "blocker" entered release
                ]

        use provider = (createServices chat tools).BuildServiceProvider()

        try
            return!
                withClient provider (fun client ->
                    task {
                        let! created = openSession client

                        let prompt =
                            SessionClientOperations.PromptAsync(
                                client,
                                created.Id,
                                UserMessage.Text "start",
                                DeliveryMode.Queue,
                                CancellationToken.None
                            )

                        let! _ = awaitWhat prompt "the prompt to land"
                        Assert.True(entered.Wait(waitBound))

                        let! outcome = SessionClientOperations.CompactAsync(client, created.Id, CancellationToken.None)

                        (outcome :? SessionCompactDeferred) |> should equal true

                        release.TrySetResult("unblocked") |> ignore
                    })
        finally
            entered.Dispose()
    }

[<Fact>]
let ``Compact on unknown and closed sessions throws`` () : Task =
    task {
        use provider =
            (createServices (scripted [ ScriptStep.Text "done" ]) (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let! missing =
                        Assert.ThrowsAsync<SessionNotFoundException>(fun () ->
                            SessionClientOperations.CompactAsync(client, SessionId.New(), CancellationToken.None))

                    (isNull (box missing)) |> should equal false

                    let! created = openSession client

                    let! _ = client.Store.CloseSession(client.Tenant, created.Id, CancellationToken.None)

                    let! closed =
                        Assert.ThrowsAsync<InvalidSessionStateException>(fun () ->
                            SessionClientOperations.CompactAsync(client, created.Id, CancellationToken.None))

                    (isNull (box closed)) |> should equal false
                })
    }

// ──────────────────────────────────────────────────────────────────────────
// WaitForSettle

[<Fact>]
let ``WaitForSettle returns the settled result when queued before the prompt`` () : Task =
    task {
        let chat = scripted [ ScriptStep.Text "waited" ]

        use provider = (createServices chat (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let! created = openSession client

                    let wait =
                        SessionClientOperations.WaitForSettleAsync(
                            client,
                            created.Id,
                            TimeSpan.FromSeconds 30.0,
                            CancellationToken.None
                        )

                    let! _ =
                        SessionClientOperations.PromptAsync(
                            client,
                            created.Id,
                            UserMessage.Text "hello",
                            DeliveryMode.Queue,
                            CancellationToken.None
                        )

                    let! result = awaitWhat wait "the settle wait"
                    result.Status |> should equal TurnStatus.Completed
                    result.AssistantText |> should equal "waited"
                })
    }

[<Fact>]
let ``WaitForSettle throws past its bound with the turn left running`` () : Task =
    task {
        let entered = new ManualResetEventSlim(false)
        let release = new TaskCompletionSource<string>()

        let chat =
            scripted
                [
                    ScriptStep.ToolCall("c1", "blocker")
                    ScriptStep.Text "done"
                ]

        let tools =
            sourced
                [
                    blockingTool "blocker" entered release
                ]

        use provider = (createServices chat tools).BuildServiceProvider()

        try
            return!
                withClient provider (fun client ->
                    task {
                        let! created = openSession client

                        let wait =
                            SessionClientOperations.WaitForSettleAsync(
                                client,
                                created.Id,
                                TimeSpan.FromMilliseconds 250.0,
                                CancellationToken.None
                            )

                        let prompt =
                            SessionClientOperations.PromptAsync(
                                client,
                                created.Id,
                                UserMessage.Text "start",
                                DeliveryMode.Queue,
                                CancellationToken.None
                            )

                        let! _ = awaitWhat prompt "the prompt to land"
                        Assert.True(entered.Wait(waitBound))

                        // A second waiter queued before the release observes
                        // the turn the bound left running.
                        let waiter = settleWaiter created.Id

                        let! bound = Assert.ThrowsAsync<DeadlineExceededException>(fun () -> wait)

                        (isNull (box bound)) |> should equal false
                        (settledOf created.Id).Count |> should equal 0

                        release.TrySetResult("unblocked") |> ignore

                        let! result = awaitWhat waiter.Task "the turn to settle after the bound"
                        result.Status |> should equal TurnStatus.Completed
                    })
        finally
            entered.Dispose()
    }

// ──────────────────────────────────────────────────────────────────────────
// Reads

[<Fact>]
let ``ReadEvents pages by cursor and limit`` () : Task =
    task {
        let chat =
            scripted
                [
                    ScriptStep.ToolCall("c1", "gated")
                    ScriptStep.Text "resumed"
                ]

        let tools = sourced [ tool "gated" "ok" (ref []) ]

        let services = createServices chat tools
        services.AddSingleton<IPermissionPolicy>(AskPolicy("gated")) |> ignore

        use provider = services.BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let! created = openSession client
                    let waiter = settleWaiter created.Id

                    let! _ =
                        SessionClientOperations.PromptAsync(
                            client,
                            created.Id,
                            UserMessage.Text "run it",
                            DeliveryMode.Queue,
                            CancellationToken.None
                        )

                    let! events = awaitWhat (collectStream client created.Id 0L 3) "the suspension"

                    let asked =
                        events
                        |> List.pick (fun event ->
                            match event with
                            | :? PermissionRequestedEvent as asked when not (isNull (box asked)) -> Some asked
                            | _ -> None)

                    let! _ =
                        SessionClientOperations.ReplyAsync(
                            client,
                            created.Id,
                            PermissionDecision(asked.RequestId, PermissionDecisionKind.AllowOnce),
                            CancellationToken.None
                        )

                    let! _ = awaitWhat waiter.Task "the resumed turn to settle"

                    let! first =
                        SessionClientOperations.ReadEventsAsync(client, created.Id, 0L, 1, CancellationToken.None)

                    first.Count |> should equal 1

                    let! rest =
                        SessionClientOperations.ReadEventsAsync(
                            client,
                            created.Id,
                            first[0].Sequence.Value,
                            100,
                            CancellationToken.None
                        )

                    (rest.Count >= 1) |> should equal true

                    rest
                    |> Seq.forall (fun event -> event.Sequence.Value > first[0].Sequence.Value)
                    |> should equal true

                    let! missing =
                        Assert.ThrowsAsync<SessionNotFoundException>(fun () ->
                            SessionClientOperations.ReadEventsAsync(
                                client,
                                SessionId.New(),
                                0L,
                                10,
                                CancellationToken.None
                            ))

                    (isNull (box missing)) |> should equal false
                })
    }

[<Fact>]
let ``ReadTranscript returns the session cells`` () : Task =
    task {
        let chat = scripted [ ScriptStep.Text "done" ]

        use provider = (createServices chat (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let! created = openSession client

                    let! empty =
                        SessionClientOperations.ReadTranscriptAsync(client, created.Id, CancellationToken.None)

                    (isNull (box empty)) |> should equal false
                    empty.Count |> should equal 0

                    let waiter = settleWaiter created.Id

                    let! _ =
                        SessionClientOperations.PromptAsync(
                            client,
                            created.Id,
                            UserMessage.Text "hello",
                            DeliveryMode.Queue,
                            CancellationToken.None
                        )

                    let! _ = awaitWhat waiter.Task "the turn to settle"

                    let! cells =
                        SessionClientOperations.ReadTranscriptAsync(client, created.Id, CancellationToken.None)

                    (isNull (box cells)) |> should equal false
                })
    }

// ──────────────────────────────────────────────────────────────────────────
// DI registration

[<Fact>]
let ``DI registers the client bus and suspend wiring`` () =
    let chat = scripted [ ScriptStep.Text "done" ]
    use provider = (createServices chat (sourced [])).BuildServiceProvider()

    let service = actorServiceOf provider
    (service :> IHostedService).StartAsync(CancellationToken.None).GetAwaiter().GetResult()
    let client = provider.GetRequiredService<SessionClient>()
    (isNull (box client)) |> should equal false

    let bus = provider.GetRequiredService<SessionEventBus>()
    (isNull (box bus)) |> should equal false
    (bus.EventStore :? InMemorySessionEventStore) |> should equal true

    (service.SessionChildFactory.IsNone) |> should equal true

[<Fact>]
let ``Without a chat client startup fails explicitly`` () =
    let database = InMemoryDatabase()
    let services = ServiceCollection() :> IServiceCollection

    LegateServiceCollectionExtensions.AddLegate(
        services,
        (fun (builder: LegateBuilder) ->
            builder.Storage.UseSessionStore(InMemorySessionStore(database))
            builder.Llm.AddProvider(BuilderTests.StubLlmProvider())
            builder.Workspace.UseRuntime(BuilderTests.StubWorkspaceRuntime()))
    )

    services.AddSingleton<ISessionEventStore>(InMemorySessionEventStore(database))
    |> ignore

    use provider = services.BuildServiceProvider()
    let service = actorServiceOf provider

    (fun () -> (service :> IHostedService).StartAsync(CancellationToken.None).GetAwaiter().GetResult())
    |> should throw typeof<InvalidOperationException>

[<Fact>]
let ``Invalid facade options fail client resolution`` () =
    let services = createServices (scripted [ ScriptStep.Text "done" ]) (sourced [])

    let options = SessionClientOptions()
    options.ClaimOwner <- "  "
    services.AddSingleton<SessionClientOptions>(options) |> ignore

    use provider = services.BuildServiceProvider()

    (fun () -> provider.GetRequiredService<SessionClient>() |> ignore)
    |> should throw typeof<InvalidOperationException>

// ──────────────────────────────────────────────────────────────────────────
// Fork and SetAgent (issue 123)

/// Builds a container with the facade registered plus the agent catalog:
/// the agent store SetAgent validates the rebound agent against.
let private createServicesWithAgents
    (chatClient: ScriptedChatClient)
    (tools: StaticToolSource)
    (agents: IAgentStore)
    : IServiceCollection =
    let database = InMemoryDatabase()

    let services = ServiceCollection() :> IServiceCollection

    LegateServiceCollectionExtensions.AddLegate(
        services,
        (fun (builder: LegateBuilder) ->
            builder.Llm.AddProvider(BuilderTests.StubLlmProvider())
            builder.Storage.UseSessionStore(InMemorySessionStore(database))
            builder.Workspace.UseRuntime(BuilderTests.StubWorkspaceRuntime())
            builder.Tools.AddSource(tools)
            builder.Agents.UseStore(agents))
    )

    services.AddSingleton<ISessionEventStore>(InMemorySessionEventStore(database))
    |> ignore

    services.AddSingleton<IChatClient>(chatClient) |> ignore
    services

/// An agent definition for the catalog, enabled or not.
let private agentDefinition (id: AgentId) (enabled: bool) : Agent =
    {
        Id = id
        Tenant = TenantId.Default
        Name = "rebindable"
        Description = "Handles rebinding questions"
        Model = ModelReference.Parse "anthropic/claude-sonnet"
        SystemPrompt = "You help with rebinding."
        EnvironmentVariables = null
        PermissionDefaults = null
        ToolSelection = null
        PackageReference = null
        Enabled = enabled
        Schedule = null
        RowVersion = 0UL
        CreatedAt = DateTimeOffset.UtcNow
        UpdatedAt = DateTimeOffset.UtcNow
    }

/// Inserts the agent into the catalog, failing the test on conflict.
let private insertAgent (agents: IAgentStore) (agent: Agent) : Task =
    task {
        let! outcome = agents.UpdateIfUnchanged(TenantId.Default, agent, 0UL, CancellationToken.None)

        match outcome with
        | :? AgentUpdated -> ()
        | _ -> failwith "Expected the agent insert to apply."
    }

/// Reads the whole journal in sequence order through the facade.
let private readAllEvents (client: SessionClient) (sessionId: SessionId) : Task<SessionEvent list> =
    task {
        let collected = ResizeArray<SessionEvent>()
        let mutable cursor = 0L
        let mutable paging = true

        while paging do
            let! page = SessionClientOperations.ReadEventsAsync(client, sessionId, cursor, 100, CancellationToken.None)

            if isNull (box page) || page.Count = 0 then
                paging <- false
            else
                for event in page do
                    if not (isNull (box event)) then
                        collected.Add(event)

                        if event.Sequence.HasValue && event.Sequence.Value > cursor then
                            cursor <- event.Sequence.Value

                if page.Count < 100 then
                    paging <- false

        return List.ofSeq collected
    }

/// Waits for the settled turn's terminal completion row to land (issue
/// 289): the settle waiter fires on the result observation, while the
/// terminal event journals best-effort just after, so prefix reads must
/// await it for deterministic counts (one terminal row per completed
/// turn). Returns the full journal once the terminal lands.
/// <param name="client">The session client.</param>
/// <param name="sessionId">The session whose terminal row to await.</param>
/// <returns>The journal with its terminal completion row.</returns>
let private awaitTerminal (client: SessionClient) (sessionId: SessionId) : Task<SessionEvent list> =
    task {
        let deadline = DateTime.UtcNow + waitBound
        let mutable events = List.empty<SessionEvent>
        let mutable landed = false

        while not landed && DateTime.UtcNow < deadline do
            let! read = readAllEvents client sessionId
            events <- read

            landed <-
                match List.tryLast read with
                | Some(:? TurnCompletedEvent) -> true
                | Some _ -> false
                | None -> false

            if not landed then
                do! Task.Delay(25)

        match List.tryLast events with
        | Some(:? TurnCompletedEvent) -> return events
        | Some _ -> return raise (TimeoutException("The test timed out waiting for the terminal completion row."))
        | None -> return raise (TimeoutException("The test timed out waiting for the terminal completion row."))
    }

/// The agent-switch events in a journal, in sequence order.
let private switchEventsOf (events: SessionEvent list) : AgentSwitchedEvent list =
    [
        for event in events do
            match event with
            | :? AgentSwitchedEvent as switched when not (isNull (box switched)) -> yield switched
            | _ -> ()
    ]

[<Fact>]
let ``SetAgent on Idle rebinds at once through the DI actor system`` () : Task =
    task {
        // No agent catalog registered: validation is skipped and any id
        // rebinds, so this also pins the catalog-less path.
        use provider =
            (createServices (scripted [ ScriptStep.Text "done" ]) (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let! created = openSession client
                    let target = AgentId.New()

                    let! rebound =
                        SessionClientOperations.SetAgentAsync(client, created.Id, target, CancellationToken.None)

                    rebound.AgentId |> should equal target

                    let! stored = storedOf client created.Id
                    stored.AgentId |> should equal target

                    let! events = readAllEvents client created.Id
                    let switches = switchEventsOf events

                    switches.Length |> should equal 1
                    switches[0].PreviousAgentId |> should equal created.AgentId
                    switches[0].NewAgentId |> should equal target

                    let! pending = client.Store.ReadPendingInbox(client.Tenant, created.Id, CancellationToken.None)

                    pending.Count |> should equal 0
                })
    }

[<Fact>]
let ``SetAgent with an unknown agent throws AgentNotFoundException`` () : Task =
    task {
        let agents = InMemoryStoreFactory.agentStore (InMemoryDatabase())

        use provider =
            (createServicesWithAgents (scripted [ ScriptStep.Text "done" ]) (sourced []) agents).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let! created = openSession client
                    let missing = AgentId.New()

                    let! rejected =
                        Assert.ThrowsAsync<AgentNotFoundException>(fun () ->
                            SessionClientOperations.SetAgentAsync(client, created.Id, missing, CancellationToken.None))

                    rejected.AgentId |> should equal missing

                    // Nothing rebound: the row still converses with the
                    // previous agent.
                    let! stored = storedOf client created.Id
                    stored.AgentId |> should equal created.AgentId
                })
    }

[<Fact>]
let ``SetAgent with a disabled agent throws AgentDisabledException`` () : Task =
    task {
        let agents = InMemoryStoreFactory.agentStore (InMemoryDatabase())
        let target = AgentId.New()
        do! insertAgent agents (agentDefinition target false)

        use provider =
            (createServicesWithAgents (scripted [ ScriptStep.Text "done" ]) (sourced []) agents).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let! created = openSession client

                    let! rejected =
                        Assert.ThrowsAsync<AgentDisabledException>(fun () ->
                            SessionClientOperations.SetAgentAsync(client, created.Id, target, CancellationToken.None))

                    rejected.AgentId |> should equal target

                    let! stored = storedOf client created.Id
                    stored.AgentId |> should equal created.AgentId
                })
    }

[<Fact>]
let ``A session opens with the one enabled agent that has the name`` () : Task =
    task {
        let agents = InMemoryStoreFactory.agentStore (InMemoryDatabase())

        let insert (name: string) (enabled: bool) =
            task {
                let id = AgentId.New()

                do!
                    insertAgent
                        agents
                        { agentDefinition id enabled with
                            Name = name
                        }

                return id
            }

        let! support = insert "support" true
        let! _ = insert "support" false
        let! retired = insert "retired" false
        let! _ = insert "twice" true
        let! _ = insert "twice" true

        use provider =
            (createServicesWithAgents (scripted []) (sourced []) agents).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let options = SessionOptions(Title = "Refund")
                    let! session = client.OpenSessionAsync("support", options)
                    session.AgentId |> should equal support
                    session.Title |> should equal "Refund"

                    for name in [ "Support"; "other" ] do
                        let! missing =
                            Assert.ThrowsAsync<AgentNotFoundException>(fun () -> client.OpenSessionAsync name)

                        missing.AgentName |> should equal name

                        missing.Message
                        |> should equal $"No agent named '{name}' exists in tenant 'default'."

                    let! disabled =
                        Assert.ThrowsAsync<AgentDisabledException>(fun () -> client.OpenSessionAsync "retired")

                    disabled.AgentId |> should equal retired

                    let! shared =
                        Assert.ThrowsAsync<InvalidOperationException>(fun () -> client.OpenSessionAsync "twice")

                    shared.Message |> should haveSubstring "Open the session with the agent's ID."
                })
    }

[<Fact>]
let ``Opening by name without any agents says that there is none`` () : Task =
    task {
        use provider = (createServices (scripted []) (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let! missing =
                        Assert.ThrowsAsync<AgentNotFoundException>(fun () -> client.OpenSessionAsync "support")

                    missing.AgentName |> should equal "support"
                })
    }

[<Fact>]
let ``SetAgent with an enabled registered agent rebinds`` () : Task =
    task {
        let agents = InMemoryStoreFactory.agentStore (InMemoryDatabase())
        let target = AgentId.New()
        do! insertAgent agents (agentDefinition target true)

        use provider =
            (createServicesWithAgents (scripted [ ScriptStep.Text "done" ]) (sourced []) agents).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let! created = openSession client

                    let! rebound =
                        SessionClientOperations.SetAgentAsync(client, created.Id, target, CancellationToken.None)

                    rebound.AgentId |> should equal target

                    let! stored = storedOf client created.Id
                    stored.AgentId |> should equal target
                })
    }

[<Fact>]
let ``SetAgent on closed and missing sessions throws`` () : Task =
    task {
        use provider =
            (createServices (scripted [ ScriptStep.Text "done" ]) (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let! missing =
                        Assert.ThrowsAsync<SessionNotFoundException>(fun () ->
                            SessionClientOperations.SetAgentAsync(
                                client,
                                SessionId.New(),
                                AgentId.New(),
                                CancellationToken.None
                            ))

                    (isNull (box missing)) |> should equal false

                    let! created = openSession client
                    let! _ = client.Store.CloseSession(client.Tenant, created.Id, CancellationToken.None)

                    let! closed =
                        Assert.ThrowsAsync<InvalidSessionStateException>(fun () ->
                            SessionClientOperations.SetAgentAsync(
                                client,
                                created.Id,
                                AgentId.New(),
                                CancellationToken.None
                            ))

                    closed.SessionId |> should equal created.Id
                })
    }

[<Fact>]
let ``SetAgent while Running defers to the quiescent boundary without stealing`` () : Task =
    task {
        let entered = new ManualResetEventSlim(false)
        let release = new TaskCompletionSource<string>()

        let chat =
            scripted
                [
                    ScriptStep.ToolCall("c1", "gated")
                    ScriptStep.Text "first"
                    ScriptStep.Text "second"
                ]

        let tools = sourced [ blockingTool "gated" entered release ]

        use provider = (createServices chat tools).BuildServiceProvider()

        try
            return!
                withClient provider (fun client ->
                    task {
                        let! created = openSession client
                        let waiter = settleWaiter created.Id

                        let prompt =
                            SessionClientOperations.PromptAsync(
                                client,
                                created.Id,
                                UserMessage.Text "start",
                                DeliveryMode.Queue,
                                CancellationToken.None
                            )

                        let! _ = awaitWhat prompt "the prompt to land"
                        Assert.True(entered.Wait(waitBound))

                        // The rebind records as pending: the row still
                        // converses with the previous agent while the turn
                        // runs.
                        let target = AgentId.New()

                        let! recorded =
                            SessionClientOperations.SetAgentAsync(client, created.Id, target, CancellationToken.None)

                        recorded.AgentId |> should equal created.AgentId

                        let! _ =
                            SessionClientOperations.PromptAsync(
                                client,
                                created.Id,
                                UserMessage.Text "follow-up",
                                DeliveryMode.Queue,
                                CancellationToken.None
                            )

                        let secondWaiter = settleWaiter created.Id
                        release.TrySetResult("unblocked") |> ignore

                        let! first = awaitWhat waiter.Task "the running turn to settle"
                        first.Status |> should equal TurnStatus.Completed
                        first.AssistantText |> should equal "first"

                        let! second = awaitWhat secondWaiter.Task "the queued turn to settle"
                        second.Status |> should equal TurnStatus.Completed
                        second.AssistantText |> should equal "second"

                        // Snapshot barrier: the snapshot answers after the
                        // finish handling (apply included) completed, making
                        // the following row and journal reads exact without
                        // polling.
                        let! actor = client.Resolve(created.Id, CancellationToken.None)
                        let! _ = SessionActor.getSuspendSnapshotAsync actor CancellationToken.None

                        // Both prompts ran, in order, and the empty inbox
                        // applied the recorded rebind at the boundary.
                        (settledOf created.Id).Count |> should equal 2

                        let! stored = storedOf client created.Id
                        stored.AgentId |> should equal target

                        let! events = readAllEvents client created.Id
                        let switches = switchEventsOf events

                        switches.Length |> should equal 1
                        switches[0].PreviousAgentId |> should equal created.AgentId
                        switches[0].NewAgentId |> should equal target

                        let! pending = client.Store.ReadPendingInbox(client.Tenant, created.Id, CancellationToken.None)

                        pending.Count |> should equal 0
                    })
        finally
            entered.Dispose()
    }

[<Fact>]
let ``Fork copies the prefix and references the source`` () : Task =
    task {
        // The source turn suspends on the Ask verdict and resumes: the
        // suspendable flow journals the in-call marker first, then the
        // suspend and resolve events, so the marker plus the suspend/resume
        // cycle is what makes the prefix non-empty.
        let invocations = ref []

        let services =
            createServices
                (scripted
                    [
                        ScriptStep.ToolCall("c1", "gated")
                        ScriptStep.Text "src"
                        ScriptStep.Text "forked"
                    ])
                (sourced [ tool "gated" "ok" invocations ])

        services.AddSingleton<IPermissionPolicy>(AskPolicy("gated")) |> ignore

        use provider = services.BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let agent = AgentId.New()
                    let options = SessionOptions()
                    options.Title <- "checkout"
                    options.MaxIterations <- 7

                    let metadata = Dictionary<string, string>(StringComparer.Ordinal)
                    metadata["lane"] <- "evening"
                    options.Metadata <- metadata :> IReadOnlyDictionary<string, string>

                    let! created =
                        SessionClientOperations.OpenSessionAsync(client, agent, options, CancellationToken.None)

                    let waiter = settleWaiter created.Id
                    let stream = collectStream client created.Id 0L 3

                    let! _ =
                        SessionClientOperations.PromptAsync(
                            client,
                            created.Id,
                            UserMessage.Text "start",
                            DeliveryMode.Queue,
                            CancellationToken.None
                        )

                    let! suspended = awaitWhat stream "the suspend lifecycle"

                    let asked =
                        suspended
                        |> List.pick (fun event ->
                            match event with
                            | :? PermissionRequestedEvent as asked when not (isNull (box asked)) -> Some asked
                            | _ -> None)

                    let! _ =
                        SessionClientOperations.ReplyAsync(
                            client,
                            created.Id,
                            PermissionDecision(asked.RequestId, PermissionDecisionKind.AllowOnce),
                            CancellationToken.None
                        )

                    let! first = awaitWhat waiter.Task "the source turn to settle"
                    first.Status |> should equal TurnStatus.Completed
                    first.AssistantText |> should equal "src"

                    let! sourceEvents = awaitTerminal client created.Id
                    Assert.True(sourceEvents.Length > 0)
                    let prefixLength = int64 sourceEvents.Length

                    let! forked =
                        SessionClientOperations.ForkAsync(client, created.Id, prefixLength, CancellationToken.None)

                    forked.Id |> should not' (equal created.Id)
                    forked.AgentId |> should equal agent
                    forked.Title |> should equal "checkout"
                    forked.State |> should equal SessionState.Idle
                    forked.CurrentTurnId.HasValue |> should equal false

                    checkForkedMetadata forked.Options created.Id

                    let! forkedEvents = readAllEvents client forked.Id
                    forkedEvents.Length |> should equal sourceEvents.Length

                    (forkedEvents |> List.map (fun event -> event.GetType().Name))
                    |> should equal (sourceEvents |> List.map (fun event -> event.GetType().Name))

                    for event in forkedEvents do
                        event.SessionId |> should equal forked.Id

                    let! forkedPending =
                        client.Store.ReadPendingInbox(client.Tenant, forked.Id, CancellationToken.None)

                    forkedPending.Count |> should equal 0

                    // The fork is live: it prompts and settles on its own
                    // actor with the copied agent.
                    let forkWaiter = settleWaiter forked.Id

                    let! _ =
                        SessionClientOperations.PromptAsync(
                            client,
                            forked.Id,
                            UserMessage.Text "hello",
                            DeliveryMode.Queue,
                            CancellationToken.None
                        )

                    let! forkedResult = awaitWhat forkWaiter.Task "the forked turn to settle"
                    forkedResult.Status |> should equal TurnStatus.Completed
                    forkedResult.AssistantText |> should equal "forked"
                })
    }

[<Fact>]
let ``Fork clamps beyond-tail and allows closed and empty prefixes`` () : Task =
    task {
        let invocations = ref []

        let services =
            createServices
                (scripted
                    [
                        ScriptStep.ToolCall("c1", "gated")
                        ScriptStep.Text "src"
                    ])
                (sourced [ tool "gated" "ok" invocations ])

        services.AddSingleton<IPermissionPolicy>(AskPolicy("gated")) |> ignore

        use provider = services.BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let! created = openSession client
                    let waiter = settleWaiter created.Id
                    let stream = collectStream client created.Id 0L 3

                    let! _ =
                        SessionClientOperations.PromptAsync(
                            client,
                            created.Id,
                            UserMessage.Text "start",
                            DeliveryMode.Queue,
                            CancellationToken.None
                        )

                    let! suspended = awaitWhat stream "the suspend lifecycle"

                    let asked =
                        suspended
                        |> List.pick (fun event ->
                            match event with
                            | :? PermissionRequestedEvent as asked when not (isNull (box asked)) -> Some asked
                            | _ -> None)

                    let! _ =
                        SessionClientOperations.ReplyAsync(
                            client,
                            created.Id,
                            PermissionDecision(asked.RequestId, PermissionDecisionKind.AllowOnce),
                            CancellationToken.None
                        )

                    let! _ = awaitWhat waiter.Task "the source turn to settle"

                    let! sourceEvents = awaitTerminal client created.Id
                    Assert.True(sourceEvents.Length > 0)

                    let! _ = client.Store.CloseSession(client.Tenant, created.Id, CancellationToken.None)

                    // A closed source forks fine, clamping past the tail to
                    // the full journal.
                    let! clamped =
                        SessionClientOperations.ForkAsync(client, created.Id, Int64.MaxValue, CancellationToken.None)

                    clamped.AgentId |> should equal created.AgentId
                    clamped.Title |> should equal created.Title

                    let! clampedEvents = readAllEvents client clamped.Id
                    clampedEvents.Length |> should equal sourceEvents.Length

                    // A cursor below the first sequence forks an empty
                    // transcript that still references its parent.
                    let! empty = SessionClientOperations.ForkAsync(client, created.Id, 0L, CancellationToken.None)

                    match Option.ofObj empty.Options.Metadata with
                    | None -> failwith "Expected the empty fork to carry metadata."
                    | Some emptyMetadata -> emptyMetadata["ForkedFrom"] |> should equal (created.Id.ToString())

                    let! emptyEvents = readAllEvents client empty.Id
                    emptyEvents.Length |> should equal 0
                })
    }

[<Fact>]
let ``Fork of a missing session throws SessionNotFoundException`` () : Task =
    task {
        use provider =
            (createServices (scripted [ ScriptStep.Text "done" ]) (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let! missing =
                        Assert.ThrowsAsync<SessionNotFoundException>(fun () ->
                            SessionClientOperations.ForkAsync(client, SessionId.New(), 1L, CancellationToken.None))

                    (isNull (box missing)) |> should equal false
                })
    }

// ──────────────────────────────────────────────────────────────────────────
// ListSessions and automatic titles (issue 124)

/// An ILogger capturing formatted lines for the no-prompt-content proof.
type private RecordingLogger() =
    let entries = ResizeArray<string * string>()

    /// The captured (level, line) pairs in call order.
    member _.Entries: IReadOnlyList<string * string> =
        entries :> IReadOnlyList<string * string>

    interface ILogger with
        member _.BeginScope<'TState when 'TState: not null>(_state: 'TState) : IDisposable =
            Unchecked.defaultof<IDisposable>

        member _.IsEnabled(_) = true

        member _.Log<'TState>
            (logLevel: LogLevel, _eventId: EventId, state: 'TState, ex: exn, formatter: Func<'TState, exn, string>)
            : unit =
            entries.Add(logLevel.ToString(), formatter.Invoke(state, ex))

/// Builds auto-title deps over the given title client for direct-client
/// and override tests.
let private titleDeps (enabled: bool) (chat: IChatClient | null) (logger: ILogger | null) : AutoTitleDeps =
    {
        Enabled = enabled
        TitleModel = null
        CompactionModel = null
        FacadeDefaultModel = null
        LlmDefaultModel = null
        FallbackModel = ModelReference.Parse "legate/default"
        ChatClient = chat
        Logger = logger
    }

/// Builds a session row with the given agent and title for direct-store
/// setup (the store stamps the tenant, state, and timestamps).
let private storedSession (agent: AgentId) (title: string) : Session =
    {
        Id = SessionId.New()
        Tenant = TenantId.Default
        AgentId = agent
        Title = title
        State = SessionState.Idle
        CurrentTurnId = Unchecked.defaultof<Nullable<TurnId>>
        CreatedAt = DateTimeOffset.UtcNow
        UpdatedAt = DateTimeOffset.UtcNow
        ClosedAt = Unchecked.defaultof<Nullable<DateTimeOffset>>
        WorkspaceBinding = null
        Options = SessionOptions()
        PermissionGrants = ResizeArray<string>() :> IReadOnlyList<string>
    }

/// Builds a SessionClient over a fresh in-memory store and journal for
/// direct auto-title tests: no actor system, since titling touches only
/// the store and the chat client.
let private directTitleSetup () : SessionClient * ISessionStore * TenantId =
    let database = InMemoryDatabase()
    let store = InMemorySessionStore(database) :> ISessionStore
    let journal = InMemorySessionEventStore(database) :> ISessionEventStore
    let bus = new SessionEventBus(journal, SessionSubscriptionOptions(), null)

    let client =
        new SessionClient(
            store,
            TenantId.Default,
            (fun (_: SessionId) (_: CancellationToken) -> Task.FromResult(Unchecked.defaultof<IActorRef>)),
            bus,
            TimeSpan.FromMinutes 1.0,
            SystemLlmDelay(TimeProvider.System) :> ILlmDelay,
            None
        )

    client, store, TenantId.Default

/// Requires the session row or fails the test: GetSession returns null
/// when the id does not exist in the tenant.
let private require (session: Session | null) =
    match session with
    | null -> failwith "The session row is missing."
    | live -> live

/// Polls the stored title until it lands or the ten-second bound lapses:
/// the fire-and-forget title write races the assertion.
let private awaitTitle (client: SessionClient) (sessionId: SessionId) : Task<string> =
    task {
        let deadline = DateTimeOffset.UtcNow.AddSeconds 10.0
        let mutable title = ""

        while title = "" && DateTimeOffset.UtcNow < deadline do
            let! found = client.Store.GetSession(client.Tenant, sessionId, CancellationToken.None)

            match found with
            | null -> do! Task.Delay(50, CancellationToken.None)
            | live when not (String.IsNullOrWhiteSpace live.Title) -> title <- live.Title
            | _ -> do! Task.Delay(50, CancellationToken.None)

        return title
    }

[<Fact>]
let ``resolveTitleModel falls back through title compaction facade default and agent default`` () =
    let chat = scripted [ ScriptStep.Text "x" ]

    let depsWith (title: string | null) (compaction: string | null) (facade: string | null) (llm: string | null) =
        { titleDeps false (chat :> IChatClient) null with
            TitleModel = title
            CompactionModel = compaction
            FacadeDefaultModel = facade
            LlmDefaultModel = llm
        }

    SessionAutoTitle.resolveTitleModel (depsWith "a/m1" "b/m2" "c/m3" "d/m4")
    |> should equal (ModelReference.Parse "a/m1")

    SessionAutoTitle.resolveTitleModel (depsWith null "b/m2" "c/m3" "d/m4")
    |> should equal (ModelReference.Parse "b/m2")

    SessionAutoTitle.resolveTitleModel (depsWith null null "c/m3" "d/m4")
    |> should equal (ModelReference.Parse "c/m3")

    SessionAutoTitle.resolveTitleModel (depsWith null null null "d/m4")
    |> should equal (ModelReference.Parse "d/m4")

    SessionAutoTitle.resolveTitleModel (depsWith null null null null)
    |> should equal (ModelReference.Parse "legate/default")

[<Fact>]
let ``normalizeTitle takes the first trimmed line within bounds`` () =
    SessionAutoTitle.normalizeTitle "  Harvest Moon  \nsecond line"
    |> should equal "Harvest Moon"

    SessionAutoTitle.normalizeTitle "\"Quoted\"" |> should equal "Quoted"
    SessionAutoTitle.normalizeTitle "   " |> should equal null
    SessionAutoTitle.normalizeTitle null |> should equal null

    let long = String.replicate 100 "a"

    match SessionAutoTitle.normalizeTitle long with
    | null -> failwith "Expected the long title to bound, not vanish."
    | bounded -> bounded.Length |> should equal SessionAutoTitle.MaxTitleLength

[<Fact>]
let ``promptTextOf joins text parts with newlines`` () =
    SessionAutoTitle.promptTextOf (UserMessage.Text "hello") |> should equal "hello"

    SessionAutoTitle.promptTextOf (Unchecked.defaultof<UserMessage>)
    |> should equal ""

    let parts =
        ResizeArray<AIContent>(
            [|
                TextContent("first") :> AIContent
                TextContent("second") :> AIContent
            |]
        )
        :> IReadOnlyList<AIContent>

    SessionAutoTitle.promptTextOf (UserMessage(parts, null))
    |> should equal ("first\nsecond")

[<Fact>]
let ``titleAsync on a disabled client makes no chat call`` () : Task =
    task {
        let client, store, tenant = directTitleSetup ()
        let chat = scripted [ ScriptStep.Text "Unused" ]
        client.AutoTitle <- Some(titleDeps false (chat :> IChatClient) null)

        let! created = store.CreateSession(tenant, storedSession (AgentId.New()) "", CancellationToken.None)

        do! SessionAutoTitle.titleAsync client created.Id (UserMessage.Text "hello") CancellationToken.None

        chat.Calls |> should equal 0

        let! stored = store.GetSession(tenant, created.Id, CancellationToken.None)
        (require stored).Title |> should equal ""
    }

[<Fact>]
let ``titleAsync makes a single call`` () : Task =
    task {
        let client, store, tenant = directTitleSetup ()

        let chat =
            new CompactionTests.SingleCallCounter(scripted [ ScriptStep.Text "Greeting" ])

        client.AutoTitle <- Some(titleDeps true (chat :> IChatClient) null)

        let! created = store.CreateSession(tenant, storedSession (AgentId.New()) "", CancellationToken.None)

        do! SessionAutoTitle.titleAsync client created.Id (UserMessage.Text "hello") CancellationToken.None

        chat.SingleCalls |> should equal 1

        let! stored = store.GetSession(tenant, created.Id, CancellationToken.None)
        (require stored).Title |> should equal "Greeting"
    }

[<Fact>]
let ``titleAsync without a chat client no-ops`` () : Task =
    task {
        let client, store, tenant = directTitleSetup ()
        client.AutoTitle <- Some(titleDeps true null null)

        let! created = store.CreateSession(tenant, storedSession (AgentId.New()) "", CancellationToken.None)

        do! SessionAutoTitle.titleAsync client created.Id (UserMessage.Text "hello") CancellationToken.None

        let! stored = store.GetSession(tenant, created.Id, CancellationToken.None)
        (require stored).Title |> should equal ""
    }

[<Fact>]
let ``titleAsync on a titled session makes no chat call`` () : Task =
    task {
        let client, store, tenant = directTitleSetup ()
        let chat = scripted [ ScriptStep.Text "Unused" ]
        client.AutoTitle <- Some(titleDeps true (chat :> IChatClient) null)

        let! created = store.CreateSession(tenant, storedSession (AgentId.New()) "Kept", CancellationToken.None)

        do! SessionAutoTitle.titleAsync client created.Id (UserMessage.Text "hello") CancellationToken.None

        chat.Calls |> should equal 0

        let! stored = store.GetSession(tenant, created.Id, CancellationToken.None)
        (require stored).Title |> should equal "Kept"
    }

[<Fact>]
let ``titleAsync on textless and missing sessions makes no chat call`` () : Task =
    task {
        let client, store, tenant = directTitleSetup ()
        let chat = scripted [ ScriptStep.Text "Unused" ]
        client.AutoTitle <- Some(titleDeps true (chat :> IChatClient) null)

        let! created = store.CreateSession(tenant, storedSession (AgentId.New()) "", CancellationToken.None)

        let fileParts =
            ResizeArray<AIContent>(
                [|
                    UserMessage.WithFile(ReadOnlyMemory [| 1uy |], "application/pdf").Parts[0]
                |]
            )
            :> IReadOnlyList<AIContent>

        do! SessionAutoTitle.titleAsync client created.Id (UserMessage(fileParts, null)) CancellationToken.None

        do! SessionAutoTitle.titleAsync client (SessionId.New()) (UserMessage.Text "hello") CancellationToken.None

        do! SessionAutoTitle.titleAsync client created.Id (Unchecked.defaultof<UserMessage>) CancellationToken.None

        chat.Calls |> should equal 0
    }

[<Fact>]
let ``titleAsync writes the normalized title through the store`` () : Task =
    task {
        let client, store, tenant = directTitleSetup ()

        let chat =
            scripted
                [
                    ScriptStep.Text "  Harvest Moon  \nignored second line"
                ]

        client.AutoTitle <- Some(titleDeps true (chat :> IChatClient) null)

        let! created = store.CreateSession(tenant, storedSession (AgentId.New()) "", CancellationToken.None)

        do!
            SessionAutoTitle.titleAsync
                client
                created.Id
                (UserMessage.Text "a quiet farming game")
                CancellationToken.None

        chat.Calls |> should equal 1

        // The title call carries the instruction plus the first prompt.
        chat.ReceivedMessages.Count |> should equal 2
        chat.ReceivedMessages[0].Role |> should equal ChatRole.System
        chat.ReceivedMessages[1].Role |> should equal ChatRole.User

        chat.ReceivedMessages[1].Text.Contains("a quiet farming game", StringComparison.Ordinal)
        |> should equal true

        let! stored = store.GetSession(tenant, created.Id, CancellationToken.None)
        (require stored).Title |> should equal "Harvest Moon"
    }

[<Fact>]
let ``titleAsync failure leaves the title empty and retries on the next prompt`` () : Task =
    task {
        let client, store, tenant = directTitleSetup ()

        let chat =
            scripted
                [
                    ScriptStep.Failure(Exception "boom")
                    ScriptStep.Text "Second Try"
                ]

        client.AutoTitle <- Some(titleDeps true (chat :> IChatClient) null)

        let! created = store.CreateSession(tenant, storedSession (AgentId.New()) "", CancellationToken.None)

        // A provider failure never throws and writes nothing.
        do! SessionAutoTitle.titleAsync client created.Id (UserMessage.Text "hello") CancellationToken.None

        let! afterFailure = store.GetSession(tenant, created.Id, CancellationToken.None)
        (require afterFailure).Title |> should equal ""

        // The failed flight clears, so the next prompt retries and lands.
        do! SessionAutoTitle.titleAsync client created.Id (UserMessage.Text "hello") CancellationToken.None

        let! stored = store.GetSession(tenant, created.Id, CancellationToken.None)
        (require stored).Title |> should equal "Second Try"
    }

[<Fact>]
let ``titleAsync fires once under concurrent prompts`` () : Task =
    task {
        let client, store, tenant = directTitleSetup ()
        let chat = scripted [ ScriptStep.Text "Only Once" ]
        client.AutoTitle <- Some(titleDeps true (chat :> IChatClient) null)

        let! created = store.CreateSession(tenant, storedSession (AgentId.New()) "", CancellationToken.None)

        let! _ =
            Task.WhenAll(
                [|
                    SessionAutoTitle.titleAsync client created.Id (UserMessage.Text "hello") CancellationToken.None
                    SessionAutoTitle.titleAsync client created.Id (UserMessage.Text "hello") CancellationToken.None
                |]
            )

        chat.Calls |> should equal 1

        let! stored = store.GetSession(tenant, created.Id, CancellationToken.None)
        (require stored).Title |> should equal "Only Once"
    }

[<Fact>]
let ``titleAsync never logs prompt content`` () : Task =
    task {
        let client, store, tenant = directTitleSetup ()
        let chat = scripted [ ScriptStep.Text "Logged Title" ]
        let logger = RecordingLogger()
        client.AutoTitle <- Some(titleDeps true (chat :> IChatClient) (logger :> ILogger))

        let! created = store.CreateSession(tenant, storedSession (AgentId.New()) "", CancellationToken.None)

        do!
            SessionAutoTitle.titleAsync
                client
                created.Id
                (UserMessage.Text "secret phrase alpha bravo 12345")
                CancellationToken.None

        let! stored = store.GetSession(tenant, created.Id, CancellationToken.None)
        (require stored).Title |> should equal "Logged Title"

        (logger.Entries.Count = 0) |> should equal false

        for _, line in logger.Entries do
            line.Contains("secret phrase alpha bravo 12345", StringComparison.Ordinal)
            |> should equal false
    }

[<Fact>]
let ``ListSessionsAsync pages the default size newest walk`` () : Task =
    task {
        use provider =
            (createServices (scripted [ ScriptStep.Text "done" ]) (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    for _ in 1..55 do
                        let! _ =
                            client.Store.CreateSession(
                                client.Tenant,
                                storedSession (AgentId.New()) "",
                                CancellationToken.None
                            )

                        ()

                    // Null options read as the defaults: 50 per page.
                    let! first = SessionClientListingOperations.ListSessionsAsync(client, null, CancellationToken.None)

                    first.Items.Count |> should equal 50
                    (isNull (box first.Continuation)) |> should equal false

                    let seen = ResizeArray<SessionId>()
                    let mutable continuation: string | null = first.Continuation
                    let mutable more = true

                    for item in first.Items do
                        seen.Add(item.Id)

                    while more do
                        let options = SessionListOptions()
                        options.Continuation <- continuation

                        let! page =
                            SessionClientListingOperations.ListSessionsAsync(client, options, CancellationToken.None)

                        for item in page.Items do
                            seen.Add(item.Id)

                        continuation <- page.Continuation
                        more <- not (isNull (box page.Continuation))

                    seen.Count |> should equal 55
                    seen |> Seq.distinct |> Seq.length |> should equal 55
                })
    }

[<Fact>]
let ``ListSessionsAsync clamps oversized pages to 200`` () : Task =
    task {
        use provider =
            (createServices (scripted [ ScriptStep.Text "done" ]) (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    for _ in 1..205 do
                        let! _ =
                            client.Store.CreateSession(
                                client.Tenant,
                                storedSession (AgentId.New()) "",
                                CancellationToken.None
                            )

                        ()

                    let options = SessionListOptions()
                    options.PageSize <- 500

                    let! first =
                        SessionClientListingOperations.ListSessionsAsync(client, options, CancellationToken.None)

                    first.Items.Count |> should equal 200
                    (isNull (box first.Continuation)) |> should equal false

                    let seen = ResizeArray<SessionId>()

                    for item in first.Items do
                        seen.Add(item.Id)

                    let follow = SessionListOptions()
                    follow.Continuation <- first.Continuation

                    let! rest =
                        SessionClientListingOperations.ListSessionsAsync(client, follow, CancellationToken.None)

                    for item in rest.Items do
                        seen.Add(item.Id)

                    seen.Count |> should equal 205
                    seen |> Seq.distinct |> Seq.length |> should equal 205
                    (isNull (box rest.Continuation)) |> should equal true
                })
    }

[<Fact>]
let ``ListSessionsAsync honors state agent and created filters`` () : Task =
    task {
        use provider =
            (createServices (scripted [ ScriptStep.Text "done" ]) (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let target = AgentId.New()
                    let now = DateTimeOffset.UtcNow

                    let! tagged =
                        client.Store.CreateSession(client.Tenant, storedSession target "", CancellationToken.None)

                    let! _ =
                        client.Store.CreateSession(
                            client.Tenant,
                            storedSession (AgentId.New()) "",
                            CancellationToken.None
                        )

                    let! _ =
                        client.Store.UpdateSessionState(
                            client.Tenant,
                            tagged.Id,
                            SessionState.Running,
                            CancellationToken.None
                        )

                    let byState = SessionListOptions()
                    byState.State <- Nullable SessionState.Running

                    let! running =
                        SessionClientListingOperations.ListSessionsAsync(client, byState, CancellationToken.None)

                    running.Items.Count |> should equal 1
                    running.Items[0].Id |> should equal tagged.Id

                    let byAgent = SessionListOptions()
                    byAgent.AgentId <- Nullable target

                    let! agentOnly =
                        SessionClientListingOperations.ListSessionsAsync(client, byAgent, CancellationToken.None)

                    agentOnly.Items.Count |> should equal 1
                    agentOnly.Items[0].Id |> should equal tagged.Id

                    let future = SessionListOptions()
                    future.CreatedFrom <- Nullable(now.AddHours 1.0)

                    let! noneFuture =
                        SessionClientListingOperations.ListSessionsAsync(client, future, CancellationToken.None)

                    noneFuture.Items.Count |> should equal 0

                    let past = SessionListOptions()
                    past.CreatedTo <- Nullable(now.AddHours -1.0)

                    let! nonePast =
                        SessionClientListingOperations.ListSessionsAsync(client, past, CancellationToken.None)

                    nonePast.Items.Count |> should equal 0

                    let wide = SessionListOptions()
                    wide.CreatedFrom <- Nullable(now.AddHours -1.0)
                    wide.CreatedTo <- Nullable(now.AddHours 1.0)

                    let! both = SessionClientListingOperations.ListSessionsAsync(client, wide, CancellationToken.None)

                    both.Items.Count |> should equal 2
                })
    }

[<Fact>]
let ``ListSessionsAsync rejects a non-positive page size`` () : Task =
    task {
        use provider =
            (createServices (scripted [ ScriptStep.Text "done" ]) (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let options = SessionListOptions()
                    options.PageSize <- 0

                    let! _ =
                        Assert.ThrowsAsync<ArgumentOutOfRangeException>(fun () ->
                            SessionClientListingOperations.ListSessionsAsync(client, options, CancellationToken.None))

                    return ()
                })
    }

[<Fact>]
let ``buildClient wires auto-title from Sessions options`` () =
    let services = createServices (scripted [ ScriptStep.Text "done" ]) (sourced [])

    services.Configure<LegateOptions>(
        Action<LegateOptions>(fun options ->
            options.Sessions.AutoTitle <- true
            options.Sessions.AutoTitleModel <- "anthropic/claude-sonnet")
    )
    |> ignore

    use provider = services.BuildServiceProvider()
    let service = actorServiceOf provider
    (service :> IHostedService).StartAsync(CancellationToken.None).GetAwaiter().GetResult()
    let client = provider.GetRequiredService<SessionClient>()

    match client.AutoTitle with
    | None -> failwith "Expected the container to wire auto-title deps."
    | Some deps ->
        deps.Enabled |> should equal true

        match deps.TitleModel with
        | null -> failwith "Expected the title model to carry through."
        | model -> model |> should equal "anthropic/claude-sonnet"

        SessionAutoTitle.resolveTitleModel deps
        |> should equal (ModelReference.Parse "anthropic/claude-sonnet")

        (isNull (box deps.ChatClient)) |> should equal false

[<Fact>]
let ``PromptAsync titles the untitled session without failing the prompt`` () : Task =
    task {
        let titleClient = scripted [ ScriptStep.Text "Pumpkin Soup" ]

        use provider =
            (createServices (scripted [ ScriptStep.Text "done" ]) (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    client.AutoTitle <- Some(titleDeps true (titleClient :> IChatClient) null)

                    let! created = openSession client

                    let! _ =
                        SessionClientOperations.PromptAsync(
                            client,
                            created.Id,
                            UserMessage.Text "tell me a bedtime story",
                            DeliveryMode.Queue,
                            CancellationToken.None
                        )

                    let! title = awaitTitle client created.Id
                    title |> should equal "Pumpkin Soup"
                })
    }

[<Fact>]
let ``PromptAndWaitAsync titles the untitled session and still settles`` () : Task =
    task {
        let titleClient = scripted [ ScriptStep.Text "Pumpkin Soup" ]

        use provider =
            (createServices (scripted [ ScriptStep.Text "done" ]) (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    client.AutoTitle <- Some(titleDeps true (titleClient :> IChatClient) null)

                    let! created = openSession client

                    let! result =
                        awaitWhat
                            (SessionClientExtensions.PromptAndWaitAsync(
                                client,
                                created.Id,
                                UserMessage.Text "tell me a bedtime story",
                                CancellationToken.None
                            ))
                            "the PromptAndWait settle"

                    result.Status |> should equal TurnStatus.Completed

                    let! title = awaitTitle client created.Id
                    title |> should equal "Pumpkin Soup"
                })
    }

[<Fact>]
let ``PromptAsync on a missing session throws and fires no title`` () : Task =
    task {
        let titleClient = scripted [ ScriptStep.Text "Unused" ]

        use provider =
            (createServices (scripted [ ScriptStep.Text "done" ]) (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    client.AutoTitle <- Some(titleDeps true (titleClient :> IChatClient) null)

                    try
                        let! _ =
                            SessionClientOperations.PromptAsync(
                                client,
                                SessionId.New(),
                                UserMessage.Text "hi",
                                DeliveryMode.Queue,
                                CancellationToken.None
                            )

                        failwith "expected SessionNotFoundException"
                    with :? SessionNotFoundException ->
                        ()

                    titleClient.Calls |> should equal 0
                })
    }

// ──────────────────────────────────────────────────────────────────────────
// Completion era marking (issue 289)

[<Fact>]
let ``OpenSessionAsync marks the completion era`` () : Task =
    task {
        use provider =
            (createServices (scripted [ ScriptStep.Text "done" ]) (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let marked = ResizeArray<TenantId * SessionId>()

                    client.CompletionEra <-
                        Some(fun tenant sessionId _ ->
                            marked.Add((tenant, sessionId))
                            Task.CompletedTask)

                    let! created = openSession client

                    marked.Count |> should equal 1
                    marked[0] |> should equal (client.Tenant, created.Id)
                })
    }

[<Fact>]
let ``ForkAsync marks the completion era`` () : Task =
    task {
        use provider =
            (createServices (scripted [ ScriptStep.Text "done" ]) (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let marked = ResizeArray<TenantId * SessionId>()

                    client.CompletionEra <-
                        Some(fun tenant sessionId _ ->
                            marked.Add((tenant, sessionId))
                            Task.CompletedTask)

                    let! created = openSession client

                    let! forked = SessionClientOperations.ForkAsync(client, created.Id, 0L, CancellationToken.None)

                    marked.Count |> should equal 2
                    marked[0] |> should equal (client.Tenant, created.Id)
                    marked[1] |> should equal (client.Tenant, forked.Id)
                })
    }

[<Fact>]
let ``Public DI abort accepts without a started actor system or any route resolution`` () : Task =
    task {
        use provider =
            (createServices (scripted [ ScriptStep.Text "must not run" ]) (sourced [])).BuildServiceProvider()

        let contexts = provider.GetRequiredService<ISessionHostContexts>()
        do! contexts.InitializeAsync(CancellationToken.None)
        let client = provider.GetRequiredService<SessionClient>()
        // Opening succeeds despite unavailable resolution; no host or actor system is started.
        let! session = openSession client

        let! _ =
            Assert.ThrowsAsync<InvalidOperationException>(fun () -> client.Resolve(session.Id, CancellationToken.None))

        let control = client.Store :?> ISessionAbortControlStore

        let! _ =
            client.Store.AppendInboxMessage(
                client.Tenant,
                session.Id,
                UserMessagePayload(UserMessage.Text "seed"),
                DeliveryMode.Queue,
                CancellationToken.None
            )

        let! lease =
            client.Store.ClaimNextTurn(
                client.Tenant,
                session.Id,
                "test owner",
                TimeSpan.FromMinutes 5.0,
                CancellationToken.None
            )

        let claim =
            match lease with
            | :? TurnLeaseRenewed as lease -> lease.Claim
            | _ -> failwith "No claim"

        let! entry =
            client.Store.AppendInboxMessage(
                client.Tenant,
                session.Id,
                UserMessagePayload(UserMessage.Text "real"),
                DeliveryMode.Queue,
                CancellationToken.None
            )

        let turn = TurnId.New()

        let! _ =
            control.BindControlTarget(client.Tenant, session.Id, turn, entry.Position, claim, CancellationToken.None)

        let! _ =
            client.Store.UpdateSessionState(client.Tenant, session.Id, SessionState.Running, CancellationToken.None)

        let! before = client.Store.ReadPendingInbox(client.Tenant, session.Id, CancellationToken.None)
        let! receipt = client.AbortAsync(session.Id, turn, StopCause.HostShutdown, "durable", CancellationToken.None)
        Assert.Equal(HostAbortOutcome.Accepted, receipt.Outcome)
        let! current = client.ReadAbortTargetAsync(session.Id, CancellationToken.None)

        match current with
        | null -> failwith "Target missing"
        | target -> Assert.Equal(turn, target.TurnId)

        let! after = client.Store.ReadPendingInbox(client.Tenant, session.Id, CancellationToken.None)
        Assert.Equal<int64>(before |> Seq.map _.Position, after |> Seq.map _.Position)
        Assert.Empty((PromptWaitHubs.GetOrAddScoped client.Tenant session.Id).Settled)
        let! stillOwned = client.Store.VerifyClaim(client.Tenant, claim, CancellationToken.None)
        Assert.IsType<TurnLeaseHeld>(stillOwned) |> ignore
    }

[<Fact>]
let ``OpenSessionAsync succeeds when the era marker fails`` () : Task =
    task {
        use provider =
            (createServices (scripted [ ScriptStep.Text "done" ]) (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    // A marking failure degrades to pre-era (quiet) and
                    // never fails the open.
                    client.CompletionEra <-
                        Some(fun _ _ _ -> Task.FromException(InvalidOperationException("era store down")))

                    let! created = openSession client
                    (isNull (box created)) |> should equal false
                })
    }

// ──────────────────────────────────────────────────────────────────────────
// Completion route gates (issue 378)

/// A sink the tests register for exactly one tenant destination.
type private GateSink() =

    interface ISessionCompletionSink with
        member _.NotifyAsync(_completion: SessionCompletion, _cancellationToken: CancellationToken) = Task.CompletedTask

/// Stores a session row carrying the destination without facade
/// validation: storage persists data, it never resolves host DI.
let private storeRoutedSession (client: SessionClient) (destinationId: string) : Task<Session> =
    task {
        let options = SessionOptions()
        options.CompletionDestinationId <- destinationId

        let template =
            {
                Id = SessionId.New()
                Tenant = client.Tenant
                AgentId = AgentId.New()
                Title = "routed"
                State = SessionState.Idle
                CurrentTurnId = Unchecked.defaultof<Nullable<TurnId>>
                CreatedAt = DateTimeOffset.UtcNow
                UpdatedAt = DateTimeOffset.UtcNow
                ClosedAt = Unchecked.defaultof<Nullable<DateTimeOffset>>
                WorkspaceBinding = null
                Options = options
                PermissionGrants = ResizeArray<string>() :> IReadOnlyList<string>
            }

        return! client.Store.CreateSession(client.Tenant, template, CancellationToken.None)
    }

[<Fact>]
let ``OpenSessionAsync refuses unknown routes before persisting`` () : Task =
    task {
        use provider =
            (createServices (scripted [ ScriptStep.Text "done" ]) (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let options = SessionOptions()
                    options.CompletionDestinationId <- "unknown-receiver"

                    let! refusal =
                        Assert.ThrowsAsync<CompletionRoutingException>(fun () ->
                            SessionClientOperations.OpenSessionAsync(
                                client,
                                AgentId.New(),
                                options,
                                CancellationToken.None
                            ))

                    Assert.Equal(CompletionRoutingReason.Unknown, refusal.Reason)

                    // Nothing persisted: the refusal preceded the store write.
                    let! listed =
                        client.Store.ListSessions(
                            client.Tenant,
                            Nullable(SessionState.Idle),
                            Nullable<AgentId>(),
                            Nullable<DateTimeOffset>(),
                            Nullable<DateTimeOffset>(),
                            100,
                            null,
                            CancellationToken.None
                        )

                    Assert.Empty(listed.Items)
                })
    }

[<Fact>]
let ``OpenSessionAsync accepts registered and sinkless routes`` () : Task =
    task {
        let services = createServices (scripted [ ScriptStep.Text "done" ]) (sourced [])

        // The builder registration is covered in BuilderTests; here the
        // exact tenant key carries the receiver the gate resolves.
        services.AddKeyedSingleton<ISessionCompletionSink>(
            box (TenantId.Default, "webhook"),
            GateSink() :> ISessionCompletionSink
        )
        |> ignore

        use provider = services.BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let options = SessionOptions()
                    options.CompletionDestinationId <- "webhook"

                    let! created =
                        SessionClientOperations.OpenSessionAsync(
                            client,
                            AgentId.New(),
                            options,
                            CancellationToken.None
                        )

                    created.Options.CompletionDestinationId |> should equal "webhook"

                    let! sinkless = openSession client
                    (isNull sinkless.Options.CompletionDestinationId) |> should equal true
                })
    }

[<Fact>]
let ``PromptAsync refuses unknown routes before accepting work`` () : Task =
    task {
        use provider =
            (createServices (scripted [ ScriptStep.Text "done" ]) (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let! created = storeRoutedSession client "unknown-receiver"

                    let! refusal =
                        Assert.ThrowsAsync<CompletionRoutingException>(fun () ->
                            SessionClientOperations.PromptAsync(
                                client,
                                created.Id,
                                UserMessage.Text "hello",
                                DeliveryMode.Queue,
                                CancellationToken.None
                            ))

                    Assert.Equal(CompletionRoutingReason.Unknown, refusal.Reason)

                    // No inbox mutation: the refusal preceded acceptance.
                    let! pending = client.Store.ReadPendingInbox(client.Tenant, created.Id, CancellationToken.None)
                    Assert.Empty(pending)
                })
    }

[<Fact>]
let ``ReplyAsync refuses unknown routes before consuming input`` () : Task =
    task {
        use provider =
            (createServices (scripted [ ScriptStep.Text "done" ]) (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let! created = storeRoutedSession client "unknown-receiver"

                    let! refusal =
                        Assert.ThrowsAsync<CompletionRoutingException>(fun () ->
                            SessionClientOperations.ReplyAsync(
                                client,
                                created.Id,
                                PermissionDecision("req-1", PermissionDecisionKind.AllowOnce),
                                CancellationToken.None
                            ))

                    Assert.Equal(CompletionRoutingReason.Unknown, refusal.Reason)
                })
    }

// ──────────────────────────────────────────────────────────────────────────
// Replay-to-live handoff and lag recovery (issue 382)

/// Appends journal events under the given turn claim on a facade-created
/// session, so the test drives the public Subscribe path over journaled
/// evidence without running a model turn.
let private appendJournaled
    (client: SessionClient)
    (sessionId: SessionId)
    (claim: TurnClaim)
    (texts: string list)
    (close: bool)
    : Task =
    task {
        let events = client.EventBus.EventStore
        let tenant = client.Tenant
        let now = DateTimeOffset.UtcNow
        let noSequence = Unchecked.defaultof<Nullable<int64>>

        let batch =
            [
                for text in texts do
                    TextDeltaEvent(sessionId, claim.TurnId, noSequence, now, text) :> SessionEvent
                if close then
                    SessionClosedEvent(sessionId, claim.TurnId, noSequence, now) :> SessionEvent
            ]
            :> IReadOnlyList<_>

        let! written =
            JournalWriter.appendWithTokenAsync events tenant sessionId claim.Token batch CancellationToken.None

        match written with
        | JournalWriter.JournalAppended _ -> ()
        | _ -> failwith "expected the journal append to land"
    }

[<Fact>]
let ``Subscribe overlaps append with replay keeping order and identity`` () : Task =
    task {
        use provider =
            (createServices (scripted [ ScriptStep.Text "done" ]) (sourced [])).BuildServiceProvider()

        return!
            withClient provider (fun client ->
                task {
                    let! created = openSession client
                    let tenant = client.Tenant
                    let inbox = UserMessagePayload(UserMessage.Text("facade-sub")) :> InboxPayload

                    let! _ =
                        client.Store.AppendInboxMessage(
                            tenant,
                            created.Id,
                            inbox,
                            DeliveryMode.Queue,
                            CancellationToken.None
                        )

                    let! claimed =
                        client.Store.ClaimNextTurn(
                            tenant,
                            created.Id,
                            "facade-owner",
                            TimeSpan.FromMinutes 5.,
                            CancellationToken.None
                        )

                    let claim = (claimed :?> TurnLeaseRenewed).Claim
                    do! appendJournaled client created.Id claim [ "one"; "two" ] false

                    // Overlap the tail append with the replay/attachment:
                    // the collect runs while events three through five land.
                    let collect = collectStream client created.Id 0L 5
                    do! appendJournaled client created.Id claim [ "three"; "four" ] true
                    let! received = awaitWhat collect "the overlapped subscription"

                    // Complete unique event coverage after consumer-side
                    // dedup on the durable identity: per-session order kept,
                    // session identity preserved, the terminal event last.
                    for evt in received do
                        evt.SessionId |> should equal created.Id

                    let unique =
                        received
                        |> Seq.map (fun evt -> evt.Sequence.Value)
                        |> Seq.distinct
                        |> Seq.sort
                        |> Seq.toList

                    unique |> should equal [ 1L; 2L; 3L; 4L; 5L ]

                    let ordered = received |> Seq.map (fun evt -> evt.Sequence.Value) |> Seq.toList

                    ordered |> should equal (List.sort ordered)
                    (received[received.Length - 1] :? SessionClosedEvent) |> should equal true
                })
    }

// ──────────────────────────────────────────────────────────────
// Bounded per-session synchronization (issue 384)
// ──────────────────────────────────────────────────────────────

[<Fact>]
let ``Sync entries carry the documented finite defaults`` () =
    let client, _, _ = directTitleSetup ()

    try
        client.WaitPollInterval |> should equal (TimeSpan.FromMilliseconds 50.0)
        client.MaxSyncSessions |> should equal 2048
        client.TrackedSyncCount |> should equal 0

        SessionsOptions().WaitPollInterval
        |> should equal (TimeSpan.FromMilliseconds 50.0)
    finally
        (client :> IDisposable).Dispose()

[<Fact>]
let ``Sync bounds reject invalid values`` () =
    let client, _, _ = directTitleSetup ()

    try
        Assert.Throws<ArgumentOutOfRangeException>(fun () -> client.MaxSyncSessions <- 0)
        |> ignore

        Assert.Throws<ArgumentOutOfRangeException>(fun () -> client.WaitPollInterval <- TimeSpan.Zero)
        |> ignore
    finally
        (client :> IDisposable).Dispose()

[<Fact>]
let ``Many sessions track and release their sync entries`` () =
    let client, _, _ = directTitleSetup ()

    try
        let ids = [ for _ in 1..25 -> SessionId.New() ]

        for sessionId in ids do
            client.SemaphoreFor(sessionId) |> ignore
            client.ReleaseSlot(sessionId)

        client.TrackedSyncCount |> should equal 25

        for sessionId in ids do
            client.ReleaseSession(sessionId) |> should equal true

        client.TrackedSyncCount |> should equal 0
        client.ReleaseSession(SessionId.New()) |> should equal false
    finally
        (client :> IDisposable).Dispose()

[<Fact>]
let ``Sync admission rejects past the cap unless an unheld entry evicts`` () =
    let client, _, _ = directTitleSetup ()

    try
        client.MaxSyncSessions <- 2

        let first = SessionId.New()
        let second = SessionId.New()
        let third = SessionId.New()

        // Both slots stay held: nothing may evict them.
        let firstSem = client.SemaphoreFor(first)
        let secondSem = client.SemaphoreFor(second)

        let rejected =
            Assert.Throws<AdmissionRejectedException>(fun () -> client.SemaphoreFor(third) |> ignore)

        rejected.Reason |> should equal "sessionSyncAtCapacity"
        client.TrackedSyncCount |> should equal 2

        // Releasing the first slot lets the third session evict it; held
        // entries are never evicted, so the second gate is untouched.
        client.ReleaseSlot(first)
        let thirdSem = client.SemaphoreFor(third)
        thirdSem.Wait(CancellationToken.None)
        thirdSem.Release() |> ignore
        client.ReleaseSlot(third)

        Object.ReferenceEquals(secondSem, client.SemaphoreFor(second))
        |> should equal true

        client.ReleaseSlot(second)
        client.ReleaseSlot(second)

        client.ReleaseSession(first) |> should equal false
        client.ReleaseSession(second) |> should equal true
        client.ReleaseSession(third) |> should equal true

        // The evicted entry stays gone: re-acquiring starts a fresh gate.
        let revived = client.SemaphoreFor(first)
        Object.ReferenceEquals(firstSem, revived) |> should equal false
        client.ReleaseSlot(first)
        client.ReleaseSession(first) |> should equal true
    finally
        (client :> IDisposable).Dispose()

[<Fact>]
let ``Sync reuse after release is safe`` () : Task =
    task {
        let client, _, _ = directTitleSetup ()

        try
            let sessionId = SessionId.New()
            let first = client.SemaphoreFor(sessionId)
            do! first.WaitAsync(CancellationToken.None)
            first.Release() |> ignore
            client.ReleaseSlot(sessionId)

            client.ReleaseSession(sessionId) |> should equal true

            let second = client.SemaphoreFor(sessionId)
            Object.ReferenceEquals(first, second) |> should equal false
            do! second.WaitAsync(CancellationToken.None)
            second.Release() |> ignore
            client.ReleaseSlot(sessionId)

            client.ReleaseSession(sessionId) |> should equal true
        finally
            (client :> IDisposable).Dispose()
    }

[<Fact>]
let ``Client disposal releases unheld entries and keeps held ones`` () =
    let client, _, _ = directTitleSetup ()

    let held = SessionId.New()
    let idle = SessionId.New()

    client.SemaphoreFor(held) |> ignore
    client.SemaphoreFor(idle) |> ignore
    client.ReleaseSlot(idle)

    (client :> IDisposable).Dispose() |> ignore

    // The held entry survives disposal; releasing its slot then
    // disposing again drops it.
    client.TrackedSyncCount |> should equal 1
    client.ReleaseSlot(held)
    (client :> IDisposable).Dispose() |> ignore
    client.TrackedSyncCount |> should equal 0

[<Fact>]
let ``Auto-title tracker bounds markers and admits after release`` () =
    let tracker = SessionAutoTitle.AutoTitleTracker(2)
    let tenant = TenantId.Create "sync-bounds"
    let first = SessionId.New()
    let second = SessionId.New()
    let third = SessionId.New()

    tracker.TryMark(tenant, first) |> should equal true
    tracker.TryMark(tenant, first) |> should equal false
    tracker.TryMark(tenant, second) |> should equal true
    tracker.TrackedCount |> should equal 2

    // Past the cap new sessions skip titling until entries release.
    tracker.TryMark(tenant, third) |> should equal false

    tracker.Release(tenant, first)
    tracker.TrackedCount |> should equal 1
    tracker.TryMark(tenant, third) |> should equal true

    Assert.Throws<ArgumentOutOfRangeException>(fun () -> tracker.MaxEntries <- 0)
    |> ignore

    tracker.MaxEntries <- 3
    tracker.MaxEntries |> should equal 3
