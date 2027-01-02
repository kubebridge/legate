// SPDX-License-Identifier: Apache-2.0
module Legate.Tests.BuilderTests

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open FsUnit.Xunit
open Legate
open Legate.Cluster
open Legate.Llm.OpenAI
open Legate.Storage.InMemory
open Legate.Testing
open Microsoft.Extensions.AI
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Options
open Xunit

// ──────────────────────────────────────────────────────────────────────────
// Stubs

/// An LLM provider with no clients: CreateChatClient is never exercised by
/// the builder tests, which only assert registration and startup checks.
type StubLlmProvider() =

    interface ILlmProvider with
        member _.Id = "stub"
        member _.DefaultModel = "stub-model"

        member _.Capabilities =
            {
                Streaming = false
                Reasoning = false
                ToolCalling = true
            }

        member _.CreateChatClient(_model: ModelReference, _options: LlmProviderOptions | null) =
            raise (NotImplementedException("The stub provider creates no clients."))

/// A workspace runtime that reports ready but binds nothing: Bind is never
/// exercised by the builder tests.
type StubWorkspaceRuntime() =

    interface IWorkspaceRuntime with
        member _.Bind(_session: Session, _options: WorkspaceOptions | null, _cancellationToken: CancellationToken) =
            raise (WorkspaceException("stub", "The stub runtime binds no workspaces."))

        member _.CheckReadiness(_cancellationToken: CancellationToken) =
            Task.FromResult(WorkspaceReadiness(true, null))

/// An admission policy that admits everything and counts nothing.
type StubAdmissionPolicy() =

    interface ISessionAdmissionPolicy with
        member _.Authorize(_context: SessionAdmissionContext) = SessionAdmissionDecision.Allow

/// A usage observer that counts checkpoints so override tests can tell it
/// apart from the no-op default.
type StubUsageObserver() =
    let mutable checkpoints = 0

    interface IUsageObserver with
        member _.OnCheckpoint(_usage: UsageCheckpoint) = checkpoints <- checkpoints + 1
        member _.OnSettled(_usage: UsageSettlement) = ()

    /// How many checkpoints the stub observed.
    member _.Checkpoints = checkpoints

/// A model policy that allows every call.
type StubModelPolicy() =

    interface IModelPolicy with
        member _.Authorize(_tenant: TenantId, _provider: string, _model: string) = ModelPolicyDecision.Allow

/// An artifact quota that grants every reservation under one id.
type StubQuota() =

    interface IArtifactQuota with
        member _.Reserve(_request: ArtifactQuotaRequest, _cancellationToken: CancellationToken) =
            Task.FromResult(ArtifactQuotaDecision.Grant "stub")

        member _.Commit(_reservationId: string, _cancellationToken: CancellationToken) = Task.CompletedTask
        member _.Release(_reservationId: string, _cancellationToken: CancellationToken) = Task.CompletedTask

/// An audit sink that acknowledges every change.
type StubAuditSink() =

    interface IAgentAuditSink with
        member _.OnAgentChanged(_agent: Agent, _cancellationToken: CancellationToken) = Task.CompletedTask

/// A tool source that contributes no tools.
type StubToolSource() =

    interface IToolSource with
        member _.GetTools(_context: ToolSourceContext, cancellationToken: CancellationToken) =
            cancellationToken.ThrowIfCancellationRequested()
            Task.FromResult(ResizeArray<AITool>() :> IReadOnlyList<AITool>)

/// A permission policy that allows every call.
type StubPermissionPolicy() =

    interface IPermissionPolicy with
        member _.Evaluate(_request: PermissionRequest) = PermissionVerdict.Allow

// ──────────────────────────────────────────────────────────────────────────
// Helpers

/// Configures the builder the F# way: a plain fun over LegateBuilder. The
/// named optional argument pins the fun overload over the Action one.
let private addLegateFSharp (services: IServiceCollection) (configure: LegateBuilder -> unit) =
    LegateServiceCollectionExtensions.AddLegate(services, configure)

