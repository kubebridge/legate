// SPDX-License-Identifier: Apache-2.0
namespace Legate

open System
open System.Collections.Generic
open System.Threading.Tasks
open Microsoft.Extensions.AI
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.DependencyInjection.Extensions
open Microsoft.Extensions.Logging

// Microsoft-style builder for services.AddLegate(configure). The builder and
// its seven sub-builders live in Legate; only the registered interfaces live
// in Legate.Abstractions. Registration methods return nothing, so F# hosts
// never pipe into ignore; Use* replaces any previous registration for that contract while
// Add* appends (providers and tool sources are multi-registration).
// Generic overloads register through ServiceDescriptor with typeof so the
// container constructs the type; instance overloads register the value.

// ──────────────────────────────────────────────────────────────────────────
// Configuration source

/// The <c>Legate</c> section the host passed to UseConfiguration. Internal.
type internal ConfiguredSection(section: IConfigurationSection) =

    member _.Section = section

    /// The <c>Legate</c> section in use: the one from UseConfiguration, else
    /// the one in the application's configuration, else an empty one.
    /// <param name="provider">The container to read from.</param>
    static member Resolve(provider: IServiceProvider) : IConfigurationSection =
        match provider.GetService<ConfiguredSection>() with
        | null ->
            let configuration =
                match provider.GetService<IConfiguration>() with
                | null -> ConfigurationBuilder().Build() :> IConfiguration
                | application -> application

            configuration.GetSection "Legate"
        | configured -> configured.Section

// ──────────────────────────────────────────────────────────────────────────
// Llm

