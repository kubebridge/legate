# Events and the journal

Every session keeps a journal: an ordered list of the events that happened in it. This page shows how to follow a session live, catch up after a disconnect, and read history.

## Follow a session

```csharp tab="C#"
await foreach (var evt in client.Subscribe(session.Id, 0L, cancellationToken))
{
    switch (evt)
    {
        case TextDeltaEvent text:
            Console.Write(text.Text);
            break;
        case ToolCallStartedEvent call:
            Console.WriteLine($"[{call.ToolName}]");
            break;
        case TurnFailedEvent failed:
            Console.WriteLine($"Failed: {failed.Reason}");
            return;
        case TurnCompletedEvent or TurnAbortedEvent:
            return;
    }
}
```

```fsharp tab="F#"
open FSharp.Control

let endsTurn (evt: SessionEvent) =
    match evt with
    | :? TurnCompletedEvent
    | :? TurnFailedEvent
    | :? TurnAbortedEvent -> true
    | _ -> false

let events =
    client.Subscribe(session.Id, 0L, cancellationToken)
    |> TaskSeq.takeWhileInclusive (endsTurn >> not)

for evt in events do
    match evt with
    | :? TextDeltaEvent as text -> printf $"{text.Text}"
    | :? ToolCallStartedEvent as call -> printfn $"[{call.ToolName}]"
    | :? TurnFailedEvent as failed -> printfn $"Failed: {failed.Reason}"
    | _ -> ()
```

`SessionClient.Subscribe` first replays the events stored after the number you pass, then continues with new ones. There is no gap and no duplicate between the two. Pass `0` for everything.

The stream has no natural end. It stays open between turns and even after a session closes, so leave the loop when you see the event you were waiting for, or cancel the token.

In F#, looping over an async stream needs the [FSharp.Control.TaskSeq](https://www.nuget.org/packages/FSharp.Control.TaskSeq) package. F# has no `break`, so `takeWhileInclusive` ends the stream after the event you were waiting for.

## What a turn writes

This is the journal of one turn that called a tool and asked for approval:

| Sequence | Event | Meaning |
|---|---|---|
| 1 | `UserMessageEvent` | Your prompt was taken up. |
| 2 | `TurnStartedEvent` | The turn began. |
| 3 | `PermissionRequestedEvent` | A tool call needs an answer. |
| 4 | `PermissionResolvedEvent` | Someone answered. |
| 5 | `ToolCallStartedEvent` | The call and its arguments. |
| 6 | `ToolCallOutputEvent` | What the tool returned. |
| 7 | `ToolCallCompletedEvent` | The call ended, with an error or a result. |
| 8 | `UsageEvent` | Tokens used so far in this turn. |
| 9 | `TextDeltaEvent` | Part of the answer. |
| 10 | `UsageEvent` | Tokens used by the whole turn. |
| 11 | `TurnCompletedEvent` | The turn settled. |

[Event types](event-types.md) lists every event with its fields.

Legate stores an event before it delivers it, so anything you receive is already in the journal. Three details matter when you build a user interface:

- **The three tool events are written together, after the tool returns.** You cannot use them to show that a slow tool is still working.
- **`UsageEvent` counts up within a turn.** Do not add the values together. The last one of a turn holds the total, the same as `TurnResult.Usage`.
- **Text can arrive in one piece.** See [Get text as it is written](#get-text-as-it-is-written).

## Resume after a disconnect

`SessionEvent.Sequence` numbers events from 1 within each session. Remember the last one you handled and pass it when you come back:

```csharp tab="C#"
long lastSeen = 0;
await foreach (var evt in client.Subscribe(session.Id, lastSeen, cancellationToken))
{
    lastSeen = evt.Sequence ?? lastSeen;
}
```

```fsharp tab="F#"
open FSharp.Control

let mutable lastSeen = 0L

for evt in client.Subscribe(session.Id, lastSeen, cancellationToken) do
    lastSeen <- evt.Sequence.GetValueOrDefault lastSeen
```

The number you pass is not included, so you receive the next event. In a browser, `EventSource` does this for you when you send the sequence as the event ID. [Stream events over HTTP](streaming-over-http.md) has the endpoint.

A subscriber that reads too slowly is cut off with `SessionSubscriptionLaggedException`. Nothing is lost: subscribe again from the last sequence you handled.

## Get text as it is written

By default, Legate collects text and stores it in large pieces, so a short answer often arrives as a single `TextDeltaEvent` once the model has finished writing it. Text that the model writes before a tool call arrives before the tool runs. Lower the buffer to see text sooner:

```json title="appsettings.json"
{
  "Legate": {
    "Turns": { "MaxStreamingPendingBytes": 32 }
  }
}
```

Smaller pieces mean more events and more writes to storage. A value of `1` stores nearly every fragment the model sends, and `32` groups a few words at a time.

## Read history

To read events without staying subscribed, ask for a page:

```csharp tab="C#"
var events = await client.ReadEventsAsync(session.Id, 0L, 100, cancellationToken);
```

```fsharp tab="F#"
let! events = client.ReadEventsAsync(session.Id, 0L, 100, cancellationToken)
```

To show a conversation, read the transcript. It turns events into messages, tool calls and tool results in order:

```csharp tab="C#"
foreach (var cell in await client.ReadTranscriptAsync(session.Id, cancellationToken))
    Console.WriteLine($"{cell.Kind}: {cell.ToolName} {cell.Content}");
```

```fsharp tab="F#"
let! cells = client.ReadTranscriptAsync(session.Id, cancellationToken)

for cell in cells do
    printfn $"{cell.Kind}: {cell.ToolName} {cell.Content}"
```

`ReadTranscriptAsync` returns an empty list for a session that does not exist. The other methods throw `SessionNotFoundException`.

## What is removed or shortened

- Values that look like credentials are replaced with `[REDACTED]`. This is pattern matching and will miss some, so keep secrets out of prompts and tool results.
- Text fields longer than 32,768 characters are cut.
- If you turn on archiving, the journals of closed sessions move to files after a while. Subscribing to an archived session throws `SessionJournalExpiredException`. See [Storage](storage.md#archive-old-journals).