/// Runs every registered hosted service start hook, the way a host start
/// runs startup validation and options validation.
let private startHosted (provider: IServiceProvider) : unit =
    for service in provider.GetServices<IHostedService>() do
        service.StartAsync(CancellationToken.None).GetAwaiter().GetResult()

/// Builds the Legate configuration section from in-memory pairs, the same
/// helper shape as LegateOptionsBindingTests.
let private buildSection (pairs: (string * string) seq) : IConfigurationSection =
    let keyValues =
        pairs
        |> Seq.map (fun (key, value) -> KeyValuePair<string, string>(key, value))
        |> Seq.toArray

    ConfigurationBuilder().AddInMemoryCollection(keyValues).Build().GetSection("Legate")

/// Registers the three required registrations through the sub-builders.
let private registerRequired (builder: LegateBuilder) : unit =
    builder.Llm.AddProvider(StubLlmProvider())

    let database = InMemoryDatabase()

    builder.Storage.UseSessionStore(InMemorySessionStore(database))

    builder.Services.AddSingleton<ISessionEventStore>(InMemorySessionEventStore(database))
    |> ignore

    builder.Services.AddSingleton<IChatClient>(
        new ScriptedChatClient(Array.empty<ScriptStep> :> IReadOnlyList<ScriptStep>)
    )
    |> ignore

    builder.Workspace.UseRuntime(StubWorkspaceRuntime())

// ──────────────────────────────────────────────────────────────────────────
// Defaults

[<Fact>]
let ``Defaults resolve the documented policies quotas and hooks`` () =
    let services = ServiceCollection()
    addLegateFSharp services (fun _ -> ())
    use provider = services.BuildServiceProvider()

    provider.GetService<ISessionAdmissionPolicy>() :? AllowAllAdmissionPolicy
    |> should equal true

    provider.GetService<IModelPolicy>() :? AllowAllModelPolicy |> should equal true

    provider.GetService<IArtifactQuota>() :? UnlimitedArtifactQuota
    |> should equal true

    provider.GetService<IUsageObserver>() :? NoopUsageObserver |> should equal true

    provider.GetService<IAgentAuditSink>() :? NoopAgentAuditSink
    |> should equal true

    provider.GetService<TimeProvider>() |> should not' (be null)
    provider.GetService<ILlmDelay>() |> should not' (be null)
    provider.GetService<ILlmRandom>() |> should not' (be null)

    // Nothing optional is registered by default: no providers, no stores,
    // no sources, no permission policy.
    isNull (box (provider.GetService<ILlmProvider>())) |> should equal true
    isNull (box (provider.GetService<ISessionStore>())) |> should equal true
    isNull (box (provider.GetService<IWorkspaceRuntime>())) |> should equal true
    isNull (box (provider.GetService<IAgentStore>())) |> should equal true
    isNull (box (provider.GetService<IToolSource>())) |> should equal true
    isNull (box (provider.GetService<IPermissionPolicy>())) |> should equal true

    // The default options are the single-node LegateOptions defaults.
    let options = provider.GetRequiredService<IOptions<LegateOptions>>().Value
    options.Sessions.Capacity |> should equal 4
    options.Validate() |> should equal null

[<Fact>]
let ``No-op observer and audit sink accept deliveries without effects`` () =
    let services = ServiceCollection()
    addLegateFSharp services (fun _ -> ())
    use provider = services.BuildServiceProvider()

    let checkpoint: UsageCheckpoint =
        {
            Tenant = TenantId.Create "acme"
            SessionId = SessionId.Parse "01ARZ3NDEKTSV4RRFFQ69G5FAV"
            TurnId = TurnId.Parse "01ARZ3NDEKTSV4RRFFQ69G5FAV"
            Attempt = 1
            Provider = "stub"
            Model = "stub-model"
            InputTokens = 120L
            OutputTokens = 45L
            IdempotencyKey = "checkpoint-1"
        }

    let observer = provider.GetRequiredService<IUsageObserver>()
    observer.OnCheckpoint(checkpoint)

    let settlement: UsageSettlement =
        {
            Tenant = TenantId.Create "acme"
            SessionId = SessionId.Parse "01ARZ3NDEKTSV4RRFFQ69G5FAV"
            TurnId = TurnId.Parse "01ARZ3NDEKTSV4RRFFQ69G5FAV"
            Attempt = 1
            Provider = "stub"
            Model = "stub-model"
            InputTokens = 120L
            OutputTokens = 45L
            IdempotencyKey = "settlement-1"
        }

    observer.OnSettled(settlement)

    let sink = provider.GetRequiredService<IAgentAuditSink>()

    sink.OnAgentChanged(Unchecked.defaultof<Agent>, CancellationToken.None).GetAwaiter().GetResult()

