# Permissions and approvals

A permission policy decides what happens when the model asks to run a tool. This page shows how to allow, refuse, or pause for a person, and how to answer a paused turn.

## Set a policy

> [!WARNING]
> With no policy registered, every tool call runs. The `Legate:Permissions` settings do not change that by themselves.

A policy returns one of three verdicts for each call:

```csharp title="SupportPolicy.cs" tab="C#"
using Legate;

public sealed class SupportPolicy : IPermissionPolicy
{
    public PermissionVerdict Evaluate(PermissionRequest request) => request.ToolName switch
    {
        "find_order" or "find_customer" => PermissionVerdict.Allow,
        "refund_order" => PermissionVerdict.Ask,
        _ => PermissionVerdict.Deny("This tool is not enabled."),
    };
}
```

```fsharp title="SupportPolicy.fs" tab="F#"
module SupportPolicy

open Legate

type SupportPolicy() =
    interface IPermissionPolicy with
        member _.Evaluate(request) =
            match request.ToolName with
            | "find_order"
            | "find_customer" -> PermissionVerdict.Allow
            | "refund_order" -> PermissionVerdict.Ask
            | _ -> PermissionVerdict.Deny "This tool is not enabled."
```

```csharp
legate.Permissions.UsePolicy(new SupportPolicy());
```

`Evaluate` is synchronous and runs before every call, so keep it fast. After a refusal the model is told that the call was denied, and the turn goes on.

In 0.1.3 the policy receives the session, turn and tool name. `PermissionRequest.ArgumentPreview` and `PermissionRequest.ToolSourceId` are always empty, so you cannot decide on the arguments here. Check them inside the tool.

## Use configured rules instead

`RuleBasedPermissionPolicy` reads patterns from options:

```csharp
legate.Permissions.UsePolicy(new RuleBasedPermissionPolicy(new PermissionsOptions
{
    DefaultDecision = PermissionDecisionKind.Deny,
    Rules =
    [
        new PermissionRuleOptions { ToolPattern = "find_*", Decision = PermissionDecisionKind.AllowOnce },
        new PermissionRuleOptions { ToolPattern = "tickets_*", Decision = PermissionDecisionKind.AllowOnce },
    ],
}));
```

The first matching rule wins. `*` matches any text and `?` one character. Rules can allow or deny. They cannot ask a person, which needs a policy of your own.

Two more policies are included. `AllowAllPermissionPolicy` allows everything. `AskForWritesAndExecPermissionPolicy` asks for tools named `write_file`, `write_binary_base64`, `edit_file` and `exec`, and allows the rest.

## Answer a request

When the verdict is `Ask`, the session moves to `WaitingForInput` and records a `PermissionRequestedEvent`. Answer with `SessionClient.ReplyAsync`:

```csharp
await client.PromptAsync(session.Id, "Refund order A-100.");

await foreach (var evt in client.Subscribe(session.Id, 0L, cancellationToken))
{
    if (evt is PermissionRequestedEvent request)
    {
        Console.Write($"Run {request.ToolName}? [y/N] ");
        var decision = Console.ReadLine() == "y" ? PermissionDecisionKind.AllowOnce : PermissionDecisionKind.Deny;
        await client.ReplyAsync(session.Id, new PermissionDecision(request.RequestId, decision));
    }

    if (evt is TurnCompletedEvent or TurnFailedEvent or TurnAbortedEvent)
        break;
}
```

| Decision | Effect |
|---|---|
| `AllowOnce` | Runs this call. The next one asks again. |
| `AllowForSession` | Runs it, and stops asking about this tool in this session. |
| `Deny` | Refuses this call. The next one asks again. |

A reply with the wrong `RequestId`, or one that arrives when nothing is waiting, throws `ReplyMismatchException`.

### Show the arguments

The event names the tool but not its arguments, and the arguments are only recorded after the call has run. An approver sees "refund_order" and no order number. Until that changes, put the details where a person can check them: let the agent create a draft with one tool, show that draft in your application, and ask for approval on a second tool that carries it out.

## Do not use `PromptAndWaitAsync` with approvals

`SessionClient.PromptAndWaitAsync` cannot show a request to anyone. It throws `PermissionApprovalRequiredException`, which carries the request ID, and leaves the turn waiting. You can still reply. In code that runs unattended, use a policy that never asks.

## Set a time limit

A request expires after five minutes and the turn then fails. To allow more time:

```json title="appsettings.json"
{
  "Legate": {
    "Permissions": { "AskTimeout": "1h" }
  }
}
```

A waiting turn survives a restart when sessions are stored in SQLite or Postgres. After a restart the time limit no longer applies, and answering runs the turn again from its prompt. Earlier tool calls in that turn can then repeat.

## Tools that skip the policy

The tools Legate handles itself never reach your policy: `task`, `finish`, `fail`, `ask_user` and `skill`. Calls made by a sub-agent do go through it.
