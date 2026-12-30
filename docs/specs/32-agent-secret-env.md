# 32 — Agent secret environment variables

## 1. Goal & scope

Let the user give one agent a permanent secret, such as a GitHub token, a database password or a service's API key, in
the agent's own settings. The agent uses it in its sandbox commands as an environment variable, without seeing it,
just like a session secret (spec 30). The difference is that it doesn't end with the conversation.

Today the only way to give an agent a permanent secret variable is a sandbox template's `SecretEnvVars` (spec 09).
That means a template per agent, a container rebuild for every change, and a value that sits in the container's
environment, where every process can read it (spec 09 §8).

**In scope:**
- `SandboxSettings.SecretEnv` in the agent's config: environment variable name → workspace `Secret`
- delivery to `shell` commands and to the external CLI process, resolved at the moment of use
- listing the names in the agent's context
- the "uses agent secret" approval chip
- output redaction for these values
- secret usage tracking, packages, and the editor UI in **Agent settings → Sandbox & browser**
- **Keep for this agent** on the session secret card (spec 30 §11)
- docs

**Out of scope:**
- `{{secret:NAME}}` placeholders for agent secrets in `web_fetch` headers. These need allowed hosts per variable — §11.
- Terminals the user opens, stdio MCP servers (they have their own `SecretEnv`, spec 13), setup and startup scripts,
  and the browser. They don't get agent secrets, the same as session secrets (spec 30 §6.3).
- Agents without a sandbox. The section is only shown when the sandbox is on.

## 2. Depends on

- 05 (agent config, versions, packages), 06 (`shell`, `ContextBuilder`), 08 (CLI launch environment), 09 (`ExecRequest.Env`,
  templates), 15 (approval cards), 20 (secrets, usages, workspace packages), 30 (session secrets, redaction, name rules).
- Decisions: D5 (model keys stay out of sandboxes), D16, D87, and the new D92.

## 3. Concepts

Glossary: **Agent secret variable**.

- An **agent secret variable** is a name (an environment variable name such as `GITHUB_TOKEN`) mapped to a workspace
  `Secret` (spec 20) in one agent's config. The config holds only the secret's ID. The value stays encrypted in the
  secret store and is decrypted only when a command or a CLI launch needs it.
- Agent secret variables belong to the agent. Every conversation of that agent can use them. Guest agents in its
  conversations and its delegated children can't (they run with their own config).
- One workspace secret can back variables of many agents, and can also back other things (provider keys, MCP headers).

## 4. Data model

No new tables. The agent config gains one field. It is versioned with the rest of the config (spec 05), and it holds
references only:

```csharp
public sealed record SandboxSettings
{
    // … existing fields …
    /// <summary>Spec 32: environment variable name → workspace Secret ID, for this agent's sandbox commands.</summary>
    public Dictionary<string, Guid> SecretEnv { get; init; } = [];
}
```

| Rule | Error (`400`, config validation issue path `sandbox.secretEnv.<NAME>`) |
|---|---|
| At most 20 entries | `too_many_secret_env` |
| Name `^[A-Z][A-Z0-9_]{0,63}$`, not reserved (spec 30 §6.1 list, without the template-name rule) | `invalid_secret_name` |
| The secret exists in the workspace | `secret_not_found` (the usual missing-reference check of spec 05) |
| The sandbox is on, when the map isn't empty | `sandbox_required` |
| The secret isn't a model provider connection's API key (D5; the same check as templates, spec 09 §8) | `model_key_in_sandbox` |

A template variable with the same name is allowed. The agent's variable wins for the agent's commands (§6.2), and the
editor says so.

## 5. Contracts

```csharp
public interface IAgentSecretEnv                        // Otomo.Runtime, singleton
{
    // Name → value for one command or launch. Decrypts through ISecretStore; never cached longer than the call.
    // Registers the values with the redactor for the thread (§6.5) before returning them.
    Task<IReadOnlyDictionary<string, string>> ResolveAsync(Guid agentId, Guid threadId, CancellationToken ct);
}
```