// ──────────────────────────────────────────────────────────────────────────
// Overrides

[<Fact>]
let ``Host registrations through the sub-builders win over the defaults`` () =
    let admission = StubAdmissionPolicy()
    let observer = StubUsageObserver()
    let model = StubModelPolicy()
    let quota = StubQuota()
    let sink = StubAuditSink()
    let source = StubToolSource()
    let policy = StubPermissionPolicy()
    let runtime = StubWorkspaceRuntime()
    let store = InMemorySessionStore(InMemoryDatabase())
    let llm = StubLlmProvider()

    let services = ServiceCollection()

    addLegateFSharp services (fun builder ->
        builder.Policies.UseAdmissionPolicy(admission)
        builder.Policies.UseUsageObserver(observer)
        builder.Policies.UseModelPolicy(model)
        builder.Storage.UseQuota(quota)
        builder.Storage.UseSessionStore(store)
        builder.Agents.UseAuditSink(sink)
        builder.Tools.AddSource(source)
        builder.Permissions.UsePolicy(policy)
        builder.Workspace.UseRuntime(runtime)
        builder.Llm.AddProvider(llm))

    use provider = services.BuildServiceProvider()

    provider.GetService<ISessionAdmissionPolicy>() |> should equal admission
    provider.GetService<IUsageObserver>() |> should equal observer
    provider.GetService<IModelPolicy>() |> should equal model
    provider.GetService<IArtifactQuota>() |> should equal quota
    provider.GetService<ISessionStore>() |> should equal store
    provider.GetService<IAgentAuditSink>() |> should equal sink
    provider.GetService<IToolSource>() |> should equal source
    provider.GetService<IPermissionPolicy>() |> should equal policy
    provider.GetService<IWorkspaceRuntime>() |> should equal runtime
    provider.GetService<ILlmProvider>() |> should equal llm

[<Fact>]
let ``Host registrations before AddLegate win over the defaults`` () =
    let admission = StubAdmissionPolicy()
    let services = ServiceCollection()
    services.AddSingleton<ISessionAdmissionPolicy>(admission) |> ignore

    addLegateFSharp services (fun _ -> ())
    use provider = services.BuildServiceProvider()

    provider.GetService<ISessionAdmissionPolicy>() |> should equal admission

[<Fact>]
let ``Generic overloads construct container types`` () =
    let services = ServiceCollection()

    // The generic session store builds through the container, so its own
    // database dependency is registered first, like a host would.
    services.AddSingleton<InMemoryDatabase>(InMemoryDatabase()) |> ignore

    addLegateFSharp services (fun builder ->
        builder.Llm.AddProvider<StubLlmProvider>()
        builder.Policies.UseAdmissionPolicy<StubAdmissionPolicy>()
        builder.Storage.UseSessionStore<InMemorySessionStore>())

    use provider = services.BuildServiceProvider()

    provider.GetService<ILlmProvider>() :? StubLlmProvider |> should equal true

    provider.GetService<ISessionAdmissionPolicy>() :? StubAdmissionPolicy
    |> should equal true

    provider.GetService<ISessionStore>() :? InMemorySessionStore
    |> should equal true

// ──────────────────────────────────────────────────────────────────────────
// Startup validation

[<Fact>]
let ``Empty host fails startup with the complete execution diagnostic`` () =
    let services = ServiceCollection()
    addLegateFSharp services (fun _ -> ())
    use provider = services.BuildServiceProvider()

    let ex = Assert.Throws<InvalidOperationException>(fun () -> startHosted provider)

    for dependency in
        [
            "ILlmProvider"
            "ISessionStore"
            "ISessionSettlementStore"
            "ISessionEventStore"
            "IWorkspaceRuntime"
        ] do
        ex.Message.Contains(dependency) |> should equal true

