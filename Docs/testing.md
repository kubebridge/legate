# Test your host

This page shows how to test your tools, policy and session code without a model account. A small scripted `IChatClient` plays the model, and everything else is real.

## Write a scripted model

The client returns one prepared answer per call and remembers what it was sent:

```csharp title="ScriptedModel.cs" tab="C#"
using Legate;
using Microsoft.Extensions.AI;

public sealed class ScriptedModel(params ChatMessage[] replies) : IChatClient, ILlmProvider
{
    private readonly Queue<ChatMessage> _replies = new(replies);

    public List<ChatMessage[]> Received { get; } = [];

    public static ChatMessage Say(string text) => new(ChatRole.Assistant, text);

    public static ChatMessage Call(string tool, object arguments) => new(ChatRole.Assistant,
        [new FunctionCallContent(Guid.NewGuid().ToString("N"), tool,
            arguments.GetType().GetProperties().ToDictionary(p => p.Name, p => p.GetValue(arguments)))]);

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Received.Add(messages.ToArray());
        return Task.FromResult(new ChatResponse(_replies.Dequeue()));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public string Id => "scripted";
    public string DefaultModel => "test";
    public LlmCapabilities Capabilities => new() { ToolCalling = true };
    public IChatClient CreateChatClient(ModelReference model, LlmProviderOptions? options) => this;
    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
```

```fsharp title="ScriptedModel.fs" tab="F#"
module ScriptedModel

open System
open System.Collections.Generic
open System.Threading.Tasks
open Legate
open Microsoft.Extensions.AI

let say (text: string) = ChatMessage(ChatRole.Assistant, text)

let call (tool: string) (arguments: (string * obj) list) =
    let content = FunctionCallContent(Guid.NewGuid().ToString "N", tool, dict arguments)
    ChatMessage(ChatRole.Assistant, [| content :> AIContent |])

type ScriptedModel(replies: ChatMessage list) =
    let replies = Queue replies
    let received = ResizeArray<ChatMessage array>()

    member _.Received = received

    interface ILlmProvider with
        member _.Id = "scripted"
        member _.DefaultModel = "test"
        member _.Capabilities = { Streaming = false; Reasoning = false; ToolCalling = true }
        member this.CreateChatClient(_, _) = this

    interface IChatClient with
        member _.GetResponseAsync(messages, _, _) =
            received.Add(Array.ofSeq messages)
            Task.FromResult(ChatResponse(replies.Dequeue()))

        member _.GetStreamingResponseAsync(_, _, _) = raise (NotSupportedException())
        member _.GetService(_, _) = null
        member _.Dispose() = ()
```

## Start a host for each test

In-memory storage keeps tests independent of each other. Add `Legate.Storage.InMemory`, `Legate.Workspace.Process` and `Microsoft.Extensions.Hosting` to the test project:

```csharp title="TestHost.cs" tab="C#"
using Legate;
using Legate.Storage.InMemory;
using Legate.Workspace.Process;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

public static class TestHost
{
    public static readonly AgentId Agent = AgentId.Parse("01ARZ3NDEKTSV4RRFFQ69G5FAV");

    public static async Task<IHost> StartAsync(ScriptedModel model, Action<LegateBuilder> configure)
    {
        var builder = Host.CreateApplicationBuilder();
        var database = new InMemoryDatabase();
        builder.Services.AddSingleton<ISessionStore>(new InMemorySessionStore(database));
        builder.Services.AddSingleton<ISessionEventStore>(new InMemorySessionEventStore(database));
        builder.Services.AddSingleton<IChatClient>(model);
        builder.Services.AddLegate(legate =>
        {
            legate.Llm.AddProvider(model);
            legate.Agents.Add("test", agent =>
            {
                agent.Id = Agent;
                return agent;
            });
            legate.Workspace.UseRuntime(new ProcessWorkspaceRuntime(
                new ProcessWorkspaceRuntimeOptions { Root = Path.Combine(Path.GetTempPath(), "legate-tests") }, null, null));
            configure(legate);
        });

        var host = builder.Build();
        await host.StartAsync();
        return host;
    }
}
```