- **No new endpoints.** The field travels with `GET/PUT /api/agents/{id}` like the rest of the config. Its values are
  secret IDs, never values.
- Spec 30's `POST /api/input-requests/{id}/secret` gains an optional `keepForAgent: boolean` (§6.7).

## 6. Behavior

### 6.1 Resolving
- `IAgentSecretEnv.ResolveAsync` reads the agent's **current** config version and decrypts each referenced secret.
  So a saved change takes effect at the next command, without a rebuild.
- A secret that was deleted, can't be decrypted, or is a model provider key (§8) is left out. The command still runs, and the tool result starts with
  a line saying `$NAME` isn't set because its secret is missing. The same text goes to the agent's log once per run.
- `Secret.LastUsedAt` is updated, debounced to once per minute (spec 20).

### 6.2 Delivery
- **`shell`** (foreground and `background`): `ExecRequest.Env` = agent secret variables, then the thread's session
  secrets on top (spec 30 §6.3). sandboxd sets them for that process and its children only. Process env overrides
  the container's, so an agent variable wins over a template variable with the same name.
- **External CLI agents** (spec 08): at every launch the variables go into the CLI process's `Env`, next to the
  API-key exception's variables. They don't go through tmpfs files, because they are known before launch. A change
  during a CLI turn takes effect at the next launch.
- Nothing is written to the container's environment, `/proc/1/environ`, the volume or the sandbox log.

### 6.3 Context and approvals
- `ContextBuilder` lists the agent's variable names in the `<session_secrets>` block (spec 30 §6.7), marked as agent
  settings, e.g. `GITHUB_TOKEN — agent setting; $GITHUB_TOKEN in shell commands`. The block now appears when either
  kind exists. Missing secrets are listed as `not set (missing secret)`.
- The approval card of a `shell` call shows the chip "uses agent secret GITHUB_TOKEN" for each referenced name
  (`$NAME`, `${NAME}`), like spec 30's chip.

### 6.4 Session secrets with the same name
- `request_secret` for a name that is an agent secret variable returns `{ status: "available", name, source: "agent" }`
  without asking, unless `replace` is true.
- With `replace: true`, it asks as usual. The provided session secret then wins in that conversation until it ends,
  because it goes on top in §6.2. The card says "overrides GITHUB_TOKEN from the agent's settings in this
  conversation".
- This replaces spec 30 §6.1's rule for template names only for agent variables. Template names stay refused.

### 6.5 Redaction
- Every value `ResolveAsync` returns is registered with `ISecretRedactor` for that thread under `[secret:NAME]`, with
  the same encodings as spec 30 §6.6.
- Registrations are kept in memory for 24 hours after the last use, and dropped earlier when the secret or the agent's
  `SecretEnv` changes.
- All of spec 30 §6.6's outputs are therefore scrubbed of agent secret values too, from the first use in a thread on.

### 6.6 Usages, deleting and packages
- `SecretService` usages list the agent (`kind: "agent"`) for every secret in its current config's `SecretEnv`. So
  Settings → Secrets shows "Used by agent Coder". Deleting such a secret gives the existing `409 secret_in_use`.
- **Agent packages** (spec 05 §5.2) export the variable names with an empty reference (`secretEnv: [GITHUB_TOKEN]`).
  Import drops them and warns, naming each variable to set again, like the API-key harness rule.
- **Workspace packages** (spec 20) turn the references into named secret placeholders and resolve them on import,
  like sandbox templates. Missing ones are listed in `missingSecrets`.

### 6.7 Keep for this agent (from a secret card)
- The session secret card (spec 30 §7) gets a checkbox **Keep for this agent**. It is off by default and only shown
  when the agent has a sandbox and the request came from that agent's own run.
