# CLI accounts

A CLI account connects Claude Code or the Codex CLI to otomo once. External CLI agents (spec 08) then use it by
default, so no agent needs a sign-in in its own sandbox. The account's card shows its plan limits and what its use
would cost at API prices. Spec: [`docs/specs/28-cli-accounts.md`](../specs/28-cli-accounts.md).

## Connect an account

1. Open **Settings → Model providers**. Click **Add provider → CLI account**, or **Connect Claude Code** / **Connect
   Codex** under *CLI accounts*. You can also connect one during onboarding.
2. Pick the CLI and a name, for example the plan ("Claude Max", "ChatGPT Pro").
3. Choose how it signs in:
   - **Subscription**: the vendor's own login. Claude Code runs `claude setup-token`; Codex runs
     `codex login --device-auth`.
   - **API key**: a key for the vendor's API. otomo stores it as a secret and passes it only to the CLI process of each
     run.
4. Read the terms notice and acknowledge it. Using one sign-in from several agents at once may use up your plan's
   limits faster. Some vendors allow subscription logins only in their own apps.
5. For a subscription, a terminal opens in the account's own sandbox. Complete the vendor's flow there (open the URL,
   enter the code). When you close the terminal, otomo checks the sign-in and the card shows **Signed in**.

The first account of a CLI becomes its default. The CLI is installed into the account's volume on the first sign-in.
**Update CLI** in the card's menu installs the latest version.

otomo never reads, stores or logs a subscription credential. It stays in the account's volume
(`otomo-cliacct-<id>`), and only the CLI and otomo's helper inside containers use it.

## Use it from agents

In the agent editor, **Harness → External CLI**, the sign-in **CLI account** is selected for new agents. The account
picker offers **Default (<name>)**, which follows whichever account is the CLI's default, or a specific account. With an
account, the agent needs neither its own install nor its own terms acknowledgment; the Harness section shows the
account's status and the limit window that is closest to its limit.

The other choices stay available: **Sign in in this agent's sandbox** (spec 08's own login) and **API key** (a secret
of the agent).

A run fails with a link to what needs doing when:

- the agent's CLI has no account (**Choose an account**);
- the account is not signed in or its sign-in expired (**Sign in to the account**);
- a plan limit is reached (**Open the limits**, with the time it resets).

## Share it with every sandbox

**Offer to all sandboxes** (card menu) mounts the account into every agent's sandbox. `claude` and `codex` then work in
any agent's terminal. This is off by default: every agent, including native agents with shell tools, and anyone with a
terminal in their sandboxes, can then use and read the sign-in. Turn it on only for agents you trust like yourself.

## Limits and usage

Subscription cards show one bar per limit window (the 5-hour session, the week, and per-model weeks). Each bar shows
how much is used, when the window resets (hover for the exact time), and where the numbers come from:

- **from a run**: Claude Code reports its windows during each run; Codex writes them to its session log, which otomo
  reads when the run ends.
- **from a check**: **Check now** asks the CLI (Claude Code's `/usage`, Codex's app server). Checks are limited to one
  per minute per account.

A window whose reset time has passed shows as reset until new numbers arrive.

Below the bars are today, 7 days and 30 days: for a subscription, the **value at API prices** (what the same tokens
would cost through the API; not money spent), for an API-key account the **spend**. The usage page can group by
**source** (connections and CLI accounts) and show the value as its own measure.

**Warn at %** (card menu, default 90) sends a notification once per window and period when its use reaches that share,
and once when it is reached. `0` turns them off; *Settings → Notifications* has a switch for these notifications too.
While an agent's account has a reached window, the chat shows a notice with the reset time. Messages are still
accepted, since the numbers may be out of date.

OpenRouter connections in *API providers* show the API key's credit ("$12.40 left of $20" or "No limit · $7.60
used"), read when the connection is tested and at the daily model refresh.

## Update or roll back the CLI

The card shows the account's CLI version (it links to the vendor's release notes). Once a day the server asks the npm
registry for the newest version of Claude Code and Codex; when there is one, the card says **Update available** and
the menu offers **Update to …**. Settings: `Otomo:CliAccounts:CheckReleases` (default `true`), `RegistryUrl` (npm's
public registry, or a mirror) and `ReleaseCheckHours` (24).

- An update installs the new version **next to** the current one, checks that it starts and still has the flags otomo
  uses, and only then switches to it. If the check fails, the current version stays active and the card shows the
  error. Agents that are running keep using their version; their next run uses the new one.
- **Roll back to …** switches to the version that was active before the last update (choose it again to go forward).
  Only the active and the previous version stay on the account's volume.
- **Newer than tested** means otomo's adapter was checked against an older version of the CLI. It usually works; if
  runs fail with errors or unknown events, roll back. **Older than supported** means the version is older than
  otomo's adapter expects: update it.
- The CLIs' own updaters are turned off in otomo's sandboxes, so only otomo changes the installed version.

### Automatic updates

**Update policy…** in the card menu chooses how the CLI is kept current:

- **Automatic (tested versions only)** — the default. Updates up to the newest version otomo was checked against;
  newer releases wait until otomo supports them.
- **Automatic** — updates to every new release.
- **Manual** — only shows **Update available**.
- **Pinned** — keeps the version you enter, and puts it back if someone changes it.

Automatic updates run in the daily **update window** (*Settings → General → CLI account updates*, default 03:00 for
4 hours in the workspace's time zone; 24 hours means at any time), and only while none of the account's agents is
running and no terminal is open on it — otherwise they wait and try again a few minutes later. A version that fails to
install or fails its check is not installed: the card shows the error and you get a notification (*Settings →
Notifications → An automatic CLI update fails*). A version that failed its check is not tried again until a newer one
comes out; a failed download is tried again the next night.

### Agents with their own CLI version

An agent that signs in in its own sandbox (or names a **CLI version** in *Harness*) installs the CLI in its sandbox.
That install works like an account's: the new version goes next to the old one, is checked, and only then replaces it.
The agent's status card says which CLI it runs (**the agent's own install** or **the account's CLI**) and whether
otomo was tested with that version. A pinned version is never updated automatically: when a newer release exists, the
*Harness* section offers **Update pin**; save, then press **Install** on the status card.

## Sign out, revoke and delete

- **Sign out** (card menu) removes the sign-in from the account's volume. Agents that use the account fail until it is
  signed in again.
- To revoke a subscription token at the vendor, use the vendor's account settings (claude.ai or chatgpt.com).
- **Delete account** signs out, then removes the account's sandbox and its volume. Agents whose version names the
  account block the deletion; agents that use "Default" need another default account. While an agent's sandbox that
  mounts the account is in use, deletion waits (`409`); idle sandboxes start again without the account.
- If a CLI rejects the sign-in during a run (an expired or revoked token), the account becomes **Sign-in expired** and
  its card offers **Sign in again**.

## Backups

Account volumes are not part of backups or exports. After a restore on another machine, sign in to each account
again.
