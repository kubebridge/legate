# Durability and recovery

This page describes what survives when your process stops in the middle of a turn, what runs again, and what you have to make safe yourself. It applies when sessions are in SQLite or Postgres. In-memory sessions are lost with the process.

## What is stored, and when

| Data | Stored |
|---|---|
| Prompt | Before `PromptAsync` returns. |
| Event | Before subscribers receive it. |
| Tool call | After the tool returns, with its arguments and result. |
| Turn result | When the turn settles. |

A tool call that was running when the process died leaves no trace in the journal. Legate cannot tell whether the tool had finished its work.

## How a turn is recovered

Only one process may run a turn. To do so it takes a **claim** on the turn, which expires unless it is renewed. While the turn runs, the process renews the claim every 15 seconds. If the process dies, the claim expires, and the next process to look finds a turn with no owner and takes it over.

![Process A claims a turn and renews the claim until it crashes; the claim expires, process B claims the turn and runs it again](images/recovery.svg)

What the new owner does is up to `SessionOptions.OnCrashResume`:

| Value | Effect |
|---|---|
| `ResumeAttempt` | The default. Runs the same turn again from its prompt. |
| `FailAttempt` | Fails the turn with "The turn was interrupted by a restart." |

Prompts that were waiting run afterwards in either case.

## Tools may run twice

`ResumeAttempt` repeats the turn. Tool calls that finished before the crash are not shown to the model as part of the conversation. Instead it gets a note that an earlier attempt was interrupted. It can then decide to call the same tools again.

> [!WARNING]
> A tool with side effects, such as sending a payment or an email, can run twice for one prompt. Make it safe to repeat, or open the session with `OnCrashResume.FailAttempt` and let your code decide what to do.

A tool can protect itself with a key taken from its own arguments, such as an order number. Here `RefundService` stands for your own code:

```csharp tab="C#"
static async Task<string> RefundOrder(string orderId, RefundService refunds, CancellationToken cancellationToken)
{
    if (await refunds.ExistsAsync(orderId, cancellationToken))
        return $"Order {orderId} was already refunded.";
    await refunds.CreateAsync(orderId, idempotencyKey: orderId, cancellationToken);
    return $"Refunded {orderId}.";
}
```

```fsharp tab="F#"
let refundOrder (orderId: string) (refunds: RefundService) (cancellationToken: CancellationToken) =
    task {
        let! exists = refunds.ExistsAsync(orderId, cancellationToken)

        if exists then
            return $"Order {orderId} was already refunded."
        else
            do! refunds.CreateAsync(orderId, idempotencyKey = orderId, cancellationToken = cancellationToken)
            return $"Refunded {orderId}."
    }
```

## Shorten the wait after a crash

In 0.2.0 the first claim on a turn lasts one hour. The first renewal, 15 seconds in, brings it down to one minute. If the process dies in those first 15 seconds, the session is blocked for up to an hour.

Register `SessionClientOptions` to change that:

```csharp tab="C#"
builder.Services.AddSingleton(new SessionClientOptions
{
    LeaseDuration = TimeSpan.FromMinutes(1),
});
```

```fsharp tab="F#"
builder.Services.AddSingleton(SessionClientOptions(LeaseDuration = TimeSpan.FromMinutes 1.0)) |> ignore
```

Register the object itself, as shown. `services.Configure<SessionClientOptions>(...)` has no effect.

A shorter time has a price: the problem described next appears after a minute instead of an hour. Shorten it only if you also handle that.

## Prompt again after a failed or stopped turn

> [!WARNING]
> In 0.2.0, the first prompt after a failed or stopped turn can be lost, and the old turn can run again with all its tools.

This happens when the old turn's claim has expired before the new prompt arrives. For a turn that took less than 15 seconds that is an hour after it began, or whatever you set as `LeaseDuration`. For a longer turn it is one minute after its last renewal. `PromptAsync` then throws `InvalidSessionStateException` with "Current target refused execution admission." Legate takes the old turn for one that crashed and recovers it. The new message is dropped.

Three measures together avoid the damage:

1. Open sessions with `OnCrashResume.FailAttempt` if their tools have side effects. The old turn is then not run again.
2. [Raise the dispatcher limits](limits-and-tuning.md#raise-these-before-production). Otherwise the recovery may never take place, and the session refuses every prompt from then on.
3. When a prompt is refused, wait and send it again:

```csharp tab="C#"
async Task<AcceptedOperation> SendAsync(SessionId sessionId, string text, CancellationToken cancellationToken)
{
    try
    {
        return await client.PromptAsync(sessionId, text, cancellationToken);
    }
    catch (InvalidSessionStateException)
    {
        await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
        return await client.PromptAsync(sessionId, text, cancellationToken);
    }
}
```

```fsharp tab="F#"
let send (sessionId: SessionId) (text: string) (cancellationToken: CancellationToken) =
    task {
        try
            return! client.PromptAsync(sessionId, text, cancellationToken)
        with :? InvalidSessionStateException ->
            do! Task.Delay(TimeSpan.FromSeconds 10.0, cancellationToken)
            return! client.PromptAsync(sessionId, text, cancellationToken)
    }
```

Legate looks for turns to recover every 5 seconds, so 10 seconds is enough. If you send again sooner, the message can arrive twice. A closed session throws the same exception type, and the second attempt then throws again.

## What is not covered

- **Provider errors are not retried.** If the model call fails, the turn fails. You can [add retries around the client](model-providers.md#retry-failed-calls).
- **External systems are not rolled back.** Legate stores its own state. It cannot undo what a tool did.
- **Workspace files are not stored.** They stay on the disk of the machine that wrote them.
- **A SQLite file has one owner.** Recovery on another machine needs [Postgres and a cluster](clustering.md).

## Shut down cleanly

On a normal stop, Legate takes no new turns and waits up to 30 seconds for running ones (`Legate:Cluster:ShutdownGraceSeconds`). In a cluster the whole stop may take 60 seconds. .NET gives all hosted services 30 seconds together, so raise that limit:

```csharp tab="C#"
builder.Services.Configure<HostOptions>(options =>
    options.ShutdownTimeout = TimeSpan.FromSeconds(75));
```

```fsharp tab="F#"
builder.Services.Configure<HostOptions>(fun (options: HostOptions) ->
    options.ShutdownTimeout <- TimeSpan.FromSeconds 75.0)
|> ignore
```

A turn that does not finish in time is recovered like any other interrupted turn.
