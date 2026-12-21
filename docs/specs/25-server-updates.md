# 25 — Server updates and version compatibility

## 1. Goal & scope

Everyone who uses otomo learns when something should be updated, and nothing breaks silently when two parts have different versions:
- **A new build in an open tab.** A browser tab that was open during a server update learns that a new web app was installed. It loads the new one on the next navigation, or when the user clicks "Reload".
- **Client and server that no longer fit.** A client whose API is too old for its server says so, instead of failing request by request. So does a server that is too old for its client. Spec 03 §5 promised this ("clients compare and show 'update required'"); no client did it yet.
- **A newer server release.** The owner of a server in server mode learns that a newer otomo release exists. The notice says how to update this deployment and to back up first.

**In scope:** a release check in the server, its endpoints, the SPA's new-build banner, the API version check with its screen, the server update notice in Settings → About and the shell, and the guides.

**Out of scope:**
- Updating the server automatically. Migrations only go forward, so an update needs a backup first and cannot be undone without it, and a container cannot safely replace itself (D69).
- The desktop apps and their embedded server, which spec 24 updates.
- The mobile apps, which their stores or a new APK update.

## 2. Depends on

- 03: `GET /api/meta` with `apiVersion` and `minClientApiVersion`, and the static SPA hosting (`_app/version.json`, `no-cache`).
- 19: the shell, the root layout's session guard, `NativeBridge`.
- 20: Settings → About (ST-10).
- 22: the releases on GitHub, tagged `v<version>` (D51), and the deployment guides.
- 24: the desktop app's update card, which the compatibility screen reuses.

## 3. Concepts

- **New build** (no glossary entry): the SPA files the server serves changed since the page loaded. SvelteKit writes a build ID to `_app/version.json`, checks it when the tab becomes visible or regains focus, and polls it (`version.pollInterval`). It sets `updated.current` once the ID differs. A navigation that fails while a newer build exists already falls back to a full page load.
- **API version** (spec 03 §5): `apiVersion` is the version of the server's API, raised on breaking changes. `minClientApiVersion` is the oldest client API the server still serves. The SPA has two constants of its own:
  - `CLIENT_API_VERSION`: the API it was built against, which equals the server's `ApiVersion` of the same commit.
  - `MIN_SERVER_API_VERSION`: the oldest server API it can work with.
- **Server update notice** (glossary): what the owner sees when a newer otomo release exists than the server runs, with how to update this deployment.
- **Deployment kind**: how the server runs. `container` means Docker or Podman, detected from `/.dockerenv`, `/run/.containerenv` or `DOTNET_RUNNING_IN_CONTAINER=true`. `embedded` is the desktop app's server. `binary` is everything else: the server archive, usually under systemd.

## 4. Data model

None in the database. The release check keeps its result in memory; a restart checks again after a minute. The SPA keeps the version whose banner the user dismissed in `localStorage` (`otomo.serverUpdate.dismissed`).

## 5. Contracts

### 5.1 Configuration (`Otomo:Updates`)

| Key | Default | Meaning |
|---|---|---|
| `Otomo:Updates:Check` | `true` | Whether the server looks for newer releases. `false`: it never contacts GitHub for this. |
| `Otomo:Updates:Repository` | the build's `OtomoUpdateRepository` (`https://github.com/nor0x/otomo`) | The repository whose releases count. Anything other than `https://github.com/<owner>/<repo>`, such as `none`, turns the check off. |
| `Otomo:Updates:ReleasesUrl` | — | Replaces GitHub's API with a URL that answers like `GET /repos/{owner}/{repo}/releases` (for tests and mirrors). |

In embedded mode the server never checks: the desktop app updates it (spec 24).

### 5.2 Endpoints

| Method & path | Auth | Response |
|---|---|---|
| `GET /api/server-update` | owner | `ServerUpdateDto` |
| `POST /api/server-update/check` | owner | `ServerUpdateDto` after a check. When the last check is less than a minute old, its result without a new request. |

```ts
interface ServerUpdateDto {
  status: 'disabled' | 'managedByApp' | 'notChecked' | 'upToDate' | 'available' | 'failed';
  currentVersion: string;          // SemVer of this server, without build metadata
  latestVersion: string | null;    // the newest release this server would update to, once a check found one
  releaseUrl: string | null;       // the page of latestVersion, else the releases page; null without a valid repository
  publishedAt: string | null;      // ISO 8601 UTC, of latestVersion
  checkedAt: string | null;        // ISO 8601 UTC of the last finished check
  deployment: 'container' | 'binary' | 'embedded';
  releaseNotes: string | null;     // Markdown: the marked changes of latestVersion's release body (D84), else null
}
```

`POST …/check` answers `409 updates_disabled` when the status is `disabled` or `managedByApp`.

### 5.3 SPA

- `web/src/lib/api/compat.ts`: `CLIENT_API_VERSION`, `MIN_SERVER_API_VERSION`, and `compatibility(meta): 'ok' | 'appTooOld' | 'serverTooOld'`.
- `/incompatible`: a public route that the session guard sends every other route to while `compatibility(meta)` is not `ok`. `/connect` stays reachable in the native apps.

