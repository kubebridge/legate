# Troubleshooting

Find your symptom below. Each entry gives the likely cause and what to do about it.

## The application does not start

**A message begins with "Invalid Legate configuration".** The text names the setting. [Configuration](configuration.md) lists the values it accepts.

**The database is in use by another process.** A SQLite file belongs to one process. Stop the other one, or use [Postgres](storage.md#postgres).

**The session store and event store do not belong together.** Register both from the same package. For memory, give both the same `InMemoryDatabase`.

**Something is missing from the registration.** The core package needs a session store, an event store, an `ILlmProvider` and a workspace runtime. The [Quickstart](quickstart.md) registers all four.

## A prompt never gets an answer

Read the session's events first:

```csharp tab="C#"
foreach (var evt in await client.ReadEventsAsync(sessionId, 0, 1000, cancellationToken))
    Console.WriteLine($"{evt.Sequence} {evt.GetType().Name}");
```

```fsharp tab="F#"
let! events = client.ReadEventsAsync(sessionId, 0L, 1000, cancellationToken)

for evt in events do
    printfn $"{evt.Sequence} {evt.GetType().Name}"
```

| Last event | Likely cause |
|---|---|
| None | The agent does not exist, is disabled, or belongs to another tenant. |
| `TurnStartedEvent` | The model or a tool is still working, or the process died. |
| `PermissionRequestedEvent` | The turn waits for an [approval](approvals.md). |
| `TurnFailedEvent` | The turn failed. `TurnFailedEvent.Reason` says why. |

For the first case, compare `Session.AgentId` with the IDs of your agents. An agent gets another ID when you [rename it](agents.md#rename-an-agent).

## PromptAsync throws "Current target refused execution admission"

The previous turn failed or was stopped, or its process died. The message was probably not kept. See [Prompt again after a failed or stopped turn](durability.md#prompt-again-after-a-failed-or-stopped-turn). If this session refuses every prompt, [raise the dispatcher limits](limits-and-tuning.md#raise-these-before-production).

## PromptAndWaitAsync throws

| Exception | Meaning |
|---|---|
| `DeadlineExceededException` | The wait ended. The turn is still running. |
| `PermissionApprovalRequiredException` | A tool needs an approval. The turn waits for it. |
| `InvalidSessionStateException` | The session is closed, or see above. |

## The agent ignores its instructions

- An agent [from a bundle](agents.md#load-an-agent-from-a-folder) keeps its last working version when an edit contains a mistake. Look for "keeps using the version of this agent that loaded before" in the log.
- A file in `SessionOptions.HostInstructionFiles` that is missing or cannot be read is left out. Look for "could not be read, so the turn runs without it" in the log.
- To see what the model receives, test with a [scripted model](testing.md). The first message contains all the instructions.

## The agent does not use a skill

- The description does not say when the skill is useful. The agent sees only the [name and description](agent-bundle-spec.md#skills) until it loads the skill.
- A sub-agent has a `tools` list without `skill`.

## The agent does not use a tool

- The tool is not offered. Test with a [scripted model](testing.md) and look at the options it receives.
- For MCP, look for "MCP tool source degraded to zero tools" in the log. See [When a server fails](mcp.md#when-a-server-fails).
- Two tools have the same name. The first one is used.
- The description does not tell the model when to use the tool.

## The turn fails with an HTTP error

The reason contains the status of the provider's answer. A 401 means that the API key is wrong or missing. Legate does not read variables such as `OPENAI_API_KEY`. See [Model providers](model-providers.md#add-a-provider). For a 429 or a 5xx, [add retries](model-providers.md#retry-failed-calls).

## Text arrives all at once

Legate groups text by default. See [Get text as it is written](events-and-journal.md#get-text-as-it-is-written). If it still arrives late in a browser, a proxy is [holding it back](streaming-over-http.md#behind-a-proxy).

## A cluster node never becomes ready

Look for the message of the `legate-cluster` health check in the log:

| Message | Action |
|---|---|
| "does not carry the session role" | Add `session` to `Legate:Cluster:Roles`. |
| "is not Up" | The node has not joined yet, or it left the cluster. If it does not change within a few minutes, restart it. |
| "reports 1 unreachable members" | Another node was lost. This passes after about 20 seconds. |

If start-up ends with "The cluster start timed out", see [If the first server does not start](clustering.md#if-the-first-server-does-not-start). On Kubernetes, check that the service account may list pods, that `POD_IP` is set, and that the label and port name match.

## A webhook does not arrive

- The first attempt can take 30 seconds.
- Private and loopback addresses are refused unless you [allow them](headless-sessions.md#send-to-an-internal-address).
- The log has a warning for each failed attempt.

## A schedule does not run

Schedules stop working when you call `Agents.Add` or `Agents.AddFromBundle` anywhere. Check also that both `Agent.Enabled` and `AgentSchedule.Enabled` are true. See [Run an agent on a schedule](schedules.md).
