# 28 — CLI accounts, plan limits and costs

## 1. Goal & scope

Today an external CLI agent (spec 08) is signed in inside its own sandbox: every new Claude Code or Codex agent needs its own install, its own sign-in in a terminal and its own terms acknowledgment. Settings → Model providers only knows API-key connections and says nothing about what they cost. This spec makes the CLIs first-class providers:

- **Connect once.** The user adds a **CLI account** (Claude Code or Codex) in Settings → Model providers and signs in once. The sign-in lives on the account's own volume and is used by every external CLI agent that uses the account; new external CLI agents use the default account of their CLI without any setup. The account can also be offered to every sandbox, so agents and the user can run `claude` or `codex` in any shell.
- **Limits.** Each subscription account shows its plan limits like the CLIs' own usage screens: the 5-hour window and the 7-day window (and model-specific weekly windows where the vendor has them) with the used percentage and the reset time, kept current from the agents' runs and from an explicit check.
- **Costs.** Every provider connection and CLI account shows what it cost today, in the last 7 and in the last 30 days. Subscription accounts show the value of their usage at API prices. OpenRouter connections show the key's remaining credit.

The server still never reads, stores or sends a subscription credential (D4). Everything that touches a credential runs inside a sandbox container, through the vendor's own CLI and its documented interfaces (D80, D81).

**In scope:** the `CliAccount` entity and its endpoints, the account sandbox and account volume, sign-in and sign-out, the credential link into agent sandboxes, `ExternalCliConfig.AccountId` and the `Account` auth mode, sandboxd's environment files, plan limit windows from runs and from checks, limit notifications and limit-aware run errors, usage records per account, spend per provider connection and CLI account, the OpenRouter credit balance, the Settings and agent editor UI, and a spike that settles the per-CLI mechanisms first.

**Out of scope:**
- Calling vendor account or usage endpoints from the server with the user's credential, or proxying sandbox traffic to read rate-limit headers (D81).
- Moving an existing agent's sign-in into an account. The user signs in once more in the account; the old sign-in stays on the agent's volume until they delete it.
- Scheduling around limits (holding jobs until a window resets), budgets with hard stops for API connections, and balances of providers other than OpenRouter (§11).
- Gemini CLI and other CLIs (spec 08 §11); the model fits them when an adapter exists.

## 2. Depends on

