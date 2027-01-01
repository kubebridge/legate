# Serve several tenants

A tenant is a customer or team whose sessions must stay separate. This page shows how to give each one its own services in an ASP.NET Core application and pick the right one for each request.

## How separation works

Every session, event and agent belongs to a `TenantId`. A `SessionClient` works for exactly one tenant and cannot see the sessions of another. If your application has one customer, use `TenantId.Default` and skip this page.

For more, you build a service provider per tenant and bind it to the application. Each has its own stores, model client, tools and policies.

## Build the services for one tenant

```csharp title="TenantServices.cs" tab="C#"
using Legate;
using Legate.Llm.OpenAI;
using Legate.Storage;
using Legate.Workspace.Process;
using Microsoft.Extensions.AI;

public static class TenantServices
{
    public static ServiceProvider Create(TenantId tenant, IConfiguration configuration, IHostEnvironment environment)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddConsole());
        services.AddSingleton(configuration);
        services.AddSingleton(environment);
        services.AddSingleton(new SessionClientOptions { Tenant = tenant });
        services.AddLegate(legate =>
        {
            legate.UseConfiguration(configuration.GetSection("Legate"));
            legate.UsePostgres(configuration);
            legate.Llm.AddOpenAI(configuration);
            legate.Workspace.UseRuntime(new ProcessWorkspaceRuntime(
                new ProcessWorkspaceRuntimeOptions { Root = Path.GetFullPath("workspaces") }, environment, null));
        });
        services.AddSingleton<IChatClient>(provider => provider.GetRequiredService<ILlmProvider>()
            .CreateChatClient(ModelReference.Parse("openai/gpt-4o-mini"), null));
        return services.BuildServiceProvider();
    }
}
```

```fsharp title="TenantServices.fs" tab="F#"
module TenantServices

open System
open System.IO
open Legate
open Legate.Llm.OpenAI
open Legate.Storage
open Legate.Workspace.Process
open Microsoft.Extensions.AI
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging

let create (tenant: TenantId) (configuration: IConfiguration) (environment: IHostEnvironment) =
    let configure (legate: LegateBuilder) =
        legate.UseConfiguration(configuration.GetSection "Legate") |> ignore
        legate.UsePostgres(configuration) |> ignore
        legate.Llm.AddOpenAI(configuration) |> ignore
        let options = ProcessWorkspaceRuntimeOptions(Root = Path.GetFullPath "workspaces")
        legate.Workspace.UseRuntime(ProcessWorkspaceRuntime(options, environment, null)) |> ignore

    let services = ServiceCollection()
    services.AddLogging(fun logging -> logging.AddConsole() |> ignore) |> ignore
    services.AddSingleton<IConfiguration>(configuration) |> ignore
    services.AddSingleton<IHostEnvironment>(environment) |> ignore
    services.AddSingleton(SessionClientOptions(Tenant = tenant)) |> ignore
    services.AddLegate(Action<LegateBuilder> configure) |> ignore

    services.AddSingleton<IChatClient>(fun (provider: IServiceProvider) ->
        provider
            .GetRequiredService<ILlmProvider>()
            .CreateChatClient(ModelReference.Parse "openai/gpt-4o-mini", null))
    |> ignore

    services.BuildServiceProvider()
```

All tenants can share one database, because every row carries its tenant. You can also give each a connection string or a SQLite file of its own.

## Bind the tenants and choose per request

```csharp title="Program.cs" tab="C#"
using Legate;
using Legate.AspNetCore;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddAuthentication().AddJwtBearer();
builder.Services.AddAuthorization();

builder.Services.AddLegate(builder.Configuration, legate =>
    legate.ConfigureAspNetCore(options => options.ResolveTenant = context =>
        TenantId.Create(context.User.FindFirst("tenant")!.Value)));

foreach (var name in new[] { "acme", "globex" })
{
    var tenant = TenantId.Create(name);
    var provider = TenantServices.Create(tenant, builder.Configuration, builder.Environment);
    builder.Services.AddLegateSessionBinding(new SessionHostBinding(tenant, _ => provider));
}

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.UseWhen(context => context.Request.Path.StartsWithSegments("/sessions"), branch => branch.UseLegate());

app.MapGet("/sessions", async (SessionClient client, CancellationToken cancellationToken) =>
    (await client.ListSessionsAsync(new SessionListOptions(), cancellationToken)).Items.Select(session => session.Id.ToString()))
    .RequireAuthorization();

await app.RunAsync();
```

