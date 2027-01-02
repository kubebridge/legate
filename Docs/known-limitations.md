# Known limitations

This page collects what Legate 0.2.0 does not do, or does differently from what its API suggests. Read it before you build something that depends on one of these points.

## Can lose work or repeat it

- The first prompt after a failed or stopped turn [can be lost](durability.md#prompt-again-after-a-failed-or-stopped-turn), and the old turn can run again.
- After a crash, a turn runs again from its prompt. [Tools may run twice](durability.md#tools-may-run-twice).
- If a process dies in the first 15 seconds of a turn, the session is [blocked for up to an hour](durability.md#shorten-the-wait-after-a-crash) by default.
- With more than four stored sessions for one agent, prompts that were accepted but not started are [no longer picked up](limits-and-tuning.md#raise-these-before-production). Raise two limits to fix this.
- A prompt to an agent that does not exist or is disabled is accepted and then waits for ever. No error and no event tells you.

## Agents

- `Agent.SystemPrompt` is only used when the agent runs as a sub-agent. Put instructions for a session in `SessionOptions.HostInstructionFiles`. See [Agents](agents.md).
- `Agent.Model` has no effect if you register your own `IChatClient`. Register a function that [creates the client of any model](model-providers.md#wrap-the-client) instead.
- `Agent.ToolSelection`, `Agent.PermissionDefaults` and `Agent.EnvironmentVariables` have no effect on a session's own agent.
- Agent packages and skills are not loaded into sessions.
- `Agents.AddFromDirectory` gives agents new IDs each time the process starts, so sessions stored earlier no longer find theirs.

## Turns

- A stop request [does not cancel](aborting.md#when-it-takes-effect) a model call or tool that is already running. Neither does `DeliveryMode.Interrupt`.
- The receipt of a prompt that was merged into a running turn with `DeliveryMode.Inject` never reports a result.
- The `ask_user` tool [does not wait for an answer](built-in-tools.md#ask-the-user).
- There is no method to close a session.

## Tools and approvals

- Without a permission policy, every tool runs.
- An approval request does not include the tool's arguments. See [Permissions and approvals](approvals.md).
- One MCP server that fails to start [removes the tools of all of them](mcp.md#when-a-server-fails).
- Tool output longer than 4,000 characters is cut, and the length cannot be changed.
- No workspace is connected to a session automatically, and [only Docker isolates commands](workspaces.md#choose-a-runtime).

## Models and cost

- Failed model calls are [not retried](model-providers.md#retry-failed-calls).
- There are no limits on calls, tokens or cost. `ISessionAdmissionPolicy` is never called. `IModelPolicy` and `IUsageObserver` are called only when a conversation is summarised.
- `TurnResult.Usage` does not include sub-agents.

## Operations

- A cluster cannot start with [several seed nodes on its first server](clustering.md#if-the-first-server-does-not-start).
- When one node is lost, all others report not ready for [about 20 seconds](clustering.md#when-a-node-is-lost).
- Traffic between nodes is not encrypted.
- A database can hold only [one Legate schema](upgrading.md#share-a-database).
- Webhooks that fail are repeated [without a maximum](headless-sessions.md#handle-retries).
- Schedules do not run if you use `Agents.Add`, and a new schedule [can run at once](schedules.md#the-first-run-may-come-at-once).
- Some settings are accepted and [have no effect](configuration.md#settings-without-effect).
- Traces have [no session ID](observability.md#traces).