[<Fact>]
let ``Partial host fails startup naming only what is missing`` () =
    let services = ServiceCollection()

    addLegateFSharp services (fun builder -> builder.Llm.AddProvider(StubLlmProvider()))

    use provider = services.BuildServiceProvider()

    let ex = Assert.Throws<InvalidOperationException>(fun () -> startHosted provider)

    ex.Message.Contains("ILlmProvider") |> should equal false
    ex.Message.Contains("ISessionStore") |> should equal true
    ex.Message.Contains("IWorkspaceRuntime") |> should equal true

/// Registers everything a host needs except the LLM provider.
let private registerAllButProvider (builder: LegateBuilder) : unit =
    let database = InMemoryDatabase()
    builder.Storage.UseSessionStore(InMemorySessionStore(database))

    builder.Services.AddSingleton<ISessionEventStore>(InMemorySessionEventStore(database))
    |> ignore

    builder.Workspace.UseRuntime(StubWorkspaceRuntime())

/// Starts a host that registers no chat client and returns the failure.
let private startupFailure (configure: LegateBuilder -> unit) : string =
    let services = ServiceCollection()

    addLegateFSharp services (fun builder ->
        registerAllButProvider builder
        configure builder)

    use provider = services.BuildServiceProvider()

    Assert.Throws<InvalidOperationException>(fun () -> startHosted provider).Message

[<Fact>]
let ``Startup shows why a provider's settings are invalid`` () =
    startupFailure (fun builder ->
        builder.Llm.AddProvider("Acme", fun _ -> raise (InvalidOperationException "Acme needs a region.")))
    |> should equal "Acme needs a region."

[<Fact>]
let ``Startup names the key a provider is missing`` () =
    startupFailure (fun builder -> builder.Llm.AddOpenAI())
    |> should equal "No API key is configured for provider 'openai': set Legate:Llm:Providers:OpenAI:ApiKey."

[<Fact>]
let ``Startup hides what an unknown provider error says`` () =
    let message =
        startupFailure (fun builder ->
            builder.Llm.AddProvider(
                { new ILlmProvider with
                    member _.Id = "acme"
                    member _.DefaultModel = "large"
                    member _.Capabilities = Unchecked.defaultof<LlmCapabilities>
                    member _.CreateChatClient(_, _) = failwith "secret-value"
                }
            ))

    message.Contains("secret-value") |> should equal false
    message.Contains("'acme'") |> should equal true

[<Fact>]
let ``Startup asks for a default model when several providers are registered`` () =
    let message =
        startupFailure (fun builder ->
            builder.Llm.AddOpenAI(fun options -> options.ApiKey <- "canned-key")
            builder.Llm.AddOllamaCloud(fun options -> options.ApiKey <- "canned-key"))

    message.Contains("Legate:Llm:DefaultModel") |> should equal true

[<Fact>]
let ``The default model comes from the application configuration without UseConfiguration`` () =
    let services = ServiceCollection()

    let configuration =
        ConfigurationBuilder()
            .AddInMemoryCollection(
                [|
                    KeyValuePair("Legate:Llm:DefaultModel", "ollamacloud/large")
                |]
            )
            .Build()

    services.AddSingleton<IConfiguration>(configuration) |> ignore

    addLegateFSharp services (fun builder ->
        registerAllButProvider builder
        builder.Llm.AddOpenAI(fun options -> options.ApiKey <- "canned-key")
        builder.Llm.AddOllamaCloud(fun options -> options.ApiKey <- "canned-key"))

    use provider = services.BuildServiceProvider()

    startHosted provider

    provider.GetRequiredService<IOptions<LegateOptions>>().Value.Llm.DefaultModel
    |> should equal "ollamacloud/large"

[<Fact>]
let ``Complete host passes startup`` () =
    let services = ServiceCollection()
    addLegateFSharp services registerRequired
    use provider = services.BuildServiceProvider()

    startHosted provider

