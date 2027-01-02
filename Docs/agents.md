# Agents

An agent is a named definition that sessions refer to by ID. This page shows how to define agents in code, in a folder or in a database, choose a model for each, and let one agent hand work to another.

## Register an agent in code

```csharp tab="C#"
var agentId = AgentId.Parse("01ARZ3NDEKTSV4RRFFQ69G5FAV");

legate.Agents.Add("support", agent =>
{
    agent.Id = agentId;
    agent.SystemPrompt = "You answer questions from customers of an online shop.";
});
```

```fsharp tab="F#"
let agentId = AgentId.Parse "01ARZ3NDEKTSV4RRFFQ69G5FAV"

legate.Agents.Add(
    "support",
    fun agent ->
        agent.Id <- agentId
        agent.SystemPrompt <- "You answer questions from customers of an online shop."
)
```

The model gets `SystemPrompt` in every turn.

Generate the ID once with `AgentId.New()` and keep it in your source or configuration. Stored sessions point to it. If you leave it out, the agent gets a new ID each time the process starts, and older sessions can no longer run.

An agent added this way is enabled and belongs to `TenantId.Default`.

## Load an agent from a folder

Longer instructions are easier to edit in files. Put them in a folder with a file named `AGENTS.md`:

```markdown title="agents/support/AGENTS.md"
---
name: support
---

You answer questions from customers of an online shop.

- Answer in two or three sentences.
- Never promise a delivery date.
```

Then register the folder:

```csharp tab="C#"
legate.Agents.AddFromDirectory(
    "agents/support", agent => agent.Id = agentId);
```

```fsharp tab="F#"
legate.Agents.AddFromDirectory(
    "agents/support",
    fun agent -> agent.Id <- agentId
)
```

