# Quickstart

This page takes you from an empty folder to an agent that replies, in a session that is still there after you restart the program. You need the .NET 10 SDK. You do not need a model account: a small stand-in model answers first, and the last step swaps in a real one.

## Create the project

```bash tab="C#"
dotnet new console -n HelloLegate -f net10.0
cd HelloLegate
dotnet add package Legate
dotnet add package Legate.Storage.Sqlite
dotnet add package Legate.Workspace.Process
dotnet add package Microsoft.Extensions.Hosting
```

```bash tab="F#"
dotnet new console -lang "F#" -n HelloLegate -f net10.0
cd HelloLegate
dotnet add package Legate
dotnet add package Legate.Storage.Sqlite
dotnet add package Legate.Workspace.Process
dotnet add package Microsoft.Extensions.Hosting
```

## Add a stand-in model

Legate talks to models through `IChatClient` from `Microsoft.Extensions.AI`. This class implements it without a network call, and also acts as the provider that Legate asks for the client. Save it next to the program file.

```csharp title="OfflineModel.cs" tab="C#"
using Legate;
using Microsoft.Extensions.AI;

public sealed class OfflineModel : IChatClient, ILlmProvider
{
    public string Id => "offline";
    public string DefaultModel => "echo";
    public LlmCapabilities Capabilities => new() { ToolCalling = true };
    public IChatClient CreateChatClient(ModelReference model, LlmProviderOptions? options) => this;

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, $"You said: {messages.Last().Text}")));

    // Legate tries streaming first and falls back to GetResponseAsync.
    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
```

```fsharp title="OfflineModel.fs" tab="F#"
module OfflineModel

open System
open System.Linq
open System.Threading.Tasks
open Legate
open Microsoft.Extensions.AI

type OfflineModel() =
    interface ILlmProvider with
        member _.Id = "offline"
        member _.DefaultModel = "echo"
        member _.Capabilities = { Streaming = false; Reasoning = false; ToolCalling = true }
        member this.CreateChatClient(_, _) = this :> IChatClient

    interface IChatClient with
        member _.GetResponseAsync(messages, _, _) =
            let reply = $"You said: {messages.Last().Text}"
            Task.FromResult(ChatResponse(ChatMessage(ChatRole.Assistant, reply)))

        // Legate tries streaming first and falls back to GetResponseAsync.
        member _.GetStreamingResponseAsync(_, _, _) = raise (NotSupportedException())
        member _.GetService(_, _) = null
        member _.Dispose() = ()
```

F# compiles files in the order the project lists them, so add `<Compile Include="OfflineModel.fs" />` above `Program.fs` in the project file.

## Write the program

Replace the contents of the program file:

```csharp title="Program.cs" tab="C#"
using Legate;
using Legate.Storage.Sqlite;
using Legate.Workspace.Process;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var agentId = AgentId.Parse("01ARZ3NDEKTSV4RRFFQ69G5FAV");

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.UseSqlite("legate.db");
builder.Services.AddLegate(legate =>
{
    legate.Agents.Add("assistant", agent =>
    {
        agent.Id = agentId;
        return agent;
    });
    legate.Llm.AddProvider(new OfflineModel());
    legate.Workspace.UseRuntime(new ProcessWorkspaceRuntime(
        new ProcessWorkspaceRuntimeOptions { Root = Path.GetFullPath("workspaces") }, null, null));
});
builder.Services.AddSingleton<IChatClient>(services =>
    services.GetRequiredService<ILlmProvider>()
        .CreateChatClient(ModelReference.Parse("offline/echo"), null));

using var host = builder.Build();
await host.StartAsync();

var client = host.Services.GetRequiredService<SessionClient>();
var session = await client.OpenSessionAsync(agentId, new SessionOptions { Title = $"Session of {DateTime.Now:T}" });
var result = await client.PromptAndWaitAsync(session.Id, "Hello, Legate!");
Console.WriteLine($"{result.Status}: {result.AssistantText}");

var page = await client.ListSessionsAsync(new SessionListOptions(), CancellationToken.None);
foreach (var stored in page.Items)
    Console.WriteLine($"{stored.Id}  {stored.State}  {stored.Title}");

await host.StopAsync();
```

