# Session secrets

Sometimes an agent needs a secret partway through a task, such as a GitHub token to push a branch, a database
password or an API key for a service. It can't ask for this in plain chat, where the value would end up in the
transcript and in the model's context. Instead it asks with a **secret card**. You type the value into a password
field, and the agent can **use** it without ever **seeing** it.

Spec: [`docs/specs/30-session-secrets.md`](../specs/30-session-secrets.md). Decision: D87.

## Giving an agent a secret

When an agent calls `request_secret`, a card appears in the chat and in the inbox. You also get a notification:
"{agent} needs a secret". The notification names the secret but never includes the agent's reason, because
notification channels are third parties. You can only provide a secret in the app.

The card shows:

- **The name** the secret will have, for example `GITHUB_TOKEN`. It is an environment variable name.
- **The agent says** — the agent's reason, in its own words. Treat it like anything else an agent writes: a
  prompt-injected agent can give a plausible reason too. Decline if the request doesn't fit what you asked it to do.
- **Where it may go**: the hosts that `web_fetch` may send it to (for example `api.github.com`), or "Only for sandbox
  commands".
- **The value** field. It hides what you type unless you click the eye icon. Values are never saved as a draft, and
  the field is emptied when you send it. Values shorter than 8 characters get a warning, because they are too short to
  be hidden reliably in output (see below).
- **Keep for**: 1 hour, 8 hours, 24 hours, or the lifetime the agent asked for (selected by default).

Click **Provide** to hand the secret over, or **Decline** to say no. The agent hears only that you declined. Once
answered, the card collapses to one line: "Provided GITHUB_TOKEN · expires 18:00 · Forget".

If the agent asks again for a name it already has, the card says it **replaces** the value you gave earlier.

If the agent already has a secret variable of that name in its settings (see below), it doesn't ask: the tool tells
it the variable is set. It asks only to replace it, for example because the token expired. The card then says the
value **overrides** the one from the agent's settings in this conversation.

## What the agent can and can't see

The agent knows the secret's **name**, its **expiry** and its **allowed hosts**. It never gets the value:

- **Sandbox commands.** In a native agent's `shell` commands the secret is an environment variable (`$GITHUB_TOKEN`),
  set only for that command and its child processes. File tools, terminals you open, stdio MCP servers and the browser
  don't get it.
- **External CLI agents** (Claude Code, Codex). The secret is in a file on a memory-only filesystem in the sandbox,
  `/run/otomo/secrets/<thread>/<NAME>`. From the CLI's next turn on, it is also a plain environment variable of the
  CLI. The file is deleted when the secret ends.
- **`web_fetch` headers.** The agent writes `{{secret:GITHUB_TOKEN}}` in a header value. The server fills in the value
  only after any approval, and only when the request goes to one of the secret's allowed hosts. A redirect to another
  origin drops that header. Placeholders anywhere else (the URL, the body, other tools) stay as text.
- **Output is scrubbed.** Before tool output is stored, shown or given to the model, every occurrence of the value is
  replaced with `[secret:NAME]`. For values of 8 or more characters this also covers their base64, URL-encoded and hex
  forms, and each line of a multi-line value such as a PEM key. The model's own tool arguments are scrubbed too.
- **Approval cards** show the command or request as the model wrote it (`$GITHUB_TOKEN`, `{{secret:…}}`), with a
  chip "uses session secret GITHUB_TOKEN".

The value is never stored in the database, the durable harness, thread entries, events, logs, traces, diagnostics
bundles, backups or exports. It lives only in the server's memory (zeroed when removed), in the environment of the
commands that use it, in the tmpfs files for external CLIs, and in the outgoing request of a filled-in header.

## The sandbox caveat

A session secret makes leaks much less likely, but it is not a sandbox-proof vault:

- **Anything running in the sandbox while a command runs can read the value** and send it anywhere the sandbox can
  reach: the command itself, a package it installs, a script it downloads. The card says so.
- **Scrubbing has limits.** A command that changes the value (reverses it, splits it, encrypts it) gets past the
  scrubbing, and short values can't be scrubbed reliably.
