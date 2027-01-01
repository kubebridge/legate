# Run sessions unattended

A headless session does one piece of work with nobody watching, closes itself, and can report the result to a webhook. This page shows how to open one, get a clear outcome, and receive the notification.

## Open a session that closes itself

```csharp tab="C#"
var session = await client.OpenSessionAsync(agentId, new SessionOptions
{
    Title = "Weekly report",
    AutoClose = true,
    Outcome = SessionOutcomeMode.Structured,
    Timeout = TimeSpan.FromMinutes(15),
});
await client.PromptAsync(session.Id, "Write the weekly report.");
```

```fsharp tab="F#"
let options =
    SessionOptions(
        Title = "Weekly report",
        AutoClose = true,
        Outcome = SessionOutcomeMode.Structured,
        Timeout = TimeSpan.FromMinutes 15.0
    )

let! session = client.OpenSessionAsync(agentId, options)
let! receipt = client.PromptAsync(session.Id, "Write the weekly report.")
```

`AutoClose` closes the session after a turn completes. If the turn fails or is stopped, the session stays open so that you can look at it or try again.

`SessionOutcomeMode.Structured` gives the agent two extra tools, `finish` and `fail`, so it can say whether it reached the goal. The result is in `TurnResult.Outcome`:

```csharp tab="C#"
switch (result.Outcome)
{
    case TurnFinished { IsImplicit: false } finished:
        Console.WriteLine($"Done: {finished.Summary}");
        break;
    case TurnFinished:
        Console.WriteLine("The agent stopped without saying whether it was done.");
        break;
    case TurnFailed failed:
        Console.WriteLine($"Not done: {failed.Reason}");
        break;
}
```

```fsharp tab="F#"
match result.Outcome with
| :? TurnFinished as finished when not finished.IsImplicit -> printfn $"Done: {finished.Summary}"
| :? TurnFinished -> printfn "The agent stopped without saying whether it was done."
| :? TurnFailed as failed -> printfn $"Not done: {failed.Reason}"
| _ -> ()
```

Nobody is there to approve anything, so use a [policy](approvals.md) that allows or denies and never asks.

## Get notified by webhook

Register a destination under a name of your choice:

```csharp tab="C#"
legate.AddCompletionDestination(TenantId.Default, "reports", _ => new WebhookCompletionSink(
    new WebhookCompletionSinkOptions
    {
        Endpoint = new Uri("https://example.com/hooks/legate"),
        SigningSecret = secret,
    },
    new SystemHostAddressResolver(),
    new SsrfGuardOptions()));
```

```fsharp tab="F#"
let reports (_: IServiceProvider) : ISessionCompletionSink =
    let options =
        WebhookCompletionSinkOptions(
            Endpoint = Uri "https://example.com/hooks/legate",
            SigningSecret = secret
        )

    new WebhookCompletionSink(options, SystemHostAddressResolver(), SsrfGuardOptions())

legate.AddCompletionDestination(TenantId.Default, "reports", reports) |> ignore
```

Then name it when you open the session:

```csharp tab="C#"
var session = await client.OpenSessionAsync(agentId, new SessionOptions
{
    AutoClose = true,
    CompletionDestinationId = "reports",
});
```

```fsharp tab="F#"
let options = SessionOptions(AutoClose = true, CompletionDestinationId = "reports")
let! session = client.OpenSessionAsync(agentId, options)
```

A name that is not registered throws `CompletionRoutingException`. In a cluster, register the same names on every node.

Every turn of the session that settles is reported, whether it completed, failed or was stopped. The message is stored with the result, so it is sent even if the process restarts in between. Delivery can take about 30 seconds to begin.

## Read the message

```json
{
  "sessionId": "01MAVRZWE2CXQCJS5D4XX5ZGNN",
  "turnId": "",
  "status": "Completed",
  "outcome": null,
  "summary": "The report is ready.",
  "outputFiles": [],
  "iterations": 1,
  "usage": { "inputTokens": 10, "outputTokens": 5 },
  "startedAt": null,
  "completedAt": "2026-12-27T12:53:43.7963473+00:00",
  "idempotencyKey": "83a871089d594ffdb018b550406dc2e2"
}
```

`summary` is the outcome's text if there is one, and the agent's answer otherwise. `turnId`, `startedAt` and `outputFiles` are always empty in 0.1.3. `SessionOptions.Metadata` is not included, so store the session ID next to your own record when you open the session.

## Check the signature

Each request has an `X-Legate-Signature` header with the value `sha256=<hex>`: an HMAC-SHA256 of the raw request body, made with your secret. Check it before you parse the body:

```csharp tab="C#"
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

app.MapPost("/hooks/legate", async (HttpRequest request) =>
{
    using var buffer = new MemoryStream();
    await request.Body.CopyToAsync(buffer);
    var body = buffer.ToArray();

    var expected = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(secret, body));
    var actual = request.Headers["X-Legate-Signature"].ToString();
    if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(actual)))
        return Results.Unauthorized();

    var completion = JsonSerializer.Deserialize<WebhookCompletionPayload>(body, JsonSerializerOptions.Web)!;
    var key = request.Headers["Idempotency-Key"].ToString();
    // Skip the message if you have already handled this key.
    return Results.Ok();
});
```

```fsharp tab="F#"
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json

app.MapPost(
    "/hooks/legate",
    Func<HttpRequest, Task<IResult>>(fun request ->
        task {
            use buffer = new MemoryStream()
            do! request.Body.CopyToAsync(buffer)
            let body = buffer.ToArray()

            let hash = Convert.ToHexStringLower(HMACSHA256.HashData(secret, body))
            let expected = Encoding.UTF8.GetBytes $"sha256={hash}"
            let actual = Encoding.UTF8.GetBytes(request.Headers["X-Legate-Signature"].ToString())

            if CryptographicOperations.FixedTimeEquals(expected, actual) then
                let completion =
                    JsonSerializer.Deserialize<WebhookCompletionPayload>(body, JsonSerializerOptions.Web)

                let key = request.Headers["Idempotency-Key"].ToString()
                // Skip the message if you have already handled this key.
                return Results.Ok()
            else
                return Results.Unauthorized()
        })
)
|> ignore
```

## Handle retries

- A delivery that does not get a 2xx answer is repeated about once a minute **with no maximum**. `Legate:Completion:MaxDeliveryAttempts` has no effect in 0.1.3.
- A 4xx answer is retried too. If you want to discard a message, answer with a 2xx.
- The same message can arrive more than once. `Idempotency-Key` stays the same across attempts. `completedAt` changes, and the signature with it.

## Send to an internal address

Webhooks to private and loopback addresses are refused. Allow a host by name or address:

```csharp tab="C#"
var guard = new SsrfGuardOptions { AllowList = ["hooks.internal.example.com"] };
```

```fsharp tab="F#"
let guard = SsrfGuardOptions(AllowList = ResizeArray [ "hooks.internal.example.com" ])
```

## Deliver somewhere else

Implement `ISessionCompletionSink` to put the result on a queue or into a table. `ISessionCompletionSink.NotifyAsync` is called again until it returns without throwing, so make it safe to repeat.

The [Headless](../samples/Headless) sample runs one session with a local receiver and checks the signature.