```fsharp title="Program.fs" tab="F#"
open System
open System.IO
open System.Threading
open Legate
open Legate.Storage.Sqlite
open Legate.Workspace.Process
open Microsoft.Extensions.AI
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open OfflineModel

let agentId = AgentId.Parse "01ARZ3NDEKTSV4RRFFQ69G5FAV"

let run (args: string array) =
    task {
        let builder = Host.CreateApplicationBuilder(args)
        builder.Logging.SetMinimumLevel(LogLevel.Warning) |> ignore
        builder.Services.UseSqlite("legate.db") |> ignore

        let configure (legate: LegateBuilder) =
            legate.Agents.Add("assistant", fun agent -> { agent with Id = agentId }) |> ignore
            legate.Llm.AddProvider(new OfflineModel()) |> ignore
            let options = ProcessWorkspaceRuntimeOptions(Root = Path.GetFullPath "workspaces")
            legate.Workspace.UseRuntime(ProcessWorkspaceRuntime(options, null, null)) |> ignore

        builder.Services.AddLegate(Action<LegateBuilder> configure) |> ignore

        builder.Services.AddSingleton<IChatClient>(fun (services: IServiceProvider) ->
            services
                .GetRequiredService<ILlmProvider>()
                .CreateChatClient(ModelReference.Parse "offline/echo", null))
        |> ignore

        use host = builder.Build()
        do! host.StartAsync()

        let client = host.Services.GetRequiredService<SessionClient>()
        let options = SessionOptions(Title = $"Session of {DateTime.Now:T}")
        let! session = client.OpenSessionAsync(agentId, options)
        let! result = client.PromptAndWaitAsync(session.Id, "Hello, Legate!")
        printfn $"{result.Status}: {result.AssistantText}"

        let! page = client.ListSessionsAsync(SessionListOptions(), CancellationToken.None)

        for stored in page.Items do
            printfn $"{stored.Id}  {stored.State}  {stored.Title}"

        do! host.StopAsync()
    }

[<EntryPoint>]
let main args =
    run(args).GetAwaiter().GetResult()
    0
```

F# needs the `Action<LegateBuilder>` wrapper because `AddLegate` has two overloads that accept a function. The ASP.NET Core overload, which also takes the configuration, works without it.

## Run it twice

```bash
dotnet run
dotnet run
```

The second run prints something like this:

```text
Completed: You said: Hello, Legate!
01MAVSB3V9Q4Y1T2ZC0H8K5D7N  Idle  Session of 14:02:51
01MAVSB1Q2N7R8M4XE6P3W9JFA  Idle  Session of 14:02:44
```

The session from the first run is still listed, because SQLite stored it in `legate.db`. You could prompt it again by its ID and the model would receive the earlier messages.

## What you set up

| Call | Purpose |
|---|---|
| `UseSqlite` | Stores sessions and their events in one local file. |
| `Agents.Add` | Registers an agent. Keep its ID fixed, because stored sessions refer to it. |
| `Llm.AddProvider` | Names the model provider. |
| `AddSingleton<IChatClient>` | Supplies the client that every turn calls. |
| `Workspace.UseRuntime` | Satisfies a startup check. [Workspaces](workspaces.md) explains when it does more. |

A **session** is a stored conversation with one agent. Each prompt you send starts a **turn**: the model calls and tool calls that lead to one result. [Sessions and turns](sessions-and-turns.md) covers both.

## Use a real model

Add a provider package:

```bash tab="OpenAI"
dotnet add package Legate.Llm.OpenAI
```

```bash tab="Anthropic"
dotnet add package Legate.Llm.Anthropic
```

```bash tab="Google"
dotnet add package Legate.Llm.Google
```

Set the key for the terminal you run from. The variable name is a configuration path, so `OPENAI_API_KEY` and similar names are not read.

```bash tab="OpenAI"
export Legate__Llm__Providers__openai__ApiKey="<your key>"
```

```bash tab="Anthropic"
export Legate__Llm__Providers__anthropic__ApiKey="<your key>"
```

```bash tab="Google"
export Legate__Llm__Providers__Google__ApiKey="<your key>"
```

In PowerShell, write `$env:Legate__Llm__Providers__openai__ApiKey = "<your key>"`.

Then replace the `AddProvider` line:

```csharp tab="OpenAI, C#"
using Legate.Llm.OpenAI;

legate.Llm.AddOpenAI(builder.Configuration);
```

```fsharp tab="OpenAI, F#"
open Legate.Llm.OpenAI

legate.Llm.AddOpenAI(builder.Configuration) |> ignore
```

```csharp tab="Anthropic, C#"
using Legate.Llm;

legate.Llm.AddAnthropic(builder.Configuration);
```

```fsharp tab="Anthropic, F#"
open Legate.Llm

legate.Llm.AddAnthropic(builder.Configuration) |> ignore
```

```csharp tab="Google, C#"
using Legate.Llm;

legate.Services.AddGoogle(builder.Configuration);
```

```fsharp tab="Google, F#"
open Legate.Llm

legate.Services.AddGoogle(builder.Configuration) |> ignore
```

Finally, replace `offline/echo` with a model from that provider, such as `openai/gpt-4o-mini`, `anthropic/claude-sonnet-5` or `google/gemini-3.8-flash`, and delete the `OfflineModel` file.

## Next steps

<!-- cards -->
- [Give the agent instructions](agents.md#give-an-agent-instructions) Tell the model how to behave.
- [Add your own tools](tools.md) Let the agent call your .NET code.
- [Ask before a tool runs](approvals.md) Pause a turn until a person approves.
- [Host Legate in ASP.NET Core](getting-started-hosted.md) Serve sessions from a web application.
