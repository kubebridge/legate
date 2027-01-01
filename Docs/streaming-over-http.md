# Stream events over HTTP

This page builds a server-sent events (SSE) endpoint that a browser can follow, reconnect to, and answer approvals through. It continues the application from [Hosted service](getting-started-hosted.md).

## Add the endpoint

```csharp tab="C#"
using System.Text.Json;

app.MapGet("/sessions/{id}/events", async (string id, SessionClient client, HttpContext context) =>
{
    if (!SessionId.TryParse(id, out var sessionId))
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    var token = context.RequestAborted;
    long.TryParse(context.Request.Headers["Last-Event-ID"], out var lastSeen);

    try
    {
        // Fails with a clear error before the response starts.
        await client.ReadEventsAsync(sessionId, lastSeen, 1, token);
    }
    catch (SessionNotFoundException)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    context.Response.ContentType = "text/event-stream";
    context.Response.Headers.CacheControl = "no-cache";
    await context.Response.WriteAsync(": connected\n\n", token);
    await context.Response.Body.FlushAsync(token);

    try
    {
        await foreach (var evt in client.Subscribe(sessionId, lastSeen, token))
        {
            var json = JsonSerializer.Serialize<SessionEvent>(evt, JsonSerializerOptions.Web);
            await context.Response.WriteAsync($"id: {evt.Sequence}\ndata: {json}\n\n", token);
            await context.Response.Body.FlushAsync(token);
        }
    }
    catch (OperationCanceledException) { /* The client went away. */ }
    catch (SessionSubscriptionLaggedException) { /* The client was too slow and will reconnect. */ }
});
```

```fsharp tab="F#"
open System.Text.Json
open FSharp.Control

let streamEvents (sessionId: SessionId) (client: SessionClient) (context: HttpContext) =
    task {
        let response = context.Response
        let token = context.RequestAborted

        let lastSeen =
            match Int64.TryParse(context.Request.Headers["Last-Event-ID"].ToString()) with
            | true, sequence -> sequence
            | _ -> 0L

        try
            // Fails with a clear error before the response starts.
            let! _ = client.ReadEventsAsync(sessionId, lastSeen, 1, token)

            response.ContentType <- "text/event-stream"
            response.Headers.CacheControl <- "no-cache"
            do! response.WriteAsync(": connected\n\n", token)
            do! response.Body.FlushAsync(token)

            for evt in client.Subscribe(sessionId, lastSeen, token) do
                let json = JsonSerializer.Serialize<SessionEvent>(evt, JsonSerializerOptions.Web)
                do! response.WriteAsync($"id: {evt.Sequence}\ndata: {json}\n\n", token)
                do! response.Body.FlushAsync(token)
        with
        | :? SessionNotFoundException when not response.HasStarted ->
            response.StatusCode <- StatusCodes.Status404NotFound
        | :? OperationCanceledException -> () // The client went away.
        | :? SessionSubscriptionLaggedException -> () // The client was too slow and will reconnect.
    }

app.MapGet(
    "/sessions/{id}/events",
    Func<_, _, _, Task>(fun (id: string) (client: SessionClient) (context: HttpContext) ->
        match SessionId.TryParse id with
        | true, sessionId -> streamEvents sessionId client context
        | _ ->
            context.Response.StatusCode <- StatusCodes.Status400BadRequest
            Task.CompletedTask)
)
|> ignore
```

Serialise as `SessionEvent`, not as the concrete type. That adds the `$type` property the browser needs to tell events apart. The F# loop uses the [FSharp.Control.TaskSeq](events-and-journal.md#follow-a-session) package.

`Legate.AspNetCore` does not add this endpoint for you, and it does not check who is asking. A session ID is hard to guess but it is not a password. Protect the route, and check that the caller may read this session.

## Follow it from a browser

```javascript title="events.js"
const source = new EventSource(`/sessions/${sessionId}/events`);

source.onmessage = message => {
  const event = JSON.parse(message.data);
  switch (event.$type) {
    case "textDelta": output.append(event.text); break;
    case "permissionRequested": showApproval(event.requestId, event.toolName); break;
    case "turnFailed": showError(event.reason); break;
    case "turnCompleted": setBusy(false); break;
  }
};
```

The browser's `EventSource` reconnects by itself. It sends the last `id` it saw as `Last-Event-ID`, so the stream continues where it stopped.

The stream does not end when a turn does, so close the source when the user leaves the page. After a page reload, `EventSource` has no last `id` and receives the whole journal again. That is usually what you want, because it redraws the conversation. If it is not, keep the last `id` yourself and let the endpoint accept it as a query parameter.

## Show text as it arrives

Legate groups text into large pieces by default. For a chat page, set `Legate:Turns:MaxStreamingPendingBytes` to a small number, as [described here](events-and-journal.md#get-text-as-it-is-written).

## Answer approvals

```csharp tab="C#"
app.MapPost("/sessions/{id}/approvals/{requestId}", async (
    string id, string requestId, bool allow, SessionClient client, CancellationToken cancellationToken) =>
{
    var decision = new PermissionDecision(requestId, allow ? PermissionDecisionKind.AllowOnce : PermissionDecisionKind.Deny);
    try
    {
        await client.ReplyAsync(SessionId.Parse(id), decision, cancellationToken);
        return Results.NoContent();
    }
    catch (ReplyMismatchException)
    {
        return Results.Conflict();
    }
});
```

```fsharp tab="F#"
let answer (id: string) (requestId: string) (allow: bool) (client: SessionClient) (cancellationToken: CancellationToken) =
    task {
        let kind = if allow then PermissionDecisionKind.AllowOnce else PermissionDecisionKind.Deny
        let decision = PermissionDecision(requestId, kind)

        try
            let! _ = client.ReplyAsync(SessionId.Parse id, decision, cancellationToken)
            return Results.NoContent()
        with :? ReplyMismatchException ->
            return Results.Conflict()
    }

app.MapPost("/sessions/{id}/approvals/{requestId}", Func<_, _, _, _, _, _> answer) |> ignore
```

The browser gets the `requestId` from a `permissionRequested` event. A conflict means that somebody else answered first, or that the request expired.

## Return the right status

| Exception | Status | Reason |
|---|---|---|
| `SessionNotFoundException` | 404 | No such session for this tenant. |
| `InvalidSessionStateException` | 409 | The session is closed, or [the prompt was refused](durability.md#prompt-again-after-a-failed-or-stopped-turn). |
| `ReplyMismatchException` | 409 | Nothing is waiting for this answer. |
| `SessionJournalExpiredException` | 410 | The journal was archived. |
| `SessionSubscriptionLimitExceededException` | 429 | Too many subscribers on this session. |
| `FormatException` | 400 | The ID is not valid. |

## Behind a proxy

Reverse proxies often buffer responses, which holds events back. Turn buffering off for this route. For nginx, send the header `X-Accel-Buffering: no`. A proxy may also close a quiet connection. The browser then reconnects and nothing is lost.

[MinimalHost](../samples/MinimalHost) has a complete F# version with these mappings.