```fsharp title="TestHost.fs" tab="F#"
module TestHost

open System
open System.IO
open Legate
open Legate.Storage.InMemory
open Legate.Workspace.Process
open Microsoft.Extensions.AI
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open ScriptedModel

let agentId = AgentId.Parse "01ARZ3NDEKTSV4RRFFQ69G5FAV"

let start (model: ScriptedModel) (configure: LegateBuilder -> unit) =
    let configureTest (legate: LegateBuilder) =
        legate.Llm.AddProvider model |> ignore
        legate.Agents.Add("test", fun agent -> { agent with Id = agentId }) |> ignore
        let root = Path.Combine(Path.GetTempPath(), "legate-tests")
        let options = ProcessWorkspaceRuntimeOptions(Root = root)
        legate.Workspace.UseRuntime(ProcessWorkspaceRuntime(options, null, null)) |> ignore
        configure legate

    task {
        let builder = Host.CreateApplicationBuilder()
        let database = InMemoryDatabase()
        builder.Services.AddSingleton<ISessionStore>(InMemorySessionStore database) |> ignore
        builder.Services.AddSingleton<ISessionEventStore>(InMemorySessionEventStore database) |> ignore
        builder.Services.AddSingleton<IChatClient>(model) |> ignore
        builder.Services.AddLegate(Action<LegateBuilder> configureTest) |> ignore

        let host = builder.Build()
        do! host.StartAsync()
        return host
    }
```

## Test a tool