## 6. Behavior

### 6.1 The release check

- **Schedule.** In server mode with `Check` on and a valid repository: the first check runs 1 minute after start, then one every 6 hours. "Check now" (§5.2) checks at once.
- **Request.** `GET https://api.github.com/repos/<owner>/<repo>/releases?per_page=30`. It is anonymous: no token, cookie or workspace data. The request carries `User-Agent: otomo-server/<version>` (GitHub refuses requests without one) and `Accept: application/vnd.github+json`, and times out after 15 s. Bodies over 1 MB are refused.
- **Choice.** The newest release by SemVer among those whose tag is `v<SemVer>` and that are not drafts. A server whose own version is a prerelease also takes prereleases; a release build takes releases only. The release is `available` when it is newer than `currentVersion`, else the status is `upToDate`.
- **Failure.** No network, a refused request or an unreadable body sets `failed` and logs the exception type once per failure streak, at Information. The next scheduled check tries again. A failure never escapes the background service, also when the answer arrives while the server stops. A server without internet access is normal.
- **Notes.** `releaseNotes` is the text between `<!-- otomo:changes -->` and `<!-- /otomo:changes -->` in the chosen release's body (D84), trimmed and cut at 20,000 characters. A body without the markers gives null.
- **Links.** `releaseUrl` is built from the configured repository and the chosen tag (`<repo>/releases/tag/v<version>`), or the releases page; URLs in the response are never passed on.

### 6.2 The server update notice (owner)

- **Settings → About → Server updates**: the status line, the time of the last check, and "Check now". With an update: "otomo <latest> is available (this server runs <current>)", "What's new in otomo <latest>" with `releaseNotes` rendered as sanitized Markdown (D84), and a link to the release page. The way to update depends on the deployment:
  - `container`: `docker compose pull && docker compose up -d`, with a note to change `OTOMO_IMAGE` first if it pins a version.
  - `binary`: replace the program folder and restart, as in the bare-metal guide's Updates.

  Both say "Make a backup first" and link Settings → Storage & backup.
  - `disabled`: says that checks are off and how to turn them on (`Otomo:Updates:Check`).
  - `managedByApp`: says that the desktop app updates this server (Settings → This device).
- **Banner** in the shell while the status is `available` and the user has not dismissed that version: "otomo <latest> is available for this server." with **How to update** (Settings → About), **What's new** (the release page) and **Later**, which hides it until a newer version appears. The SPA reads `GET /api/server-update` when the shell loads, then every hour.

### 6.3 New build in an open tab

- Browser only. In the native apps the SPA is part of the app, so a new build comes with an app update.
- `version.pollInterval` is 15 minutes, on top of SvelteKit's checks on focus and visibility.
- Once `updated.current` is true:
  - The shell shows "otomo was updated on the server. Reload to use the new version." with **Reload**.
  - The next client navigation becomes a full page load (`beforeNavigate`), so the new build loads without the click.

### 6.4 API compatibility

- The root layout compares after loading `GET /api/meta`:
  - `CLIENT_API_VERSION < minClientApiVersion` is `appTooOld`.
  - `apiVersion < MIN_SERVER_API_VERSION` is `serverTooOld`.
- While not `ok`, the guard sends every route except `/incompatible` (and `/connect` in a native app) to `/incompatible`. `/api/me` is not loaded.
- **`/incompatible`** shows both versions and what to do:

| Case | Browser | Desktop app | Mobile app |
|---|---|---|---|
| `appTooOld` | The page is older than the server: **Reload** | Update the app: the Updates card of spec 24 (check, restart, or download) | Update the app where you installed it; **Switch server** |
| `serverTooOld` | The server is older than the page (only while the server goes back to an older version): **Reload** | The server at `<host>` needs an update by its owner; **Switch server** | Same as desktop |

  "Switch server" opens `/connect`. The desktop app's own embedded server is always compatible (the same build).
- **Rules for versions.**
  - Raise `ApiVersion` with a breaking change, and `CLIENT_API_VERSION` with it, since they are equal in one commit.
  - Raise `MinClientApiVersion` only when older clients would break.
  - Raise `MIN_SERVER_API_VERSION` when the SPA needs something older servers lack.
  - A test checks that `CLIENT_API_VERSION` equals `ApiVersion`, and that `MinClientApiVersion` and `MIN_SERVER_API_VERSION` are at most `ApiVersion`.

## 7. UI

- The new-build banner and the server update banner sit in the shell above the page, like the app update banner of spec 24. At most one shows; the new-build banner wins.
- Settings → About gains the Server updates card above the versions card.
- `/incompatible` is a centered card like `/connect`, outside the shell.
- All strings go through `t()`.

## 8. Configuration & security

