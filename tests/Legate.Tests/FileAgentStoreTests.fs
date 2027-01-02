// SPDX-License-Identifier: Apache-2.0
module Legate.Tests.FileAgentStoreTests

open System
open System.Collections.Generic
open System.IO
open System.Threading
open System.Threading.Tasks
open FsUnit.Xunit
open Legate
open Legate.Agents
open Legate.Storage.InMemory
open Legate.Tests.AgentBundlesTests
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging.Abstractions
open Xunit

// ──────────────────────────────────────────────────────────────────────────
// Helpers

/// The AGENTS.md of a bundle with this name and these instructions.
let private agentsFile (name: string) (prompt: string) =
    "AGENTS.md", $"---\nname: {name}\n---\n{prompt}\n"

/// Builds a backing-store agent row.
let private backingAgent (tenant: TenantId) (name: string) (prompt: string) : Agent =
    {
        Id = AgentId.New()
        Tenant = tenant
        Name = name
        Description = null
        Model = ModelReference.Parse "test/model"
        SystemPrompt = prompt
        EnvironmentVariables = null
        PermissionDefaults = null
        ToolSelection = null
        PackageReference = null
        Enabled = true
        Schedule = null
        RowVersion = 0UL
        CreatedAt = DateTimeOffset.UtcNow
        UpdatedAt = DateTimeOffset.UtcNow
    }

/// Inserts one agent into the backing store and returns the stored row.
let private insertBacking (store: IAgentStore) (tenant: TenantId) (name: string) (prompt: string) : Agent =
    let outcome =
        store
            .UpdateIfUnchanged(tenant, backingAgent tenant name prompt, 0UL, CancellationToken.None)
            .GetAwaiter()
            .GetResult()

    match outcome with
    | :? AgentUpdated as updated -> updated.Agent
    | :? AgentUpdateConflict -> failwith "The backing insert unexpectedly conflicted."
    | _ -> failwith "The backing insert returned an unknown outcome."

/// Builds a code-defined agent template the way AgentsBuilder.Add does.
let private codeAgent (name: string) (prompt: string) : Agent =
    {
        Id = AgentId.New()
        Tenant = TenantId.Default
        Name = name
        Description = null
        Model = ModelReference.Parse "test/model"
        SystemPrompt = prompt
        EnvironmentVariables = null
        PermissionDefaults = null
        ToolSelection = null
        PackageReference = null
        Enabled = true
        Schedule = null
        RowVersion = 0UL
        CreatedAt = DateTimeOffset.UtcNow
        UpdatedAt = DateTimeOffset.UtcNow
    }

/// Builds the composite store over one backing database.
let private composite (database: InMemoryDatabase) (folders: string list) (coded: Agent list) : IAgentStore =
    let backing = InMemoryStoreFactory.agentStore database

    let bundles =
        AgentBundleCatalog(
            folders |> List.map (fun folder -> AgentBundleRegistration(folder, id)),
            coded |> List.map (fun agent -> agent.Name),
            Path.GetTempPath(),
            NullLogger.Instance
        )

    FileAgentStore(backing, bundles, coded) :> IAgentStore

/// Prompts keyed by agent name for one tenant.
let private promptsOf (store: IAgentStore) (tenant: TenantId) : Dictionary<string, string> =
    let agents =
        store.ListAgents(tenant, CancellationToken.None).GetAwaiter().GetResult()

    let table = Dictionary<string, string>(StringComparer.Ordinal)

    for agent in agents do
        table[agent.Name] <- agent.SystemPrompt

    table

// ──────────────────────────────────────────────────────────────────────────
// Merge precedence

[<Fact>]
let ``Code wins over a folder, and a folder over the store`` () =
    withBundle
        [
            "shared/AGENTS.md", snd (agentsFile "shared" "Folder prompt.")
            "middle/AGENTS.md", snd (agentsFile "middle" "Folder only.")
        ]
        (fun root ->
            let database = InMemoryDatabase()
            let backing = InMemoryStoreFactory.agentStore database
            insertBacking backing TenantId.Default "shared" "Backing prompt." |> ignore
            insertBacking backing TenantId.Default "middle" "Backing prompt." |> ignore
            insertBacking backing TenantId.Default "backing-only" "Backing only." |> ignore

            let store =
                composite
                    database
                    [
                        Path.Combine(root, "shared")
                        Path.Combine(root, "middle")
                    ]
                    [
                        codeAgent "shared" "Code prompt."
                        codeAgent "code-only" "Code only."
                    ]

            let prompts = promptsOf store TenantId.Default

            prompts["shared"] |> should equal "Code prompt."
            prompts["middle"] |> should equal "Folder only."
            prompts["backing-only"] |> should equal "Backing only."
            prompts["code-only"] |> should equal "Code only."
            prompts.Count |> should equal 4)