- **The allowed hosts apply to `web_fetch` only.** Sandbox commands can use the variable with any host the sandbox can
  reach.

What helps:

- Give agents tokens with the narrowest scope and the shortest lifetime that work, for example a fine-grained GitHub
  token for one repository.
- Keep `shell` under an approval policy (`Ask`). Calls that use a secret carry the "uses session secret" chip.
- Forget secrets when the task is done.

The full fix is the egress proxy (spec 09 §11). There, sandbox commands would see only placeholders, and the proxy would
add the real value for allowed hosts.

## Keep a secret for an agent

A session secret ends with the conversation. If the agent needs the same token in every conversation, keep it:

- On the card, tick **Keep for this agent** before you click **Provide**. The checkbox is only there when the agent
  has a sandbox.
- otomo provides the value for this conversation as usual. It also stores it as a workspace secret named
  `GITHUB_TOKEN (Coder)` and saves a new version of the agent's settings that sets `GITHUB_TOKEN` from that secret.
  The version is yours, with the note "Kept GITHUB_TOKEN from a conversation", so you can roll it back under
  **History**.
- The card collapses to "Provided GITHUB_TOKEN · kept for Coder".
- If the agent's settings can't be saved (for example it already has 20 secret variables), the new secret is deleted
  again. The value still works in this conversation, and the card says "not kept".

This is the only way a value you type into a conversation ends up in the database, encrypted like every other secret,
and only because you ticked the box.

### Agent secret variables

The kept value becomes one of the agent's **secret environment variables**, under **Agent settings → Sandbox &
browser**. You can also add them there directly: a variable name and a secret from **Settings → Secrets** (or **New
secret…** to create one in place). Spec: [`docs/specs/32-agent-secret-env.md`](../specs/32-agent-secret-env.md), D92.

- They are set for each of the agent's `shell` commands and each external CLI launch, never on the container. A change
  applies to the next command; nothing needs a rebuild.
- A session secret with the same name wins in its conversation.
- Output is scrubbed of their values from their first use in a conversation, like session secrets.
- Approval cards show the chip "uses agent secret GITHUB_TOKEN".
- **Conversation menu → Secrets** lists them under "From the agent's settings". There is no Forget there; change them
  in the agent's settings.
- If a variable's secret is deleted, commands run without it and the agent is told the variable isn't set.
- A model provider's API key can't be used as a variable, and agents can't set these variables themselves, not even
  with workspace control.

The sandbox caveat above applies to them too: anything running in the sandbox during a command can read them.

## Expiry and forgetting

A session secret belongs to one conversation and one agent. It ends:

- when it expires (at most 24 hours, set on the card),
- when you **Forget** it, on the collapsed card or under **Conversation menu → Secrets**,
- when the conversation is archived or deleted,
- when the server restarts, because the values exist only in its memory.

While a conversation has secrets, its header shows a small key badge with the count. Click it to open the list with
each secret's agent, expiry and hosts.

Cancelling a run doesn't forget its secrets, because you may want to continue. After a restart or an expiry, the
agent asks again when it needs the secret. Guest agents in the same conversation and delegated child conversations
never get it.

## Settings

Server configuration, section `Otomo:SessionSecrets`:

| Key | Default | Meaning |
|---|---|---|
| `DefaultTtlMinutes` | 480 | Lifetime when the agent doesn't ask for one |
| `MaxTtlMinutes` | 1440 | Longest lifetime anyone can choose |
| `MaxValueBytes` | 16384 | Largest value |
| `MaxPerThread` | 20 | Secrets per conversation |
| `MinRedactableLength` | 8 | Shortest value whose encodings are scrubbed too; shorter values get the warning |

To keep a secret permanently, tick **Keep for this agent** (above), add it under **Agent settings → Sandbox &
browser → Secret environment variables**, or put it into a sandbox template ([sandbox templates](sandbox-templates.md)
explains the difference). You can turn off `request_secret` per agent in the agent editor's tool
list.
