# Sessions and turns

A session is a stored conversation with one agent, and a turn is one piece of work inside it. This page explains how prompts become turns, how to wait for the result, and what happens when several messages arrive at once.

## Open a session and prompt it

```csharp tab="C#"
var session = await client.OpenSessionAsync("support", new SessionOptions { Title = "Refund for order A-100" });
var result = await client.PromptAndWaitAsync(session.Id, "Refund order A-100.");
Console.WriteLine($"{result.Status}: {result.AssistantText}");
```

```fsharp tab="F#"
let! session = client.OpenSessionAsync("support", SessionOptions(Title = "Refund for order A-100"))
let! result = client.PromptAndWaitAsync(session.Id, "Refund order A-100.")
printfn $"{result.Status}: {result.AssistantText}"
```

Opening a session only writes a record. Nothing runs until you prompt it.

A **turn** starts when a session picks up a prompt. Inside the turn, Legate calls the model, runs the tools the model asks for, gives it the results, and repeats until the model answers without asking for a tool. The turn then **settles**: its final status is stored and never changes.

![A prompt is stored, a turn starts, the model and tools alternate, and the turn settles as completed, failed or aborted](images/turn.svg)

## Session states

| State | Meaning |
|---|---|
| `Idle` | No turn is running. The session accepts prompts. |
| `Running` | A turn is in progress. New prompts are stored and wait. |
| `WaitingForInput` | The turn is paused until someone answers an approval request. |
| `Closed` | The session accepts no more prompts. |

A session closes in one of two ways: you opened it with `SessionOptions.AutoClose` and a turn completed, or you turned on [idle expiry](storage.md#close-idle-sessions) and nothing happened for that long. There is no method to close a session yourself. Prompting a closed session throws `InvalidSessionStateException`.

## Choose how to wait

There are two ways to send a prompt.

`SessionClient.PromptAndWaitAsync` sends it and waits for the turn to settle. The wait is limited by `SessionOptions.Timeout`, or by five minutes if you set none. When the wait runs out you get a `DeadlineExceededException`, but the turn carries on.

`SessionClient.PromptAsync` returns as soon as the prompt is stored. Keep the receipt and use it later, from any place that has the client:

```csharp tab="C#"
var receipt = await client.PromptAsync(session.Id, "Refund order A-100.");

// Later: check without waiting, or wait for up to a minute.
var now = await client.GetOperationResultAsync(receipt, cancellationToken);
var done = await client.WaitForOperationAsync(receipt, TimeSpan.FromMinutes(1), cancellationToken);
if (done.Status == OperationStatus.Terminal)
    Console.WriteLine(done.Result!.AssistantText);
```

```fsharp tab="F#"
let! receipt = client.PromptAsync(session.Id, "Refund order A-100.")

// Later: check without waiting, or wait for up to a minute.
let! now = client.GetOperationResultAsync(receipt, cancellationToken)
let! settled = client.WaitForOperationAsync(receipt, TimeSpan.FromMinutes 1.0, cancellationToken)

match settled.Result with
| null -> printfn $"No result yet: {settled.Status}"
| result -> printfn $"{result.AssistantText}"
```

Cancelling the token stops your wait. It never stops the turn. To do that, see [Stop a turn](aborting.md).

## Read the result

`TurnResult.Status` is `Completed`, `Failed` or `Aborted` once a turn has settled. `TurnResult.Outcome` says why:

| Outcome | When |
|---|---|
| `null` | The turn completed with a plain answer. |
| `TurnFinished` | The agent called `finish`, in a session with structured outcomes. |
| `TurnFailed` | The turn failed. `TurnFailed.Reason` is a short explanation. |
| `TurnAborted` | The turn was stopped. |

A failed turn does not throw. Always check the status:

```csharp tab="C#"
if (result.Outcome is TurnFailed failure)
    Console.WriteLine($"The turn failed: {failure.Reason}");
```

```fsharp tab="F#"
match result.Outcome with
| :? TurnFailed as failure -> printfn $"The turn failed: {failure.Reason}"
| _ -> ()
```

`TurnResult.Usage` holds the input and output tokens of the turn's own model calls. Calls made by sub-agents are not included.

A session accepts new prompts after a failed turn, but the first one needs care. See [Prompt again after a failed or stopped turn](durability.md#prompt-again-after-a-failed-or-stopped-turn).

## Send a message while a turn runs

A prompt sent to a busy session is stored and delivered according to its `DeliveryMode`:

| Mode | Behaviour |
|---|---|
| `Queue` | The default. Runs as its own turn after the current one. |
| `Inject` | Joins the running turn before its next model call. |
| `Interrupt` | Asks the running turn to stop, then runs next. |

```csharp tab="C#"
await client.PromptAsync(session.Id, "Use the EU account.", DeliveryMode.Inject);
```

```fsharp tab="F#"
let! receipt = client.PromptAsync(session.Id, "Use the EU account.", DeliveryMode.Inject)
```

Queued prompts run one at a time, in order. A session never runs two turns at once. If you need parallel work, open more sessions.

Two behaviours may surprise you:

- `Interrupt` does not cut off a model call or tool that has already started. The running turn stops when that call returns.
- The receipt of an injected message stays `Pending` once the message has joined a turn, because the message has no turn of its own. Wait on the receipt of the prompt that started the turn.

## Limits on one turn

A turn fails when it reaches 50 model calls or 30 minutes. Change either per session:

```csharp tab="C#"
var options = new SessionOptions { MaxIterations = 20, Timeout = TimeSpan.FromMinutes(10) };
var session = await client.OpenSessionAsync("support", options);
```

```fsharp tab="F#"
let options = SessionOptions(MaxIterations = 20, Timeout = TimeSpan.FromMinutes 10.0)
let! session = client.OpenSessionAsync("support", options)
```

To change them for every session, set `Legate:Turns:DefaultMaxIterations` and `Legate:Turns:DefaultTimeout`.

## Find and copy sessions

```csharp tab="C#"
var page = await client.ListSessionsAsync(new SessionListOptions { State = SessionState.Idle, PageSize = 20 }, cancellationToken);
foreach (var item in page.Items)
    Console.WriteLine($"{item.Id} {item.Title}");
```

```fsharp tab="F#"
let filter = SessionListOptions(State = SessionState.Idle, PageSize = 20)
let! page = client.ListSessionsAsync(filter, cancellationToken)

for item in page.Items do
    printfn $"{item.Id} {item.Title}"
```

Pass `page.Continuation` as `SessionListOptions.Continuation` to read the next page. A null value means there are no more.

`SessionClient.ForkAsync` creates a new session with the history up to a given event, so you can try a different direction and leave the original untouched. `SessionClient.SetAgentAsync` moves a session to another agent, once any running or waiting work has finished.

## Check the agent before you prompt

Legate does not check the agent when you open or prompt a session. If the agent does not exist, or is disabled, the prompt is accepted and then waits for ever, with no event and no error. Validate agent IDs that come from outside your code.
