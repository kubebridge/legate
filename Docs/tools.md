# Give an agent tools

Tools let the model call your code. This page shows how to turn a .NET method into a tool, choose which tools an agent gets, and handle errors and long results.

## Turn a method into a tool

A tool comes from an `IToolSource`. The source returns the tools for one session, and `AIFunctionFactory` from `Microsoft.Extensions.AI` builds a tool from any method:

```csharp title="OrderTools.cs" tab="C#"
using System.ComponentModel;
using Legate;
using Microsoft.Extensions.AI;

public sealed class OrderTools : IToolSource
{
    public Task<IReadOnlyList<AITool>> GetTools(ToolSourceContext context, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<AITool>>(
        [
            AIFunctionFactory.Create(FindOrder, "find_order", "Looks up an order by its number."),
        ]);

    private static async Task<string> FindOrder(
        [Description("The order number, for example A-100.")] string orderId,
        CancellationToken cancellationToken)
    {
        await Task.Delay(10, cancellationToken); // Your database call goes here.
        return $"Order {orderId}: shipped on Monday.";
    }
}
```

```fsharp title="OrderTools.fs" tab="F#"
module OrderTools

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open Legate
open Microsoft.Extensions.AI

let findOrder (orderId: string) (cancellationToken: CancellationToken) =
    task {
        do! Task.Delay(10, cancellationToken) // Your database call goes here.
        return $"Order {orderId}: shipped on Monday."
    }

type OrderTools() =
    let findOrderTool =
        AIFunctionFactory.Create(
            Func<_, _, _> findOrder,
            "find_order",
            "Looks up an order by its number, for example A-100."
        )

    interface IToolSource with
        member _.GetTools(_, _) =
            Task.FromResult<IReadOnlyList<AITool>>([ findOrderTool :> AITool ])
```

Register the source:

```csharp tab="C#"
legate.Tools.AddSource(new OrderTools());
```

```fsharp tab="F#"
legate.Tools.AddSource(OrderTools())
```

The method name, parameter names and descriptions are what the model reads, so write them for the model. A `CancellationToken` parameter is filled in for you and is not shown to it.

In F#, a delegate keeps the parameter names of the function you give it, but not `[<Description>]` attributes. Explain each argument in the tool's description. The names are lost when you apply a function partially, or when a parameter is an interface or a class that others can inherit from. Wrap those functions in a lambda.

## Use your own services

Register the source by type and its constructor parameters are resolved from the container:

```csharp tab="C#"
legate.Tools.AddSource<CustomerTools>();
```

```fsharp tab="F#"
legate.Tools.AddSource<CustomerTools>()
```

```csharp tab="C#"
public sealed class CustomerTools(IHttpClientFactory http) : IToolSource
{
    public Task<IReadOnlyList<AITool>> GetTools(ToolSourceContext context, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<AITool>>(
        [
            AIFunctionFactory.Create(
                (string email, CancellationToken token) =>
                    http.CreateClient("crm").GetStringAsync($"customers?email={Uri.EscapeDataString(email)}", token),
                "find_customer",
                "Finds a customer by email address."),
        ]);
}
```

```fsharp tab="F#"
type CustomerTools(http: IHttpClientFactory) =
    let findCustomer =
        AIFunctionFactory.Create(
            Func<string, CancellationToken, Task<string>>(fun email cancellationToken ->
                let address = $"customers?email={Uri.EscapeDataString email}"
                http.CreateClient("crm").GetStringAsync(address, cancellationToken)),
            "find_customer",
            "Finds a customer by email address."
        )

    interface IToolSource with
        member _.GetTools(_, _) =
            Task.FromResult<IReadOnlyList<AITool>>([ findCustomer :> AITool ])
```

The source is a singleton. For a scoped service, such as an Entity Framework context, inject `IServiceScopeFactory` and create a scope inside the tool.

## Offer different tools to different agents

`GetTools` runs at the start of every turn and receives the tenant, agent and session. Return only what that session should have:

```csharp tab="C#"
public sealed class RefundTools(AgentId supportAgent) : IToolSource
{
    public Task<IReadOnlyList<AITool>> GetTools(ToolSourceContext context, CancellationToken cancellationToken)
    {
        if (!context.AgentId.Equals(supportAgent))
            return Task.FromResult<IReadOnlyList<AITool>>([]);

        return Task.FromResult<IReadOnlyList<AITool>>(
        [
            AIFunctionFactory.Create((string orderId) => $"Refunded {orderId}.", "refund_order", "Refunds an order."),
        ]);
    }
}
```

