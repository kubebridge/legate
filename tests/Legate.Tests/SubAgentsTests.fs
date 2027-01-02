// SPDX-License-Identifier: Apache-2.0
module Legate.Tests.SubAgentsTests

open System
open System.Collections.Generic
open FsUnit.Xunit
open Legate
open Legate.Agents
open Xunit

// ──────────────────────────────────────────────────────────────────────────
// Helpers

/// Builds one agent row the way the store serves it.
let private listedAgent (name: string) (description: string | null) : Agent =
    {
        Id = AgentId.New()
        Tenant = TenantId.Default
        Name = name
        Description = description
        Model = ModelReference.Parse "test/model"
        SystemPrompt = "Prompt."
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

[<Fact>]
let ``Explore tools are the read-only subset`` () =
    SubAgents.exploreToolNames
    |> should
        equal
        [
            "read_file"
            "list_files"
            "read_binary_base64"
            "glob"
            "grep"
        ]

    SubAgents.exploreToolNames |> List.contains "write_file" |> should equal false
    SubAgents.exploreToolNames |> List.contains "exec" |> should equal false
    SubAgents.exploreToolNames |> List.contains "edit_file" |> should equal false

// ──────────────────────────────────────────────────────────────────────────
// ToolSelection mapping

[<Fact>]
let ``No allowlist means every tool`` () =
    Assert.Null(SubAgents.toToolSelection None)

[<Fact>]
let ``Present allowlist maps verbatim with empty tool sources`` () =
    let selection = SubAgents.toToolSelection (Some [ "read_file"; "glob" ])

    isNull (box selection) |> should equal false

    match box selection with
    | :? ToolSelection as selected ->
        selected.BuiltIns |> Seq.toList |> should equal [ "read_file"; "glob" ]
        selected.ToolSources.Count |> should equal 0
    | _ -> failwith "Expected a tool selection for a present allowlist."

// ──────────────────────────────────────────────────────────────────────────
// Built-ins

[<Fact>]
let ``Explore ships read-only with its description and prompt`` () =
    let explore = SubAgents.createExploreAgent TenantId.Default

    explore.Name |> should equal "explore"
    explore.Description |> should equal SubAgents.ExploreDescription
    explore.SystemPrompt |> should equal SubAgents.ExploreSystemPrompt
    explore.Enabled |> should equal true
    explore.Tenant |> should equal TenantId.Default

    match box explore.ToolSelection with
    | :? ToolSelection as selected -> selected.BuiltIns |> Seq.toList |> should equal SubAgents.exploreToolNames
    | _ -> failwith "Expected explore to carry a tool selection."

[<Fact>]
let ``General ships the runtime default with its description and prompt`` () =
    let general = SubAgents.createGeneralAgent TenantId.Default

    general.Name |> should equal "general"
    general.Description |> should equal SubAgents.GeneralDescription
    general.SystemPrompt |> should equal SubAgents.GeneralSystemPrompt
    general.Enabled |> should equal true
    general.Tenant |> should equal TenantId.Default
    isNull (box general.ToolSelection) |> should equal true

// ──────────────────────────────────────────────────────────────────────────
// Task description

[<Fact>]
let ``Task description lists names and descriptions in ordinal order`` () =
    let agents =
        ResizeArray<Agent>(
            [|
                listedAgent "zeta" "Last."
                listedAgent "alpha" "First."
            |]
        )
        :> IReadOnlyList<Agent>

    SubAgents.buildTaskDescription agents
    |> should equal "Available sub-agents:\n- alpha: First.\n- zeta: Last."

[<Fact>]
let ``Task description placeholders missing descriptions`` () =
    let agents =
        ResizeArray<Agent>([| listedAgent "helper" null |]) :> IReadOnlyList<Agent>

    SubAgents.buildTaskDescription agents
    |> should equal "Available sub-agents:\n- helper: (no description)"

[<Fact>]
let ``Task description with no agents names none`` () =
    let agents = ResizeArray<Agent>() :> IReadOnlyList<Agent>

    SubAgents.buildTaskDescription agents
    |> should equal "Available sub-agents:\nnone"

[<Fact>]
let ``Built-ins list under the task description`` () =
    let agents =
        ResizeArray<Agent>(
            [|
                SubAgents.createGeneralAgent TenantId.Default
                SubAgents.createExploreAgent TenantId.Default
            |]
        )
        :> IReadOnlyList<Agent>

    SubAgents.buildTaskDescription agents
    |> should
        equal
        ("Available sub-agents:\n- explore: "
         + SubAgents.ExploreDescription
         + "\n- general: "
         + SubAgents.GeneralDescription)