The folder can also hold [skills](#add-a-skill) and the agent's own sub-agents. The [agent bundle specification](agent-bundle-spec.md) describes all the files and has a template to download.

Call `AddFromDirectory` once for each agent. The function you pass starts with the values from the folder and can change them, for example to use another model in production. It is optional. Without it, Legate makes the agent's ID from its name, so the ID stays the same until you rename the agent.

Changes to the files apply from the next turn, without a restart.

### Ship the folder with your application

Add the folder to the project file, so that it is copied when you build and publish:

```xml title="MyApp.csproj or MyApp.fsproj"
<ItemGroup>
  <Content Include="agents/**" CopyToOutputDirectory="PreserveNewest" />
</ItemGroup>
```

A relative path starts at the application's content root, which is normally the folder you start the application from. In a cluster, every node needs the same files.

> [!WARNING]
> Anyone who can change these files decides what the agent does. Protect them like your code.

## Add a skill

A skill holds instructions that the agent loads only when a task needs them, so that `AGENTS.md` can stay short. Create a folder for the skill inside the agent's folder, with a file named `SKILL.md`:

```markdown title="agents/support/.agents/skills/refunds/SKILL.md"
---
name: refunds
description: Decides whether a customer gets a refund. Use it for every question about refunds and returns.
---

1. Find out when the order was delivered. Ask if the customer did not say.
2. Up to 30 days after delivery, confirm the refund. It arrives within five working days.
3. After 30 days, refuse politely and name the limit.
```

You do not have to register the skill. `name` must be the name of its folder.

The agent sees the name and description of each skill in every turn. When a question matches, it loads the rest with a tool named `skill`, which Legate adds. Say in the description which requests the skill is for, because the agent decides from that text alone.

A skill can have more files, such as tables and scripts. [Skills](agent-bundle-spec.md#skills) in the specification shows how. Only agents from a folder can have skills.

## Add instructions to one session

Name extra files when you open a session:

```csharp tab="C#"
var session = await client.OpenSessionAsync(agentId, new SessionOptions
{
    HostInstructionFiles = [Path.GetFullPath("instructions/holiday-sale.md")],
});
```

```fsharp tab="F#"
let options = SessionOptions(HostInstructionFiles = [| Path.GetFullPath "instructions/holiday-sale.md" |])
let! session = client.OpenSessionAsync(agentId, options)
```

Legate reads the files at the start of every turn and adds them after the agent's own instructions, in the order you list them. An edit applies to the next turn of existing sessions.

If a file is missing or cannot be read, Legate logs a warning and the turn runs without it. In a cluster, the file must exist at the same path on every node.

## Choose a model per agent

Set the agent's `Model`:

```csharp tab="C#"
legate.Agents.Add("researcher", agent =>
{
    agent.Id = AgentId.Parse("01ARZ3NDEKTSV4RRFFQ69G5FAW");
    agent.Model = ModelReference.Parse("anthropic/claude-sonnet-5");
});
```

```fsharp tab="F#"
legate.Agents.Add(
    "researcher",
    fun agent ->
        agent.Id <- AgentId.Parse "01ARZ3NDEKTSV4RRFFQ69G5FAW"
        agent.Model <- ModelReference.Parse "anthropic/claude-sonnet-5"
)
```

A `ModelReference` has the form `provider/model`. [Add that provider](model-providers.md#add-a-provider) too, or each turn of this agent fails and the reason names what is missing. An agent without a model uses the [default model](model-providers.md#choose-the-model).

> [!NOTE]
> If you register an `IChatClient` yourself, every agent uses that client and `Agent.Model` has no effect. [Wrap the client](model-providers.md#wrap-the-client) shows how to have both.

## Let an agent delegate

When at least one enabled agent has a description, the model gets a tool named `task`. It uses the description to decide which agent should do a piece of work:

```csharp tab="C#"
legate.Agents.Add("reviewer", agent =>
{
    agent.Id = AgentId.Parse("01ARZ3NDEKTSV4RRFFQ69G5FAX");
    agent.Description = "Checks a draft reply for tone and factual errors.";
    agent.SystemPrompt = "You review customer replies. List problems only.";
});
```

```fsharp tab="F#"
legate.Agents.Add(
    "reviewer",
    fun agent ->
        agent.Id <- AgentId.Parse "01ARZ3NDEKTSV4RRFFQ69G5FAX"
        agent.Description <- "Checks a draft reply for tone and factual errors."
        agent.SystemPrompt <- "You review customer replies. List problems only."
)
```

The sub-agent runs inside the same turn, with its own `SystemPrompt` and `Model` and a fresh conversation that contains only the task. Without a model it uses the one of the calling agent. It sees the same tools as the session, unless you list the ones it may use in `ToolSelection.BuiltIns`. Its answer goes back to the calling agent as a tool result. Its token use counts towards the turn.

| Limit | Default | Setting |
|---|---|---|
| Depth | 1 | `Legate:Sessions:SubAgents:MaxDepth` |
| Time | 10 minutes | `Legate:Sessions:SubAgents:Timeout` |

With a depth of 1, a sub-agent cannot start another. Leave `Description` unset on every agent if you do not want the `task` tool at all.

An agent from a folder can only call the [sub-agents in that folder](agent-bundle-spec.md#sub-agents). If its `AGENTS.md` has a description, agents from code or a database can call it, and it then works with its own skills.

## Keep agents in a database

SQLite and Postgres storage include an agent store. Use it when agents are created or edited at run time:

```csharp tab="C#"
var agents = provider.GetRequiredService<IAgentStore>();
var outcome = await agents.UpdateIfUnchanged(TenantId.Default, new Agent
{
    Id = AgentId.New(),
    Tenant = TenantId.Default,
    Name = "support",
    SystemPrompt = "You answer questions from customers of an online shop.",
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
        SystemPrompt = "You answer questions from customers of an online shop."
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
> Calling `Agents.Add` or `Agents.AddFromDirectory` even once makes the whole agent store read-only. Updates then throw `ReadOnlyAgentStoreException`, and [schedules](schedules.md) do not run. Use either code and folders, or the database.

## Fields without effect

These `Agent` members are stored but do nothing for an ordinary session in 0.2.0: `ToolSelection`, `PermissionDefaults`, `EnvironmentVariables` and `PackageReference`. To control tools per agent, check the agent in your [tool source](tools.md#offer-different-tools-to-different-agents).
