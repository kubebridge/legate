# Agents

An agent is a named definition that sessions refer to by ID. This page shows how to register agents, give them instructions, choose a model for each, and let one agent hand work to another.

## Register an agent in code

```csharp tab="C#"
var agentId = AgentId.Parse("01ARZ3NDEKTSV4RRFFQ69G5FAV");

legate.Agents.Add("support", agent =>
{
    agent.Id = agentId;
    return agent;
});
```

```fsharp tab="F#"
let agentId = AgentId.Parse "01ARZ3NDEKTSV4RRFFQ69G5FAV"

legate.Agents.Add("support", fun agent -> { agent with Id = agentId }) |> ignore
```

Generate the ID once with `AgentId.New()` and keep it in your source or configuration. Stored sessions point to it. If you leave it out, the agent gets a new ID each time the process starts, and older sessions can no longer run.

An agent added this way is enabled and belongs to `TenantId.Default`.

## Give an agent instructions

In 0.1.3, `Agent.SystemPrompt` is not sent to the model when you prompt a session. It is only used for [sub-agents](#let-an-agent-delegate). To give a session instructions, put them in a file:

```text title="instructions/support.md"
You are a support agent for an online shop.
Answer in two or three sentences. Never promise a delivery date.
```

Then name the file when you open the session:

```csharp tab="C#"
var session = await client.OpenSessionAsync(agentId, new SessionOptions
{
    HostInstructionFiles = [Path.GetFullPath("instructions/support.md")],
});
```

```fsharp tab="F#"
let options = SessionOptions(HostInstructionFiles = [| Path.GetFullPath "instructions/support.md" |])
let! session = client.OpenSessionAsync(agentId, options)
```

Legate reads the files at the start of every turn and sends them as one system message, in the order you list them. Because they are read each time, an edit applies to the next turn of existing sessions.

A file that is missing or cannot be read is skipped without an error. Check that it exists when your application starts. In a cluster, the file must exist at the same path on every node.

## Choose a model per agent

`Agent.Model` is stored, but by itself it does not change which model is called. Every turn uses the `IChatClient` you registered. To use a different model per agent, also register a function that creates the client for a model:

```csharp tab="C#"
legate.Agents.Add("researcher", agent =>
{
    agent.Id = AgentId.Parse("01ARZ3NDEKTSV4RRFFQ69G5FAW");
    agent.Model = ModelReference.Parse("anthropic/claude-sonnet-5");
    return agent;
});

services.AddSingleton<Func<ModelReference, IChatClient>>(provider => model =>
    provider.GetServices<ILlmProvider>()
        .Single(candidate => candidate.Id == model.Provider)
        .CreateChatClient(model, null));
```

```fsharp tab="F#"
legate.Agents.Add(
    "researcher",
    fun agent ->
        { agent with
            Id = AgentId.Parse "01ARZ3NDEKTSV4RRFFQ69G5FAW"
            Model = ModelReference.Parse "anthropic/claude-sonnet-5"
        }
)
|> ignore

let clientFor (provider: IServiceProvider) =
    Func<ModelReference, IChatClient>(fun model ->
        provider.GetServices<ILlmProvider>()
        |> Seq.find (fun candidate -> candidate.Id = model.Provider)
        |> _.CreateChatClient(model, null))

services.AddSingleton<Func<ModelReference, IChatClient>>(clientFor) |> ignore
```

A `ModelReference` has the form `provider/model`. The provider part must match an `ILlmProvider` you registered.

## Let an agent delegate

When at least one enabled agent has a description, the model gets a tool named `task`. It uses the description to decide which agent should do a piece of work:

```csharp tab="C#"
legate.Agents.Add("reviewer", agent =>
{
    agent.Id = AgentId.Parse("01ARZ3NDEKTSV4RRFFQ69G5FAX");
    agent.Description = "Checks a draft reply for tone and factual errors.";
    agent.SystemPrompt = "You review customer replies. List problems only.";
    return agent;
});
```

```fsharp tab="F#"
legate.Agents.Add(
    "reviewer",
    fun agent ->
        { agent with
            Id = AgentId.Parse "01ARZ3NDEKTSV4RRFFQ69G5FAX"
            Description = "Checks a draft reply for tone and factual errors."
            SystemPrompt = "You review customer replies. List problems only."
        }
)
|> ignore
```

The sub-agent runs inside the same turn, with its own `SystemPrompt` and a fresh conversation that contains only the task. It sees the same tools as the session, and its answer goes back to the calling agent as a tool result. Its token use counts towards the turn.

| Limit | Default | Setting |
|---|---|---|
| Depth | 1 | `Legate:Sessions:SubAgents:MaxDepth` |
| Time | 10 minutes | `Legate:Sessions:SubAgents:Timeout` |

With a depth of 1, a sub-agent cannot start another. Leave `Description` unset on every agent if you do not want the `task` tool at all.

## Load agents from files

```csharp tab="C#"
legate.Agents.AddFromDirectory("agents");
```

```fsharp tab="F#"
legate.Agents.AddFromDirectory "agents" |> ignore
```

Each `.md` file in the folder is one agent. The text below the second `---` is its system prompt:

```yaml title="agents/reviewer.md"
---
name: reviewer
description: Checks a draft reply for tone and factual errors.
model: anthropic/claude-sonnet-5
tools: [glob, grep]
enabled: true
---
You review customer replies. List problems only.
```

Only `name` is required. `tools` limits which tools the agent sees when it runs as a sub-agent. A file without `name`, or with invalid YAML, makes reading agents fail.

Agents from files get a new ID each time the process starts. Use them as sub-agents, which are found by name. For agents that own stored sessions, use `Agents.Add` or a store.

## Keep agents in a database

SQLite and Postgres storage include an agent store. Use it when agents are created or edited at run time:

```csharp tab="C#"
var agents = provider.GetRequiredService<IAgentStore>();
var outcome = await agents.UpdateIfUnchanged(TenantId.Default, new Agent
{
    Id = AgentId.New(),
    Tenant = TenantId.Default,
    Name = "support",
    SystemPrompt = "",
    Model = ModelReference.Parse("openai/gpt-4o-mini"),
    Enabled = true,
}, expectedRowVersion: 0, cancellationToken);
```

```fsharp tab="F#"
let agents = provider.GetRequiredService<IAgentStore>()

let support: Agent =
    {
        Id = AgentId.New()
        Tenant = TenantId.Default
        Name = "support"
        Description = null
        Model = ModelReference.Parse "openai/gpt-4o-mini"
        SystemPrompt = ""
        EnvironmentVariables = null
        PermissionDefaults = null
        ToolSelection = null
        PackageReference = null
        Enabled = true
        Schedule = null
        // The store sets the version and both times.
        RowVersion = 0UL
        CreatedAt = DateTimeOffset.MinValue
        UpdatedAt = DateTimeOffset.MinValue
    }

let! outcome = agents.UpdateIfUnchanged(TenantId.Default, support, 0UL, cancellationToken)
```

Pass `0` to create an agent. F# records need a value for every field, including those the store fills in. To change an agent, read it first and pass its `Agent.RowVersion`. The result is `AgentUpdated`, or `AgentUpdateConflict` when somebody else changed it in between.

> [!NOTE]
> Calling `Agents.Add` or `Agents.AddFromDirectory` even once makes the whole agent store read-only. Updates then throw `ReadOnlyAgentStoreException`, and [schedules](schedules.md) do not run. Use either code and files, or the database.

## Fields without effect

These `Agent` members are stored but do nothing for an ordinary session in 0.1.3: `SystemPrompt`, `ToolSelection`, `PermissionDefaults`, `EnvironmentVariables` and `PackageReference`. To control tools per agent, check the agent in your [tool source](tools.md#offer-different-tools-to-different-agents).
