# 33 — Mistral models (API key provider and Vibe CLI)

## 1. Goal & scope

Let the user run agents on Mistral models in the two ways otomo offers for other vendors (issue #36):

1. **API key:** a native `Mistral` model provider for native agents (spec 04), talking to Mistral's API directly.
2. **Subscription:** Mistral's **Vibe CLI** (`vibe`) as a third external CLI harness next to Claude Code and Codex
   (spec 08), signed in once for the workspace as a CLI account (spec 28).

Today Mistral works only indirectly, through OpenRouter or an `OpenAICompatible` connection pointed at Mistral, which
misses reasoning, capability discovery, prices and Mistral's error codes.

**In scope:**
- `ProviderKind.Mistral`: chat, embeddings, model discovery with capabilities, regional endpoints, reasoning, error
  classification, catalog prices, the provider dialog
- `ModelCallErrorKind.QuotaExceeded` for "budget / credits used up" answers (Mistral `402`, and the same answer from
  other providers)
- `ExternalCliKind.Vibe`: install, version checks and updates, CLI accounts by key, the run (start, resume, streaming
  output, usage), otomo's MCP server, limits, the fake CLI and golden tests, an agent template, the harness and
  account UI
- docs

**Out of scope:**
- Speech to text with Voxtral (spec 29 §11 lists providers; later).
- Mistral's Agents, Conversations, Libraries, Batch and OCR APIs. otomo has its own loop, knowledge and files.
- `AskOtomo` approvals for Vibe (§6.9) and account sign-in through `vibe-acp`. Both are in §11.
- FIM (code completion) models as chat models.

## 2. Depends on

- 04 (adapters, catalog, error classification, provider dialog), 08 (external harness, run task, mapping, approvals),
  28 (CLI accounts, account helper, limits, versions and updates), 09 (sandbox images), 18 (usage), 19 (onboarding).
- Decisions: D4 (subscriptions only through the vendor's CLI), D5 and its CLI API-key exception (spec 08), D89–D91
  (side-by-side CLI installs, automatic updates, pins), and the new D93.

## 3. Concepts

Glossary: **Vibe CLI**, **Mistral allowance**.

- **Mistral allowances.** Mistral's paid plans (Pro, Max, Team) include two separate monthly allowances: the **Vibe
  allowance** (Vibe Code, the Studio playground, the Vibe CLI) and the **API allowance** (your own apps and third-party
  tools). Free mode has only the Vibe allowance. When one runs out, the organization's pay-as-you-go settings decide
  what happens next. So:
  - a `Mistral` provider connection with an API key from that organization draws on the **API allowance**;
  - a **Vibe** CLI account with a key from **chat.mistral.ai › Code › Extensions › Vibe CLI** draws on the **Vibe
    allowance**. That key works with Free mode too.
- **Vibe CLI.** Mistral's coding agent CLI (`vibe`, PyPI `mistral-vibe`, Python ≥ 3.12). Its headless mode (`vibe -p`)
  always authenticates with `MISTRAL_API_KEY`, even when the user has signed in interactively. So a Vibe CLI account is
  a key, and no browser sign-in happens in a sandbox.

## 4. Data model

No new entities or columns. Enums are stored as strings, so new members need no migration (`./scripts/ef.sh check`
must stay clean).

- `ProviderKind` gets `Mistral`.
- `ExternalCliKind` gets `Vibe`.
- `ModelCallErrorKind` gets `QuotaExceeded`.
- `CliInstallSpec` (spec 28 §5.4) gets `Manager`: `Npm` (default, today's behavior) or `Uv`, and `PackageIndex` for
  release checks: `Npm` or `PyPI`.
- `known-models.json` (spec 04 §4) gets Mistral entries (§6.3) and its `version` goes up.

## 5. Contracts

### 5.1 Mistral adapter

```csharp
/// ProviderKind.Mistral (spec 33 §6.1). Chat Completions against the connection's region, embeddings, discovery.
public sealed class MistralAdapter : OpenAISdkAdapter
{
    public const string GlobalBaseUrl = "https://api.mistral.ai/v1";
    public const string EuBaseUrl = "https://api.eu.mistral.ai/v1";
    public const string UsBaseUrl = "https://api.us.mistral.ai/v1";
}
```

- `BaseUrl` is optional for `Mistral`. Empty means `GlobalBaseUrl`. The dialog offers the three as choices; any other
  `https` URL is accepted too (a proxy such as LiteLLM in front of Mistral).
- Requests go through a `MistralRequestPolicy` on the SDK's pipeline (§6.1). Responses go through
  `MistralChatClient`, a delegating `IChatClient` that turns thinking chunks into `TextReasoningContent` (§6.2).

### 5.2 Vibe adapter

```csharp
/// ExternalCliKind.Vibe (spec 33 §6.5–6.10).
public sealed class VibeAdapter : ExternalCliAdapterBase
{
    // Install: uv tool install mistral-vibe==<version> into the account/agent root (D93).
    // AccountSpec: ApiKeyEnv = "MISTRAL_API_KEY", no subscription sign-in.
    // BuildFiles: $VIBE_HOME/config.toml with otomo's MCP server and the tool permissions (§6.7, §6.9).
    // BuildStart / ResumeCommand: vibe -p … --output streaming --output-dir <run dir> (§6.6).
    // Map: one streaming line → run events (§6.8); export.json → usage (§6.8).
}
```

### 5.3 Endpoints

No new endpoints. Existing ones accept the new enum members:

- `POST /api/providers` with `kind: "Mistral"`: `baseUrl` optional, `apiKey` required.
- `POST /api/cli-accounts` with `cli: "Vibe"` and `auth: "ApiKey"`. `auth: "Subscription"` for Vibe is
  `400 subscription_not_supported` with a message that points to the Vibe CLI key page.
- `PUT /api/agents/{id}/config` with `harness.externalCli.cli: "Vibe"`.

## 6. Behavior

### 6.1 Chat requests

Mistral's native `POST /v1/chat/completions` is close to OpenAI's Chat Completions, but its request schema rejects
unknown fields. The adapter uses the OpenAI SDK's Chat Completions client (like `OpenRouter`) with a request policy that
rewrites the JSON body before it is sent:

| OpenAI field | Mistral |
|---|---|
| `stream_options` | removed (Mistral sends `usage` on the last chunk anyway) |
| `max_completion_tokens` | `max_tokens` |
| `seed` | `random_seed` |
| `user`, `store`, `metadata`, `service_tier: "auto"` | removed |
| `tool_choice: "required"` | kept (Mistral accepts `required` and `any`) |
| `reasoning_effort` | kept, values mapped (§6.2) |
| message `name` | removed |

- Tool call IDs from Mistral are passed back unchanged. IDs otomo makes up itself (none today) must be 9 alphanumeric
  characters, the shape Mistral uses; the adapter test checks that a history with Mistral's IDs round-trips.
- `finish_reason` `model_length` maps to `ChatFinishReason.Length`, `error` to a `ModelCallException(Unavailable)`.
- `FunctionCall.arguments` can come back as a JSON object instead of a string; the response handler turns it into a
  string before the SDK parses it.
- Usage comes from the final chunk, including `prompt_tokens_details.cached_tokens`.
- Check at implementation time whether Mistral's OpenAI-compatible endpoint (`/openai/v1`, public preview when this spec
  was written) has left preview. If it has and covers reasoning, the adapter may use it and drop the policy; record the
  choice in §9.1.

### 6.2 Reasoning

- Discovery marks a model `SupportsReasoning` when its `capabilities.reasoning` is true or it lists `reasoning_efforts`.
- `ModelSelection.ReasoningEffort` (spec 05) maps to `reasoning_effort`: `Low` → `low`, `Medium` → `medium`, `High` →
  `high`, `None` → `none`. `Default` sends nothing. A level the model doesn't list in `reasoning_efforts` is replaced
  by the nearest one it lists (a model that rejects `none` gets its lowest level). The guard of spec 04 still drops the
  option for models without `SupportsReasoning`.
- With reasoning on, Mistral returns `message.content` as an array of chunks:
  `[{"type":"thinking","thinking":[{"type":"text","text":…}]},{"type":"text","text":…}]`. When streaming, the deltas
  are lists of thinking chunks, then a closing thinking chunk with the first text chunk, then plain string deltas.
  `MistralChatClient` reads these (a response handler turns the array into a string plus a side channel the client
  reads, so the SDK's parser never sees an array) and emits `TextReasoningContent` for thinking and `TextContent` for
  text. Thinking never ends up in the answer text.
- Thinking isn't sent back in later requests. The history keeps only the text and tool calls.

### 6.3 Discovery and prices

- `GET /v1/models` lists the models with `capabilities`. A model is listed as:
  - a chat model when `capabilities.completion_chat` is true: `SupportsTools` = `function_calling`, `SupportsVision`
    = `vision`, `SupportsReasoning` as in §6.2, `ContextWindow` = `max_context_length`;
  - an embedding model when `capabilities.embedding` is true (`mistral-embed`, `codestral-embed`);
  - not at all otherwise (OCR, moderation, classification, audio-only and FIM-only models).
- Aliases (`mistral-large-latest` and so on) are listed as Mistral returns them. A model whose `deprecation` date has
  passed is hidden like a model that vanished (spec 04 §5.4); one with a future date is listed normally (showing the
  date is in §11).
- Mistral publishes no machine-readable prices. `known-models.json` gets entries for the models on
  https://docs.mistral.ai/inference/pricing at implementation time, with `pricesAsOf`. Models without an entry have
  no price: usage records their tokens and a cost of `null`, like other unknown models. Regional endpoints cost 1.1×;
  the adapter multiplies catalog prices by 1.1 for `EuBaseUrl` and `UsBaseUrl` connections.
- Embeddings use `POST /v1/embeddings` (OpenAI-shaped) with the SDK's embeddings client. Batch size 96 (default).

### 6.4 Errors

`ModelErrorClassifier` learns Mistral's error body (`{"object":"error","message","type","code","raw_status_code"}`,
or `{"detail": …}` for `401` and `422`):

| Mistral | `ModelCallErrorKind` |
|---|---|
| `401` (`Invalid API Key`) | `AuthFailed` |
| `400` code `3059` (`invalid_request_prompt_too_long`) | `ContextTooLong` |
| `402` codes `2303` (API budget exhausted), `2304` (Vibe budget exhausted), `2308` (out of credits), `2314` (no API usage on the plan), and any other `402` | `QuotaExceeded` (new) |
| `429` code `1300`, `3505`, `3801`; `503` | `RateLimited` / `Unavailable` (retried, `Retry-After` honored) |
| `422` | `InvalidRequest` |

- `QuotaExceeded` is not retried. Its message says which budget ran out and that the organization's billing settings
  decide what happens next, without the raw body. The agent loop (spec 06 §5, step 8) treats it like `RateLimited`
  after retries: the next model in `[Primary, ...Fallbacks]` with `notice(model_fallback)`; none left → fail
  `provider_quota_exceeded`. Spec 06 gets this line in MI-02.
- Other providers' `402` answers (OpenRouter out of credits) are classified `QuotaExceeded` too.

### 6.5 Installing Vibe (D93)

Vibe is a Python package, not an npm package. The account helper of spec 28 §5.3 (side-by-side installs, smoke test,
atomic switch, previous version kept) gets a second install manager:

- `Manager = Uv`: `uv tool install --python 3.12 mistral-vibe==<version>` with `UV_TOOL_DIR` and `UV_TOOL_BIN_DIR`
  inside the version's folder under the account root (`/var/otomo/cli-accounts/<slug>/versions/<version>`) or the agent
  root (`~/.local/lib/otomo-cli`). The smoke test runs `vibe --version` and `vibe --help` and checks that `--output`
  and `--prompt` are listed.
- The sandbox base image gets `uv` (a static binary, pinned by version and checksum, like the other tools in the
  Dockerfile). Python itself is downloaded by uv on first install into the version folder, so images don't grow by a
  Python runtime and each Vibe version keeps the Python it was tested with.
- Release checks (spec 28 §6.12) read `https://pypi.org/pypi/mistral-vibe/json` for `PackageIndex = PyPI`: the
  latest non-yanked release and its upload time. Versions follow PEP 440; prereleases are ignored like npm's.
- `TestedVersions` starts at the version the golden fixtures were recorded with. `scripts/cli-compat.sh` and the daily
  compatibility workflow (D91) get a `vibe` line.
- `VIBE_HOME` is per agent (`/home/agent/.vibe`), so sessions and logs stay with the agent; the account provides only
  the install and the key.

### 6.6 Runs

Start:

```bash
vibe -p --prompt-file <tmpfs prompt file> --output streaming --output-dir <run dir> \
  --session-id <run's session UUID> --workdir /home/agent/workspace --trust \
  [--model <alias>] [--max-turns <MaxSteps>] [--max-price <MaxCostUsd>] \
  --approval-policy <accept-edits|auto-approve> --system-prompt-file <tmpfs instructions file>
```

- Follow-up messages resume with `--resume <session UUID>` instead of `--session-id`. The session ID is the run's
  external session ID of spec 08 §6.2, so a restarted server resumes the same conversation.
- The prompt and instructions go through tmpfs files (like session secret files, spec 30), not the command line.
- `MISTRAL_API_KEY` comes from the CLI account's key, set only in the CLI process's environment (spec 08's API-key
  exception to D5), and replaced with `[redacted]` in every output line and in the stderr tail.
- `--max-turns` and `--max-price` come from the agent's limits (spec 05), so Vibe stops itself at the same point
  otomo would.
- Exit codes (as documented by Vibe; confirmed with the recorded fixtures in MI-06): `0` finished; `1` config error (a missing or rejected key → the account is marked `NeedsSignIn` with "The
  Vibe key was rejected"); `2` the API failed after Vibe's retries; `3` a limit, the length or a refusal; `4` aborted.
  Anything but `0` and `4` fails the run with the last `notice` of level `error` or the stderr tail.

### 6.7 otomo's MCP server

`BuildFiles` writes `$VIBE_HOME/config.toml` for the run (merged with nothing; the agent's own config file isn't
used):

```toml
[[mcp_servers]]
name = "otomo"
transport = "streamable-http"
url = "<bridge URL>/mcp"
[mcp_servers.auth]
headers = { "X-Otomo-Run" = "<run id>" }
```

Vibe names these tools `otomo_<tool>`. The mapper strips the prefix like it strips `mcp__otomo__` for Claude Code.
The exact TOML keys are checked against the recorded Vibe version in MI-06 and the example is corrected then if
needed.

### 6.8 Mapping

`--output streaming` writes one JSON line per history entry once it is complete (camelCase fields):

| Line | otomo |
|---|---|
| `type: "message"`, `role: "assistant"`, `outcome: "committed"` | `assistant.message` text (whole, not streamed) |
| `type: "message"` with `outcome: "discarded"`, or `role` ≠ `assistant` | ignored |
| `type: "reasoning"` | `Reasoning` of the next assistant entry (`text`, else the joined `summary`) |
| `type: "effect"` | a `cli.<toolName>` tool call (`detail.input` as arguments, `title` as its label) and, for `state.status` `completed` / `failed` / `cancelled` / `skipped`, its `tool.result` (`outputText`, or `error.message`). `error.code: "tool_denied"` shows "Vibe denied this tool: it needs approval" |
| `type: "notice"` | `level: "error"` → `error` entry; `warning` / `info` → run log only |
| `type: "agent_result"` | a `cli.subagent` tool result |
| `callback`, `checkpoint` | ignored |

- Tool calls of otomo's MCP server (`otomo_*`) are not shown twice: the MCP call already has its own tool call row
  (spec 08 §6.3).
- Usage isn't in the stream. After the process exits, the run reads `<run dir>/export.json`: `usage.input_tokens`,
  `output_tokens`, `cached_input_tokens` and `cost_usd` become the run's usage record (`ProviderKind.Mistral`, the
  model from the session). `cost_usd` is Vibe's own estimate from its model prices; spec 28 §6.9's "value at API
  prices" uses the catalog's prices (§6.3) when the model has an entry, and Vibe's figure otherwise.
- `export.json` also gives `stop_reason` and `error`, which the run uses for its final status when the stream ended
  without an error notice.

### 6.9 Approvals

Headless Vibe denies every tool call that needs approval; it can't ask otomo. So:

| Agent's `PermissionMode` | Vibe |
|---|---|
| `AcceptEdits` (default for Vibe) | `--approval-policy accept-edits`, plus the shell tool set to `always` in the run's config: file edits and shell commands run; the container is the boundary, as for Codex |
| `BypassAll` | `--auto-approve` |
| `AskOtomo` | not supported: runs as `AcceptEdits`, and the validator warns `external_cli_no_approvals`, exactly as for Codex today; the harness section shows the same hint |

The agent's otomo tools still go through otomo's approval gate, because they are calls to otomo's MCP server.

### 6.10 Accounts and limits

- A Vibe CLI account has `Auth = ApiKey` only. The add dialog asks for the key and links to
  `https://chat.mistral.ai` (Code › Extensions › Vibe CLI), with the note: "Uses your plan's Vibe allowance. A Studio
  API key works too, but draws on the API allowance."
- There is no usage-limit endpoint to read (spec 28 §6.7's `ReadLimitsAsync` returns nothing for Vibe). A run that
  fails with `2304` (Vibe budget exhausted), `2303`, `2308`, `2314` or another `402` marks the account `LimitReached`
  until the next calendar month (UTC) or until the user clears it, and sends the `CliLimit` notification. Other agents
  on that account then fail fast with the same message, as for the other CLIs.

### 6.11 Templates and onboarding

- A built-in agent template `vibe` ("Mistral Vibe coder"), like `claude-code`: external CLI `Vibe`, the workspace's
  Vibe account, `AcceptEdits`, sandbox on.
- Onboarding (spec 19) lists Vibe next to Claude Code and Codex, and `Mistral` next to the other providers.

## 7. UI

- **Settings → Model providers → Add provider:** a `Mistral` kind with:
  - API key (required), with "Keys from a Pro, Max or Team organization draw on its API allowance first."
  - **Region:** Global (default), EU, US, or Custom URL; EU and US say "Costs 10% more; only models hosted there."
  - The kind icon is the generic one; vendor logos aren't used (spec 04 §7).
- **Model picker:** Mistral models show tools, vision and reasoning badges from discovery.
- **Settings → CLI accounts:** **Connect Vibe** next to Claude Code and Codex. The card shows the key's hint, the
  installed version, updates and pins like the others, and no plan-limit bars.
- **Agent settings → Harness:** `Vibe` in the CLI list; "Ask otomo" with the same "runs as Accept edits" hint as Codex; the model field
  suggests `mistral-large-latest`, `mistral-medium-latest` and `devstral-latest` and accepts any alias.

## 8. Configuration & security

- **D5:** the `Mistral` provider's key never enters a sandbox. A Vibe account's key does, but only in the CLI
  process's environment, like Claude Code's and Codex's API-key mode (spec 08), and it is scrubbed from all output.
  The two are separate secrets; using the same key for both is the user's choice, and the editor says that a Studio
  API key in a Vibe account is visible to the CLI.
- **D16:** Vibe's output, tool results and notices are untrusted text, like the other CLIs'.
- **Supply chain:** `uv` is pinned by version and checksum in the image. `mistral-vibe` is installed by exact version
  from PyPI; uv verifies the hashes PyPI publishes. Release checks never install anything by themselves unless the
  account's update policy says so (D90).
- **`--trust`** only tells Vibe to load a project `.vibe/config.toml` from the workspace. Since otomo writes its own
  `VIBE_HOME` config and the workspace belongs to the agent, this adds no new trust; it avoids an interactive prompt.
- Configuration: none new. Model prices live in the catalog; regions in the connection's base URL.

## 9. Tasks

| ID | Task | Acceptance |
|---|---|---|
| MI-01 ✅ | This spec, D93, glossary entries, README row and milestone, issue #36 linked | Docs merged |
| MI-02 ✅ | `ProviderKind.Mistral`, `MistralAdapter` (regions, request policy §6.1, embeddings, discovery §6.3), registration, base-URL rules, `ModelCallErrorKind.QuotaExceeded` and the error table (§6.4) | Adapter contract tests with recorded fixtures under `tests/fixtures/providers/mistral/`: chat, streaming with usage, tool calls round trip, object arguments, embeddings, discovery mapping, every row of §6.4; the request body never contains a field of §6.1's left column |
| MI-03 ✅ | Reasoning (§6.2) and catalog prices (§6.3, 1.1× regions) | Fixtures with thinking chunks (whole and streamed) give `TextReasoningContent` and clean text; effort mapping incl. nearest level; catalog match tests; regional price test |
| MI-04 ✅ | Provider dialog and onboarding (§7), i18n, OpenAPI client | Vitest for the dialog (region choices, custom URL, allowance note); Playwright: add a Mistral connection against the mock provider at a custom URL, models listed |
| MI-05 ✅ | Install manager `Uv` and PyPI release checks (§6.5, D93): `CliInstallSpec.Manager`/`PackageIndex`, the account helper, `uv` in the base image, `cli-compat.sh`, the daily workflow | Helper tests with the fake sandbox (install, smoke test, switch, keep previous, failed smoke test keeps the active version); PyPI feed parsing tests (yanked, prereleases); image smoke test runs `uv --version` |
| MI-06 | `VibeAdapter`: start/resume (§6.6), config and MCP (§6.7), approvals (§6.9), mapping and usage (§6.8), errors and limits (§6.6, §6.10), the fake CLI, golden fixtures, the `vibe` line of `cli-compat.sh` | Golden tests from a recorded and scrubbed Vibe session (text, reasoning, effects incl. a denied tool, an otomo MCP call, an error notice, export.json usage); exit-code table; key scrubbing; `LimitReached` from `2304`; validator warns on `AskOtomo` |
| MI-07 | CLI accounts and harness UI, the `vibe` template, onboarding (§6.10, §6.11, §7) | Vitest for the account dialog and harness section; Playwright with the fake Vibe CLI: connect an account, create an agent from the template, a run shows text and a tool call and its usage |
| MI-08 | Docs: `docs/guides/cli-accounts.md` (Vibe), a "Mistral" section in the providers docs, specs 04/08/28 cross-references, `docs/security.md` | Guide merged |

### 9.1 Implementation notes

- **MI-02.**
  - The adapter keeps Mistral's native `/v1` API. `/openai/v1` was still a public preview on 2027-01-01, with parameters and error responses that may change.
  - `MistralRequestPolicy` is a per-call policy on the OpenAI SDK pipeline, added through a new `OpenAISdkAdapter.ConfigureClientOptions` hook. It rewrites the request body of `/chat/completions` and `/embeddings` calls.
    - On the way back it rewrites the response: the buffered JSON, or each `data:` line of the event stream.
    - Chunks that need no change are passed through untouched.
    - Besides §6.1's table it also maps the `developer` role to `system`.
    - For embeddings it drops `encoding_format` and `user`, and renames `dimensions` to `output_dimension`.
  - `finish_reason: "error"` throws `ModelCallException(Unavailable)` from the response rewrite, so the usual retries apply.
  - `ProviderKind.Mistral` is added after `Fake`, so the existing members keep their numbers. Enums are stored as strings, so no migration was needed.
  - Discovery also counts a model as an embedding model when its ID contains `embed`, for older entries without `capabilities.embedding`.
  - Discovery fills `SupportsReasoning` (§6.2) in this task. MI-03 adds the reasoning requests and responses.
  - The classifier reads Mistral's four-digit `code`:
    - `3059` → `ContextTooLong`.
    - Any `402` → `QuotaExceeded`, with a message per code (`2303`, `2304`, `2308`, `2314`) and a generic one for other providers.
  - The agent loop falls back on `QuotaExceeded` like on rate limits and fails with the new `provider_quota_exceeded` (not retryable). Spec 06 §5 says so now.
  - The fixtures in `tests/fixtures/providers/mistral/` are written by hand from Mistral's API reference and error docs, not recorded: no key was available. §10 still asks for recordings, and they should replace these the first time someone has a key at hand.
  - The mock OpenAI server's `/v1/models` now includes Mistral-style `capabilities`, so server and e2e tests can point a `Mistral` connection at it.
  - The web gets the `Mistral` kind label and icon (`Wind`). The kind is not in the add dialog's list until MI-04.
- **MI-03.**
  - **Thinking text.** The response rewrite of `MistralRequestPolicy` turns an array `content` into its text chunks.
    - It moves the thinking text into a root field `otomo_reasoning` of that response or chunk.
    - The OpenAI SDK keeps unknown fields in the model's JSON patch (`ChatCompletion.Patch`, `StreamingChatCompletionUpdate.Patch`, marked experimental as `SCME0001`).
    - `MistralChatClient` reads the field from there and puts a `TextReasoningContent` first in the same message or update, so streamed thinking always comes before the text that followed it.
    - MEAI's Chat Completions client ignores `TextReasoningContent` in the history, so thinking is not sent back.
  - **Efforts.** `MistralChatClient` asks `GET /models/{id}` for the model's `reasoning_efforts` on the first request with an effort.
    - The list is cached per API root and model for 12 hours. A failed lookup is cached for 10 minutes and sends the requested level as it is.
    - The level is sent as `reasoning_effort` through the SDK's JSON patch, as OpenRouter's client does.
    - Nearest level: on a tie the lower one wins (`low` with `none`/`high` listed → `none`).
  - **Catalog** (version 2). Entries only for models whose API name is on Mistral's model pages and whose price is on the pricing page, checked 2027-01-01:
    - `mistral-large-4-0` and `mistral-large`;
    - `mistral-small-4-0-26-03`, `mistral-small-2603` and `mistral-small-latest`;
    - `mistral-5-flash` and `mistral-5-nano`, with their `-5-0-` names;
    - `mistral-embed*` and `codestral-embed*`.
  - Magistral and Ministral 3 have prices but no published API names, so they have no entries. Codestral, Devstral and Medium 3.5 are deprecated with no price listed.
  - The document has a single `pricesAsOf`; it was left at the OpenAI and Anthropic check date.
  - **Regional prices.** Discovery on `api.eu.mistral.ai` and `api.us.mistral.ai` fills each model's prices from the catalog × 1.1. Discovered prices win over the catalog, so the stored rows get the regional price. A custom URL counts as global.
- **MI-04.**
  - **Dialog.** `Mistral` sits between OpenRouter and OpenAI-compatible in the kind list.
    - For Mistral the base URL field gives way to a **Region** choice. `mistralRegionOf` and `mistralBaseUrl` in `providers.ts` map between region and stored base URL.
    - Global sends no base URL; EU and US send their endpoints.
    - Custom URL shows the base URL field, required.
    - Editing a connection shows its region again; a stored URL that is none of the three counts as custom.
  - **Hints.** EU and US show "Costs 10% more; only models hosted there."; Custom URL suggests a proxy such as LiteLLM.
  - The API key's hint is the allowance note until a key is stored. After that it shows the usual "Stored key …" hint.
  - **Onboarding** uses the same dialog, so Mistral is offered there too. Its intro text now names Mistral.
  - No endpoint changed, so the OpenAPI client needed no regeneration.
  - The Playwright test adds the connection at a custom URL against the e2e mock server. That server's `/v1/models` has Mistral-style `capabilities` since MI-02.
- **MI-05.**
  - **Spec.** `CliInstallSpec.NpmPackage` is now `Package`. `Manager` and `PackageIndex` are init properties that default to `Npm`, so the Claude Code and Codex adapters are unchanged.
  - **Fallback install.** Without the helper (older images), a uv CLI is installed with `UV_TOOL_BIN_DIR="$HOME/.local/bin" uv tool install --force --python 3.12 <package>[==<version>]`.
  - **Helper.** Each CLI now has a `manager`. A `vibe` entry installs `mistral-vibe` with `uv tool install --python 3.12 mistral-vibe==<version>`.
    - `UV_TOOL_DIR`, `UV_TOOL_BIN_DIR` and `UV_PYTHON_INSTALL_DIR` point into `cli/versions/<version>`, with `UV_PYTHON_PREFERENCE=only-managed`.
    - The uv cache is `<account>/.uv-cache`, and `UV_NO_CONFIG` is set.
    - Without a version, it asks PyPI (`OTOMO_PYPI_URL`, default `https://pypi.org/pypi/`) for the newest `x.y.z` release with a file that is not yanked, the same rule as the server.
    - The venv's scripts hold absolute paths. They work because account volumes mount at the same `/otomo/accounts/<cli>` in account and agent sandboxes, and agent installs stay in `~/.local/lib/otomo-cli`.
    - `MISTRAL_API_KEY` is removed from the installer's environment, like `ANTHROPIC_API_KEY`.
    - `login` refuses Vibe with `subscription_not_supported`, `limits` answers `limits_unavailable`, and `status` reports `signedIn: false`, since the key lives on the server.
  - **Release check.** `CliReleaseFeed` asks `Otomo:CliAccounts:PyPIUrl` (default `https://pypi.org/pypi/`) at `<root>/<package>/json` for `PackageIndex = PyPI`. An empty URL skips those CLIs.
    - `ParsePyPILatest` takes the highest SemVer final release in `releases` with at least one non-yanked file. It skips PEP 440 pre-, dev- and post-releases and anything that is not plain `x.y.z`.
    - PyPI's answer lists every file, so its size limit is 8 MB; npm's stays at 64 KB.
    - The upload time from §6.5 isn't used: `CliRelease` keeps only the version and when it was checked.
  - **Image.** The base image already had `uv` from `ghcr.io/astral-sh/uv:latest`. It is now pinned to `0.14.0` by tag and manifest digest, and `/otomo/accounts/vibe` exists like the other mount points. The image test checks `uv --version` and the folder.
  - **Compatibility script.** `cli-compat.sh` takes an index (`npm` or `pypi`) per CLI and reads PyPI's newest release with the same rule.
    - The daily workflow sets up uv 0.14.0 (`astral-sh/setup-uv`, pinned by SHA) and knows the `vibe` issue title.
    - The `vibe` line itself comes with `VibeAdapter` in MI-06, because the script reads `TestedVersions` from the adapter's file.
  - `ExternalCliKind.Vibe` also comes in MI-06, with its adapter. MI-05's .NET tests use a substitute adapter with a PyPI install spec.

## 10. Tests

- Provider contract tests use recorded responses only; no live keys in CI. Fixtures are recorded once by hand with a
  real key and scrubbed (keys, organization IDs, request IDs).
- The Vibe golden fixtures are recorded the same way, from `vibe -p --output streaming --output-dir` with a throwaway
  workspace, and checked into `tests/fixtures/vibe/` with a README naming the Vibe version.
- The fake CLI (`tests/fixtures/fake-cli/fake-vibe.sh`) replays those fixtures for e2e tests, like the Claude Code and
  Codex fakes.

## 11. Open questions / later

- **`AskOtomo` for Vibe.** Two possible routes: Vibe's experimental `--agent-socket` (a host serves tools and approvals
  over a Unix socket), or `vibe-acp` (Agent Client Protocol), which also brings account sign-in instead of a key.
  Revisit when either is documented as stable.
- **Deprecation dates in the model picker.** Mistral's `/v1/models` gives a `deprecation` date. Showing it needs a
  `ModelInfo` field (spec 02) and a migration; v1 only hides models after the date.
- **Voxtral** for voice input (spec 29).
- **Codestral FIM** if otomo ever gets inline completion.
- Whether a Vibe CLI key always draws on the Vibe allowance (Mistral's docs say so for keys from the Vibe CLI page;
  confirm with the first recorded session's billing).
