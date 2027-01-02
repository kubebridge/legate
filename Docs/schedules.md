# Run an agent on a schedule

An agent can carry a schedule that opens a session and sends it a fixed message. This page shows how to set one up and which guarantees you get.

## Store the agent in the database

Schedules only run for agents kept in the agent store, which SQLite and Postgres provide. After the host has started:

```csharp tab="C#"
var agents = host.Services.GetRequiredService<IAgentStore>();
var agentId = AgentId.Parse("01ARZ3NDEKTSV4RRFFQ69G5FAV");

if (await agents.GetAgent(TenantId.Default, agentId, cancellationToken) is null)
{
    await agents.UpdateIfUnchanged(TenantId.Default, new Agent
    {
        Id = agentId,
        Tenant = TenantId.Default,
        Name = "reporter",
        SystemPrompt = "You write short reports about yesterday's orders.",
        Model = ModelReference.Parse("openai/gpt-4o-mini"),
        Enabled = true,
        Schedule = new AgentSchedule
        {
            Cron = "0 7 * * 1-5",
            TimeZone = "Europe/London",
            Message = "Write the morning report.",
            Enabled = true,
        },
    }, expectedRowVersion: 0, cancellationToken);
}
```

```fsharp tab="F#"
let agents = host.Services.GetRequiredService<IAgentStore>()
let agentId = AgentId.Parse "01ARZ3NDEKTSV4RRFFQ69G5FAV"

let reporter: Agent =
    {
        Id = agentId
        Tenant = TenantId.Default
        Name = "reporter"
        Description = null
        Model = ModelReference.Parse "openai/gpt-4o-mini"
        SystemPrompt = "You write short reports about yesterday's orders."
        EnvironmentVariables = null
        PermissionDefaults = null
        ToolSelection = null
        PackageReference = null
        Enabled = true
        Schedule =
            {
                Cron = "0 7 * * 1-5"
                TimeZone = "Europe/London"
                Message = "Write the morning report."
                Enabled = true
            }
        // The store sets the version and both times.
        RowVersion = 0UL
        CreatedAt = DateTimeOffset.MinValue
        UpdatedAt = DateTimeOffset.MinValue
    }

match! agents.GetAgent(TenantId.Default, agentId, cancellationToken) with
| null -> do! agents.UpdateIfUnchanged(TenantId.Default, reporter, 0UL, cancellationToken) :> Task
| _ -> ()
```

> [!WARNING]
> Schedules never run, and nothing is logged, if you also call `Agents.Add` or `Agents.AddFromDirectory` anywhere in the application. Keep all agents in the store.

`Cron` has five fields: minute, hour, day of month, month, day of week. `TimeZone` is an IANA name. Saving an agent with an invalid value throws `InvalidAgentScheduleException`. To check a value beforehand, for example in a form:

```csharp tab="C#"
AgentScheduleRules.ValidateCron("0 7 * * 1-5");
AgentScheduleRules.ResolveTimeZone("Europe/London");
```

```fsharp tab="F#"
AgentScheduleRules.ValidateCron "0 7 * * 1-5" |> ignore
AgentScheduleRules.ResolveTimeZone "Europe/London" |> ignore
```

## The first run may come at once

Legate looks for the most recent time a schedule should have run, up to 370 days back, and runs it if it has not done so. A new schedule has never run. So if you create a yearly schedule for 1 June in December, it runs within a minute, for the June that has passed.

If that matters, let the agent or a tool check the date before it acts, or store the agent with `AgentSchedule.Enabled` set to false and turn it on after the first intended time.

## What happens when it is due

1. Legate checks for due schedules every minute. Change this with `Legate:Schedules:PollInterval`.
2. It opens a session titled "Scheduled run of agent reporter at ...".
3. It sends the message. The session closes when the turn completes.

A run starts up to a minute late with the default interval.

## Guarantees

- **At most once.** In a cluster, one node wins each run. If that node stops between claiming the run and sending the message, the run is lost.
- **No catching up.** After downtime, only the latest missed run takes place.
- **No overlap check.** A new run starts even if the previous one is still going.

## Find the results

Scheduled sessions have no webhook, and there is no setting to add one. Find them by agent, or have the agent deliver its result with a tool:

```csharp tab="C#"
var page = await client.ListSessionsAsync(new SessionListOptions { AgentId = agentId }, cancellationToken);
```

```fsharp tab="F#"
let! page = client.ListSessionsAsync(SessionListOptions(AgentId = agentId), cancellationToken)
```

If you need a webhook, options or instructions per run, use your own timer and [open the session yourself](headless-sessions.md). [Hosted service](getting-started-hosted.md#use-sessions-outside-a-request) has an example.
