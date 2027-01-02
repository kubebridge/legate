# Agent bundle template

An example of an agent bundle for Legate: a support agent with one skill and one sub-agent. Replace the texts with your own.

| File | Purpose |
|---|---|
| `AGENTS.md` | The agent: its settings at the top, its instructions below. |
| `.agents/skills/refunds/SKILL.md` | A skill. The agent loads it when it needs it. |
| `.agents/skills/refunds/limits.md` | A file that belongs to the skill. |
| `.agents/agents/reviewer/AGENT.md` | A sub-agent that the agent can give work to. |
| `README.md` | This file. Legate does not read it. |

Put the folder next to your application, for example in `agents/support`, and load it:

```csharp
legate.Agents.AddFromDirectory("agents/support");
```

```fsharp
legate.Agents.AddFromDirectory "agents/support"
```

The specification describes every file: https://legate.kubebridge.com/docs/agent-bundle-spec.html
