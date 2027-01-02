# Observability

This page shows how to collect Legate's metrics and traces, measure model calls and token use, and check health. It also lists what you have to record yourself.

## Export metrics and traces

Legate uses the standard .NET meter and activity source, both named `Legate`. With OpenTelemetry:

```bash
dotnet add package OpenTelemetry.Extensions.Hosting
dotnet add package OpenTelemetry.Exporter.OpenTelemetryProtocol
```

```csharp tab="C#"
using OpenTelemetry;

builder.Services.AddOpenTelemetry()
    .WithMetrics(metrics => metrics.AddMeter("Legate"))
    .WithTracing(tracing => tracing.AddSource("Legate"))
    .UseOtlpExporter();
```

```fsharp tab="F#"
open OpenTelemetry

builder.Services
    .AddOpenTelemetry()
    .WithMetrics(fun metrics -> metrics.AddMeter "Legate" |> ignore)
    .WithTracing(fun tracing -> tracing.AddSource "Legate" |> ignore)
    .UseOtlpExporter()
|> ignore
```

## Metrics

| Name | Tags | Counts |
|---|---|---|
| `legate.turns.started` | none | Turns that began, including repeats after a crash. |
| `legate.turns.settled` | `status` | Turns that ended: `Completed`, `Failed` or `Aborted`. |
| `legate.tool.calls` | `tool`, `status` | Tool calls. |
| `legate.tool.latency` | `tool` | Duration of tool calls in milliseconds. |
| `legate.lease.renewals` | `outcome` | Renewed claims on running turns. |
| `legate.dispatch.latency` | none | Milliseconds a stored prompt waited to be picked up. |

Good first alerts are a rise of `legate.turns.settled` with status `Failed`, and turns that start but do not settle.

The source also defines `legate.provider.*` and `legate.session.queue.depth`. They are never recorded in 0.3.0.

## Traces

There are two spans: `Legate.Turn` for a turn and `Legate.ToolCall` for each tool. Their session, turn, agent and tenant tags are empty in 0.3.0, so a span cannot be matched to a session.

Spans you start inside a tool become children of `Legate.ToolCall`. Add the session ID there from `ToolSourceContext.SessionId`.

## Measure model calls

Wrap your model client with the instrumentation from the `Microsoft.Extensions.AI` package:

```csharp tab="C#"
using Microsoft.Extensions.AI;

services.AddSingleton<IChatClient>(provider =>
    provider.GetRequiredService<ILlmProvider>()
        .CreateChatClient(ModelReference.Parse("openai/gpt-4o-mini"), null)
        .AsBuilder()
        .UseOpenTelemetry(sourceName: "MyApp.Models")
        .Build());
```

```fsharp tab="F#"
open Microsoft.Extensions.AI

services.AddSingleton<IChatClient>(fun (provider: IServiceProvider) ->
    provider
        .GetRequiredService<ILlmProvider>()
        .CreateChatClient(ModelReference.Parse "openai/gpt-4o-mini", null)
        .AsBuilder()
        .UseOpenTelemetry(sourceName = "MyApp.Models")
        .Build())
|> ignore
```

Then add `MyApp.Models` as a meter and as a source. This records the duration and token count of each call. Every agent now uses this client. If your agents use different models, [wrap the client of each](model-providers.md#wrap-the-client) the same way.

## Record token use

`TurnResult.Usage` has the input and output tokens of the whole turn. Record it where you wait for the result:

```csharp tab="C#"
var result = await client.PromptAndWaitAsync(session.Id, text, cancellationToken);
logger.LogInformation("Session {SessionId}: {Status}, {Input} input and {Output} output tokens",
    session.Id, result.Status, result.Usage.InputTokens, result.Usage.OutputTokens);
```

```fsharp tab="F#"
let! result = client.PromptAndWaitAsync(session.Id, text, cancellationToken)

logger.LogInformation(
    "Session {SessionId}: {Status}, {Input} input and {Output} output tokens",
    session.Id,
    result.Status,
    result.Usage.InputTokens,
    result.Usage.OutputTokens
)
```

`InputTokens` includes what the provider read from or wrote to its prompt cache. These tokens have a different price, so `CachedInputTokens` and `CacheWriteInputTokens` also show them separately. The rest, `InputTokens - CachedInputTokens - CacheWriteInputTokens`, costs the normal input price. Both are 0 if the provider does not report them.

If nobody waits, use a [webhook](headless-sessions.md#get-notified-by-webhook), which carries the same numbers. Do not add up `UsageEvent` entries, because they repeat a running total.

## Logs

Legate logs very little about individual turns. A failed turn, for example, writes no log line. The reason is in `TurnResult.Outcome` and in the `TurnFailedEvent`, so log it from there.

Warnings come from the background services, in categories that start with `Legate.`. Repeated ones, such as "Dispatch pass failed", usually mean that the database cannot be reached.

## Health checks

```csharp tab="C#"
builder.Services.AddHealthChecks();
// AddLegate comes after this line.
```

```fsharp tab="F#"
builder.Services.AddHealthChecks() |> ignore
// AddLegate comes after this line.
```

| Check | Healthy when |
|---|---|
| `legate-cluster` | The node can do its work in the [cluster](clustering.md#check-that-a-node-is-ready). Always, for a single server. |
| `legate-llm-coordination` | Redis can be reached, if you use the Redis package. |

Neither looks at the database or the model provider. Add checks of your own for those.

## Look into one session

The journal is the most complete record of what happened. This prints all of it:

```csharp tab="C#"
foreach (var evt in await client.ReadEventsAsync(sessionId, 0, 1000, cancellationToken))
    Console.WriteLine($"{evt.Sequence} {evt.Timestamp:O} {JsonSerializer.Serialize<SessionEvent>(evt)}");
```

```fsharp tab="F#"
let! events = client.ReadEventsAsync(sessionId, 0L, 1000, cancellationToken)

for evt in events do
    let json = JsonSerializer.Serialize<SessionEvent> evt
    printfn $"{evt.Sequence} {evt.Timestamp:O} {json}"
```

It can contain whatever users and tools wrote, so treat it as sensitive data.