[<Fact>]
let ``Code entries win in call order`` () =
    let store =
        composite
            (InMemoryDatabase())
            []
            [
                codeAgent "shared" "First call."
                codeAgent "shared" "Second call."
            ]

    let prompts = promptsOf store TenantId.Default

    prompts["shared"] |> should equal "Second call."

// ──────────────────────────────────────────────────────────────────────────
// Read-only writes

[<Fact>]
let ``UpdateIfUnchanged throws the typed read-only exception`` () : Task =
    task {
        let store = composite (InMemoryDatabase()) [] []

        let! ex =
            Assert.ThrowsAsync<ReadOnlyAgentStoreException>(fun () ->
                store.UpdateIfUnchanged(
                    TenantId.Default,
                    backingAgent TenantId.Default "agent" "Prompt.",
                    0UL,
                    CancellationToken.None
                ))

        ex.Operation |> should equal "UpdateIfUnchanged"
    }

[<Fact>]
let ``DeleteAgent throws the typed read-only exception`` () : Task =
    task {
        let store = composite (InMemoryDatabase()) [] []

        let! ex =
            Assert.ThrowsAsync<ReadOnlyAgentStoreException>(fun () ->
                store.DeleteAgent(TenantId.Default, AgentId.New(), CancellationToken.None))

        ex.Operation |> should equal "DeleteAgent"
    }

[<Fact>]
let ``TryConsumeScheduleOccurrence throws the typed read-only exception`` () : Task =
    task {
        let store = composite (InMemoryDatabase()) [] []

        let! ex =
            Assert.ThrowsAsync<ReadOnlyAgentStoreException>(fun () ->
                store.TryConsumeScheduleOccurrence(
                    TenantId.Default,
                    AgentId.New(),
                    "agent:cron:ticks",
                    DateTimeOffset.UtcNow,
                    CancellationToken.None
                ))

        ex.Operation |> should equal "TryConsumeScheduleOccurrence"
    }

// ──────────────────────────────────────────────────────────────────────────
// Tenancy

[<Fact>]
let ``Other tenants see the backing store alone`` () =
    withBundle
        [
            agentsFile "folder-agent" "Folder prompt."
        ]
        (fun root ->
            let database = InMemoryDatabase()
            let backing = InMemoryStoreFactory.agentStore database

            let otherRow =
                insertBacking backing (TenantId.Create "other") "other-agent" "Other prompt."

            insertBacking backing TenantId.Default "backing-agent" "Backing prompt."
            |> ignore

            let store =
                composite
                    database
                    [ root ]
                    [
                        codeAgent "code-agent" "Code prompt."
                    ]

            let other = promptsOf store (TenantId.Create "other")

            other.Count |> should equal 1
            other["other-agent"] |> should equal "Other prompt."

            let found =
                store.GetAgent(TenantId.Create "other", otherRow.Id, CancellationToken.None).GetAwaiter().GetResult()

            (nonNull found).Name |> should equal "other-agent"
            (promptsOf store TenantId.Default).Count |> should equal 3)

// ──────────────────────────────────────────────────────────────────────────
// Schedules and builder composition