// ──────────────────────────────────────────────────────────────────────────
// Configuration

[<Fact>]
let ``UseConfiguration binds the Legate section with durations and enums`` () =
    let section =
        buildSection
            [
                "Legate:Sessions:Capacity", "8"
                "Legate:Sessions:LeaseDuration", "30s"
                "Legate:Sessions:LeaseRenewalInterval", "5s"
                "Legate:Turns:DefaultDelivery", "Inject"
                "Legate:Llm:DefaultModel", "anthropic/claude-sonnet"
            ]

    let services = ServiceCollection()

    addLegateFSharp services (fun builder ->
        registerRequired builder
        builder.UseConfiguration(section))

    use provider = services.BuildServiceProvider()
    let options = provider.GetRequiredService<IOptions<LegateOptions>>().Value

    options.Sessions.Capacity |> should equal 8
    options.Sessions.LeaseDuration |> should equal (TimeSpan.FromSeconds 30.0)
    options.Sessions.LeaseRenewalInterval |> should equal (TimeSpan.FromSeconds 5.0)
    options.Turns.DefaultDelivery |> should equal DeliveryMode.Inject
    options.Llm.DefaultModel |> should equal "anthropic/claude-sonnet"
    options.Validate() |> should equal null

[<Fact>]
let ``UseConfiguration rejects unknown values at registration`` () =
    let section =
        buildSection
            [
                "Legate:Turns:DefaultDelivery", "Teleport"
            ]

    let services = ServiceCollection()

    let register () =
        addLegateFSharp services (fun builder -> builder.UseConfiguration(section))

    let ex = Assert.Throws<InvalidOperationException>(register)
    ex.Message.Contains("DefaultDelivery") |> should equal true

// ──────────────────────────────────────────────────────────────────────────
// Single tools

let private namedTool (name: string) : AITool =
    AIFunctionFactory.Create(Func<string>(fun () -> name), name)

[<Fact>]
let ``Tools Add serves one tool to every session`` () : Task =
    task {
        let services = ServiceCollection()

        addLegateFSharp services (fun builder ->
            builder.Tools.Add(namedTool "first")
            builder.Tools.Add(namedTool "second"))

        use provider = services.BuildServiceProvider()

        let context: ToolSourceContext =
            {
                Tenant = TenantId.Create "acme"
                AgentId = AgentId.New()
                SessionId = SessionId.New()
            }

        let names = ResizeArray<string>()

        for source in provider.GetServices<IToolSource>() do
            let! tools = source.GetTools(context, CancellationToken.None)
            names.AddRange(tools |> Seq.map _.Name)

        List.ofSeq names |> should equal [ "first"; "second" ]
    }

[<Fact>]
let ``Tools Add rejects a name that is taken or malformed`` () =
    let builder = LegateBuilder(ServiceCollection())
    builder.Tools.Add(namedTool "find_order")

    let taken =
        Assert.Throws<ArgumentException>(fun () -> builder.Tools.Add(namedTool "find_order"))

    taken.Message.Contains("find_order") |> should equal true

    Assert.Throws<ArgumentException>(fun () -> builder.Tools.Add(namedTool "find order"))
    |> ignore

// ──────────────────────────────────────────────────────────────────────────
// Call styles

[<Fact>]
let ``C# Action style registers through the same builder`` () =
    let section = buildSection [ "Legate:Sessions:Capacity", "8" ]
    let llm = StubLlmProvider()
    let services = ServiceCollection()

    LegateServiceCollectionExtensions.AddLegate(
        services,
        Action<LegateBuilder>(fun builder ->
            registerRequired builder
            builder.Llm.AddProvider(llm)
            builder.UseConfiguration(section))
    )

    use provider = services.BuildServiceProvider()
    provider.GetService<ILlmProvider>() |> should equal llm

    let options = provider.GetRequiredService<IOptions<LegateOptions>>().Value
    options.Sessions.Capacity |> should equal 8

    startHosted provider

// ──────────────────────────────────────────────────────────────────────────
// Cluster bootstrap (issue 138)

