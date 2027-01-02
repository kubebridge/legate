# Event types

This page lists the events you can receive from `SessionClient.Subscribe` and `SessionClient.ReadEventsAsync`, with their JSON names and fields. [Events and the journal](events-and-journal.md) explains how to use them.

## Fields on every event

| Field | Type | Meaning |
|---|---|---|
| `$type` | string | The event name from the tables below. Only in JSON. |
| `sessionId` | string | The session. |
| `turnId` | string | The turn the event belongs to. |
| `sequence` | number | Position in the journal, starting at 1. |
| `timestamp` | string | When it was stored, in UTC. |

The names are those you get with `JsonSerializerOptions.Web`:

```csharp tab="C#"
var json = JsonSerializer.Serialize<SessionEvent>(evt, JsonSerializerOptions.Web);
```

```fsharp tab="F#"
let json = JsonSerializer.Serialize<SessionEvent>(evt, JsonSerializerOptions.Web)
```

```json
{ "$type": "textDelta", "text": "It shipped on Monday.", "sessionId": "01MAVSMERCP4K0WHNE3JGKDEX9", "turnId": "01MAVSNSGEJV5HDGAA0NZYXQMG", "sequence": 9, "timestamp": "2026-12-27T13:05:12.34+00:00" }
```

Serialise as `SessionEvent`. If you serialise the concrete type, `$type` is missing.

## Turn events

| Name | Class | Fields |
|---|---|---|
| `userMessage` | `UserMessageEvent` | `message`: the prompt, with its `parts` |
| `turnStarted` | `TurnStartedEvent` | none |
| `turnCompleted` | `TurnCompletedEvent` | none |
| `turnFailed` | `TurnFailedEvent` | `reason` |
| `turnAborted` | `TurnAbortedEvent` | `cause`, `reason` |

Each turn that starts ends with exactly one of the last three. If a turn is run again after a crash, there are two `turnStarted` events with the same `turnId`.

## Model output

| Name | Class | Fields |
|---|---|---|
| `textDelta` | `TextDeltaEvent` | `text` |
| `reasoningDelta` | `ReasoningDeltaEvent` | `text` |
| `usage` | `UsageEvent` | `inputTokens`, `outputTokens`, `cachedInputTokens`, `cacheWriteInputTokens`: totals for the turn so far |

`reasoningDelta` is sent only by models that return their reasoning.

## Tools and approvals

| Name | Class | Fields |
|---|---|---|
| `toolCallStarted` | `ToolCallStartedEvent` | `toolCallId`, `toolName`, `argumentsJson` |
| `toolCallOutput` | `ToolCallOutputEvent` | `toolCallId`, `output` |
| `toolCallCompleted` | `ToolCallCompletedEvent` | `toolCallId`, `error`, `resultText` |
| `permissionRequested` | `PermissionRequestedEvent` | `requestId`, `toolName` |
| `permissionResolved` | `PermissionResolvedEvent` | `requestId`, `decision` |
| `skillLoaded` | `SkillLoadedEvent` | `skillName`, `companions`: the skill's other files |

`argumentsJson` is a string that contains JSON. `error` is null when the call succeeded.

`decision` and `cause` are numbers in JSON. For `decision`, 0 is `AllowOnce`, 1 is `AllowForSession` and 2 is `Deny`. For `cause`, 0 is `ExplicitAbort`, 1 is `Deadline`, 2 is `LeaseLoss` and 3 is `HostShutdown`.

## Session changes

| Name | Class | Fields |
|---|---|---|
| `compacted` | `CompactedEvent` | `summary`, `beforeEstimate`, `afterEstimate`, `retainedMessages` |
| `compactionFailed` | `CompactionFailedEvent` | `reason` |
| `agentSwitched` | `AgentSwitchedEvent` | `previousAgentId`, `newAgentId` |

`compacted` tells you that the conversation was summarised. The two estimates are token counts.

## Events that are never sent

These classes exist, but 0.3.0 does not write them: `SessionClosedEvent`, `QuestionAskedEvent`, `QuestionAnsweredEvent`, `ContextPrunedEvent`, `SkillInvalidEvent` and `AgentInvalidEvent`. To find out whether a session has closed, look at its state with `SessionClient.ListSessionsAsync`.

New event types may be added. Ignore the ones you do not know.
