# Host sessions in ASP.NET Core

This page adds Legate to a web application, answers a prompt over HTTP, and then replaces the defaults that are only suitable for development. It assumes you have finished the [Quickstart](quickstart.md) or know what a session is.

## Create the project

```bash tab="C#"
dotnet new web -n LegateWeb -f net10.0
cd LegateWeb
dotnet add package Legate.AspNetCore
dotnet add package Legate.Llm.OpenAI
```

```bash tab="F#"
dotnet new web -lang "F#" -n LegateWeb -f net10.0
cd LegateWeb
dotnet add package Legate.AspNetCore
dotnet add package Legate.Llm.OpenAI
```

Give the application a key through configuration. In development, user secrets keep it out of the source tree:

```bash
dotnet user-secrets init
dotnet user-secrets set "Legate:Llm:Providers:openai:ApiKey" "<your key>"
```

## Register Legate and add an endpoint

Replace the contents of the program file:

```csharp title="Program.cs" tab="C#"
using Legate;
using Legate.AspNetCore;
using Legate.Llm.OpenAI;
using SessionOptions = Legate.SessionOptions;

var builder = WebApplication.CreateBuilder(args);
var agentId = AgentId.Parse("01ARZ3NDEKTSV4RRFFQ69G5FAV");
builder.Services.AddLegate(builder.Configuration, legate =>
{
    legate.Llm.AddOpenAI(builder.Configuration);
    legate.Agents.Add("assistant", agent =>
    {
        agent.Id = agentId;
        agent.Model = ModelReference.Parse("openai/gpt-4o-mini");
    });
});

var app = builder.Build();
app.UseLegate();
app.MapPost("/ask", async (SessionClient client) =>
{
    var session = await client.OpenSessionAsync(agentId);
    var result = await client.PromptAndWaitAsync(
        session.Id, "Hello, Legate!");
    return Results.Ok(result.AssistantText);
});
await app.RunAsync();
```

```fsharp title="Program.fs" tab="F#"
open System
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Legate
open Legate.AspNetCore
open Legate.Llm.OpenAI

let agentId = AgentId.Parse "01ARZ3NDEKTSV4RRFFQ69G5FAV"

let assistant (agent: AgentOptions) =
    agent.Id <- agentId
    agent.Model <- ModelReference.Parse "openai/gpt-4o-mini"

let ask (client: SessionClient) =
    task {
        let! session = client.OpenSessionAsync(agentId)
        let! result = client.PromptAndWaitAsync(session.Id, "Hello, Legate!")
        return Results.Ok(result.AssistantText)
    }

[<EntryPoint>]
let main args =
    let builder = WebApplication.CreateBuilder(args)

    builder.Services.AddLegate(
        builder.Configuration,
        fun legate ->
            legate.Llm.AddOpenAI(builder.Configuration)
            legate.Agents.Add("assistant", assistant)
    )

    let app = builder.Build()
    app.UseLegate()
    app.MapPost("/ask", Func<_, _> ask) |> ignore
    app.Run()
    0
```

ASP.NET Core has its own `SessionOptions`. C# needs the alias on the fourth line to choose the right one. In F# the last `open` wins, so keep `open Legate` below the ASP.NET Core namespaces.

In F#, `MapPost` needs the handler as a delegate. `Func<_, _>` is enough: the compiler fills in the types.

Run the application on a fixed port:

```bash
dotnet run -- --urls http://localhost:5000
```

From another terminal, ask for a reply:

```bash
curl -X POST http://localhost:5000/ask
```

## What the adapter does

`AddLegate` from `Legate.AspNetCore` reads the `Legate` configuration section, applies your code on top, and fills in anything you did not register:

| Service | Default | Replace when |
|---|---|---|
| Session storage | Memory, lost on restart | Sessions must outlive the process. |
| Workspace | A process workspace in `.legate/scratch` | You need a different root or a container. |
| `IChatClient` | Built from the provider and `Legate:Llm:DefaultModel` | You want to wrap or choose the client. |

With one provider, its own default model is used if you set none. With several, you must set `Legate:Llm:DefaultModel` or start-up fails.

`UseLegate` binds a `SessionClient` to each request. It adds no endpoints and no authentication: anyone who can reach `/ask` can use your model account until you protect the route.

