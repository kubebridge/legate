// SPDX-License-Identifier: Apache-2.0
module internal Legate.Agents.SubAgents

open System
open System.Collections.Generic
open Legate

// Shared pieces of sub-agents: how a tool list becomes a tool selection, the
// two sub-agents a host can seed (explore with read-only tools, general with
// every tool), and the list of sub-agents in the task tool's description.

/// The read-only subset backing the <c>explore</c> sub-agent: the text and
/// binary reads, the directory listing, and the two search tools. Writes,
/// edits, exec, and the turn/download tools stay out: exploration observes,
/// never changes.
/// <returns>The read-only tool names, in vocabulary order.</returns>
let exploreToolNames: string list =
    [
        "read_file"
        "list_files"
        "read_binary_base64"
        "glob"
        "grep"
    ]

// ──────────────────────────────────────────────────────────────────────────
// ToolSelection mapping

/// Turns a tool list into a tool selection.
/// <param name="tools">The names of the allowed tools, or None for all tools.</param>
/// <returns>The selection, or null for all tools.</returns>
let toToolSelection (tools: string list option) : ToolSelection | null =
    match tools with
    | None -> null
    | Some names -> ToolSelection(BuiltIns = ResizeArray<string>(names))

// ──────────────────────────────────────────────────────────────────────────
// Built-in sub-agents

/// The name of the read-only exploration sub-agent.
[<Literal>]
let ExploreName = "explore"

/// The name of the general-purpose sub-agent.
[<Literal>]
let GeneralName = "general"

/// What the <c>explore</c> sub-agent is for, listed by the task tool.
[<Literal>]
let ExploreDescription =
    "Explores the workspace with read-only tools and reports back what it found."

/// What the <c>general</c> sub-agent is for, listed by the task tool.
[<Literal>]
let GeneralDescription =
    "A general-purpose sub-agent for tasks that need the full tool set."

/// The system prompt the <c>explore</c> sub-agent runs with.
[<Literal>]
let ExploreSystemPrompt =
    "You are a read-only exploration sub-agent. Inspect workspace files with your tools and report your findings concisely. Never modify files or run commands."

/// The system prompt the <c>general</c> sub-agent runs with.
[<Literal>]
let GeneralSystemPrompt =
    "You are a general-purpose sub-agent. Carry out the task you were given and report the outcome concisely."

/// Builds one built-in sub-agent row over the given tenant: a fresh id, the
/// default model, enabled, and the built-in's prompt and tool selection.
/// <param name="tenant">The tenant the agent is served under.</param>
/// <param name="name">The built-in's name.</param>
/// <param name="description">The built-in's description.</param>
/// <param name="systemPrompt">The built-in's system prompt.</param>
/// <param name="tools">The built-in's allowlist, or None for every tool.</param>
/// <returns>The built-in agent row.</returns>
let private createBuiltin
    (tenant: TenantId)
    (name: string)
    (description: string)
    (systemPrompt: string)
    (tools: string list option)
    : Agent =
    let stamp = DateTimeOffset.UtcNow

    {
        Id = AgentId.New()
        Tenant = tenant
        Name = name
        Description = description
        Model = AgentFileParser.defaultModel
        SystemPrompt = systemPrompt
        EnvironmentVariables = null
        PermissionDefaults = null
        ToolSelection = toToolSelection tools
        PackageReference = null
        Enabled = true
        Schedule = null
        RowVersion = 0UL
        CreatedAt = stamp
        UpdatedAt = stamp
    }

/// Builds the <c>explore</c> sub-agent row: the read-only tool selection.
/// Hosts seed it through <c>AgentsBuilder.Add</c>; user definitions with the
/// same name win over it through the file store's later-definitions-win
/// merge.
/// <param name="tenant">The tenant the agent is served under.</param>
/// <returns>The explore agent row.</returns>
let createExploreAgent (tenant: TenantId) : Agent =
    createBuiltin tenant ExploreName ExploreDescription ExploreSystemPrompt (Some exploreToolNames)

/// Builds the <c>general</c> sub-agent row: the runtime-default (full) tool
/// selection. Hosts seed it through <c>AgentsBuilder.Add</c>; user
/// definitions with the same name win over it through the file store's
/// later-definitions-win merge.
/// <param name="tenant">The tenant the agent is served under.</param>
/// <returns>The general agent row.</returns>
let createGeneralAgent (tenant: TenantId) : Agent =
    createBuiltin tenant GeneralName GeneralDescription GeneralSystemPrompt None

// ──────────────────────────────────────────────────────────────────────────
// Task-tool description

/// Placeholder the listing carries when an agent has no usable
/// description, so the task tool still names it.
[<Literal>]
let MissingDescriptionPlaceholder = "(no description)"

/// Builds the task tool's sub-agent listing over the given agents, sorted
/// ordinally by name: one <c>- name: description</c> line per agent under
/// the <c>Available sub-agents:</c> header. Agents without a description
/// list with the placeholder, never a blank. With no agents the listing is
/// the header plus <c>none</c>, so #72 embeds a total function of the store.
/// <param name="agents">The agents to list.</param>
/// <returns>The listing text the task tool description embeds.</returns>
let buildTaskDescription (agents: IReadOnlyList<Agent>) : string =
    let rows =
        if isNull (box agents) then
            []
        else
            agents
            |> Seq.filter (fun agent -> not (isNull (box agent)))
            |> Seq.sortWith (fun left right -> String.Compare(left.Name, right.Name, StringComparison.Ordinal))
            |> Seq.map (fun agent ->
                let description =
                    match Option.ofObj agent.Description with
                    | Some text when not (String.IsNullOrWhiteSpace text) -> text
                    | _ -> MissingDescriptionPlaceholder

                sprintf "- %s: %s" agent.Name description)
            |> Seq.toList

    match rows with
    | [] -> "Available sub-agents:\nnone"
    | lines -> String.Join("\n", "Available sub-agents:" :: lines)