```fsharp tab="F#"
type RefundTools(supportAgent: AgentId) =
    let refundOrder =
        AIFunctionFactory.Create(
            Func<string, string>(fun orderId -> $"Refunded {orderId}."),
            "refund_order",
            "Refunds an order."
        )

    interface IToolSource with
        member _.GetTools(context, _) =
            let tools: AITool list = if context.AgentId = supportAgent then [ refundOrder ] else []
            Task.FromResult<IReadOnlyList<AITool>> tools
```

This is the only way to limit tools per agent in 0.1.3, because `Agent.ToolSelection` has no effect on ordinary sessions. Take the tenant from `ToolSourceContext.Tenant` when a tool reads customer data. Never let the model supply it as an argument.

If `GetTools` throws, the turn fails. When a tool's backend is unavailable, log the problem and return an empty list so the rest of the turn can go on.

## Decide who may call a tool

> [!WARNING]
> Without a permission policy, every tool runs as soon as the model asks for it. Set one before you add tools that change data or spend money.

[Permissions and approvals](approvals.md) shows how to refuse a call or ask a person first.

## Handle errors and long results

- An exception in a tool does not end the turn. The model receives `Error:` followed by the exception message and can try something else. Do not put secrets in exception messages.
- A result longer than 4,000 characters is cut and marked `[truncated]`. Return a page or a summary, and offer a second tool for details.
- Tools run one at a time, in the order the model asked for them.
- A tool has no time limit of its own. The turn's limit cancels its token, so pass the token on.
- After a crash, a turn can run again and repeat its tool calls. See [Tools may run twice](durability.md#tools-may-run-twice).

## Naming rules

A name may contain letters, digits, `_` and `-`, up to 128 characters. When two sources offer the same name, the one registered first wins. Avoid `task`, `finish`, `fail`, `ask_user` and `skill`, which Legate uses itself.

## Call an HTTP endpoint without writing a tool

An `AgentCustomTool` describes an HTTP endpoint that acts as a tool for one agent. It is stored as data, so you can add one without deploying code. The agent itself must be [stored in the same database](schedules.md#store-the-agent-in-the-database); for one that exists only through `Agents.Add`, `UpsertCustomTool` throws `AgentNotFoundException`.

```csharp tab="C#"
using Legate.Storage.Postgres;

IAgentCustomToolStore definitions = new PostgresAgentStore(new PostgresOptions { ConnectionString = connectionString });
legate.Tools.AddCustomTools(definitions);
```

```fsharp tab="F#"
open Legate.Storage.Postgres

let definitions: IAgentCustomToolStore =
    PostgresAgentStore(PostgresOptions(ConnectionString = connectionString))

legate.Tools.AddCustomTools definitions
```

```csharp tab="C#"
await definitions.UpsertCustomTool(TenantId.Default, agentId, new AgentCustomTool
{
    Tenant = TenantId.Default,
    AgentId = agentId,
    Name = "find_stock",
    Description = "Returns the stock level for a product code.",
    Endpoint = new Uri("https://inventory.example.com/tools/find-stock"),
    InputSchema = """{"type":"object","properties":{"code":{"type":"string"}},"required":["code"]}""",
    SigningSecret = secret,
    Enabled = true,
}, cancellationToken);
```

```fsharp tab="F#"
let findStock: AgentCustomTool =
    {
        Tenant = TenantId.Default
        AgentId = agentId
        Name = "find_stock"
        Description = "Returns the stock level for a product code."
        Endpoint = Uri "https://inventory.example.com/tools/find-stock"
        InputSchema = """{"type":"object","properties":{"code":{"type":"string"}},"required":["code"]}"""
        Headers = null
        SigningSecret = secret
        Enabled = true
        // The store sets the version and both times.
        RowVersion = 0UL
        CreatedAt = DateTimeOffset.MinValue
        UpdatedAt = DateTimeOffset.MinValue
    }

let! stored = definitions.UpsertCustomTool(TenantId.Default, agentId, findStock, cancellationToken)
```

Legate sends the arguments as a JSON `POST` and expects `{"content": "...", "isError": false}` back within 30 seconds. Each request carries `X-Legate-Signature: sha256:<hex>`, an HMAC-SHA256 of the body made with your secret. Note the colon: [webhooks](headless-sessions.md#check-the-signature) use an equals sign.

Private and loopback addresses are refused. To allow an internal host:

```csharp tab="C#"
legate.Tools.AddCustomTools(definitions, null, new SsrfGuardOptions { AllowList = ["inventory.internal"] });
```

```fsharp tab="F#"
let guard = SsrfGuardOptions(AllowList = ResizeArray [ "inventory.internal" ])
legate.Tools.AddCustomTools(definitions, null, guard)
```

## Next steps

- [Built-in tools](built-in-tools.md) lists what Legate supplies.
- [MCP servers](mcp.md) connects tools that somebody else wrote.
- [Workspaces](workspaces.md) gives an agent files and a shell.