- 02 (`ProviderConnection`, `UsageRecord`, `Sandbox`, `Secret`), 03 (API conventions, realtime events), 04 (provider settings, known-models catalog prices), 05 (`ExternalCliConfig`, agent packages), 08 (adapters, `ExternalCliRunTask`, sign-in terminal, terms notice, fake CLIs), 09 (provider, sandboxd processes and terminals, reaper, reconciliation, base image), 15 (notifications), 18 (`GET /api/usage`), 19 (settings UI, `components/ui`, `t()`), 20 (settings navigation, backups).
- Decisions: D4 (subscriptions only through official CLIs, credentials never handled), D5 (model API keys stay out of sandboxes, with spec 08's per-process exception), D6 (volumes persist), D10 (sandboxd), D16 (CLI output is untrusted), and the new D80, D81.

## 3. Concepts

All terms are in the glossary under "CLI accounts (spec 28)".

- **CLI account** (`CliAccount`): one sign-in of one vendor CLI, made once for the workspace, e.g. "Claude Max" or "ChatGPT Pro (work)". Its auth is `Subscription` (the vendor's sign-in, kept on the account volume) or `ApiKey` (an otomo secret, injected into the CLI process as in spec 08 §6.1). A workspace may have several accounts per CLI; one of them is the CLI's **default account**.
- **Account volume** (`otomo-cliacct-<id>`): the Docker volume that holds the account's credential, its CLI install and a small facts file. The server never reads the credential on it.
- **Account sandbox**: a small container of the account (`Sandbox.Purpose = CliAccount`), with only the account volume mounted. Sign-in, sign-out, status checks and limit checks run there. It starts on demand and stops after 5 idle minutes.
- **Credential link**: how an agent's sandbox uses the account: the account volume is mounted at `/otomo/accounts/<cli>` and the CLI finds its credential there, per CLI as settled by CA-01 (§6.4).
- **Limit window** (`LimitWindow`): one rolling usage limit of a subscription: its key (`five_hour`, `seven_day`, `seven_day_opus`, …), its length, how much of it is used, when it resets and its state (`Ok`, `Warning`, `Reached`).
- **Limit snapshot** (`CliLimitSnapshot`): the account's last known windows, when and how they were observed (`Run` or `Check`).
- **Value at API prices**: what a subscription account's token usage would have cost on the vendor's API, from the CLI's own cost report or the known-models catalog. It is shown as a value, never as spend.
- **Provider balance**: what a provider reports about the key's credit (only OpenRouter in v1).

## 4. Data model

### 4.1 `CliAccount` (`cli_accounts`)

| Field | Type | Notes |
|---|---|---|
| Name | string(100) | unique per workspace |
| Cli | enum `ExternalCliKind` | `ClaudeCode`, `Codex` |
| Auth | enum `CliAccountAuth` | `Subscription`, `ApiKey` |
| ApiKeySecretId | Guid? | only with `ApiKey`; reference-guarded like spec 08's |
| IsDefault | bool | at most one per `(WorkspaceId, Cli)` (filtered unique index); the first account of a CLI becomes the default |
| ShareWithAllSandboxes | bool | default `false`; mounts the account into every agent sandbox (§6.5) |
| WarnAtPercent | int | default `90`; `0` turns limit warnings off (§6.8) |
| VolumeName | string(128) | `otomo-cliacct-<id>` |
| SandboxId | Guid? | the account sandbox, once provisioned |
| Status | enum `CliAccountStatus` | `NotSignedIn`, `SignedIn`, `Expired`, `Error` |
| CliVersion | string(50)? | installed version in the account volume |
| PreviousCliVersion | string(50)? | the version a rollback returns to (§6.12) |
| CliUpdatedAt | DateTimeOffset? | when the active version last changed through an update or a rollback |
| UpdatePolicy | enum `CliUpdatePolicy` | `AutomaticTested` (default), `Automatic`, `Manual`, `Pinned` (§6.13) |
| PinnedCliVersion | string(50)? | the version `Pinned` holds |
| UpdateTaskId | Guid? | the `otomo.cli.update` task in charge |
| LastUpdateCheckAt | DateTimeOffset? | when the update task last decided |
| LastUpdateError | string(500)? | why the last automatic update failed; null after a success |
| FailedCliVersion | string(50)? | the version that failed; not tried again until a newer one is the target |
| Plan | string(100)? | plan name as the CLI reports it (`max`, `pro`, `plus`, …), display only |
| SignedInAt | DateTimeOffset? | |
| CredentialExpiresAt | DateTimeOffset? | when known (CA-01); the UI reminds 14 days before |
| TermsAcknowledgedAt | DateTimeOffset? | the terms notice of spec 08 §8, acknowledged once per account |
| Limits | `CliLimitSnapshot` JSON? | §4.2 |
| LastCheckedAt | DateTimeOffset? | last status or limit check |
| LastCheckError | string(500)? | never contains output that could hold a credential (§8) |
| ConcurrencyStamp | int | ETag |

### 4.2 Limit snapshot

```csharp
public sealed record CliLimitSnapshot
{
    public required DateTimeOffset ObservedAt { get; init; }
    public required LimitSource Source { get; init; }          // Run, Check
    public LimitState State { get; init; }                     // Ok, Warning, Reached: the worst window
    public IReadOnlyList<LimitWindow> Windows { get; init; } = [];
    public string? Note { get; init; }                         // e.g. "Extra usage on", from the CLI; display only
}

public sealed record LimitWindow
{
    public required string Key { get; init; }                  // five_hour, seven_day, seven_day_opus, seven_day_sonnet, …
    public required string Label { get; init; }                // "5-hour", "Weekly", "Weekly · Opus"
    public int DurationMinutes { get; init; }                  // 300, 10080
    public double? UsedPercent { get; init; }                  // 0–100; null when the source only reports a state
    public DateTimeOffset? ResetsAt { get; init; }
    public LimitState State { get; init; }
    public DateTimeOffset ObservedAt { get; init; }            // windows are merged one by one (§6.7)
}
```

Codex reports a primary and a secondary window with their lengths; they get the keys `five_hour` and `seven_day` when their length is 300 and 10080 minutes, otherwise `window_<minutes>m`. Unknown Claude window types keep their key and get a label from it.

### 4.3 Changes to existing entities

- **`ExternalCliConfig`** (spec 08 §4): new `Guid? AccountId`; `ExternalCliAuth` gains `Account`, which becomes the default for new agents. `Auth = Account` with `AccountId = null` means "the CLI's default account at run time". `Subscription` stays for agents signed in inside their own sandbox (the UI calls it "Sign in in this agent's sandbox").
- **`Sandbox`**: new `Purpose` (`Agent`, `CliAccount`; default `Agent`), `CliAccountId Guid?`, `MountRevision string(64)?`. `AgentId` becomes nullable; its unique index is filtered to `Purpose = Agent`. Lists and endpoints of spec 09 show agent sandboxes only.
- **`UsageRecord`**: new `CliAccountId Guid?` (indexed with `CreatedAt`), set by external runs that used an account (`ConnectionId` stays `Guid.Empty` for them), and `ValueMicroUsd long` (default 0), the value at API prices of subscription usage (§6.9).
- **`ProviderConnection`**: new `Balance` JSON? (`{ checkedAt, limitUsd?, usedUsd?, remainingUsd?, isFreeTier? }`), written by OpenRouter balance checks (§6.10).
- **Agent packages** (spec 05): an exported agent keeps `Auth = Account` and drops `AccountId`; an import uses the default account.

Migrations for SQLite and PostgreSQL.

### 4.4 The account volume

```
/otomo/accounts/<cli>/            the account volume, <cli> = claude-code | codex
  cli/
    versions/<version>/           one npm prefix per installed version (bin/, lib/), at most the active and the previous (§6.12)
    current -> versions/<v>       the active version, switched atomically
    previous -> versions/<v>      the version a rollback returns to
    bin -> current/bin            what PATH and the adapters use (bin/claude, bin/codex)
  account.json                    non-secret facts written by the helper: { signedInAt, expiresAt?, plan?, cliVersion }
  <credential>                    per CLI, settled by CA-01 (§6.4); never read by the server
```

`account.json` holds no credential and may be read by the server through the helper's `status` output (§5.3).

## 5. Contracts

### 5.1 Endpoints

| Method & path | Request | Response |
|---|---|---|
| `GET /api/cli-accounts` | | list of `CliAccountDto` (`id, name, cli, auth, apiKeyHint?, isDefault, shareWithAllSandboxes, warnAtPercent, status, plan, cliVersion, signedInAt, credentialExpiresAt, termsAcknowledgedAt, limits, lastCheckedAt, lastCheckError, agentCount, usage`) |
| `GET /api/cli-accounts/{id}` | | one DTO with ETag |
| `POST /api/cli-accounts` | `{ name, cli, auth, apiKey?, acknowledgeTerms }` | `201` DTO; `400 terms_required` unless `acknowledgeTerms`; an API key is stored as a new secret `CLI_<SLUG>_API_KEY` |
| `PUT /api/cli-accounts/{id}` | `{ name?, isDefault?, shareWithAllSandboxes?, warnAtPercent?, apiKey?, updatePolicy?, pinnedCliVersion? }`, If-Match | DTO; setting `isDefault` clears it on the CLI's other accounts; `cli` and `auth` cannot change (`409 cli_account_immutable`) |
| `DELETE /api/cli-accounts/{id}` | `?signOut=true` (default) | `204`; `409 in_use` when an agent's current version names it; signs out (§6.3), then removes the account sandbox and the volume |
| `POST /api/cli-accounts/{id}/install` | `{ version? }` | `202` with the install process (output as in spec 08 EH-02); side by side with a smoke test (§6.12); without `version`, the release check's latest version |
| `POST /api/cli-accounts/{id}/rollback` | | `200` DTO after switching to `previousCliVersion` (§6.12); `409 cli_account_no_previous_version`, `409 cli_account_installing` |
| `POST /api/cli-accounts/{id}/sign-in` | | `202` terminal launch in the account sandbox (§6.2) |
| `POST /api/cli-accounts/{id}/sign-out` | | `200` DTO with `NotSignedIn` |
| `POST /api/cli-accounts/{id}/check` | `{ limits: bool }` | `200` DTO after the status check and, with `limits`, the limit check (§6.7); waits at most 60 s, then `202` and the result follows as an event; `429 limits_check_too_soon` with `retryAfter` within the throttle of §6.7 |
| `GET /api/usage` | spec 18, new `groupBy=source` | rows keyed `connection:<id>` or `cli-account:<id>` (label: the connection's or account's name) |

`CliAccountDto` also carries `previousCliVersion`, `cliUpdatedAt`, `latestCliVersion` (the release check's answer, null until there is one), `updateAvailable`, `compatibility` (`CliCompatibility`) and `testedCliVersion` (the adapter's tested maximum) (§6.12), and `updatePolicy`, `pinnedCliVersion`, `lastUpdateCheckAt`, `lastUpdateError` (§6.13). A policy on an API-key account is `409 cli_account_immutable`; `Pinned` without a SemVer version is `400 invalid_pinned_version`. `WorkspaceSettings.CliUpdates` (`{ start: "HH:mm", hours: 1–24 }`, default `03:00` for 4 hours) is saved with `PUT /api/workspace`; an invalid window is `400 invalid_cli_update_window`.

`usage` in the DTOs of CLI accounts and provider connections (`ProviderConnectionDto` gains it too): `{ today, last7Days, last30Days }`, each `{ costUsd, valueUsd, inputTokens, outputTokens, calls }`, in the workspace time zone as in spec 18's summary. `costUsd` is spend (API-key connections and `ApiKey` accounts); `valueUsd` is value at API prices (`Subscription` accounts; `0` otherwise).

Error codes: `cli_account_no_previous_version`, `cli_account_installing`, `cli_account_not_found`, `cli_account_immutable`, `cli_account_mismatch`, `cli_account_not_signed_in`, `cli_account_expired`, `terms_required`, `in_use`, `limits_check_too_soon`, `limits_unavailable`.

Realtime: `cliAccount.updated` (`{ id }`, after every change of status, limits or usage totals; at most once per second per account) and `cliAccount.deleted`.

### 5.2 sandboxd: environment files

`ProcessStart` and terminal starts get `EnvFiles: Dictionary<string, string>?` (variable → file path inside the container). sandboxd reads each file when it starts the process, trims one trailing newline, and sets the variable for that process only. A missing file fails the start with `env_file_missing` (the path in the message, never content). The values are never logged, never returned by `GET /v1/processes` or any other sandboxd endpoint, and never put into sandboxd's own environment. Files over 16 KB are refused (`env_file_too_large`).

### 5.3 The account helper

`otomo-cli-account`, a script shipped in otomo's sandbox base image (`/usr/local/bin`), is the only code that handles an account's credential. It runs as `agent` in the account sandbox and prints one JSON object on stdout; it never prints a credential.

| Command | Does | Prints |
|---|---|---|
| `install <cli> [version]` | installs side by side into `/otomo/accounts/<cli>/cli/versions/<version>`, smoke tests, switches `cli/current`, prunes (§6.12) | npm output (streamed), then `{ cliVersion, activeVersion, previousVersion }`, or `{ error }` with `install_failed` / `smoke_test_failed` |
| `activate <cli> <version>` | smoke tests an installed version and switches `cli/current` to it (rollback) | `{ cliVersion, activeVersion, previousVersion }`, or `{ error }` with `version_not_installed` / `smoke_test_failed` |
| `login <cli>` | runs the CLI's sign-in in the terminal and stores the credential where CA-01 decided (§6.2) | the CLI's own terminal output, then `{ signedIn, expiresAt?, plan? }` |
| `status <cli>` | checks that the credential exists and, where the CLI has a cheap check, that it is accepted | `{ installed, cliVersion?, activeVersion?, previousVersion?, versions, signedIn, expired?, expiresAt?, plan? }` |
| `limits <cli>` | reads the limits through the CLI (§6.7) | the CLI's own answer, unparsed: `{ cli, observedAt, usage }` (Claude Code's `/usage` text) or `{ cli, observedAt, plan?, rateLimits }` (Codex app-server), or `{ error: { code, message } }`; the server parses it into windows (CA-07) |
| `logout <cli>` | the CLI's own sign-out where it has one, then deletes the credential | `{ signedIn: false }` |

The server calls it through sandboxd processes and parses the last JSON line. Output is untrusted (D16): the parser accepts only the documented fields and bounds every string.

### 5.4 Adapter additions

```csharp
public interface IExternalCliAdapter
{
    // … spec 08 §5 …
    CliAccountSpec Account { get; }   // mount path, credential link, env files, helper name
}

public sealed record CliAccountSpec(
    string HelperName,                                   // claude-code, codex
    IReadOnlyDictionary<string, string> EnvFiles,         // e.g. CLAUDE_CODE_OAUTH_TOKEN → /otomo/accounts/claude-code/<file>
    IReadOnlyList<CliLink> Links);                       // links created in the agent's home before a run

public abstract class ExternalMappingContext
{
    // … spec 08 …
    public abstract void Limit(LimitWindowReport report); // one window as the CLI reported it during a run
}
```

`CliAccountSpec`'s values are settled by CA-01; §6.4 gives the intended ones.

## 6. Behavior

### 6.1 Adding an account
1. Settings → Model providers → "Add" → "CLI account" (§7). The dialog asks for the CLI, a name, the auth mode (and the key for `ApiKey`), shows the terms notice of spec 08 §8 and needs it acknowledged.
2. `POST /api/cli-accounts` creates the row. A `Subscription` account starts `NotSignedIn` and the dialog goes on to "Sign in" (§6.2). An `ApiKey` account is `SignedIn` once the key is stored.
3. The first account of a CLI becomes its default. The CLI install into the account volume starts in the background on the first sign-in or check (§6.2 step 2).

### 6.2 Sign-in
1. `EnsureAccountSandbox`: provision the account sandbox if needed (§6.6) and start it.
2. If the account's CLI is not installed (`status` says so), run `otomo-cli-account install <cli>` first and stream its output into the sign-in dialog.
3. Register a terminal launch (spec 08's `TerminalLaunch`) running `otomo-cli-account login <cli>` in the account sandbox, and answer `202` with it. The dialog opens the terminal.
4. The helper runs the vendor's sign-in in the terminal; the user completes the vendor's flow there (a URL and a code, as today in spec 08 §6.1).
5. When the terminal closes, the UI calls `POST /check` without limits. The server runs `status`, updates `Status`, `Plan`, `SignedInAt`, `CredentialExpiresAt`, `CliVersion`, and emits `cliAccount.updated`.

Signing in again replaces the credential; agents pick it up on their next run without a restart (the link points at the account volume).

### 6.3 Sign-out and deletion
Sign-out runs `otomo-cli-account logout <cli>` in the account sandbox and sets `NotSignedIn`. The UI says that a subscription token can also be revoked in the vendor's account settings and links the vendor's page. Deleting an account signs out first (`signOut=true`), then removes the account sandbox and the volume. Runs of agents that still resolve to the deleted account through "default" fail with `external_cli_no_account` (action `chooseAccount`) until another account is the default.

### 6.4 The credential link (D82, from CA-01)
An agent's sandbox mounts each account it uses at `/otomo/accounts/<cli>` (§6.5). Per CLI (results in `28-cli-accounts/spike.md`):

- **Claude Code.** The account stores the long-lived token from `claude setup-token` (made for unattended use; it is never refreshed, so sandboxes cannot race) in `/otomo/accounts/claude-code/oauth-token` (mode 0600). The helper's `login` runs `claude setup-token` in the terminal and captures the token inside the container; if it cannot find it in the output it asks the user to paste it (hidden input). Runs get it through sandboxd's env files: `CLAUDE_CODE_OAUTH_TOKEN ← /otomo/accounts/claude-code/oauth-token`. The mount is read-only in agent sandboxes. `CredentialExpiresAt` = sign-in + 365 days.
- **Codex.** The account's `CODEX_HOME` for the sign-in is `/otomo/accounts/codex/home`; `codex login --device-auth` writes `auth.json` there. In agent sandboxes `~/.codex/auth.json` is a symlink to `/otomo/accounts/codex/home/auth.json`, created in the run's `start` phase; the rest of `~/.codex` (sessions, `AGENTS.md`, `config.toml`) stays the agent's own. The mount is read-write: Codex writes refreshed tokens onto the link's target (it keeps the link), locks `auth.json.lock` next to it on the shared volume, reloads the file before refreshing and writes only if no other process changed it.

### 6.5 Mounts of agent sandboxes
- An agent sandbox mounts the account its config resolves to (external CLI agents with `Auth = Account`) and every account with `ShareWithAllSandboxes`, each at `/otomo/accounts/<cli>` (if two accounts of one CLI apply, the agent's own wins; a second shared account of the same CLI is not mounted and the Settings card says so).
- `Sandbox.MountRevision` is a hash of the mount list. `EnsureRunningAsync` (spec 09 §6.3) compares it with the container's label `io.otomo.mounts`; when it differs, the container is recreated on the next start, or at once when nothing runs in it (no run, no attached terminal, no live view). A run's `start` phase recreates it when needed before launching the CLI; the volume of `/home/agent` is unaffected.
- With a shared account, `/etc/profile.d/otomo-cli-accounts.sh` in the base image puts `/otomo/accounts/<cli>/cli/bin` on `PATH` after the agent's own bins and, for Claude Code, exports `CLAUDE_CODE_OAUTH_TOKEN` from the mounted file in interactive shells, so `claude` and `codex` work in the agent's terminal (CA-01 confirms the Claude part; with another link it follows that).
- An external CLI agent without its own CLI install uses the account's (`/otomo/accounts/<cli>/cli/bin`), so it needs no "Install" step. An agent with `CliVersion` set installs its own as in spec 08.

### 6.6 The account sandbox
- A `Sandbox` row with `Purpose = CliAccount`, `CliAccountId`, no template: always otomo's base image (`Otomo:Sandbox:BaseImage`), resources 1 CPU, 1024 MB, 256 PIDs, the account volume at `/otomo/accounts/<cli>` (read-write) and no home volume (`/home/agent` is the container's own).
- Network as the workspace's sandboxes (spec 09 §6.4). No host bridge, no MCP, no browser.
- The reaper stops it after 5 idle minutes (`Otomo:CliAccounts:IdleStopMinutes`). Reconciliation treats it like an agent sandbox. It is never shown in the sandboxes list; terminals open only through the sign-in launch.

### 6.7 Limits
Limits come only from the CLIs (D81), in two ways:

**From runs.** The adapters map the CLIs' limit reports to `map.Limit(...)`:
- Claude Code: `rate_limit_event` lines of stream-JSON. `rate_limit_info.unifiedWindows` holds every window (`five_hour`, `seven_day`, `seven_day_opus`, …) with `utilization` (0–1), `resetsAt` (Unix seconds) and `status` (`allowed`, `allowed_warning`, `rejected`); without it, the top-level `rateLimitType`, `resetsAt`, `status` and `utilization` stand for one window.
- Codex: `codex exec --json` has no limits. In `finish` the run reads the tail (at most 64 KB) of the session log `~/.codex/sessions/YYYY/MM/DD/rollout-*-<threadId>.jsonl` through sandboxd and maps the `rate_limits` (primary and secondary: `used_percent`, `window_minutes`, `resets_at`) of its last `token_count` event. A compressed log (`.jsonl.zst`) is skipped.

The run's commits project the reports to the account's snapshot (`CliLimitsObserved`): windows merge one by one, a report replaces a window only when its `ObservedAt` is newer, so a rerun of a phase changes nothing. A window whose `ResetsAt` has passed is shown as reset (`UsedPercent = 0`, state `Ok`, "since reset") until a new report arrives.

**From checks.** `POST /check` with `limits` runs `otomo-cli-account limits <cli>` in the account sandbox. Both checks are free; they run at most once a minute per account (`limits_check_too_soon`), and the Settings page runs them when it opens and a snapshot is older than 5 minutes.
- Codex: `codex app-server` over stdio (one JSON object per line, no `"jsonrpc"` field): `initialize` with `clientInfo`, the notification `initialized`, `account/read` (plan) and `account/rateLimits/read` (`rateLimits.primary/secondary`: `usedPercent`, `windowDurationMins`, `resetsAt`).
- Claude Code: `claude -p /usage --output-format json` answers without a model call. The helper prints the answer's lines `Current session: 21% used · … · resets Dec 20, 11:40pm (UTC)`, `Current week (all models): …` and `Current week (<model>): …`; the server parses them (session → `five_hour`, all models → `seven_day`, a model → `seven_day_<model>`). The account sandbox runs with `TZ=UTC`, so reset times are UTC; the year is the next occurrence of that date.

`ApiKey` accounts have no plan limits; their card shows spend only.

### 6.8 Warnings and limit-aware errors
- When a window's `UsedPercent` crosses `WarnAtPercent`, or its state becomes `Reached`, a notification (spec 15, kind `cliLimit`) is created once per window and reset period: "Claude Max: 5-hour limit at 90 %, resets 15:40". Turning `WarnAtPercent` to `0` stops them.
- A run that fails because the CLI reports a reached limit (Claude Code `rejected` / its error result; Codex `turn.failed` with a usage-limit error, codes listed by CA-01) fails with `external_cli_limit_reached`; the `error` entry carries `resetsAt` and the action `limits`, which opens the account card.
- While an agent's account is `Reached`, the composer shows a notice with the reset time. Messages are still accepted (the snapshot may be out of date); queued and job runs start as usual.

### 6.9 Usage and costs
- External runs write `UsageRecord.CliAccountId` when they used an account. Cost: `ApiKey` accounts and agents use the CLI's reported cost (`total_cost_usd`) as spend, or tokens × the known-models catalog price of the model when the CLI reports none (Codex). `Subscription` accounts write `CostMicroUsd = 0` and the value at API prices into `ValueMicroUsd` (same sources).
- Spec 18's reports keep summing `CostMicroUsd` and add `valueUsd`.
- `usage` totals in the DTOs are computed per request from `usage_records` (indexed by `ConnectionId, CreatedAt` and `CliAccountId, CreatedAt`), cached for 30 s.

### 6.10 OpenRouter balance
For `OpenRouter` connections, the test call and the daily refresh (spec 04 §6.4) also read `GET https://openrouter.ai/api/v1/key` with the connection's key and store `Balance` (`limit`, `usage`, `limit_remaining`, `is_free_tier`; verify field names at implementation time). The card shows "$12.40 left of $20" or "No limit · $7.60 used". This is the provider's documented API with the user's API key, not a subscription credential.

### 6.11 Run start with an account (spec 08 §6.2 `start`)
1. Resolve the account: `AccountId`, else the CLI's default; none → fail `external_cli_no_account` (action `chooseAccount`); another CLI's account → `cli_account_mismatch`.
2. Terms: an account's `TermsAcknowledgedAt` counts for its agents; the agent's own acknowledgment is needed only for `Subscription` and `ApiKey` auth on the agent (spec 08 §9.1).
3. Account `NotSignedIn` / `Expired` → fail `external_cli_not_signed_in` with action `signInAccount` and the account ID.
4. Ensure the agent sandbox's mounts (§6.5), create the links of `CliAccountSpec`, and launch with its env files (and the API key for `ApiKey` accounts, as spec 08 §6.1).
5. A run that ends with an authentication error from the CLI (codes from CA-01) sets the account to `Expired` and emits `cliAccount.updated`.

### 6.12 CLI versions, updates and rollback (D89, issue #75)

1. **Release check.** A minute after start and then every `ReleaseCheckHours` (24), the server asks the npm registry for each adapter package's dist-tags (`GET <RegistryUrl>-/package/<package>/dist-tags`) and keeps the `latest` tag in memory (only a SemVer string is accepted, D16). No sandbox, no credential, no workspace data; the process's proxy settings apply; a failure is logged once and keeps the last answer. `CheckReleases = false` turns it off.
2. **Tested versions.** Each adapter declares `TestedVersions = { Min, Max }`: the versions its arguments, fixtures and event mapping were checked against (spec 08 §9.1). The account DTO compares the installed version with them: `Tested`, `NewerThanTested` (above `Max`), `OlderThanSupported` (below `Min`) or `Unknown` (not installed or no SemVer), and with the latest release: `updateAvailable`.
3. **Install side by side.** `install` resolves the version (the server passes the release check's latest when the request names none; otherwise the helper asks `npm view`), installs it into `cli/versions/<version>`, then smoke tests it: `--version` must name the version, and `claude --help` / `codex exec --help` must still list every flag the adapter passes (`--print --output-format --input-format --resume --model --mcp-config --permission-mode --allowedTools` / `--json --skip-git-repo-check --sandbox --model --config`). Only then does it rename a new `cli/current` link over the old one; the version it replaces becomes `cli/previous`. A failed install or smoke test removes the new folder and leaves the active version as it was. Versions other than the active and the previous one are removed. An install from before this layout (a real `cli/bin`) is moved into `cli/versions/<its version>` first and becomes the previous version.
4. **Running processes** keep the files of their version: nothing that is current or previous is deleted, and the switch is a link rename. New runs start with the new version without a restart.
5. **Rollback.** `POST /rollback` runs `activate <cli> <previousCliVersion>`: the same smoke test, then the switch; the version it leaves becomes the previous one, so a second rollback goes forward again. Refused while an install runs.
6. **After an install or rollback** the server records `CliVersion`, `PreviousCliVersion` and `CliUpdatedAt` (from the rollback's answer, or from the next status check after an install, which the UI runs when the install ends) and emits `cliAccount.updated`.
7. **The CLIs' own updaters are off.** Claude Code processes get `DISABLE_AUTOUPDATER=1` (adapter environment, helper environment, and `otomo-cli-accounts.sh` for shells); Codex runs and resume terminals pass `-c check_for_update_on_startup=false`. otomo is the only thing that changes an installed version.

Manual updates ("Update to …" on the card) run at once, with the same steps.

### 6.13 Automatic updates (D90, issue #75)

1. **Policy per account** (`UpdatePolicy`, subscription accounts only): `AutomaticTested` (default) updates up to the adapter's tested maximum — to the latest release when it is not newer, else to `TestedVersions.Max`; `Automatic` follows the latest release; `Manual` only shows "Update available"; `Pinned` holds `PinnedCliVersion` and puts it back when it changed (in both directions). Automatic policies never install an older version than the active one and never install into an account without a CLI (the sign-in's install comes first).
2. **Update window** (`WorkspaceSettings.CliUpdates`): daily from `start` (HH:mm, workspace time zone, DST-correct) for `hours` (1–24; 24 means at any time). Each window is used once per account.
3. **The task** `otomo.cli.update`: one per account whose policy is not `Manual`, named by `UpdateTaskId`. The scheduler starts it when an account is created or its policy or pin changes (cancelling the old one), and on server start and every 6 hours starts tasks that are missing or ended. Phases:
   - `wait`: sleeps until the window opens, but at most an hour at a time, so changed windows, zones and policies apply without a restart.
   - `check`: in the window, asks the planner for the target (§6.13.1; a version that failed before is skipped until a newer one is the target, a pin is retried). Nothing to do ends the window. While the account is **busy** — a queued, running or waiting run of an agent whose sandbox mounts the account, a terminal or live view attached to such a sandbox or to the account sandbox, or an install that runs — it looks again every 5 minutes until the window closes.
   - `install`: the helper's side-by-side install of the target with its smoke test (§6.12), memoized per window and version so a rerun does not install twice. Success records `CliVersion`, `PreviousCliVersion`, `CliUpdatedAt` and clears `LastUpdateError`; failure records `LastUpdateError` — and `FailedCliVersion` when the smoke test failed (an npm or network failure is tried again in the next window) — and sends a `CliUpdate` notification (its own toggle in notification settings; memoized). The active version stays in either case.
4. `LastUpdateCheckAt` is set at every decision. Events: `cliAccount.updated` as for other account changes.

### 6.14 Agent pins and the agent's CLI version (D91, issue #75)

1. **Side-by-side agent installs.** An external agent's own install (spec 08 §6.1, "Install" on its status card) uses the account helper with `OTOMO_CLI_ACCOUNTS_ROOT=$HOME/.local/lib/otomo-cli`: the same resolve, side-by-side install, smoke test, atomic switch and prune as §6.12, on the agent's volume, then `~/.local/bin/<binary>` links to `…/<slug>/cli/bin/<binary>`. A failed install or smoke test keeps the version that was there. Images without the helper fall back to `npm install -g --prefix ~/.local`.
2. **Pins are never updated automatically.** The agent's `cliVersion` (spec 08 §4) is its pin; the update policy of §6.13 is for accounts only.
3. **The status names the version and its source.** The status check prints the path `command -v` resolves next to `--version`; the status DTO adds `versionSource` (`Agent` for the agent's own install, `Account` for a mounted account's `cli/bin`), `pinnedVersion`, `pinInstalled` (the agent's own install runs the exact pin; true without an exact pin), `pinUpdate` (the latest release when it is newer than an exact pin), `latestVersion`, `testedVersion`, `compatibility` and `updateAvailable` (§6.12 rules).
4. **UI.** The status card shows "Installed (version X) · the agent's own install / the account's CLI", a "Newer than tested" / "Older than supported" notice, and "Pinned version X is not installed yet [Install X]". The harness section shows "Version Y is available. Update pin" under the version field when `pinUpdate` is set; it sets the field to Y, and saving and "Install Y" switch to it. Without a pin it shows the latest and the tested version.

### 6.15 Compatibility workflow (issue #75)

`.github/workflows/cli-compat.yml` runs daily and on demand: `scripts/cli-compat.sh` installs each CLI's npm `latest` with the account helper (so the same smoke test of §6.12 step 3 runs against the real release), and the adapters' golden event-parsing tests run. When a CLI's latest is newer than `TestedVersions.Max`, or it fails the smoke test, the workflow opens one issue per CLI ("CLI compatibility: Claude Code X is not tested yet" / "… fails the smoke test") or updates the open one (title and body). No credentials are used and no model is called; checking a release's events and raising `TestedVersions` stays a manual step.

Automatic rollback after an update is in §11.

## 7. UI

- **Settings → Model providers** (spec 04 §7) gets two sections:
  - **API providers**: the existing connection list; each row adds spend today / 7 days / 30 days and, for OpenRouter, the balance.
  - **CLI accounts**: a card per account: CLI icon and name, "Default" badge, plan, status ("Signed in", "Not signed in" [Sign in], "Expired" [Sign in again], "Expires in 12 days"), and for subscriptions a bar per limit window: label, used percentage, "resets in 2 h 10 min" (absolute time on hover), color by state, "as of 5 min ago · from a run". Below: value at API prices (subscriptions) or spend (API key) for today / 7 / 30 days, "Used by 4 agents". Actions: Check now, Sign in again, menu: Rename, Make default, Offer to all sandboxes (with the warning of §8), Warn at %, Update CLI, Sign out, Delete.
  - "Add" offers "API provider" (spec 04's dialog) or "CLI account" (§6.1: CLI picker, name, auth, terms notice, then the sign-in terminal in the same dialog).
- **Agent editor → Harness** (spec 08 §7): the auth picker offers "Account" first (default) with an account picker ("Default (Claude Max)" and the CLI's accounts), "Sign in in this agent's sandbox" and "API key". With an account, the status card shows the account's status and a compact limit bar, and links to its card; the terms notice is not repeated when the account has it.
- **Composer**: the limit notice of §6.8.
- **Usage page** (spec 18): a "Source" grouping (connections and CLI accounts) and the value at API prices as a second series for subscription accounts.
- **Onboarding** (spec 19 §6.4): the providers step offers "Connect Claude Code" and "Connect Codex" next to the API providers.
- All strings through `t()`; components from `components/ui`; the limit bar is a small component used in the card, the harness section and the composer notice. Works at 390 px.

## 8. Configuration & security

| Key | Default | Meaning |
|---|---|---|
| `Otomo:CliAccounts:IdleStopMinutes` | `5` | account sandbox idle stop |
| `Otomo:CliAccounts:CheckMinIntervalSeconds` | `60` | throttle of limit checks per account |

- **The server never reads, stores, logs or returns a subscription credential** (D4, D80, D82). Only `otomo-cli-account` and the CLIs touch it, inside containers. sandboxd's env files never leave the process they are set for (§5.2). The helper's output is parsed against a fixed schema; `LastCheckError` and run errors take only the helper's `error.message` (bounded, redacted like spec 08's stderr tail).
- **Wider reach of one sign-in.** Every sandbox that mounts an account can read its credential: the CLI, the agent's shell tools and anyone with the terminal. Mounting an account into an agent therefore needs the same trust as signing in there. "Offer to all sandboxes" shows a warning that every agent, including native agents with shell tools, can then use and read the sign-in; it is off by default. The Claude Code mount is read-only.
- The account sandbox has no host bridge and no otomo MCP server; nothing but the helper runs there.
- **Backups and exports**: account volumes are never part of backups or exports (spec 20); the backup page says that CLI accounts need a sign-in again after a restore on another machine. Agent packages carry no account IDs.
- Terms notice: unchanged text (spec 08 §8), acknowledged once per account; adding "Using one sign-in from several agents at once may count against your plan's limits faster" to the notice.
- Deleting an account deletes its credential with the volume; the UI names the vendor page where a token can be revoked.

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| ✅ CA-01 | **Spike**: per CLI, settle the credential link (§6.4), the limit sources (§6.7), the Claude Code limit check (headless `/usage` vs a minimal turn), the CLI error codes for reached limits and rejected credentials, and the token lifetime | Done by hand with real accounts (Claude Pro/Max, ChatGPT plan) on Docker and written up in `docs/specs/28-cli-accounts/spike.md`: each §6.4 criterion passed or failed with what was tried; recorded transcripts (redacted) for `rate_limit_event`, Codex `token_count` and `account/rateLimits/read` in `tests/fixtures/claude-code/` and `tests/fixtures/codex/`; a new decision records the mechanisms; §6.4, §6.7 and the adapters' `CliAccountSpec` values updated |
| CA-02 ✅ | Domain: `CliAccount`, `Sandbox.Purpose`/`CliAccountId`/`MountRevision` (nullable `AgentId`, filtered unique index), `UsageRecord.CliAccountId`/`ValueMicroUsd`, `ProviderConnection.Balance`, `ExternalCliConfig.AccountId` and `ExternalCliAuth.Account`, reference guards, agent package export/import | Migrations for both providers; `ef.sh check` clean; existing agents keep their auth; at most one default per CLI (DB test on SQLite and PostgreSQL); package round trip drops `AccountId` |
| CA-03 ✅ | sandboxd env files for processes and terminals (§5.2) | sandboxd tests: the variable reaches the process; it is absent from process listings, logs and other processes; missing and oversized files fail with their codes and without content |
| CA-04 ✅ | Account sandbox (§6.6) and `otomo-cli-account` in the base image (§5.3) | Docker integration test (skipped without Docker) with the fake CLIs: provision, install, login, status, limits and logout through the helper; the reaper stops it after the idle time; reconciliation keeps it; it is not listed in `/api/sandboxes`. The fake CLIs of spec 08 learn the helper's commands (`FakeCliEmulator` too) |
| CA-05 ✅ | Endpoints §5.1, sign-in launch, sign-out, delete, check with throttles, realtime events | Integration tests: CRUD with ETags, default switching, `in_use`, `terms_required`, `limits_check_too_soon` with `retryAfter`; `SecretTests`' sweep covers `/api/cli-accounts*` |
| CA-06 ✅ | Agent sandbox mounts (§6.5), mount revision and recreate, links and env files at run start, run start resolution and errors (§6.11), account CLI on `PATH` | Tests with `FakeSandboxProvider`: mounts follow config and sharing; a changed mount list recreates only when idle; `external_cli_no_account`, `cli_account_mismatch`, `external_cli_not_signed_in` with actions; a run uses the env file, never an env value from the server |
| ✅ CA-07 | Limits: model, Claude Code `rate_limit_event` mapping, Codex rollout reading in `finish`, the `limits` check per CLI, snapshot merging and reset handling | Golden tests on CA-01's fixtures; a replayed phase leaves the snapshot unchanged; an older report never replaces a newer window; a passed reset shows as reset |
| ✅ CA-08 | Usage and costs: `CliAccountId`/`ValueMicroUsd` on external usage records, catalog prices for Codex, `usage` in both DTOs, `groupBy=source` | Aggregation tests on SQLite and PostgreSQL; a subscription run adds value, not cost; an API-key Codex run is priced from the catalog |
| ✅ CA-09 | OpenRouter balance (§6.10) | Fixture test of the key endpoint; balance shown in the DTO; a failed balance read does not fail the connection test |
| ✅ CA-10 | Limit notifications, `external_cli_limit_reached` with `resetsAt`, `Expired` on rejected credentials, composer notice data | Tests: one notification per window and period at the threshold and at reached; none with `WarnAtPercent = 0`; the error entry's action and reset time |
| ✅ CA-11 | UI: Settings → Model providers sections, account cards with limit bars and usage, add-account dialog with terms and sign-in terminal, harness section account picker, composer notice, usage page grouping, onboarding entries | Playwright with the fake CLIs: add a Claude Code account, sign in, see the limit bars from a replayed run, make an agent with the default account and run it without any sign-in in its sandbox; screenshots at 390 px without sideways scrolling; component tests for the limit bar |
| ✅ CA-12 | Docs: `docs/guides/cli-accounts.md` (connect, share, limits, revoke), spec 08's manual checklist extended with accounts | Guide reviewed against the UI; the checklist names each §6.4 criterion |
| ✅ CA-13 | Release check and tested versions (§6.12 steps 1–2): `CliReleaseFeed`, `TestedVersions` on both adapters, the DTO's version fields | Tests with a fake registry: latest per CLI, the user agent, a failed check keeps the last answer, `CheckReleases = false` asks nothing, a non-SemVer tag is refused; the compatibility and update-available rules; the test server never reaches npm |
| ✅ CA-14 | Side-by-side install, smoke test, atomic switch, prune, legacy migration and `activate` in `otomo-cli-account`; `POST /rollback`; `PreviousCliVersion`/`CliUpdatedAt` with migrations for both providers; the fake CLIs learn `--help` and versions | The helper script against a fake npm: a legacy install becomes the previous version, a broken help is refused and leaves the active version, only two versions stay, `activate` swaps, an unknown version is refused; endpoint tests with the fake sandbox: install, update to the latest, refused update, rollback and forward again, `cli_account_no_previous_version`, API-key accounts refused |
| ✅ CA-15 | Built-in updaters off (§6.12 step 7) and the account card: version link to the release notes, "Update available" / "Newer than tested" / "Older than supported", "Update to …", "Roll back to …", a check after an install | Golden tests of the adapters' arguments and environment; unit tests of the card's version notice |
| ✅ CA-16 | Update policy and window (§6.13 steps 1–2): `CliUpdatePolicy`, `PinnedCliVersion`, `WorkspaceSettings.CliUpdates`, validation, `CliUpdatePlanner`, migrations for both providers (existing accounts get `AutomaticTested`) | Planner tests: every policy's target, never older, failed versions skipped, pins in both directions and retried, windows across midnight and in a zone; `invalid_pinned_version`, `invalid_cli_update_window`, API-key accounts refused |
| ✅ CA-17 | `otomo.cli.update` and its scheduler (§6.13 step 3): one task per account, restart on policy change, ensure on start, busy detection, memoized install, result recording, `CliUpdate` notification | Server test with the fake sandbox and fake registry: nothing before the window; a busy account waits; the window installs the latest release; a failing pin keeps the active version, records the error and notifies once; `Manual` ends the task; a missing task is started again |
| ✅ CA-18 | UI: "Update policy…" dialog on the account card with the pinned version, policy and last-check line, last update error; update window in Settings → General; the `CliUpdate` notification toggle | Type check, lint and unit tests; strings through `t()` |
| ✅ CA-19 | Agent pins (§6.14 steps 1–2): the agent's install through the helper side by side in `~/.local/lib/otomo-cli` with the npm fallback; `FakeCliEmulator` learns it | Status test of the install command; endpoint test with the fake sandbox and registry: a pinned install, moving the pin to the latest and installing it, a broken pin keeps the installed version |
| ✅ CA-20 | The agent's CLI version (§6.14 steps 3–4): the binary's path in the status check, the status DTO's version fields, the status card's source and notices, "Install <pin>", "Update pin" in the harness section | Status tests of the path and version parsing; endpoint tests of `versionSource` (agent and account), `pinInstalled`, `pinUpdate` and `compatibility`; unit tests of the card's version notice; strings through `t()` |
| ✅ CA-21 | Compatibility workflow (§6.15): `scripts/cli-compat.sh` and `.github/workflows/cli-compat.yml` | The script run by hand against npm: both latest releases installed and smoke tested; the workflow opens or updates one issue per CLI |

### 9.1 Implementation notes

Clarifications made while implementing go here; they do not change the behavior above.

- **CA-01** ran live for Claude Code 2.1.346 (a `/usage` call and one minimal Haiku run on the developer's subscription). Codex was settled from its source (`openai/codex` `ff4ed7f`), since no Codex binary or ChatGPT account was available; the live Codex checks and a real `setup-token` capture are on CA-12's checklist (`28-cli-accounts/spike.md`, "Not checked live").
- **CA-02.** `sandboxes.agent_id` keeps a plain unique index: NULLs are distinct on SQLite and PostgreSQL, so account sandboxes (no agent) never collide and no provider-specific filter is needed. The one-default-per-CLI index uses the filter `is_default`, which both providers read the same. Making `agent_id` nullable rebuilds the table on SQLite (EF's supported way), whose non-transactional warning is ignored for SQLite.
- **CA-03.** Processes and exec read env files in sandboxd at start. Terminals take them as `envFile=VAR:/path` query parameters; sandboxd checks the files (name, existence, size) and the terminal's own shell reads them, so their values never pass through sandboxd or tmux arguments.
- **CA-04.** The helper prints the CLI's answer for `limits` unparsed (§5.3); the server parses it (CA-07), where golden tests cover it. Docker tests use the base image `otomo-sandbox-base:dev`, built only when missing: rebuild it after changing the image.
- **CA-06.** A run's `start` checks that the account's env files and link targets exist (`stat`, existence only, like spec 08's credential check; never a read) and creates the links with `ln -sfn`; a file of the agent's own in a link's place is kept as `<path>.otomo-own` and put back by the next run without an account. When the sandbox is in use and still has older mounts, the run fails with `cli_account_not_mounted` instead of recreating it. Deleting an account first removes idle agent containers that mount it (they start again without it) and answers `409 cli_account_busy` while a sandbox in use still mounts it, since a mounted volume cannot be removed. Run start and the status check put the account's CLI on `PATH` with `export PATH="$PATH:/otomo/accounts/<cli>/cli/bin"` in the process's shell. Run output is also redacted for Claude Code OAuth tokens by their shape (`sk-ant-oat…`), since the CLI process holds one in its environment.
- **CA-07.** The §5.4 shapes as built: the adapter answers `AccountSpec(CliAccountAuth)` (a method, since a Subscription and an API-key account link different files), and `ExternalMappingContext.Limit` takes the list of windows one report holds. Adapters also get `ReadLimitsAsync` for limits outside the CLI's output (Codex's session log, read in `finish` from the last 64 KB of `~/.codex/sessions/**/rollout-*-<thread>.jsonl`). A log timestamp later than the read counts as observed at the read.
- **CA-08.** Source keys of `groupBy=source` are `connection:<id>`, `cli-account:<id>` and `none` (external runs without an account). Pricing from the catalog matches the CLI's model against the OpenAI (Codex) or Anthropic (Claude Code) entries of the embedded known-models list; an unknown model costs 0. Agents signed in inside their own sandbox keep spec 08's behavior (the reported cost or 0).
- **CA-09.** `GET /key` gives the key's own limit, not the account's balance (that needs a management key): `limit` and `limit_remaining` are null for a key without a limit, all amounts in USD. The read is part of `ModelCatalog.RefreshAsync` and the connection test; a failure is logged and keeps the last balance.
- **CA-10.** The notification kind is `CliLimit`, with its own toggle in notification settings, and leads to `/settings/providers`. `WarnedWindows` holds `<key>@<reset>:warn|reached` marks of the current periods; a reached window also counts as warned. The CLI's own error texts are classified (Claude Code: "hit your limit", "Failed to authenticate", "OAuth token has expired", "Invalid API key", 401; Codex: "hit your usage limit", "Quota exceeded", "access token could not be refreshed", 401): a reached limit fails the run with `external_cli_limit_reached` (also when the CLI reported the window as rejected before a generic error); a rejected credential fails it with `external_cli_not_signed_in` and the action `signInAccount`, and a Subscription account becomes `Expired` (an API-key account's key is the user's to fix and keeps its status).
- **CA-11.** "Add provider" opens a menu (API provider, CLI account); with no accounts yet, the CLI accounts section offers "Connect Claude Code" and "Connect Codex" itself. The agent's own sign-in is labeled "Sign in in this agent's sandbox". The usage page shows value at API prices as its own measure ("Value", per day and stacked like cost) and a Sources table with a Value column, rather than a second series in the cost chart. The composer notice reads the agent's config and the account list. For end-to-end tests the fake sandbox provider emulates the account volume: a sandbox that mounts it gets the files the account sandbox wrote under the mount path when it starts (not live, unlike Docker).
- **CA-12.** The guide is `docs/guides/cli-accounts.md`; the checklist extends `08-external-harness/manual-checklist.md` with a "CLI accounts" section whose items marked §6.4 are this spec's credential-link criteria, plus the open points of the spike. The backup page and `backup-format.md` say that account sign-ins are not in backups (§8).

## 10. Tests

- The fake CLIs (`tests/fixtures/fake-cli/`, `FakeCliEmulator`) learn the helper's commands: `login` writes a placeholder credential, `limits` answers from `usage.txt` and `app-server-limits.jsonl`, and the transcripts gain `rate_limit_event` lines and a Codex rollout file with `token_count` events.
- A test asserts that no server-side code path opens a file under `/otomo/accounts/` other than through the helper's `status` and `limits` commands (sandboxd file API calls with that prefix fail the test).
- Live checks with real accounts are manual (CA-01, CA-12).

## 11. Open questions / later

- **Automatic rollback** (issue #75): whether a run that fails with unknown events or CLI errors right after an automatic update should roll back by itself. A failed smoke test already never activates a version (§6.12).

- Holding job runs and queued messages until a reached window resets, and choosing another account of the same CLI when one is limited.
- Budgets with warnings and hard stops for API connections (spec 04 §11), and balances for providers with a documented endpoint.
- Rate-limit headers of API-key providers (requests and tokens per minute).
- Moving an agent's existing in-sandbox sign-in into an account without signing in again.
- Account sandboxes on remote sandbox engines with several hosts.
- Vibe accounts (key only, no limit endpoint) and the `uv` install manager with PyPI release checks: spec 33 §6.5, §6.10 (D93).