- **Outgoing request.** The release check is the server's only outgoing request that nobody configured: anonymous, to `api.github.com`, every 6 hours. `Otomo:Updates:Check=false` turns it off. `docs/security.md` lists it.
- **No secrets** in the request.
- **Untrusted response.** Only tag names, the draft and prerelease flags and `published_at` are read; links are built from configuration. The body size is capped.
- **Owner only.** The endpoints need a signed-in owner. `GET /api/meta` stays as it is and says nothing about updates.

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| SU-01 ✅ | This spec, D69, glossary term, cross-references from spec 03 §5 and spec 22 | Docs merged |
| SU-02 ✅ | Server: `ServerUpdateChecker` (schedule, request, choice), `Otomo:Updates` options, deployment kind, the endpoints of §5.2; OpenAPI and client regenerated | Unit tests with a fake handler and clock: schedule, prerelease rule, drafts and odd tags ignored, failure and retry, size cap, disabled and embedded make no request; integration tests of both endpoints |
| SU-03 ✅ | SPA: `version.pollInterval`, the new-build banner, the full reload on navigation | Component test; Playwright: a changed `_app/version.json` shows the banner, and the next navigation loads the new build |
| SU-04 ✅ | SPA: `compat.ts`, the guard, `/incompatible` with the cases of §6.4 | Unit tests of `compatibility` and the guard; the version test; component tests per case; Playwright: a server that needs a newer client shows the screen |
| SU-05 ✅ | SPA: the Server updates card and the shell banner, with "Later" per version | Component tests for every status and deployment; Playwright against a fake releases endpoint: the banner, "How to update", and "Later" |
| SU-06 ✅ | Guides: compose and bare-metal updates, `docs/security.md`, the configuration of §5.1 | Guides updated; `scripts/test-guides.sh` unaffected |

### 9.1 Implementation notes

- **SU-02.** `Updates/ServerUpdateChecker.cs` (a `BackgroundService`, singleton, with `CheckNowAsync` for the endpoint) and `Updates/SemanticVersion.cs` (SemVer 2.0 precedence; build metadata dropped). `ServerDeployment.Detect` checks `/.dockerenv`, `/run/.containerenv` and `DOTNET_RUNNING_IN_CONTAINER=true`. The current version is the informational version without `+<commit>`. The MSBuild property `OtomoUpdateRepository` moved to `Directory.Build.props`, so the server (spec 25) and the desktop apps (spec 24) share one value; both carry it as assembly metadata. A tag counts only with a leading `v`; `prerelease` is also true when the tag itself is a prerelease. A failure logs `HTTP <code>` or the exception type, once per streak; an available version is logged once per version. `releaseUrl` is null only when the repository is not valid (then the status is `disabled` anyway). Tests: `ServerUpdateTests` (33).
- **SU-03.** `version.pollInterval` sits in the `sveltekit({...})` options of `vite.config.ts`. SvelteKit also checks on window focus and when the tab becomes visible. The root layout's `beforeNavigate` sets `location.href` when `updated.current`, except for navigations that unload anyway and in the native apps. `shell/new-build-banner.svelte` takes `updated` as a prop for tests.
- **SU-04.** `web/src/lib/api/compat.ts`; `guardRedirect` takes the compatibility as its last parameter and also sends `/incompatible` back to `/` once things fit. The page is `routes/(auth)/incompatible`, the UI `shell/incompatible-screen.svelte`; the desktop app's Updates card (spec 24) comes in as a snippet. The version rule test is in `compat.spec.ts` (Node), reading `MetaEndpoints.cs`.
- **SU-05.** `settings/server-update-card.svelte` (top of Settings → About), `shell/server-update-banner.svelte` and `shell/server-update-notice.svelte` (the query, every hour, server mode only; hidden while the new-build banner shows). The mock provider serves `/github/releases` with only a draft and a prerelease newer than a dev build, so a check in e2e ends `upToDate` and no banner leaks into other test files; the `available` state is routed in the browser. The banners got `lg:pr-14`: the shell's side panel toggle sits at the top right of `main` and covered their last button (also the app update banner of spec 24).
- **SU-06.** Compose: `OTOMO_UPDATES_CHECK` in `.env.example` and `docker-compose.yml`; guides, `docs/security.md` ("Update checks") and spec 03's configuration table updated. `scripts/test-guides.sh` turns the check off for its compose servers and `scripts/release.sh` for its smoke start.

## 10. Tests

- Unit (.NET): `ServerUpdateChecker` with a fake `HttpMessageHandler` and `FakeTimeProvider`; the version rules in `SemanticVersion` cases of `ServerUpdateTests`.
- Integration: the endpoints through `OtomoAppFactory`, with the checker's HTTP client replaced.
- SPA: Vitest for `compat.ts`, the banners and the card; a Node test that reads `MetaEndpoints.cs` for the version rule.
- Playwright: `36-updates.e2e.ts`. The e2e server sets `Otomo:Updates:ReleasesUrl` to a fake releases list served by the mock provider; the tests route `_app/version.json` and `/api/meta` in the browser.

## 11. Open questions / later

- A command such as `otomo-server update` for bare metal, which would download, check, back up and swap.
- Showing the release notes themselves rather than a link.
