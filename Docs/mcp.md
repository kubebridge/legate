# Connect MCP servers

The Model Context Protocol (MCP) is a standard way for a program to offer tools. This page shows how to connect local and remote MCP servers and what happens when one of them fails.

## Load servers from a file

```bash
dotnet add package Legate.Mcp
```

```csharp tab="C#"
using Legate.Mcp;

legate.Tools.AddMcpServersFromConfig("mcp.json");
```

```fsharp tab="F#"
open Legate.Mcp

legate.Tools.AddMcpServersFromConfig "mcp.json" |> ignore
```

```json title="mcp.json"
{
  "mcpServers": {
    "files": {
      "command": "npx",
      "args": ["-y", "@modelcontextprotocol/server-filesystem", "/srv/shared"]
    },
    "tickets": {
      "url": "https://tickets.example.com/mcp",
      "headers": { "Authorization": "Bearer ${TICKETS_TOKEN}" }
    }
  }
}
```

An entry with `command` starts a local process and talks to it over standard input and output. An entry with `url` connects over HTTP. Set one of the two.

`${NAME}` is replaced with an environment variable in `command`, `args`, `env`, `url` and `headers`. If the variable is missing or empty, start-up fails and names it. Other forms, such as `${NAME:-default}`, are left as they are.

The model sees each tool as `server_tool`, for example `tickets_search`.

## Load servers from configuration

Use `AddMcp` to keep servers in `appsettings.json`, or to hide some of a server's tools:

```csharp tab="C#"
using Legate.Mcp;

legate.AddMcp(builder.Configuration);
```

```fsharp tab="F#"
open Legate.Mcp

legate.AddMcp(builder.Configuration) |> ignore
```

```json title="appsettings.json"
{
  "Legate": {
    "Mcp": {
      "Servers": [
        {
          "Name": "tickets",
          "Url": "https://tickets.example.com/mcp",
          "Overrides": {
            "DisabledTools": ["delete_ticket"],
            "DescriptionOverrides": { "search": "Searches open tickets by keyword." }
          }
        }
      ]
    }
  }
}
```

[Configuration](configuration.md#mcp) lists all the settings.

## When a server fails

All servers start with your application. If any one of them cannot start, Legate logs a warning and offers **no MCP tools at all**, including those from servers that are working. It does not try again until the application restarts.

The log message begins with "MCP tool source degraded to zero tools". Alert on it, because sessions otherwise carry on without the tools.

If you depend on several servers and want them to fail separately, write an `IToolSource` for the unreliable one.

## Security

> [!WARNING]
> A local MCP server inherits every environment variable of your application, including model provider keys. Only start programs you trust with them.

- Tools from MCP servers go through your [permission policy](approvals.md) like any other. Without a policy they all run.
- Policies match on the name the model sees, so a rule for `tickets_*` covers one server.
- Treat what a remote server returns as untrusted text. It reaches the model and can contain instructions.

## Try it with the sample server

The repository contains a small server that echoes text:

```bash
dotnet build samples/McpFixture/McpFixture.fsproj
export LEGATE_MCP_FIXTURE_DLL="$PWD/samples/McpFixture/bin/Debug/net10.0/McpFixture.dll"
dotnet run --project samples/LegateCli -- --scripted --mcp samples/LegateCli/mcp.json
```
