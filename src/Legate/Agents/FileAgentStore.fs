// SPDX-License-Identifier: Apache-2.0
namespace Legate.Agents

open System
open System.Collections.Generic
open System.IO
open System.Threading
open System.Threading.Tasks
open Legate
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.DependencyInjection.Extensions
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Logging.Abstractions

// The read-only IAgentStore of a host that adds agents from folders or in
// code. Reads merge three layers by name, and later layers win: the store from
// AgentsBuilder.UseStore, the bundles from AgentsBuilder.AddFromBundle, then
// the agents from AgentsBuilder.Add. Bundles and agents from code belong to
// TenantId.Default only, so other tenants see the backing store alone. Every
// write throws ReadOnlyAgentStoreException.

// ──────────────────────────────────────────────────────────────────────────
// The store

/// The store that adds agents from folders and from code to the host's own
/// store. Internal: hosts reach it through
/// <c>AgentsBuilder.AddFromBundle</c> and <c>AgentsBuilder.Add</c>, never
/// by construction.
type internal FileAgentStore
    (backing: IAgentStore | null, bundles: AgentBundleCatalog, codeDefined: IReadOnlyList<Agent>) =

    do
        ArgumentNullException.ThrowIfNull(bundles)
        ArgumentNullException.ThrowIfNull(codeDefined)

    /// Loads the merged agent view for one tenant: backing rows, then
    /// bundles, then code-defined entries, later names winning.
    /// <param name="tenant">The tenant whose agents to load.</param>
    /// <param name="cancellationToken">Token that abandons the load.</param>
    /// <returns>The merged agents sorted by name.</returns>
    let loadMerged (tenant: TenantId) (cancellationToken: CancellationToken) : Task<IReadOnlyList<Agent>> =
        task {
            let merged = Dictionary<string, Agent>(StringComparer.Ordinal)

            let! stored =
                match backing with
                | null -> Task.FromResult(ResizeArray<Agent>() :> IReadOnlyList<Agent>)
                | store -> store.ListAgents(tenant, cancellationToken)

            for agent in stored do
                merged[agent.Name] <- agent

            if tenant.Equals TenantId.Default then
                for bundle in bundles.Read() do
                    merged[bundle.Agent.Name] <- bundle.Agent

                for coded in codeDefined do
                    merged[coded.Name] <- { coded with Tenant = tenant }

            return merged.Values |> Seq.sortBy (fun agent -> agent.Name) |> Seq.toList :> IReadOnlyList<Agent>
        }

    interface IAgentStore with

        member _.GetAgent(tenant, agentId, cancellationToken) =
            task {
                let! agents = loadMerged tenant cancellationToken

                return agents |> Seq.tryFind (fun agent -> agent.Id.Equals agentId) |> Option.toObj
            }

        member _.ListAgents(tenant, cancellationToken) = loadMerged tenant cancellationToken

        member _.UpdateIfUnchanged(_, _, _, _) =
            Task.FromException<AgentUpdateOutcome>(
                ReadOnlyAgentStoreException(
                    "UpdateIfUnchanged",
                    "The file-based agent store is read-only: the host adds agents from folders or in code, and those cannot be changed through the store."
                )
            )

        member _.DeleteAgent(_, _, _) =
            Task.FromException<bool>(
                ReadOnlyAgentStoreException(
                    "DeleteAgent",
                    "The file-based agent store is read-only: the host adds agents from folders or in code, and those cannot be changed through the store."
                )
            )

        member _.ListAgentsWithEnabledSchedules(tenant, cancellationToken) =
            task {
                let! agents = loadMerged tenant cancellationToken

                return
                    agents
                    |> Seq.filter (fun agent ->
                        match agent.Schedule with
                        | null -> false
                        | schedule -> schedule.Enabled)
                    |> Seq.sortBy (fun agent -> agent.Name)
                    |> Seq.toList
                    :> IReadOnlyList<Agent>
            }

        member _.TryConsumeScheduleOccurrence(_, _, _, _, _) =
            Task.FromException<ScheduleOccurrenceOutcome>(
                ReadOnlyAgentStoreException(
                    "TryConsumeScheduleOccurrence",
                    "The file-based agent store is read-only: a schedule needs a store that the host registers alone, without agents from folders or code."
                )
            )

// ──────────────────────────────────────────────────────────────────────────
// Builder composition

/// Wires the builder's file layers into the container: when the host
/// registered at least one directory or code-defined agent, the current
/// IAgentStore registration (if any) becomes the backing layer of a
/// FileAgentStore. Internal: runs once from AddLegate after the host
/// configuration, so UseStore wins as backing whatever order the host
/// called it in.
module internal FileAgentStoreRegistration =

    /// Composes the file layers when the host registered any.
    /// <param name="agents">The configured agents sub-builder.</param>
    let compose (agents: AgentsBuilder) : unit =
        ArgumentNullException.ThrowIfNull(agents)

        if agents.HasFileLayers then
            let services = agents.Services

            services.TryAddSingleton<AgentBundleCatalog>(
                Func<IServiceProvider, AgentBundleCatalog>(fun provider ->
                    let baseFolder =
                        match provider.GetService<IHostEnvironment>() with
                        | null -> Directory.GetCurrentDirectory()
                        | environment -> environment.ContentRootPath

                    let logger: ILogger =
                        match provider.GetService<ILogger<AgentBundleCatalog>>() with
                        | null -> NullLogger.Instance
                        | registered -> registered

                    AgentBundleCatalog(
                        provider.GetServices<AgentBundleRegistration>(),
                        agents.FileAgents |> Seq.map (fun agent -> agent.Name),
                        baseFolder,
                        logger
                    ))
            )

            let prior =
                services
                |> Seq.filter (fun descriptor -> descriptor.ServiceType = typeof<IAgentStore>)
                |> Seq.toArray

            for descriptor in prior do
                services.Remove(descriptor) |> ignore

            let last: obj | null =
                if prior.Length = 0 then
                    null
                else
                    box prior[prior.Length - 1]

            services.AddSingleton<IAgentStore>(
                Func<IServiceProvider, IAgentStore>(fun provider ->
                    let backing: IAgentStore | null =
                        match last with
                        | null -> null
                        | :? ServiceDescriptor as descriptor ->
                            match box descriptor.ImplementationInstance :?> (IAgentStore | null) with
                            | null ->
                                match
                                    box descriptor.ImplementationFactory :?> (Func<IServiceProvider, obj> | null)
                                with
                                | null ->
                                    match box descriptor.ImplementationType with
                                    | :? Type as implementationType ->
                                        box (ActivatorUtilities.CreateInstance(provider, implementationType))
                                        :?> (IAgentStore | null)
                                    | _ -> null
                                | factory -> box (factory.Invoke(provider)) :?> (IAgentStore | null)
                            | instance -> instance
                        | _ -> null

                    FileAgentStore(backing, provider.GetRequiredService<AgentBundleCatalog>(), agents.FileAgents)
                    :> IAgentStore)
            )
            |> ignore