/// A bootstrap hook that contributes no HOCON and starts nothing: the
/// builder tests only assert registration, never cluster formation.
type StubClusterBootstrap() =

    interface IClusterBootstrap with
        member _.BuildHocon() = ""
        member _.StartAsync(_system: obj, _cancellationToken: CancellationToken) = Task.CompletedTask

[<Fact>]
let ``Cluster UseBootstrap registers the hook instance`` () =
    let hook = StubClusterBootstrap()
    let services = ServiceCollection()

    addLegateFSharp services (fun builder -> builder.Cluster.UseBootstrap(hook :> IClusterBootstrap))

    use provider = services.BuildServiceProvider()
    provider.GetService<IClusterBootstrap>() |> should equal hook

    // No hook by default: Kubernetes keeps the singleton self-join.
    let plain = ServiceCollection()
    addLegateFSharp plain (fun _ -> ())
    use plainProvider = plain.BuildServiceProvider()

    isNull (box (plainProvider.GetService<IClusterBootstrap>()))
    |> should equal true

[<Fact>]
let ``Cluster UseBootstrap generic registers the hook type`` () =
    let services = ServiceCollection()

    addLegateFSharp services (fun builder -> builder.Cluster.UseBootstrap<StubClusterBootstrap>())

    use provider = services.BuildServiceProvider()

    provider.GetService<IClusterBootstrap>() :? StubClusterBootstrap
    |> should equal true

[<Fact>]
let ``Cluster UseKubernetes registers the bootstrap hook with shaped options`` () =
    let services = ServiceCollection()

    addLegateFSharp services (fun builder ->
        builder.Cluster.UseKubernetes(Action<KubernetesOptions>(fun options -> options.RequiredContactPoints <- 3)))

    use provider = services.BuildServiceProvider()

    provider.GetService<IClusterBootstrap>() |> should not' (be null)

    let options = provider.GetRequiredService<IOptions<KubernetesOptions>>().Value
    options.RequiredContactPoints |> should equal 3
    options.Validate() |> should equal null

[<Fact>]
let ``Cluster UseKubernetes fails fast on invalid options`` () =
    let services = ServiceCollection()

    let register () =
        addLegateFSharp services (fun builder ->
            builder.Cluster.UseKubernetes(Action<KubernetesOptions>(fun options -> options.ManagementPort <- 0)))

    let ex = Assert.Throws<InvalidOperationException>(register)
    ex.Message.Contains("ManagementPort") |> should equal true

// ──────────────────────────────────────────────────────────────────────────
// Completion destinations (issue 378)

/// A completion sink carrying an identity: resolution returns the exact
/// registered instance.
type StubCompletionSink() =

    interface ISessionCompletionSink with
        member _.NotifyAsync(_completion: SessionCompletion, _cancellationToken: CancellationToken) = Task.CompletedTask

/// A completion sink recording disposal: DI owns the factory lifetime.
type DisposableCompletionSink() =
    let mutable disposed = 0

    interface ISessionCompletionSink with
        member _.NotifyAsync(_completion: SessionCompletion, _cancellationToken: CancellationToken) = Task.CompletedTask

    interface IDisposable with
        member _.Dispose() = disposed <- disposed + 1

    /// How many times the container disposed the sink.
    member _.Disposed = disposed

[<Fact>]
let ``AddCompletionDestination resolves exact tenant destinations with no fallback`` () =
    let tenantA = TenantId.Create "tenant-a"
    let tenantB = TenantId.Create "tenant-b"
    let sinkA = StubCompletionSink() :> ISessionCompletionSink
    let sinkB = StubCompletionSink() :> ISessionCompletionSink
    let services = ServiceCollection()

    addLegateFSharp services (fun builder ->
        builder.AddCompletionDestination(
            tenantA,
            "webhook",
            Func<IServiceProvider, ISessionCompletionSink>(fun _ -> sinkA)
        )

        builder.AddCompletionDestination(
            tenantB,
            "webhook",
            Func<IServiceProvider, ISessionCompletionSink>(fun _ -> sinkB)
        ))

    use provider = services.BuildServiceProvider()
    let routes = provider.GetRequiredService<CompletionDestinations>()

    routes.Resolve(tenantA, Nullable(), "webhook") |> should equal sinkA
    routes.Resolve(tenantB, Nullable(), "webhook") |> should equal sinkB

    // Same id in another tenant is a different route: no global fallback.
    let unknownTenant =
        Assert.Throws<CompletionRoutingException>(fun () ->
            routes.Resolve(TenantId.Create "tenant-c", Nullable(), "webhook") |> ignore)

    Assert.Equal(CompletionRoutingReason.Unknown, unknownTenant.Reason)

    let unknownId =
        Assert.Throws<CompletionRoutingException>(fun () -> routes.Resolve(tenantA, Nullable(), "other") |> ignore)

    Assert.Equal(CompletionRoutingReason.Unknown, unknownId.Reason)