[<Fact>]
let ``Schedule query lists only enabled schedules`` () =
    let database = InMemoryDatabase()
    let backing = InMemoryStoreFactory.agentStore database

    let scheduled =
        { backingAgent TenantId.Default "scheduled" "Prompt." with
            Schedule =
                {
                    Cron = "0 9 * * 1-5"
                    TimeZone = "Europe/Berlin"
                    Message = "Standup"
                    Enabled = true
                }
        }

    backing.UpdateIfUnchanged(TenantId.Default, scheduled, 0UL, CancellationToken.None).GetAwaiter().GetResult()
    |> ignore

    let disabledCode =
        { codeAgent "code-scheduled" "Code prompt." with
            Schedule =
                {
                    Cron = "0 9 * * 1-5"
                    TimeZone = "Europe/Berlin"
                    Message = "Standup"
                    Enabled = false
                }
        }

    let store = composite database [] [ disabledCode ]

    let listed =
        store.ListAgentsWithEnabledSchedules(TenantId.Default, CancellationToken.None).GetAwaiter().GetResult()

    listed.Count |> should equal 1
    listed[0].Name |> should equal "scheduled"

[<Fact>]
let ``AddLegate adds agents from folders and code to the store`` () =
    withBundle
        [
            agentsFile "folder-agent" "Folder prompt."
        ]
        (fun root ->
            let backing = InMemoryStoreFactory.agentStore (InMemoryDatabase())

            insertBacking backing TenantId.Default "backing-agent" "Backing prompt."
            |> ignore

            let services = ServiceCollection()

            services.AddLegate(fun builder ->
                builder.Agents.UseStore backing
                builder.Agents.AddFromBundle root
                builder.Agents.Add("code-agent", fun agent -> agent.SystemPrompt <- "Code prompt."))

            use provider = services.BuildServiceProvider()

            let prompts =
                promptsOf (provider.GetRequiredService<IAgentStore>()) TenantId.Default

            prompts["backing-agent"] |> should equal "Backing prompt."
            prompts["folder-agent"] |> should equal "Folder prompt."
            prompts["code-agent"] |> should equal "Code prompt.")

[<Fact>]
let ``An agent registered in code keeps every option`` () =
    let id = AgentId.New()
    let variables = Dictionary<string, string>()
    let permissions = PermissionDefaults()
    let tools = ToolSelection()

    let schedule =
        {
            Cron = "0 9 * * 1-5"
            TimeZone = "Europe/Berlin"
            Message = "Standup"
            Enabled = true
        }

    let services = ServiceCollection()

    services.AddLegate(fun builder ->
        builder.Agents.UseStore(InMemoryStoreFactory.agentStore (InMemoryDatabase()))
        builder.Agents.Add(" plain ", ignore)

        builder.Agents.Add(
            "full",
            fun agent ->
                agent.Id <- id
                agent.Description <- "Reviews drafts."
                agent.Model <- ModelReference.Parse "test/model"
                agent.SystemPrompt <- "Review."
                agent.EnvironmentVariables <- variables
                agent.PermissionDefaults <- permissions
                agent.ToolSelection <- tools
                agent.PackageReference <- "package-1"
                agent.Enabled <- false
                agent.Schedule <- schedule
        ))

    use provider = services.BuildServiceProvider()
    let store = provider.GetRequiredService<IAgentStore>()

    let agents =
        store.ListAgents(TenantId.Default, CancellationToken.None).GetAwaiter().GetResult()

    let plain = agents |> Seq.find (fun agent -> agent.Name = "plain")
    plain.Tenant |> should equal TenantId.Default
    plain.Enabled |> should equal true
    plain.SystemPrompt |> should equal ""
    Assert.Null plain.Description
    Assert.Null plain.Schedule

    let full = agents |> Seq.find (fun agent -> agent.Name = "full")
    full.Id |> should equal id
    full.Description |> should equal "Reviews drafts."
    full.Model |> should equal (ModelReference.Parse "test/model")
    full.SystemPrompt |> should equal "Review."
    Assert.Same(variables, full.EnvironmentVariables)
    Assert.Same(permissions, full.PermissionDefaults)
    Assert.Same(tools, full.ToolSelection)
    full.PackageReference |> should equal "package-1"
    full.Enabled |> should equal false
    full.Schedule |> should equal schedule

[<Fact>]
let ``AddLegate without file layers keeps the backing registration`` () =
    let database = InMemoryDatabase()
    let backing = InMemoryStoreFactory.agentStore database

    let services = ServiceCollection()

    LegateServiceCollectionExtensions.AddLegate(
        services,
        Action<LegateBuilder>(fun builder -> builder.Agents.UseStore(backing))
    )

    use provider = services.BuildServiceProvider()
    let store = provider.GetRequiredService<IAgentStore>()

    store |> should equal backing