This test uses xUnit and the `OrderTools` source from [Give an agent tools](tools.md#turn-a-method-into-a-tool):

```csharp title="OrderToolTests.cs" tab="C#"
using Legate;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

public class OrderToolTests
{
    [Fact]
    public async Task The_model_receives_the_order()
    {
        var model = new ScriptedModel(
            ScriptedModel.Call("find_order", new { orderId = "A-100" }),
            ScriptedModel.Say("It shipped on Monday."));
        using var host = await TestHost.StartAsync(model, legate => legate.Tools.AddSource(new OrderTools()));
        var client = host.Services.GetRequiredService<SessionClient>();

        var session = await client.OpenSessionAsync(TestHost.Agent);
        var result = await client.PromptAndWaitAsync(session.Id, "Where is order A-100?");

        Assert.Equal(TurnStatus.Completed, result.Status);
        var toolResult = model.Received[1].SelectMany(message => message.Contents).OfType<FunctionResultContent>().Single();
        Assert.Contains("shipped on Monday", toolResult.Result?.ToString());
    }
}
```

```fsharp title="OrderToolTests.fs" tab="F#"
module OrderToolTests

open Legate
open Microsoft.Extensions.AI
open Microsoft.Extensions.DependencyInjection
open OrderTools
open ScriptedModel
open Xunit

[<Fact>]
let ``The model receives the order`` () =
    task {
        let model =
            new ScriptedModel(
                [
                    call "find_order" [ "orderId", "A-100" ]
                    say "It shipped on Monday."
                ]
            )

        use! host = TestHost.start model (fun legate -> legate.Tools.AddSource(OrderTools()) |> ignore)
        let client = host.Services.GetRequiredService<SessionClient>()

        let! session = client.OpenSessionAsync(TestHost.agentId)
        let! result = client.PromptAndWaitAsync(session.Id, "Where is order A-100?")

        let toolResult =
            model.Received[1]
            |> Seq.collect _.Contents
            |> Seq.pick (function
                | :? FunctionResultContent as content -> Some(string content.Result)
                | _ -> None)

        Assert.Equal(TurnStatus.Completed, result.Status)
        Assert.Contains("shipped on Monday", toolResult)
    }
```

`Received[1]` is the second model call, which contains the tool's result. That is what the real model would see.

F# compiles files in the order the project lists them: `OrderTools.fs`, `ScriptedModel.fs`, `TestHost.fs`, then the tests.

## Test an approval

```csharp title="ApprovalTests.cs" tab="C#"
using Legate;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

public class ApprovalTests
{
    [Fact]
    public async Task A_refund_does_not_run_when_refused()
    {
        var refunds = 0;
        var model = new ScriptedModel(
            ScriptedModel.Call("refund_order", new { orderId = "A-100" }),
            ScriptedModel.Say("I did not refund the order."));
        using var host = await TestHost.StartAsync(model, legate =>
        {
            legate.Tools.AddSource(new OneTool(AIFunctionFactory.Create(
                (string orderId) => { refunds++; return $"Refunded {orderId}."; }, "refund_order", "Refunds an order.")));
            legate.Permissions.UsePolicy(new AlwaysAsk());
        });
        var client = host.Services.GetRequiredService<SessionClient>();
        var session = await client.OpenSessionAsync(TestHost.Agent);

        var request = await Assert.ThrowsAsync<PermissionApprovalRequiredException>(
            () => client.PromptAndWaitAsync(session.Id, "Refund A-100."));
        var settled = client.WaitForSettleAsync(session.Id, TimeSpan.FromSeconds(10));
        await client.ReplyAsync(session.Id, new PermissionDecision(request.RequestId, PermissionDecisionKind.Deny));

        Assert.Equal(TurnStatus.Completed, (await settled).Status);
        Assert.Equal(0, refunds);
    }

    private sealed class AlwaysAsk : IPermissionPolicy
    {
        public PermissionVerdict Evaluate(PermissionRequest request) => PermissionVerdict.Ask;
    }

    private sealed class OneTool(AITool tool) : IToolSource
    {
        public Task<IReadOnlyList<AITool>> GetTools(ToolSourceContext context, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AITool>>([tool]);
    }
}
```

```fsharp title="ApprovalTests.fs" tab="F#"
module ApprovalTests

open System
open System.Collections.Generic
open System.Threading.Tasks
open Legate
open Microsoft.Extensions.AI
open Microsoft.Extensions.DependencyInjection
open ScriptedModel
open Xunit

type AlwaysAsk() =
    interface IPermissionPolicy with
        member _.Evaluate(_) = PermissionVerdict.Ask

type OneTool(tool: AITool) =
    interface IToolSource with
        member _.GetTools(_, _) = Task.FromResult<IReadOnlyList<AITool>>([ tool ])

[<Fact>]
let ``A refund does not run when refused`` () =
    task {
        let refunded = ResizeArray<string>()

        let refundOrder =
            AIFunctionFactory.Create(
                Func<string, string>(fun orderId ->
                    refunded.Add orderId
                    $"Refunded {orderId}."),
                "refund_order",
                "Refunds an order."
            )

        let model =
            new ScriptedModel(
                [
                    call "refund_order" [ "orderId", "A-100" ]
                    say "I did not refund the order."
                ]
            )

        use! host =
            TestHost.start model (fun legate ->
                legate.Tools.AddSource(OneTool refundOrder) |> ignore
                legate.Permissions.UsePolicy(AlwaysAsk()) |> ignore)

        let client = host.Services.GetRequiredService<SessionClient>()
        let! session = client.OpenSessionAsync(TestHost.agentId)

        let! request =
            Assert.ThrowsAsync<PermissionApprovalRequiredException>(fun () ->
                client.PromptAndWaitAsync(session.Id, "Refund A-100."))

        let settled = client.WaitForSettleAsync(session.Id, TimeSpan.FromSeconds 10.0)
        let refusal = PermissionDecision(request.RequestId, PermissionDecisionKind.Deny)
        let! _ = client.ReplyAsync(session.Id, refusal)
        let! result = settled

        Assert.Equal(TurnStatus.Completed, result.Status)
        Assert.Empty refunded
    }
```

Start `SessionClient.WaitForSettleAsync` before you reply. It only sees turns that settle while it is waiting.

## What to test elsewhere

A scripted model checks your code. It cannot tell you whether a real model picks the right tool or understands your instructions. Keep a few separate checks against the real model, and compare outcomes instead of exact wording.

To test recovery after a crash, use SQLite storage and stop the process for real. [Durability and recovery](durability.md) describes what to expect.