- With `keepForAgent: true`, `POST …/secret` does three things:
  1. Provides the session secret as usual.
  2. Creates a workspace `Secret` of kind `Token`, named `<NAME> (<agent name>)`, with a number added if the name is
     taken.
  3. Saves a new agent config version with `SecretEnv[NAME] = <new secret>`. The version is attributed to the user,
     with the change note "Kept GITHUB_TOKEN from a conversation".
- If the config save fails, the new secret is deleted again. The session secret stays, and the response is `409` with
  `agent_config_changed`. The card says the value was provided but not kept.
- This is the one path where a value given in a conversation is stored, encrypted, in the database. Only the user's
  explicit choice can take it. Spec 30 §8's "where it isn't" applies to everything else.

## 7. UI

- **Agent settings → Sandbox & browser → Secret environment variables**, under the template picker:
  - Rows of `NAME` (monospace input) and a secret picker (the workspace secrets by name and hint, plus **New
    secret…**, which opens Settings → Secrets' create dialog in place and selects the new secret). Each row has
    remove.
  - A row whose name is also set by the template has the note "overrides the template's GITHUB_TOKEN".
  - A row whose secret is missing shows "secret missing", and the agent's status shows a warning issue.
  - The help text: "Set for this agent's shell commands and CLI runs, never in the container. The agent can use the
    values but won't see them. Anything running in its sandbox can read them while a command runs."
  - Hidden with "Turn on the sandbox to use secret variables" when the sandbox is off.
- **Settings → Secrets:** a secret's usages link to the agent's Sandbox & browser section.
- **Session secret card:** the **Keep for this agent** checkbox (§6.7). The answered line says "Provided GITHUB_TOKEN
  · kept for Coder" when it was kept.
- **Conversation → Secrets** dialog: a second list, "From the agent's settings", with names and a link to the agent's
  settings. It has no Forget button.

## 8. Configuration & security

- **D16:** only an authenticated user can set `SecretEnv` or tick "Keep for this agent". The workspace-control tools
  `create_agent` and `update_agent_config` refuse any change to `sandbox.secretEnv`, for every agent and even with
  approval, with `403 not_allowed_by_agent`. Otherwise a manipulated agent could ask the user to approve a patch
  that routes any workspace secret into a sandbox it controls. Other config changes by agents work as before (D31).
- **D5:** a model provider connection's key can't be mapped (`model_key_in_sandbox`), as with templates. The check runs
  on save and again at resolve time, so a secret that later becomes a provider key isn't delivered either.
- **Where the value is:** the secret store (encrypted, spec 20), the server's memory for the length of a call and as a
  redaction pattern (§6.5), and the process environment of the commands and CLI processes that use it.
- **Where it isn't:** the agent config, config versions, packages, thread entries, the harness, events, model
  context, logs, traces and diagnostics bundles. Backups contain it only inside the encrypted secret store, as for
  every secret.
- **Remaining risk:** the same as spec 30 §8 and template secrets. Code running in the sandbox during a command can
  read the value and send it anywhere the sandbox can reach. Because these values last, scoped and revocable tokens
  matter more. The guide says so. `docs/security.md` T7 lists agent secret variables next to session secrets.

## 9. Tasks

| ID | Task | Acceptance |
|---|---|---|
| AE-01 ✅ | This spec, D92, glossary entry, README row, cross-references in specs 05, 09, 20, 30 and `docs/security.md` | Docs merged |
| AE-02 ✅ | `SandboxSettings.SecretEnv`, validation (§4) including `model_key_in_sandbox`, missing-reference check, `not_allowed_by_agent` for workspace-control tools, secret usages (§6.6), agent and workspace package rules; OpenAPI client regenerated | Unit tests for every validation rule; usages list the agent and `409 secret_in_use` on delete; package round trips (agent: names dropped with a warning; workspace: placeholders resolved, missing listed) |
| AE-03 ✅ | `IAgentSecretEnv`, delivery to `shell` (foreground and background) and the CLI launch, the missing-secret line, `LastUsedAt`, context lines, approval chip, the `request_secret` rules of §6.4 | Integration tests with the fake sandbox: `ExecRequest.Env` has the variable, with a session secret on top when replaced; the CLI launch has it in `Env`; a deleted secret gives the note and no variable; a saved change applies to the next command; context and chip snapshots; the config version and thread entries don't contain the value |
| AE-04 ✅ | Redaction registrations (§6.5) | Tests: `shell` output that echoes the value or its base64 is stored as `[secret:NAME]`; registrations end when the secret changes; the no-leak search of spec 30 §10 extended to an agent secret |
| AE-05 ✅ | Editor section, Settings → Secrets usage link, the Conversation → Secrets "From the agent's settings" list | Vitest for the section (add, pick, create inline, override note, missing note, sandbox off); Playwright: set a variable, the next `shell` call sees it, the chat never shows the value |
| AE-06 ✅ | **Keep for this agent** (§6.7): checkbox, `keepForAgent`, secret creation, config version, rollback, answered line | Integration tests: kept → secret and version exist and the next run's command has it; config conflict → secret deleted, `409 agent_config_changed`, the session secret still works; Vitest for the checkbox |
| AE-07 ✅ | Docs: a section in `docs/guides/session-secrets.md` (keep a secret for an agent), `docs/guides/sandbox-templates.md` (template vs agent variables), `docs/security.md` T7 | Guide merged |

### 9.1 Implementation notes

- **AE-02:**
  - The name rules of spec 30 §6.1 moved to `Otomo.Core.Agents.SecretEnvNames`; `SessionSecretNames` adds only the template-name rule on top.
  - Secret variables are a sandbox requirement ("secret environment variables"), so a config without the sandbox gets the usual `sandbox_required` error on `sandbox.enabled`.
  - `AgentReferenceFacts.ModelKeySecrets` lists the referenced secrets that are a provider connection's key, for `model_key_in_sandbox`.
  - The refusal before the approval gate is a new tool contract, `IApprovalRefusal`. Native workspace-control tools implement it through `WorkspaceTool.Refuse`, and otomo's MCP server through `OtomoMcpTool.Refuse`, so CLI agents get the same answer. The calls check again after the merge, which also catches `sandbox: null`.
  - Users on `/mcp` (no agent caller) can set the field, like in the editor.
  - Agent packages list the names under `sandbox.secretEnv`. Workspace packages carry the placeholders in `agent-secret-env.json` (slug → name → placeholder). A workspace import with `overwrite` replaces the agent's variables with the resolved ones.
- **AE-03:**
  - `IAgentSecretEnv` lives in `Otomo.Runtime.SessionSecrets` and is scoped. Besides `ResolveAsync` it has `ListAsync` (names and whether each is usable, no decryption) for the context block, the approval chips and `request_secret`. The Server implementation `AgentSecretEnvService` reads the current config version and decrypts through `ISecretStore`, which logs the purpose and debounces `LastUsedAt`. A secret that fails to decrypt counts as missing.
  - `shell` always asks for the current variables, not the run's config, so a variable saved during a run applies to its next command. The missing-secret note is a text block before the result; `AgentSecretLog` logs each missing name once per run.
  - At a CLI launch the variables go into `ProcessStartSpec.Env`. They never replace the CLI's own variables, and a name that also comes through `EnvFiles` (session secrets, account files) is left to the file.
  - Context lines appear only when the sandbox is available. A name with a session secret in the conversation is listed once, as the session secret.
  - `ApprovalPayload.AgentSecrets` leaves out names a session secret overrides, which get the session chip instead.
  - `request_secret` reports `available` with `source: "agent"` only when the variable's secret is usable; otherwise it asks. Its payload has `overridesAgentSecret`, and the card shows the note.
- **AE-04:**
  - `IAgentSecretRedaction` is implemented by the session secret store, so one `ISecretRedactor` covers both kinds.
  - Every `ResolveAsync` registers the values it returns for the thread before handing them out, and the registration replaces the agent's earlier ones in that thread. A removed variable, another secret or a new value ends the old registration at the next command.
  - Changes are also seen without a next command:
    - `DataProtectionSecretStore` tells every `ISecretChangeListener` (new, in Core) after a value is replaced or a secret is deleted, whichever page or service did it.
    - `AgentService.SaveConfigAsync` ends the agent's registrations when `sandbox.secretEnv` differs from the previous version, and deleting the agent ends them too.
    - Deleting or archiving a thread ends its registrations, like its session secrets.
  - The 24 hours (`Otomo:SessionSecrets:AgentSecretRedactionHours`) count from the last resolve, and expired registrations are removed lazily on the next redaction or registration. Values are kept in zeroed-on-removal buffers like session secrets.
- **AE-05:**
  - The editor is `secret-env-editor.svelte`, under the template picker. Rows keep half-filled entries while typing; the config gets only complete rows. A map changed from outside (Discard changes, a reloaded version) replaces the rows.
  - **New secret…** opens `secret-create-dialog.svelte`, Settings → Secrets' create form as its own component, and selects the new secret. Settings → Secrets keeps its own form for now.
  - The template note compares the row names with the selected template's `secretEnvVars`.
  - "Secret missing" shows when the referenced ID isn't among the workspace secrets. The agent's status has no issue list, so the warning is the validator's `secret_not_found` on the row (an error, from AE-02) plus that note.
  - `SecretUsageDto` got an optional `section` (`sandbox` for a variable, `harness` for the external CLI's API key), so the "used by" chip opens the right section of the agent settings.
  - Conversation → Secrets lists the owner agent's variable names from its cached config when its sandbox is on, with a link to its Sandbox & browser section and no Forget.
- **AE-06:**
  - `SecretPayload.canKeepForAgent` is set when the request is planned: the agent has a sandbox, the server has an `IAgentSecretKeeper`, and the name is a valid variable name. `keepForAgent` on any other request is `400 keep_not_allowed`.
  - The order is: session secret stored, then `AgentSecretKeeper` (secret, then config version through `AgentService.SaveConfigAsync`), then the request answered. A failed save clears what it left tracked, deletes the new secret, and answers the request with `notKept: true`; the endpoint then returns `409 agent_config_changed`. A kept value answers with `keptForAgent: "<agent name>"`, which the card's answered line shows.
  - If the agent lost its sandbox since the request, that counts as a failed save.
  - The secret's description is "Kept for <agent> from a conversation". Names past 100 characters are cut with "…" before the number.
  - Agent config versions now record `CreatedByUserId` on every save (`db.Workspace.UserId`). Before, the save interceptor only stamped workspace entities, so versions never had a user. This is how "attributed to the user" is met.
- **AE-07:** the user guide is a section of `docs/guides/session-secrets.md` ("Keep a secret for an agent", with "Agent secret variables" under it), next to the session secrets the feature builds on. `docs/guides/sandbox-templates.md` compares template and agent variables in a table. `docs/security.md` T7 and its session secrets list name the keep path. The readme's feature row and guide index mention both.

## 10. Tests

- The no-leak test of spec 30 §10 gains a run that uses an agent secret variable. The value must not appear in the
  database outside the encrypted `secrets` table, nor in the harness storage, logs, traces, diagnostics bundles,
  agent and workspace packages, or the agent config versions.
- D16 test: `update_agent_config` and `create_agent` with `sandbox.secretEnv` get `403 not_allowed_by_agent` without
  asking for approval, for the caller's own config and for other agents'.
- D5 test: mapping a provider connection's key gives `model_key_in_sandbox` on save. A secret that becomes a provider
  key after saving isn't delivered.

## 11. Open questions / later

- `web_fetch` header placeholders for agent secret variables, with allowed hosts per variable (and per spec 30
  §6.5's rules).
- Agent secret variables for terminals the user opens, behind an explicit switch.
- Workspace-wide secret variables for every agent with a sandbox (a third layer between template and agent).
- The egress proxy (spec 09 §11) applies here as it does for session and template secrets.
