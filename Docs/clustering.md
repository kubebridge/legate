# Run on several servers

This page shows how to run one Legate application on three or more servers, so that sessions are spread between them and continue when one is lost. Each running copy is called a node.

## What a cluster does

Every session lives on one node at a time. You can call any node: it passes prompts and replies to the node that has the session, and `SessionClient.Subscribe` works from every node. A load balancer does not need sticky sessions.

When a node is lost, the others notice, take over its sessions and [recover the interrupted turns](durability.md#how-a-turn-is-recovered).

## What you need

- **Three nodes or more.** Nodes that lose contact with the majority stop working, so that two groups never run side by side. With two nodes there is no majority left after a failure, and the remaining node can stop too.
- **Postgres**, shared by all nodes. See [Store sessions](storage.md#postgres).
- **A workspace runtime of your choice.** `Legate.AspNetCore` does not add its default one in a cluster and refuses to start without. See [Workspaces](workspaces.md#choose-a-runtime).
- **The same setup everywhere**: agents with the same IDs, the same tools, policy and webhook destinations.
- **A private network.** Traffic between nodes is neither encrypted nor authenticated. Anything that can reach the port can act as a node.

Workspace files are not shared. If a session moves to another node, it starts there with an empty folder.

On Kubernetes, use [Deploy to Kubernetes](kubernetes.md) in place of the next section.

## Configure fixed servers

The first server starts the cluster, so it lists only itself:

```json tab="First server" title="appsettings.Production.json"
{
  "Legate": {
    "Cluster": {
      "Mode": "StaticSeeds",
      "Roles": [ "session" ],
      "RemotingHostname": "10.0.0.1",
      "RemotingPort": 4053,
      "SeedNodes": [ "10.0.0.1:4053" ],
      "JoinTimeout": "60s"
    }
  }
}
```

```json tab="Second and third server" title="appsettings.Production.json"
{
  "Legate": {
    "Cluster": {
      "Mode": "StaticSeeds",
      "Roles": [ "session" ],
      "RemotingHostname": "10.0.0.2",
      "RemotingPort": 4053,
      "SeedNodes": [ "10.0.0.1:4053" ],
      "MinimumMembers": 3,
      "JoinTimeout": "60s"
    }
  }
}
```

`RemotingHostname` is the server's own address, which the others use to reach it. `Roles` must contain `session`, or the node takes no sessions and never reports ready. With `MinimumMembers`, a node waits until that many nodes have joined before it finishes starting.

Start the first server, wait until it is ready, then start the others.

> [!WARNING]
> Change the first server's `SeedNodes` to the addresses of the **other** servers once the cluster is running. If it restarts while it lists only itself, it forms a second cluster on its own.

### If the first server does not start

Do not give the first server several seed nodes for its first start. In 0.1.3 a node waits `JoinTimeout` for the other seeds before it starts a cluster, and it also gives up starting after `JoinTimeout`. It then fails with "The cluster start timed out waiting for 1 Up members". A longer timeout does not help.

## Check that a node is ready

```csharp tab="C#"
builder.Services.AddHealthChecks();
builder.Services.AddLegate(builder.Configuration, legate => { /* ... */ });

var app = builder.Build();
app.MapHealthChecks("/ready");
```

```fsharp tab="F#"
builder.Services.AddHealthChecks() |> ignore
builder.Services.AddLegate(builder.Configuration, fun legate -> (* ... *) ()) |> ignore

let app = builder.Build()
app.MapHealthChecks "/ready" |> ignore
```

Call `AddHealthChecks` before `AddLegate`. Otherwise Legate's check is not added, and `/ready` always reports healthy.

A node is ready when it has joined, has the `session` role and can reach every other node.

## When a node is lost

1. The other nodes find that it no longer answers. From then on **all** nodes report not ready, because each has lost sight of one.
2. After `StableAfter`, 20 seconds by default, they remove the lost node and report ready again.
3. Its sessions open on other nodes. A turn that was running starts again once its claim has expired.

Allow for step 1 in your load balancer. If it stops sending traffic to every node that is not ready, your service is unreachable for that time. Many load balancers can be told to keep using the nodes when all of them fail the check.

A node that finds itself in the minority leaves the cluster. Its process keeps running, but it stays not ready until you restart it. Watch for that, or let your process manager restart a node that has not been ready for several minutes.

## Stop a node

A normal stop hands sessions over and waits for running turns, as described in [Shut down cleanly](durability.md#shut-down-cleanly). Restart one node at a time, and wait until all report ready before you stop the next.

[CSharpWebHost](../samples/CSharpWebHost) has a Docker Compose file with three nodes.
