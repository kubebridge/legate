// SPDX-License-Identifier: Apache-2.0
namespace Legate

open System
open System.Runtime.CompilerServices
open Legate.Agents
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.DependencyInjection.Extensions

// Minimal service registration for hosts that build their own container.
// Future hosting work extends this method; it does not re-register, so hosts
// that call it twice keep their own overrides.

// ──────────────────────────────────────────────────────────────────────────
// Overloads

/// Entry points for the Legate builder: <c>services.AddLegate()</c> and
/// <c>services.AddLegate(builder =&gt; ...)</c>, or
/// <c>services.AddLegate(fun builder -&gt; ...)</c> in F#.
/// Defaults (allow-all admission and model policy, unlimited artifact quota,
/// no-op usage observer and audit sink, system clock, delay, and random)
/// apply with <c>TryAdd</c> after the host configuration runs, so host
/// registrations always win. Missing required registrations (no provider, no
/// session store, no workspace runtime) fail at host start with one message
/// listing everything missing. Registers the local and cluster actor
/// system hosted services (only the mode-matching one starts: Local owns
/// the in-process router, StaticSeeds and Kubernetes own the session
/// shard region) and the session client facade. A host that registers no
/// IChatClient gets one made from its providers: the default model for agents
/// that name none, and the agent's own model otherwise.
[<Sealed; AbstractClass; Extension>]
type LegateServiceCollectionExtensions =

    /// Adds a trusted, immutable tenant execution binding to this node.
    /// The callback returns an existing host-owned provider, never a request scope.
    /// <param name="services">The node's service collection.</param>
    /// <param name="binding">A descriptor retained by the host to access its bound client.</param>
    [<Extension>]
    static member AddLegateSessionBinding(services: IServiceCollection, binding: SessionHostBinding) : unit =
        ArgumentNullException.ThrowIfNull(services)
        ArgumentNullException.ThrowIfNull(binding)
        services.AddSingleton(binding) |> ignore

    /// Registers the Legate runtime in <paramref name="services" /> with the
    /// seams and defaults only.
    /// <param name="services">The container to add Legate services to.</param>
    [<Extension>]
    static member AddLegate(services: IServiceCollection) : unit =
        LegateServiceCollectionExtensions.AddLegate(services, Action<LegateBuilder>(ignore))

    /// Registers the Legate runtime in <paramref name="services" /> and
    /// applies the host's builder configuration: sub-builders for providers,
    /// storage, workspaces, tools, policies, agents, and permissions, plus
    /// <c>UseConfiguration</c> for the <c>Legate</c> section.
    /// <param name="services">The container to add Legate services to.</param>
    /// <param name="configure">The host configuration over the Legate builder.</param>
    [<Extension>]
    static member AddLegate(services: IServiceCollection, configure: Action<LegateBuilder>) : unit =
        ArgumentNullException.ThrowIfNull(services)
        ArgumentNullException.ThrowIfNull(configure)

        services.TryAddSingleton(TimeProvider.System) |> ignore
        services.TryAddSingleton<ILlmDelay, SystemLlmDelay>() |> ignore
        services.TryAddSingleton<ILlmRandom, SystemLlmRandom>() |> ignore

        let builder = LegateBuilder(services)
        configure.Invoke(builder)
        FileAgentStoreRegistration.compose builder.Agents

        LegateDefaultRegistration.register services
        services.TryAddSingleton<CompletionDestinations>() |> ignore

        services.TryAddSingleton<ISessionHostContexts, SessionHostContextRegistry>()
        |> ignore

        services.TryAddSingleton<ISessionClientFactory, SessionClientFactory>()
        |> ignore

        LegateStartupChecks.register services
        CompletionEraRegistration.register services
        SessionArtifactRegistration.register services
        LocalActorSystemRegistration.register services
        ClusterActorSystemRegistration.register services
        ClusterHealthRegistration.register services
        LlmCoordinationHealthRegistration.register services
        SessionClientRegistration.register services
        CompletionRedriverRegistration.register services
        JournalArchiveRegistration.register services
        SessionExpiryRegistration.register services
        DispatcherRegistration.register services
        ScheduleEvaluatorRegistration.register services