> [!NOTE]
> To give the agent instructions, use `SessionOptions.HostInstructionFiles`. Version 0.2.0 stores `Agent.SystemPrompt` but does not send it to the model in an ordinary session. [Agents](agents.md#give-an-agent-instructions) shows how.

## Keep sessions after a restart

For one server, SQLite is enough. Add the package:

```bash
dotnet add package Legate.Storage.Sqlite
```

Register it before `AddLegate`:

```csharp tab="C#"
using Legate.Storage.Sqlite;

builder.Services.UseSqlite(Path.Combine(builder.Environment.ContentRootPath, "legate.db"));
```

```fsharp tab="F#"
open System.IO
open Legate.Storage.Sqlite

builder.Services.UseSqlite(Path.Combine(builder.Environment.ContentRootPath, "legate.db"))
```

Only one process may use the file. For several servers use Postgres, as [Storage](storage.md#postgres) describes.

## Do not tie a turn to the request

The `/ask` endpoint holds the request open until the turn ends. That suits short answers. For longer work, accept the prompt and return at once:

```csharp tab="C#"
app.MapPost("/sessions", async (SessionClient client, CancellationToken cancellationToken) =>
{
    var session = await client.OpenSessionAsync(agentId, cancellationToken);
    return Results.Ok(new { id = session.Id.ToString() });
});

app.MapPost("/sessions/{id}/prompt", async (string id, PromptBody body, SessionClient client, CancellationToken cancellationToken) =>
{
    var receipt = await client.PromptAsync(SessionId.Parse(id), body.Text, cancellationToken);
    return Results.Accepted($"/sessions/{id}/events", new { position = receipt.Position });
});

record PromptBody(string Text);
```

```fsharp tab="F#"
type PromptBody = { Text: string }

let openSession (client: SessionClient) (cancellationToken: CancellationToken) =
    task {
        let! session = client.OpenSessionAsync(agentId, cancellationToken)
        return Results.Ok {| id = string session.Id |}
    }

let prompt (id: string) (body: PromptBody) (client: SessionClient) (cancellationToken: CancellationToken) =
    task {
        let! receipt = client.PromptAsync(SessionId.Parse id, body.Text, cancellationToken)
        return Results.Accepted($"/sessions/{id}/events", {| position = receipt.Position |})
    }

// In main:
app.MapPost("/sessions", Func<_, _, _> openSession) |> ignore
app.MapPost("/sessions/{id}/prompt", Func<_, _, _, _, _> prompt) |> ignore
```

Once `PromptAsync` returns, the prompt is stored. The turn runs whether or not the caller stays connected, and the cancellation token stops only the call it is given to. Clients follow progress with [server-sent events](streaming-over-http.md).

> [!NOTE]
> ASP.NET Core finds `{id}` by the name of the parameter. F# drops the parameter names of a function when one of them is an interface or a class that others can inherit from, such as `HttpContext`. Write the handler as a lambda in that case, like the endpoint in [Stream events over HTTP](streaming-over-http.md#add-the-endpoint).

## Use sessions outside a request

`SessionClient` can only be resolved inside a request, after `UseLegate`. A background service asks `ISessionClientFactory` for one:

```csharp tab="C#"
public sealed class NightlyReport(ISessionClientFactory clients) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var agentId = AgentId.Parse("01ARZ3NDEKTSV4RRFFQ69G5FAV");
        using var timer = new PeriodicTimer(TimeSpan.FromHours(24));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var client = clients.GetClient(TenantId.Default);
            var session = await client.OpenSessionAsync(agentId, stoppingToken);
            await client.PromptAsync(session.Id, "Write the nightly report.", stoppingToken);
        }
    }
}
```

```fsharp tab="F#"
type NightlyReport(clients: ISessionClientFactory) =
    inherit BackgroundService()

    override _.ExecuteAsync(stoppingToken) =
        task {
            let agentId = AgentId.Parse "01ARZ3NDEKTSV4RRFFQ69G5FAV"
            use timer = new PeriodicTimer(TimeSpan.FromHours 24)

            while! timer.WaitForNextTickAsync(stoppingToken) do
                let client = clients.GetClient(TenantId.Default)
                let! session = client.OpenSessionAsync(agentId, stoppingToken)
                do! client.PromptAsync(session.Id, "Write the nightly report.", stoppingToken) :> Task
        }
```

Call `GetClient` when you need it, as here. It throws until the host has started and again once it is stopping.

## Place it in the pipeline

With minimal APIs, `app.UseLegate()` before your endpoints is all you need. If you call middleware yourself, this order works:

1. `UseRouting`
2. `UseAuthentication` and `UseAuthorization`
3. `UseLegate`
4. Endpoints that use sessions

Call `UseLegate` once. A second call throws. To serve more than one customer, choose the tenant per request as shown in [Tenants](tenants.md).

## Move to several servers

A cluster needs shared storage and an explicit workspace. The adapter refuses to start with its in-memory defaults when `Legate:Cluster:Mode` is anything other than `Local`.

<!-- compile:deployment -->
```csharp tab="C#"
using Legate.Storage;

static void RegisterDistributed(WebApplicationBuilder builder, IWorkspaceRuntime execution)
{
    builder.Services.AddLegate(builder.Configuration, legate =>
    {
        legate.Llm.AddOpenAI(builder.Configuration);
        legate.UsePostgres(builder.Configuration);
        legate.Workspace.UseRuntime(execution);
    });
}
```

```fsharp tab="F#"
open Legate.Storage

let registerDistributed (builder: WebApplicationBuilder) (execution: IWorkspaceRuntime) =
    builder.Services.AddLegate(
        builder.Configuration,
        fun legate ->
            legate.Llm.AddOpenAI(builder.Configuration)
            legate.UsePostgres(builder.Configuration)
            legate.Workspace.UseRuntime(execution)
    )
```

This fragment also needs the `Legate.Storage.Postgres` package. [Clustering](clustering.md) covers the rest.

## Sample applications

Both run without a key, on scripted models:

- [CSharpWebHost](../samples/CSharpWebHost) is a C# minimal API with approvals, events and an optional Postgres cluster.
- [MinimalHost](../samples/MinimalHost) is an F# application with a JSON API, health checks and Kubernetes manifests.

```bash
dotnet run --project samples/MinimalHost -- --urls http://127.0.0.1:5097
curl -X POST http://127.0.0.1:5097/sessions -H 'Content-Type: application/json' -d '{"title":"demo"}'
```

The second command returns the new session's `sessionId`. MinimalHost then serves these routes:

| Route | Method | Purpose |
|---|---|---|
| `/sessions` | POST | Open a session. |
| `/sessions/{id}/prompt` | POST | Send `text`, with an optional `delivery`. |
| `/sessions/{id}/reply` | POST | Answer an approval request. |
| `/sessions/{id}/events` | GET | Stream events, resuming from `Last-Event-ID`. |
| `/sessions/{id}/abort-target` | GET | Read the turn that can be stopped. |
| `/sessions/{id}/abort` | POST | Ask that turn to stop. |
| `/healthz` | GET | Report that the process is up. |