[<Fact>]
let ``AddCompletionDestination rejects invalid duplicate and null registrations`` () =
    let tenant = TenantId.Create "acme"

    for invalid in
        [
            Unchecked.defaultof<string>
            ""
            " "
            " leading"
            "-leading"
            "https://receiver.example/hook"
        ] do
        let services = ServiceCollection()

        let register () =
            addLegateFSharp services (fun builder ->
                builder.AddCompletionDestination(
                    tenant,
                    invalid,
                    Func<IServiceProvider, ISessionCompletionSink>(fun _ -> StubCompletionSink())
                ))

        let refused = Assert.Throws<CompletionRoutingException>(register)
        Assert.Equal(CompletionRoutingReason.Invalid, refused.Reason)

    let duplicate = ServiceCollection()

    addLegateFSharp duplicate (fun builder ->
        builder.AddCompletionDestination(
            tenant,
            "webhook",
            Func<IServiceProvider, ISessionCompletionSink>(fun _ -> StubCompletionSink())
        )

        (fun () ->
            builder.AddCompletionDestination(
                tenant,
                "webhook",
                Func<IServiceProvider, ISessionCompletionSink>(fun _ -> StubCompletionSink())
            ))
        |> should throw typeof<ArgumentException>)

    let missingFactory = ServiceCollection()

    (fun () ->
        addLegateFSharp missingFactory (fun builder ->
            builder.AddCompletionDestination(
                tenant,
                "webhook",
                Unchecked.defaultof<Func<IServiceProvider, ISessionCompletionSink>>
            )))
    |> should throw typeof<ArgumentNullException>

[<Fact>]
let ``Throwing and null factories read as unavailable routing`` () =
    let tenant = TenantId.Create "acme"
    let services = ServiceCollection()

    addLegateFSharp services (fun builder ->
        builder.AddCompletionDestination(
            tenant,
            "throwing",
            Func<IServiceProvider, ISessionCompletionSink>(fun _ -> failwith "boom")
        )

        builder.AddCompletionDestination(
            tenant,
            "nulling",
            Func<IServiceProvider, ISessionCompletionSink>(fun _ -> Unchecked.defaultof<ISessionCompletionSink>)
        ))

    use provider = services.BuildServiceProvider()
    let routes = provider.GetRequiredService<CompletionDestinations>()

    for destinationId in [ "throwing"; "nulling" ] do
        let unavailable =
            Assert.Throws<CompletionRoutingException>(fun () ->
                routes.Resolve(tenant, Nullable(), destinationId) |> ignore)

        Assert.Equal(CompletionRoutingReason.Unavailable, unavailable.Reason)

[<Fact>]
let ``DI disposes factory sinks once`` () =
    let tenant = TenantId.Create "acme"
    let sink = new DisposableCompletionSink()
    let services = ServiceCollection()

    addLegateFSharp services (fun builder ->
        builder.AddCompletionDestination(
            tenant,
            "webhook",
            Func<IServiceProvider, ISessionCompletionSink>(fun _ -> sink :> ISessionCompletionSink)
        ))

    let provider = services.BuildServiceProvider()
    let routes = provider.GetRequiredService<CompletionDestinations>()

    routes.Resolve(tenant, Nullable(), "webhook")
    |> should equal (sink :> ISessionCompletionSink)

    provider.Dispose()
    sink.Disposed |> should equal 1
