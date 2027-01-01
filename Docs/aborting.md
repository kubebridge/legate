# Stop a turn

This page shows how to abort a running turn, how to tell whether it stopped, and what to do about a turn that is waiting for approval.

## Ask the current turn to stop

```csharp tab="C#"
var target = await client.ReadAbortTargetAsync(session.Id, cancellationToken);
if (target is not null)
{
    var stop = await client.AbortAsync(
        session.Id, target.TurnId, StopCause.ExplicitAbort, "The user pressed stop.", cancellationToken);
    Console.WriteLine(stop.Outcome);
}
```

```fsharp tab="F#"
match! client.ReadAbortTargetAsync(session.Id, cancellationToken) with
| null -> ()
| target ->
    let cause, reason = StopCause.ExplicitAbort, "The user pressed stop."
    let! stop = client.AbortAsync(session.Id, target.TurnId, cause, reason, cancellationToken)
    printfn $"{stop.Outcome}"
```

You name the turn you want to stop. That way, a click that arrives late cannot stop the next turn by accident. `SessionClient.ReadAbortTargetAsync` returns null when nothing is running.

The reason is stored and may be shown to users. It can be up to 512 characters. Use `StopCause.ExplicitAbort`, or `StopCause.HostShutdown` when your application is closing. Other causes are refused.

## When it takes effect

> [!NOTE]
> A model call or tool that has already started is not cancelled. The turn stops when that call returns. If a tool runs for ten minutes, stopping can take ten minutes.

`SessionClient.AbortAsync` returns as soon as the request is stored. To wait until the turn has stopped, use the receipt of the prompt that started it:

```csharp tab="C#"
var settled = await client.WaitForOperationAsync(receipt, TimeSpan.FromMinutes(1), cancellationToken);
if (settled.Result?.Outcome is TurnAborted aborted)
    Console.WriteLine($"Stopped: {aborted.Reason}");
```

```fsharp tab="F#"
let! settled = client.WaitForOperationAsync(receipt, TimeSpan.FromMinutes 1.0, cancellationToken)

match settled.Result with
| null -> ()
| result ->
    match result.Outcome with
    | :? TurnAborted as aborted -> printfn $"Stopped: {aborted.Reason}"
    | _ -> ()
```

Subscribers see a `TurnAbortedEvent`. Prompts that were queued behind the turn still run. Work a tool has already done is not undone.

Before you let users continue a stopped session, read [Prompt again after a failed or stopped turn](durability.md#prompt-again-after-a-failed-or-stopped-turn). Without the measures described there, a stopped turn can start again later.

For a stop that does cut off a slow call, give the session a `SessionOptions.Timeout`. When a turn runs out of time, the token passed to the model client and to tools is cancelled, and the turn ends as `Failed`.

## Read the answer

| Outcome | Meaning |
|---|---|
| `Accepted` | The request is stored. |
| `AlreadyAccepted` | This turn was already asked to stop. You get the first request's details. |
| `NoCurrentTurn` | Nothing is running. |
| `TargetChanged` | A different turn is running now. |
| `AlreadyTerminal` | The turn settled before the request arrived. |

If the call fails and you do not know whether it arrived, repeat it with the **same** turn ID. Do not read the target again first, because that could stop a different turn.

## Stop a turn that waits for approval

`AbortAsync` throws `InvalidSessionStateException` while the session is `WaitingForInput`. Refuse the pending request instead:

```csharp tab="C#"
await client.ReplyAsync(session.Id, new PermissionDecision(requestId, PermissionDecisionKind.Deny));
```

```fsharp tab="F#"
let refusal = PermissionDecision(requestId, PermissionDecisionKind.Deny)
let! receipt = client.ReplyAsync(session.Id, refusal)
```

The model then gets one more call to respond to the refusal. You can stop the turn at that point.

## Replace the current work

To stop a turn and start another in one step, send the new prompt with `DeliveryMode.Interrupt`. It waits for the running call in the same way.