/// Configures the LLM providers the coordinator resolves models through.
/// At least one provider is required: startup fails listing it when none is
/// registered.
[<Sealed>]
type LlmBuilder internal (services: IServiceCollection) =
    do ArgumentNullException.ThrowIfNull(services)

    /// Registers one LLM provider instance.
    /// <param name="provider">The provider to serve its provider id.</param>
    member _.AddProvider(provider: ILlmProvider) : unit =
        ArgumentNullException.ThrowIfNull(provider)
        services.AddSingleton<ILlmProvider>(provider) |> ignore

    /// Registers an LLM provider type for container construction.
    /// <typeparam name="T">The provider type to construct per container.</typeparam>
    member _.AddProvider<'T when 'T :> ILlmProvider>() : unit =
        services.Add(ServiceDescriptor(typeof<ILlmProvider>, typeof<'T>, ServiceLifetime.Singleton))
        |> ignore

    /// Registers an LLM provider that is built from its own settings,
    /// <c>Legate:Llm:Providers:&lt;name&gt;</c>, when the host starts. They
    /// come from the section given to
    /// <see cref="M:Legate.LegateBuilder.UseConfiguration(Microsoft.Extensions.Configuration.IConfigurationSection)" />,
    /// or from the application's configuration when the host gave none.
    /// Provider packages build on this.
    /// <param name="name">The name of the settings section, for example <c>OpenAI</c>.</param>
    /// <param name="create">Builds the provider. The section is empty when nothing is configured. Throw an <see cref="T:System.InvalidOperationException" /> for invalid settings: startup fails with its message, so leave secrets out of it.</param>
    member _.AddProvider(name: string, create: Func<IConfigurationSection, ILlmProvider>) : unit =
        ArgumentException.ThrowIfNullOrWhiteSpace(name)
        ArgumentNullException.ThrowIfNull(create)

        let build (provider: IServiceProvider) : ILlmProvider =
            let section =
                (ConfiguredSection.Resolve provider).GetSection("Llm:Providers").GetSection(name)

            let built =
                try
                    create.Invoke section
                with :? InvalidOperationException as error ->
                    raise (ExecutionSetupException error.Message)

            if isNull (box built) then
                raise (ExecutionSetupException $"The '{name}' provider registration returned no provider.")

            built

        services.AddSingleton<ILlmProvider>(Func<IServiceProvider, ILlmProvider>(build))
        |> ignore

// ──────────────────────────────────────────────────────────────────────────
// Storage

/// Configures session storage and the artifact quota. A session store is
/// required: startup fails listing it when none is registered.
[<Sealed>]
type StorageBuilder internal (services: IServiceCollection) =
    do ArgumentNullException.ThrowIfNull(services)

    /// Registers the session store, replacing any previous one.
    /// <param name="store">The session store to persist sessions with.</param>
    member _.UseSessionStore(store: ISessionStore) : unit =
        ArgumentNullException.ThrowIfNull(store)
        services.Replace(ServiceDescriptor.Singleton<ISessionStore>(store)) |> ignore

    /// Registers a session store type for container construction, replacing
    /// any previous one.
    /// <typeparam name="T">The session store type to construct per container.</typeparam>
    member _.UseSessionStore<'T when 'T :> ISessionStore>() : unit =
        services.Replace(ServiceDescriptor(typeof<ISessionStore>, typeof<'T>, ServiceLifetime.Singleton))
        |> ignore

    /// Registers the artifact quota, replacing the unlimited default.
    /// <param name="quota">The quota to bound artifact storage with.</param>
    member _.UseQuota(quota: IArtifactQuota) : unit =
        ArgumentNullException.ThrowIfNull(quota)
        services.Replace(ServiceDescriptor.Singleton<IArtifactQuota>(quota)) |> ignore

    /// Registers an artifact quota type for container construction,
    /// replacing the unlimited default.
    /// <typeparam name="T">The quota type to construct per container.</typeparam>
    member _.UseQuota<'T when 'T :> IArtifactQuota>() : unit =
        services.Replace(ServiceDescriptor(typeof<IArtifactQuota>, typeof<'T>, ServiceLifetime.Singleton))
        |> ignore

// ──────────────────────────────────────────────────────────────────────────
// Workspace

/// Configures the workspace runtime sessions bind workspaces through. A
/// runtime is required: startup fails listing it when none is registered.
/// There is no implicit fallback: a runtime that cannot bind throws.
[<Sealed>]
type WorkspaceBuilder internal (services: IServiceCollection) =
    do ArgumentNullException.ThrowIfNull(services)

    /// Registers the workspace runtime, replacing any previous one.
    /// <param name="runtime">The runtime to bind session workspaces with.</param>
    member _.UseRuntime(runtime: IWorkspaceRuntime) : unit =
        ArgumentNullException.ThrowIfNull(runtime)

        services.Replace(ServiceDescriptor.Singleton<IWorkspaceRuntime>(runtime))
        |> ignore

    /// Registers a workspace runtime type for container construction,
    /// replacing any previous one.
    /// <typeparam name="T">The runtime type to construct per container.</typeparam>
    member _.UseRuntime<'T when 'T :> IWorkspaceRuntime>() : unit =
        services.Replace(ServiceDescriptor(typeof<IWorkspaceRuntime>, typeof<'T>, ServiceLifetime.Singleton))
        |> ignore

// ──────────────────────────────────────────────────────────────────────────
// Tools

/// The source behind ToolsBuilder.Add: one tool for every session. Internal.
type internal SingleToolSource(tool: AITool) =

    member _.Tool = tool

    interface IToolSource with
        member _.GetTools(_, cancellationToken) =
            cancellationToken.ThrowIfCancellationRequested()
            Task.FromResult([| tool |] :> IReadOnlyList<AITool>)

/// Configures the tools sessions offer to the model. Tools are optional: a
/// session with none simply offers no tools.
[<Sealed>]
type ToolsBuilder internal (services: IServiceCollection) =
    do ArgumentNullException.ThrowIfNull(services)

    /// The container the builder registers into.
    member _.Services: IServiceCollection = services

    /// Registers one tool for every session. Use a source instead for tools
    /// that depend on the tenant, the agent or the session.
    /// <param name="tool">The tool, for example from <c>AIFunctionFactory.Create</c>.</param>
    /// <exception cref="T:System.ArgumentException">The name breaks the rule in <see cref="P:Legate.ToolNameRules.Pattern" />, or a tool with this name was already added.</exception>
    member _.Add(tool: AITool) : unit =
        ArgumentNullException.ThrowIfNull(tool)
        ToolNameRules.Validate tool.Name |> ignore

        let isTaken =
            services
            |> Seq.exists (fun descriptor ->
                not descriptor.IsKeyedService
                && match descriptor.ImplementationInstance with
                   | :? SingleToolSource as added -> added.Tool.Name = tool.Name
                   | _ -> false)

        if isTaken then
            raise (ArgumentException($"A tool named '{tool.Name}' was already added.", nameof tool))

        services.AddSingleton<IToolSource>(SingleToolSource tool) |> ignore

    /// Registers one tool source instance.
    /// <param name="source">The source contributing tools to sessions.</param>
    member _.AddSource(source: IToolSource) : unit =
        ArgumentNullException.ThrowIfNull(source)
        services.AddSingleton<IToolSource>(source) |> ignore

    /// Registers a tool source type for container construction.
    /// <typeparam name="T">The source type to construct per container.</typeparam>
    member _.AddSource<'T when 'T :> IToolSource>() : unit =
        services.Add(ServiceDescriptor(typeof<IToolSource>, typeof<'T>, ServiceLifetime.Singleton))
        |> ignore

    /// Registers the agent custom HTTP tool source: per session it builds
    /// one signed function per enabled custom tool, losing name collisions
    /// to built-ins so built-ins keep first claim. Uses system DNS, the
    /// default SSRF posture (reserved addresses denied), the 30 s call
    /// bound, and the container's logger.
    /// <param name="toolStore">The store listing the agent's enabled custom tools. Must not be null.</param>
    member this.AddCustomTools(toolStore: IAgentCustomToolStore) : unit =
        ArgumentNullException.ThrowIfNull(toolStore)
        this.AddCustomTools(toolStore, null, null)

    /// Registers the agent custom HTTP tool source with explicit
    /// networking posture: per session it builds one signed function per
    /// enabled custom tool, losing name collisions to built-ins so
    /// built-ins keep first claim. Uses the 30 s call bound and the
    /// container's logger.
    /// <param name="toolStore">The store listing the agent's enabled custom tools. Must not be null.</param>
    /// <param name="resolver">The address resolver the call-time SSRF guard resolves through, or null for system DNS.</param>
    /// <param name="options">The host-level SSRF allow/deny lists, or null for deny-reserved only.</param>
    member _.AddCustomTools
        (toolStore: IAgentCustomToolStore, resolver: IHostAddressResolver | null, options: SsrfGuardOptions | null)
        : unit =
        ArgumentNullException.ThrowIfNull(toolStore)

        let build (provider: IServiceProvider) : IToolSource =
            let effectiveResolver =
                match Option.ofObj resolver with
                | Some live -> live
                | None -> SystemHostAddressResolver() :> IHostAddressResolver

            let effectiveOptions =
                match Option.ofObj options with
                | Some live -> live
                | None -> SsrfGuardOptions()

            let logger = provider.GetService<ILogger<CustomToolSource>>()

            CustomToolSource(
                toolStore,
                effectiveResolver,
                effectiveOptions,
                null,
                CustomToolFunction.DefaultTimeout,
                logger
            )
            :> IToolSource

        services.AddSingleton<IToolSource>(Func<IServiceProvider, IToolSource>(build))
        |> ignore

// ──────────────────────────────────────────────────────────────────────────
// Policies

/// Configures the admission, usage, and model policies. Each carries a
/// builder default (allow-all admission, no-op usage observer, allow-all
/// model policy) that a host registration replaces.
[<Sealed>]
type PoliciesBuilder internal (services: IServiceCollection) =
    do ArgumentNullException.ThrowIfNull(services)

    /// Registers the session admission policy, replacing the allow-all
    /// default. The runtime does not call it yet.
    /// <param name="policy">The policy gating session opens and prompts.</param>
    member _.UseAdmissionPolicy(policy: ISessionAdmissionPolicy) : unit =
        ArgumentNullException.ThrowIfNull(policy)

        services.Replace(ServiceDescriptor.Singleton<ISessionAdmissionPolicy>(policy))
        |> ignore

    /// Registers a session admission policy type for container
    /// construction, replacing the allow-all default. The runtime does not
    /// call it yet.
    /// <typeparam name="T">The policy type to construct per container.</typeparam>
    member _.UseAdmissionPolicy<'T when 'T :> ISessionAdmissionPolicy>() : unit =
        services.Replace(ServiceDescriptor(typeof<ISessionAdmissionPolicy>, typeof<'T>, ServiceLifetime.Singleton))
        |> ignore

    /// Registers the usage observer, replacing the no-op default.
    /// <param name="observer">The observer receiving usage checkpoints and settlements.</param>
    member _.UseUsageObserver(observer: IUsageObserver) : unit =
        ArgumentNullException.ThrowIfNull(observer)

        services.Replace(ServiceDescriptor.Singleton<IUsageObserver>(observer))
        |> ignore

    /// Registers a usage observer type for container construction,
    /// replacing the no-op default.
    /// <typeparam name="T">The observer type to construct per container.</typeparam>
    member _.UseUsageObserver<'T when 'T :> IUsageObserver>() : unit =
        services.Replace(ServiceDescriptor(typeof<IUsageObserver>, typeof<'T>, ServiceLifetime.Singleton))
        |> ignore

    /// Registers the model policy, replacing the allow-all default.
    /// <param name="policy">The policy authorising tenant-provider-model calls.</param>
    member _.UseModelPolicy(policy: IModelPolicy) : unit =
        ArgumentNullException.ThrowIfNull(policy)
        services.Replace(ServiceDescriptor.Singleton<IModelPolicy>(policy)) |> ignore

    /// Registers a model policy type for container construction, replacing
    /// the allow-all default.
    /// <typeparam name="T">The policy type to construct per container.</typeparam>
    member _.UseModelPolicy<'T when 'T :> IModelPolicy>() : unit =
        services.Replace(ServiceDescriptor(typeof<IModelPolicy>, typeof<'T>, ServiceLifetime.Singleton))
        |> ignore

// ──────────────────────────────────────────────────────────────────────────
// Agents

/// What a host sets on an agent it registers in code with
/// <see cref="M:Legate.AgentsBuilder.Add(System.String,System.Action{Legate.AgentOptions})" />,
/// or changes on one it loads with
/// <see cref="M:Legate.AgentsBuilder.AddFromBundle(System.String,System.Action{Legate.AgentOptions})" />.
/// The name comes from that call or from the bundle, and the agent belongs to
/// <see cref="F:Legate.TenantId.Default" />.
[<Sealed>]
type AgentOptions() =

    /// The agent's durable identifier, which stored sessions refer to. It
    /// defaults to one that comes from the agent's name, so it stays the same
    /// after a restart and changes when you rename the agent. Set it to
    /// rename an agent that already has sessions.
    member val Id: AgentId = AgentId.New() with get, set

    /// What the agent is for, or null. An agent with a description can be
    /// called by other agents.
    member val Description: string | null = null with get, set

    /// The model the agent runs on. Leave it out for the default model. The
    /// provider it names must be registered. It has no effect when the host
    /// registers its own IChatClient, because every turn then goes through
    /// that client.
    member val Model: ModelReference = Agents.AgentFileParser.defaultModel with get, set

    /// The agent's instructions, which the model gets as its system prompt.
    member val SystemPrompt: string = "" with get, set

    /// The environment variables the agent's workspace sets, or null.
    member val EnvironmentVariables: IReadOnlyDictionary<string, string> | null = null with get, set

    /// The permission defaults the agent's sessions start with, or null for
    /// the runtime default.
    member val PermissionDefaults: PermissionDefaults | null = null with get, set

    /// Which built-ins and tool sources apply to the agent, or null for the
    /// runtime default.
    member val ToolSelection: ToolSelection | null = null with get, set

    /// An opaque reference the host uses to locate the agent's package
    /// contents, or null.
    member val PackageReference: string | null = null with get, set

    /// Whether the runtime starts turns for the agent. Defaults to true.
    member val Enabled: bool = true with get, set

    /// The agent's schedule, or null when it runs on demand only.
    member val Schedule: AgentSchedule | null = null with get, set

    /// Writes these settings over an agent.
    member internal this.ApplyTo(agent: Agent) : Agent =
        { agent with
            Id = this.Id
            Description = this.Description
            Model = this.Model
            SystemPrompt = this.SystemPrompt
            EnvironmentVariables = this.EnvironmentVariables
            PermissionDefaults = this.PermissionDefaults
            ToolSelection = this.ToolSelection
            PackageReference = this.PackageReference
            Enabled = this.Enabled
            Schedule = this.Schedule
        }

    /// Reads the settings of an agent, so that a host can change some of them.
    static member internal From(agent: Agent) : AgentOptions =
        AgentOptions(
            Id = agent.Id,
            Description = agent.Description,
            Model = agent.Model,
            SystemPrompt = agent.SystemPrompt,
            EnvironmentVariables = agent.EnvironmentVariables,
            PermissionDefaults = agent.PermissionDefaults,
            ToolSelection = agent.ToolSelection,
            PackageReference = agent.PackageReference,
            Enabled = agent.Enabled,
            Schedule = agent.Schedule
        )

/// Configures the agents and the agent audit sink. Neither is required:
/// sessions can run without a managed agent catalog, and the audit sink
/// defaults to a builder-scoped no-op.
///
/// Agents come from three places. When two have the same name, one added with
/// <c>Add</c> wins over one from <c>AddFromBundle</c>, and both win over the
/// store from <c>UseStore</c>. Agents from <c>Add</c> and <c>AddFromBundle</c>
/// belong to <see cref="F:Legate.TenantId.Default" />; other tenants see the
/// store alone.
[<Sealed>]
type AgentsBuilder internal (services: IServiceCollection) =
    do ArgumentNullException.ThrowIfNull(services)

    let codeDefined = ResizeArray<Agent>()
    let mutable hasBundles = false

    /// The container the builder registers into.
    member internal _.Services: IServiceCollection = services

    /// Whether the host added an agent next to the store.
    member internal _.HasFileLayers: bool = hasBundles || codeDefined.Count > 0

    /// The code-defined agent templates, in call order.
    member internal _.FileAgents: IReadOnlyList<Agent> =
        codeDefined :> IReadOnlyList<Agent>

    /// Registers the agent store, replacing any previous one.
    /// <param name="store">The store managing host agents.</param>
    member _.UseStore(store: IAgentStore) : unit =
        ArgumentNullException.ThrowIfNull(store)
        services.Replace(ServiceDescriptor.Singleton<IAgentStore>(store)) |> ignore

    /// Registers an agent store type for container construction, replacing
    /// any previous one.
    /// <typeparam name="T">The store type to construct per container.</typeparam>
    member _.UseStore<'T when 'T :> IAgentStore>() : unit =
        services.Replace(ServiceDescriptor(typeof<IAgentStore>, typeof<'T>, ServiceLifetime.Singleton))
        |> ignore

    /// Loads an agent from its bundle: a folder, or a zip file of that folder,
    /// that holds its <c>AGENTS.md</c>, its skills and its sub-agents. Startup
    /// fails when the bundle is not valid. Later changes to it apply from the
    /// next turn. See the agent bundle specification at
    /// https://legate.kubebridge.com/docs/agent-bundle-spec.html.
    /// <param name="path">The agent's folder or zip file. A relative path starts at the application's content root.</param>
    member this.AddFromBundle(path: string) : unit =
        this.AddFromBundle(path, Action<AgentOptions>(ignore))

    /// Loads an agent from its bundle: a folder, or a zip file of that folder,
    /// that holds its <c>AGENTS.md</c>, its skills and its sub-agents. Changes
    /// the settings that do not belong in the bundle, such as the agent's ID.
    /// Startup fails when the bundle is not valid. Later changes to it apply
    /// from the next turn.
    /// <param name="path">The agent's folder or zip file. A relative path starts at the application's content root.</param>
    /// <param name="configure">Changes the agent's settings. They start with the values from the bundle. It runs each time the bundle is read.</param>
    member _.AddFromBundle(path: string, configure: Action<AgentOptions>) : unit =
        ArgumentException.ThrowIfNullOrWhiteSpace(path)
        ArgumentNullException.ThrowIfNull(configure)

        let apply (agent: Agent) =
            let options = AgentOptions.From agent
            configure.Invoke options
            options.ApplyTo agent

        services.AddSingleton(Agents.AgentBundleRegistration(path, apply)) |> ignore
        hasBundles <- true

    /// Registers a code-defined agent on
    /// <see cref="F:Legate.TenantId.Default" />. It wins over an agent with the
    /// same name from the store or from a bundle.
    /// <param name="name">The agent name keying the entry.</param>
    /// <param name="configure">Sets the agent's properties.</param>
    member _.Add(name: string, configure: Action<AgentOptions>) : unit =
        if isNull (box name) then
            raise (ArgumentNullException(nameof name))

        if String.IsNullOrWhiteSpace name then
            raise (ArgumentException("An agent name must be a non-empty string.", nameof name))

        ArgumentNullException.ThrowIfNull(configure)

        let name = name.Trim()
        let options = AgentOptions(Id = Agents.AgentBundles.agentIdOf name)
        configure.Invoke(options)
        let now = DateTimeOffset.UtcNow

        codeDefined.Add(
            options.ApplyTo
                {
                    Id = options.Id
                    Tenant = TenantId.Default
                    Name = name
                    Description = null
                    Model = options.Model
                    SystemPrompt = ""
                    EnvironmentVariables = null
                    PermissionDefaults = null
                    ToolSelection = null
                    PackageReference = null
                    Enabled = true
                    Schedule = null
                    RowVersion = 0UL
                    CreatedAt = now
                    UpdatedAt = now
                }
        )

    /// Registers the agent audit sink, replacing the no-op default.
    /// <param name="sink">The sink notified when a managed agent changes.</param>
    member _.UseAuditSink(sink: IAgentAuditSink) : unit =
        ArgumentNullException.ThrowIfNull(sink)
        services.Replace(ServiceDescriptor.Singleton<IAgentAuditSink>(sink)) |> ignore

    /// Registers an agent audit sink type for container construction,
    /// replacing the no-op default.
    /// <typeparam name="T">The sink type to construct per container.</typeparam>
    member _.UseAuditSink<'T when 'T :> IAgentAuditSink>() : unit =
        services.Replace(ServiceDescriptor(typeof<IAgentAuditSink>, typeof<'T>, ServiceLifetime.Singleton))
        |> ignore

// ──────────────────────────────────────────────────────────────────────────
// Permissions

/// Configures the permission policy gating tool calls. Without a policy every
/// tool call runs, whatever the permission settings say.
[<Sealed>]
type PermissionsBuilder internal (services: IServiceCollection) =
    do ArgumentNullException.ThrowIfNull(services)

    /// Registers the permission policy, replacing any previous one.
    /// <param name="policy">The policy deciding what happens to tool calls.</param>
    member _.UsePolicy(policy: IPermissionPolicy) : unit =
        ArgumentNullException.ThrowIfNull(policy)

        services.Replace(ServiceDescriptor.Singleton<IPermissionPolicy>(policy))
        |> ignore

    /// Registers a permission policy type for container construction,
    /// replacing any previous one.
    /// <typeparam name="T">The policy type to construct per container.</typeparam>
    member _.UsePolicy<'T when 'T :> IPermissionPolicy>() : unit =
        services.Replace(ServiceDescriptor(typeof<IPermissionPolicy>, typeof<'T>, ServiceLifetime.Singleton))
        |> ignore

// ──────────────────────────────────────────────────────────────────────────
// Cluster

/// Configures how a clustered Legate host forms its Akka cluster.
/// Optional: without a bootstrap hook the Kubernetes start branch keeps
/// today's singleton self-join, and StaticSeeds joins its seed nodes.
/// The Kubernetes bootstrap package registers its hook through here.
[<Sealed>]
type ClusterBuilder internal (services: IServiceCollection) =
    do ArgumentNullException.ThrowIfNull(services)

    /// The container the builder registers into.
    member _.Services: IServiceCollection = services

    /// Registers the cluster bootstrap hook the Kubernetes start branch
    /// consults, replacing any previous one. The hook supplies the
    /// management plus discovery HOCON merged into the node configuration
    /// and starts cluster formation against the running actor system.
    /// <param name="hook">The bootstrap hook forming the cluster through discovery.</param>
    member _.UseBootstrap(hook: IClusterBootstrap) : unit =
        ArgumentNullException.ThrowIfNull(hook)

        services.Replace(ServiceDescriptor.Singleton<IClusterBootstrap>(hook)) |> ignore

    /// Registers a cluster bootstrap hook type for container construction,
    /// replacing any previous one.
    /// <typeparam name="T">The hook type to construct per container.</typeparam>
    member _.UseBootstrap<'T when 'T :> IClusterBootstrap>() : unit =
        services.Replace(ServiceDescriptor(typeof<IClusterBootstrap>, typeof<'T>, ServiceLifetime.Singleton))
        |> ignore

// ──────────────────────────────────────────────────────────────────────────
// Root builder

/// The Microsoft-style builder hosts configure inside
/// <c>services.AddLegate(configure)</c>: eight sub-builders plus
/// <see cref="M:Legate.LegateBuilder.UseConfiguration(Microsoft.Extensions.Configuration.IConfigurationSection)" />.
/// The local actor system registers through AddLegate (Local mode only)
/// with the session client facade: registration, options, and startup
/// validation only.
[<Sealed>]
type LegateBuilder internal (services: IServiceCollection) =
    do ArgumentNullException.ThrowIfNull(services)

    let llm = LlmBuilder(services)
    let storage = StorageBuilder(services)
    let workspace = WorkspaceBuilder(services)
    let tools = ToolsBuilder(services)
    let policies = PoliciesBuilder(services)
    let agents = AgentsBuilder(services)
    let permissions = PermissionsBuilder(services)
    let cluster = ClusterBuilder(services)

    /// The container the builder registers into.
    member _.Services: IServiceCollection = services

    /// Adds a synchronous, read-only startup composition check for every execution graph.
    /// Runs before any context is assembled, with the actual node cluster mode.
    /// Do not construct providers, scopes or resources, rerun binding callbacks, or retain request services.
    /// Successful validation proves wiring only, not backend sharing or durability.
    /// <param name="validate">The check; throw a secret-free configuration error on incompatible wiring.</param>
    member _.AddExecutionValidation(validate: Action<IServiceProvider, ClusterMode>) : unit =
        ArgumentNullException.ThrowIfNull(validate)
        services.AddSingleton(ExecutionValidation(validate)) |> ignore

    /// Registers one exact tenant/destination singleton with DI-owned lifetime.
    /// Participating hosts must preserve the ID's logical receiver; there is no fallback.
    /// <param name="tenant">The authorized tenant.</param>
    /// <param name="destinationId">An ordinal logical ID.</param>
    /// <param name="factory">Creates a new sink from host-only configuration.</param>
    member _.AddCompletionDestination
        (tenant: TenantId, destinationId: string, factory: Func<IServiceProvider, ISessionCompletionSink>)
        : unit =
        TenantId.Create(tenant.ToString()) |> ignore
        CompletionDestinationRules.Validate destinationId
        ArgumentNullException.ThrowIfNull(factory)
        let key = box (tenant, destinationId)

        if
            services
            |> Seq.exists (fun descriptor ->
                descriptor.IsKeyedService
                && descriptor.ServiceType = typeof<ISessionCompletionSink>
                && Object.Equals(descriptor.ServiceKey, key))
        then
            raise (
                ArgumentException(
                    "A completion destination is already registered for this tenant.",
                    nameof destinationId
                )
            )

        services.AddKeyedSingleton<ISessionCompletionSink>(
            key,
            Func<IServiceProvider, obj, ISessionCompletionSink>(fun provider _ ->
                let sink = factory.Invoke provider

                if isNull (box sink) then
                    raise (
                        CompletionRoutingException(
                            Nullable tenant,
                            Nullable(),
                            destinationId,
                            CompletionRoutingReason.Unavailable
                        )
                    )

                sink)
        )
        |> ignore

    /// Configures the LLM providers the coordinator resolves models through.
    member _.Llm: LlmBuilder = llm

    /// Configures session storage and the artifact quota.
    member _.Storage: StorageBuilder = storage

    /// Configures the workspace runtime sessions bind workspaces through.
    member _.Workspace: WorkspaceBuilder = workspace

    /// Configures the tools sessions offer to the model.
    member _.Tools: ToolsBuilder = tools

    /// Configures the admission, usage, and model policies.
    member _.Policies: PoliciesBuilder = policies

    /// Configures the agent store and the agent audit sink.
    member _.Agents: AgentsBuilder = agents

    /// Configures the permission policy gating tool calls.
    member _.Permissions: PermissionsBuilder = permissions

    /// Configures how a clustered host forms its Akka cluster.
    member _.Cluster: ClusterBuilder = cluster

    /// Binds the <c>Legate:Artifacts</c> configuration section onto
    /// <see cref="T:Legate.ArtifactOptions" /> with a snapshot copy, failing
    /// fast on the first violation like the root binder. Durations bind in
    /// the canonical TimeSpan form (for example "7.00:00:00" for 7 days).
    /// <param name="section">The <c>Legate</c> configuration section.</param>
    /// <param name="services">The container receiving the configured options.</param>
    static member private BindArtifacts(section: IConfigurationSection, services: IServiceCollection) : unit =
        ArgumentNullException.ThrowIfNull(section)
        ArgumentNullException.ThrowIfNull(services)

        let probe = ArtifactOptions()
        section.GetSection("Artifacts").Bind(probe)

        match probe.Validate() with
        | null -> ()
        | violation ->
            raise (
                InvalidOperationException(
                    $"Invalid Legate configuration at '%s{section.Path}:Artifacts': %s{violation}"
                )
            )

        services.Configure<ArtifactOptions>(
            Action<ArtifactOptions>(fun target ->
                target.MaxEncodedBytes <- probe.MaxEncodedBytes
                target.MaxDecodedBytes <- probe.MaxDecodedBytes
                target.MaxWidth <- probe.MaxWidth
                target.MaxHeight <- probe.MaxHeight
                target.MaxPixels <- probe.MaxPixels
                target.PreviewThresholdBytes <- probe.PreviewThresholdBytes
                target.PreviewMaxDimension <- probe.PreviewMaxDimension
                target.AllowedImageMediaTypes <- List<string>(probe.AllowedImageMediaTypes)
                target.AllowedVideoMediaTypes <- List<string>(probe.AllowedVideoMediaTypes)
                target.PresignedExpiry <- probe.PresignedExpiry
                target.ReservationReclaimAfter <- probe.ReservationReclaimAfter)
        )
        |> ignore

    /// Binds the <c>Legate</c> configuration section onto
    /// <see cref="T:Legate.LegateOptions" /> with the shared binder
    /// (durations and flat-choice enums parse from raw strings, unknown
    /// values fail binding), replacing the defaults section by section.
    /// <param name="section">The <c>Legate</c> configuration section to bind.</param>
    member _.UseConfiguration(section: IConfigurationSection) : unit =
        ArgumentNullException.ThrowIfNull(section)
        let bound = LegateOptionsBinding.bind section

        services.Replace(ServiceDescriptor.Singleton<ConfiguredSection>(ConfiguredSection section))
        |> ignore

        services.Configure<LegateOptions>(
            Action<LegateOptions>(fun target ->
                target.Sessions <- bound.Sessions
                target.Turns <- bound.Turns
                target.Permissions <- bound.Permissions
                target.Llm <- bound.Llm
                target.Workspace <- bound.Workspace
                target.Completion <- bound.Completion
                target.AskUser <- bound.AskUser
                target.Cluster <- bound.Cluster
                target.Dispatcher <- bound.Dispatcher
                target.Pruning <- bound.Pruning
                target.Schedules <- bound.Schedules)
        )
        |> ignore

        LegateBuilder.BindArtifacts(section, services)
