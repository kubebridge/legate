# Run an agent in your terminal

The repository has two terminal programs built on Legate. This page helps you run them, connect a model, and decide which one to copy from when you write your own.

## Get the source

```bash
git clone https://github.com/kubebridge/legate.git
cd legate
```

Both programs need the .NET 10 SDK.

| Sample | Purpose | Sessions |
|---|---|---|
| `LegateCli` | A small prompt loop with approvals and MCP tools. | In memory |
| `Dot` | A coding agent with file and shell tools, sub-agents and a full-screen view. | SQLite file |

Read [LegateCli](../samples/LegateCli) to see how little a host needs. Read [Dot](../samples/Dot) when you want to see how a host gives an agent access to files.

## Try it without a model

```bash
dotnet run --project samples/LegateCli -- --scripted
dotnet run --project samples/Dot/Dot.fsproj -- --scripted -p "hello"
```

`--scripted` replaces the model with fixed replies, so neither command uses a key or the network.

## Use a real model

The samples read the usual vendor variables and pass them to Legate:

```bash tab="Anthropic"
export ANTHROPIC_API_KEY="<your key>"
dotnet run --project samples/LegateCli -- --provider anthropic
```

```bash tab="OpenAI"
export OPENAI_API_KEY="<your key>"
dotnet run --project samples/LegateCli -- --provider openai --model openai/gpt-4o-mini
```

```bash tab="Google"
export GOOGLE_API_KEY="<your key>"
dotnet run --project samples/LegateCli -- --provider google
```

Reading `OPENAI_API_KEY` is something these samples do. The packages themselves read `Legate:Llm:Providers:<Name>:ApiKey`, as [Model providers](model-providers.md) describes.

> [!WARNING]
> Dot runs file and shell tools as you, in the current directory, and allows every call unless you start it with `--ask`. Run it in a folder whose contents you can afford to lose.

## LegateCli flags

| Flag | Default | Meaning |
|---|---|---|
| `--provider <id>` | `anthropic` | `anthropic`, `openai` or `google`. |
| `--model <provider/model>` | provider default | The model to call. |
| `--mcp <path>` | none | Load MCP servers from an `mcp.json` file. |
| `--resume <session-id>` | none | Attach to a session from this process. |
| `--scripted` | off | Use fixed replies. |
| `--wait-minutes <n>` | `5` | How long to wait for a turn. |

At the prompt you can type `/new [title]`, `/sessions`, `/resume <id-or-index>`, `/compact`, `/abort` and `/quit`. `/agent` is listed too, but the sample does not implement it.

LegateCli keeps sessions in memory, so `--resume` cannot find a session from an earlier run. Dot stores its sessions in `%APPDATA%/dot/dot.db` on Windows and `~/.config/dot/dot.db` elsewhere. Set `DOT_DB_PATH` to move the file.

## Attach an MCP server

```bash
dotnet build samples/McpFixture/McpFixture.fsproj
export LEGATE_MCP_FIXTURE_DLL="$PWD/samples/McpFixture/bin/Debug/net10.0/McpFixture.dll"
dotnet run --project samples/LegateCli -- --scripted --mcp samples/LegateCli/mcp.json
```

The fixture is a tiny local server for trying the connection. [Connect MCP servers](mcp.md) explains the file format and what happens when a server fails.

## Build your own

A terminal host needs the same registrations as the [Quickstart](quickstart.md), plus three things:

1. A loop that reads a line and calls `SessionClient.PromptAsync`.
2. A subscriber that prints events, as in [Events and the journal](events-and-journal.md).
3. An approval prompt, as in [Permissions and approvals](approvals.md).

To let the agent work on files in the user's folder, add file tools over a workspace. [Workspaces](workspaces.md#give-the-agent-file-tools) has a complete example.
