# Agent bundle specification

An agent bundle is a folder that defines one agent: its instructions, the skills it can load, and the sub-agents it can give work to. This page describes every file in the folder, and how to pack it as a [zip file](#zip-files). [Agents](agents.md#load-an-agent-from-a-folder) shows how to use one in your application, and there is a [template](#start-from-the-template) to start from.

## Folder layout

```text
support/
├── AGENTS.md
├── README.md
└── .agents/
    ├── skills/
    │   └── refunds/
    │       ├── SKILL.md
    │       └── limits.md
    └── agents/
        └── reviewer/
            └── AGENT.md
```

| Path | Purpose |
|---|---|
| `AGENTS.md` | The agent's name, settings and instructions. |
| `.agents/skills/<name>/SKILL.md` | A skill: instructions for one kind of task. |
| `.agents/skills/<name>/` | Any other files of that skill. Subfolders are allowed. |
| `.agents/agents/<name>/AGENT.md` | A sub-agent. |

Only `AGENTS.md` is required. Legate does not read anything else in the folder, so you can add files such as `README.md` for people.

## AGENTS.md

```markdown title="AGENTS.md"
---
name: support
description: Answers questions from customers of an online shop.
model: openai/gpt-4o-mini
version: 1.0.0
author: Your name
---

# Support

You answer questions from customers of an online shop.

- Answer in two or three sentences, in the customer's language.
- If you do not know something, say so. Never guess a price or a delivery date.
- Before you answer a question about a refund, load the `refunds` skill. Then give the question and your draft to the `reviewer` sub-agent, and correct what it finds.
```

The text below the settings is the agent's system prompt. The model gets it in every turn.

| Key | Required | Meaning |
|---|---|---|
| `name` | Yes | The agent's name. |
| `description` | No | What the agent does. Add it if [other agents](agents.md#let-an-agent-delegate) may call this one. |
| `model` | No | The model, written as `provider/model`. An agent without it uses the [default model](model-providers.md#choose-the-model). |

The agent can use every tool your application offers. A `tools` key is not allowed here, because it would have no effect. To limit the tools of an agent, [check the agent in your tool source](tools.md#offer-different-tools-to-different-agents).

## Skills

A skill holds instructions that the agent only needs for some tasks. Each skill has its own folder:

```markdown title=".agents/skills/refunds/SKILL.md"
---
name: refunds
description: Decides whether a customer gets a refund. Use it for every question about refunds and returns.
---

# Refunds

1. Find out what the customer bought and when it was delivered. Ask if they did not say.
2. Read `limits.md` and find the time limit for the product.
3. Within the limit, confirm the refund and say that the money arrives within five working days.
4. After the limit, refuse politely and name the limit. Do not offer exceptions.
```

| Key | Required | Meaning |
|---|---|---|
| `name` | Yes | The name of the skill's folder. |
| `description` | Yes | What the skill does and when to use it. |
| `allowed-tools` | No | The tools the skill needs. The agent sees them next to the description. They do not restrict it. |

Every turn starts with the names and descriptions of all skills. The agent decides from them which skill it needs, so say in the description which requests the skill is for. It then loads the whole file with the [`skill` tool](built-in-tools.md#tools-that-appear-by-themselves), which Legate adds.

### Files of a skill

Put longer tables, examples and scripts in files next to `SKILL.md`, and mention them by name as in the example. The agent sees a list of these files when it loads the skill, and reads them with the same tool. They must be text files.

To run a script, the agent also needs [tools that write files and run commands](workspaces.md#give-the-agent-file-tools). It reads the script from the skill and saves it in its workspace first.

## Sub-agents

A sub-agent does one piece of work for the agent and reports the result. Each one has its own folder:

```markdown title=".agents/agents/reviewer/AGENT.md"
---
description: Checks a draft reply about a refund. Give it the customer's question and the draft.
tools:
  - skill
---

You check replies to customers of an online shop. You get a question and a draft.

Load the `refunds` skill and compare the draft with its steps and time limits. List each mistake on its own line. If you find none, answer "No mistakes".
```

| Key | Required | Meaning |
|---|---|---|
| `description` | Yes | When to use the sub-agent and what to tell it. |
| `model` | No | The model, written as `provider/model`. Without it, the sub-agent uses the model of the agent that calls it. |
| `tools` | No | The only tools the sub-agent may use. Without it, the sub-agent can use the same tools as the agent. An empty list, `[]`, means no tools. |
| `name` | No | The name of the sub-agent's folder. |

The agent calls its sub-agents with the [`task` tool](built-in-tools.md#tools-that-appear-by-themselves), which Legate adds. A sub-agent gets its own instructions and the text of the task. It does not see the conversation, so the description should say what it needs to know.

Only the agent of this bundle can call these sub-agents, and it cannot call agents outside the bundle.

### Tool names

Write each tool in `tools` with the name the model sees. That is the name you gave [your own tool](tools.md), or the server and tool name of an [MCP tool](mcp.md), such as `tickets_search`. Add `skill` if the sub-agent should use the skills of the bundle.

If your application does not offer a tool on the list, Legate logs a warning and the sub-agent runs without it.

## Rules for all files

- The names of skill and sub-agent folders can have up to 64 lowercase letters, digits and single hyphens, for example `refund-policy`.
- Write `AGENTS.md`, `SKILL.md` and `AGENT.md` in exactly this case, on Windows and macOS too.
- Each of these three files starts with a `---` line, its settings as YAML, and another `---` line. Put quotes around a value that contains a colon followed by a space.
- Save files as UTF-8. Each file can have up to 256 KB.
- Keys that are not on this page are ignored. You can use them for your own notes, like `version` and `author` in the example.

## Zip files

A bundle can also be a zip file of the folder. `AGENTS.md` is then at the top of the zip file, or in a single folder at the top:

```bash
cd agents
zip -r support.zip support
```

In PowerShell on Windows, use `Compress-Archive agents/support agents/support.zip`.

Legate reads the zip file into memory and writes nothing to disk. `AGENTS.md` and the files in `.agents` can have up to 32 MB in total when they are unpacked. All other rules are the same as for a folder.

## When a file has a mistake

Legate checks the bundle when your application starts. If something is wrong, the application does not start, and the error names the file and what to change:

```text
The agent bundle file '/app/agents/support/AGENTS.md' has the model 'gpt-4o-mini'. Write it as provider/model, for example 'openai/gpt-4o-mini'.
```

While the application runs, changes to the files apply from the next turn. This includes a new version of a zip file. If a change contains a mistake, Legate logs an error and keeps using the last version that worked.

Legate logs a warning if it finds skills or sub-agents in `skills`, `agents` or `.agent` at the top of the bundle, because it only reads them from `.agents`.

## Start from the template

The [template](https://legate.kubebridge.com/docs/agent-bundle.zip) contains the example from this page. It names no model, so it works with any provider. You can also [look at it on GitHub](../samples/agent-bundle).

Unpack it in the folder of your project:

```bash
curl -O https://legate.kubebridge.com/docs/agent-bundle.zip
unzip agent-bundle.zip -d agents/support
```

Then load it where you configure Legate:

```csharp tab="C#"
legate.Agents.AddFromBundle("agents/support");
```

```fsharp tab="F#"
legate.Agents.AddFromBundle("agents/support")
```

[Load an agent from a folder](agents.md#load-an-agent-from-a-folder) explains how to change settings in code and how to ship the folder with your application.