```fsharp title="Program.fs" tab="F#"
open System
open System.Threading
open System.Threading.Tasks
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Legate
open Legate.AspNetCore

let resolveTenant (context: HttpContext) =
    match context.User.FindFirst "tenant" with
    | null -> failwith "The signed-in user has no tenant."
    | claim -> TenantId.Create claim.Value

[<EntryPoint>]
let main args =
    let builder = WebApplication.CreateBuilder(args)
    builder.Services.AddAuthentication().AddJwtBearer() |> ignore
    builder.Services.AddAuthorization() |> ignore

    builder.Services.AddLegate(
        builder.Configuration,
        fun legate ->
            legate.ConfigureAspNetCore(fun options -> options.ResolveTenant <- resolveTenant)
            |> ignore
    )
    |> ignore

    for name in [ "acme"; "globex" ] do
        let tenant = TenantId.Create name
        let provider = TenantServices.create tenant builder.Configuration builder.Environment
        builder.Services.AddLegateSessionBinding(SessionHostBinding(tenant, fun _ -> provider)) |> ignore

    let app = builder.Build()
    app.UseAuthentication() |> ignore
    app.UseAuthorization() |> ignore

    app.UseWhen(
        (fun context -> context.Request.Path.StartsWithSegments "/sessions"),
        (fun branch -> branch.UseLegate() |> ignore)
    )
    |> ignore

    app
        .MapGet(
            "/sessions",
            Func<SessionClient, CancellationToken, Task<string list>>(fun client cancellationToken ->
                task {
                    let! page = client.ListSessionsAsync(SessionListOptions(), cancellationToken)
                    return [ for session in page.Items -> string session.Id ]
                })
        )
        .RequireAuthorization()
    |> ignore

    app.Run()
    0
```

This uses the `Microsoft.AspNetCore.Authentication.JwtBearer` package. Any authentication works, as long as it runs before `UseLegate`.

> [!WARNING]
> Take the tenant from a verified identity. If you read it from a header, a route value or the request body, a caller can choose someone else's tenant.

`ResolveTenant` runs for every request that reaches `UseLegate`, before authorisation on the endpoint. In the example, `UseWhen` keeps health checks and public pages away from it, and `UseAuthorization` runs first so that anonymous requests to `/sessions` are turned away before a tenant is needed.

A tenant that is not bound throws `SessionScopeRejectedException`. Tenants are fixed when the application starts, so adding one needs a restart.

## Add agents for each tenant

`Agents.Add` and `Agents.AddFromDirectory` only register agents for `TenantId.Default`. For any other tenant they are invisible, and a prompt then waits for ever. Store each tenant's agents in its database:

```csharp tab="C#"
var agents = provider.GetRequiredService<IAgentStore>();
await agents.UpdateIfUnchanged(tenant, new Agent
{
    Id = agentId,
    Tenant = tenant,
    Name = "assistant",
    SystemPrompt = "",
    Model = ModelReference.Parse("openai/gpt-4o-mini"),
    Enabled = true,
}, expectedRowVersion: 0, cancellationToken);
```

```fsharp tab="F#"
let agents = provider.GetRequiredService<IAgentStore>()

let assistant: Agent =
    {
        Id = agentId
        Tenant = tenant
        Name = "assistant"
        Description = null
        Model = ModelReference.Parse "openai/gpt-4o-mini"
        SystemPrompt = ""
        EnvironmentVariables = null
        PermissionDefaults = null
        ToolSelection = null
        PackageReference = null
        Enabled = true
        Schedule = null
        // The store sets the version and both times.
        RowVersion = 0UL
        CreatedAt = DateTimeOffset.MinValue
        UpdatedAt = DateTimeOffset.MinValue
    }

let! outcome = agents.UpdateIfUnchanged(tenant, assistant, 0UL, cancellationToken)
```

## What is shared

Tenants run in the same process. That has consequences:

- A tool, log or cache that you share between tenants is not separated for you. Use `ToolSourceContext.Tenant`.
- The process workspace does not isolate commands. See [Workspaces](workspaces.md).
- Legate has no per-tenant limits on cost or model calls.
- Idle expiry and archiving only run for the application's own tenant, not for bound ones.
