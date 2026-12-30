# Glossary

The canonical vocabulary for otomo. Every spec, class name, table name and UI label uses these terms with these spellings. If a spec needs a new term, add it here first.

C# type names are given in `code`. Entity fields are defined in [02-domain-model](specs/02-domain-model.md).

## Workspace & identity

| Term | Type | Meaning |
|---|---|---|
| **Workspace** | `Workspace` | The top-level data and access boundary. Every entity belongs to exactly one workspace. v1 has one default workspace per server (D1), but the schema allows more. |
| **User** | `User` | A person who can sign in. v1 has exactly one, the **Owner**, created during first-run setup. |
| **Device** | `Device` | A paired client (mobile app, another desktop) that holds a long-lived device token. Can be revoked. |
| **Server mode** | | otomo runs as a standalone ASP.NET Core process (VPS, cloud, Docker). |
| **Channel** | | The build line an image tag follows: `edge` (every push to `main`, deployed to staging) or a release (a `vX.Y.Z` tag, published as `<version>`, `<major>.<minor>` and `latest`). A server build defaults to the sandbox image of its own channel (D36, spec 22 §5.4). |
| **Embedded mode** | | The desktop MAUI app runs its bundled otomo server as a managed sidecar process on `127.0.0.1` (D2). |
| **Server profile** | `ServerProfile` | A saved connection in a native app: name, base URL, device token. The embedded server is the profile `local` ("This computer"). `ServerProfileStore` keeps the remote ones in the app's preferences and their tokens in the platform's secure storage (spec 21 NA-07, D41). |
| **Passkey** | `IdentityUserPasskey` | A WebAuthn credential the owner added in a browser to sign in to a server without the password (spec 03 API-11, D57). The server keeps its public key; signing in with it is not a fresh authentication. |
| **Pairing link** | | The text in a server's pairing QR code, `otomo://pair?url=<base64url of the server URL>&code=<pairing code>` (spec 03 §5.6). `/connect` accepts it scanned or pasted, and fills in the server address and code from it. |
| **Embedded server manager** | `EmbeddedServerManager` | The desktop app's supervisor of its embedded server: starts `otomo-server` with a per-run port and token, waits for `/health/ready`, restarts it after crashes (3 within 5 minutes), stops it on quit or leaves it running for the next app run when the user chose so (spec 21 §5.4). |
| **App-data folder** | `IAppDataFolder` | The platform folder of a desktop app (spec 00 §5) that holds the embedded server's data and the app's own files: `embedded.token`, `embedded.json`, `desktop.json`. |
| **App update** | `AppUpdater` | A newer release of the desktop app that the app downloads by itself and installs on "Restart to update": it stops the embedded server, quits, and Velopack's updater swaps the files and starts the new version (spec 24, D68). Only for the AppImage, the Windows installer and portable zip, and the Developer-ID macOS app. |
| **Update feed** | | Velopack's list of app packages for one runtime ID (`releases.<rid>.json` and the full `.nupkg` files it names), uploaded to each GitHub Release. Velopack calls it a channel; it is not the image **Channel** (spec 24, D68). |
| **Server update notice** | `ServerUpdateChecker` | What the owner of a server in server mode sees when a newer otomo release exists: Settings → About and a banner, with how to update this deployment and a reminder to back up first. The server looks anonymously on GitHub a minute after start and every 6 hours; it never updates itself (spec 25, D69). |
| **Desktop settings** | `DesktopSettings` | The desktop app's own settings in `<appdata>/desktop.json`: "Keep the server running when the app is closed", "Allow other devices to connect", the fixed port and the address other devices use (`publicBaseUrl`). Changed in Settings → This device through `getDesktopSettings`/`setDesktopSettings` (spec 21 NA-11, D48, D49). |
| **Sharing** | `SharingState` | Whether the embedded server serves other devices now: `on` (listening on `0.0.0.0:<port>`), `portInUse` (the setting is on but the port was taken, so the server listens on loopback only), `off`, or `stopped` (no local server runs) (spec 21 NA-11, D48). |
| **Network address** | `NetworkAddress` | An IPv4 address of this computer that other devices can reach, as the desktop app offers it for "Allow other devices to connect": kind `lan` (a private address on an interface with a default gateway) or `tailscale` (100.64.0.0/10) (D48). |
| **Bundled origin** | | The origin a native app serves its bundled SPA from, such as `app://0.0.0.1` (a custom URI scheme on Linux, D37). The SPA reaches the active server's origin from it with CORS and a bearer token. |
| **Frame route** | `NativeFrames` | `/_frame/<server path>` on a native app's bundled origin: the web host fetches a script block frame or an artifact file from the active server with the bearer token and answers it under `sandbox allow-scripts`, so untrusted pages run in sandboxed frames with their own policy (D73). |
| **App head** | | A native app project that starts the shared app code on one or more platforms: `Otomo.App` (Android, iOS, Windows), `Otomo.App.MacOS` (AppKit) and `Otomo.App.Linux` (GTK4). All heads share `Otomo.App.Shared` (spec 21 §5.1). |
| **Web host** | `IOtomoWebHost` | The part of a native app that owns its web view: it loads the SPA (from the bundle or from a server), injects `window.__OTOMO_NATIVE__` and carries the native bridge. `WebViewBridgeHost` (WebKitGTK, WKWebView) or `HybridWebViewHost`, per platform as D37 decides (spec 21 §5.2). |
| **Active connection** | `ActiveConnection` | The server a native app talks to now: base URL, token and profile ID of its active server profile, as `NativeBridge.getConnection()` returns them. Its origin is the one the bundled SPA's CSP and the web host's navigation rule admit besides the bundled origin (D38). None until a profile is active (spec 21 NA-05, NA-07). |
| **Bridge contract page** | | A developer page bundled only into debug builds of the native apps (`/_dev/bridge-contract/index.html` on the bundled origin) that calls every `NativeBridge` method through `maui-bridge.ts` and the native side and reports pass or fail per check (spec 21 NA-04, D39). |
| **Deep link** | `DeepLink` | An `otomo://` URI that opens the native app: `otomo://open?route=/…` (a route of the SPA) or a pairing link. Untrusted (D16): `DeepLinkRouter` turns it into a SPA route and hands it to the page's `onDeepLink`; a pairing link becomes `/connect?pair=…`, which fills in the form and never pairs by itself. Notification clicks take the same path (spec 21 §6.5, NA-08, D42). |
| **App lock** | `AppLock` | The optional setting of a mobile app, "Require device unlock to open otomo", kept on the device: after a fresh start, or after 5 minutes or more in the background, a native lock screen covers the app until the user passes the device's biometrics or PIN (`IDeviceAuthenticator`). While locked, deep links wait and the bridge refuses calls that act (`locked`) (spec 21 §6.6, NA-09, D43). |
| **Notification permission gate** | `NotificationPermissionGate` | When a native app asks the OS for permission to show notifications, where the OS asks (Android 13+): not at startup, but the next time the app comes to the foreground after the first notification it could not show. It asks at most once per install; that notification stays only in the inbox, and after a denial the app shows none (spec 21 NA-08, D59). |
| **Resume** | | The SPA or the native app coming back to the foreground. The SPA then sends its presence again, reconnects the realtime hub at once if it is down, checks a connection that says it is up after 30 s or more hidden, and resyncs when it had to reconnect (spec 21 §6.4, NA-09, D44). |
| **App package** | | An installable file of a native app made from its build or publish folder: the AppImage on Linux, the APK (and AAB) on Android, later MSIX and zip on Windows, the `.app` in a zip or dmg on macOS and the IPA on iOS (spec 21 §6.7). `scripts/package-*.sh` write them to `artifacts/packages/` (NA-10, D45, D46). |
| **Version code** | `ApplicationVersion` | The whole number an OS or app store compares to order builds (Android `versionCode`, Apple `CFBundleVersion`), next to the version shown (`ApplicationDisplayVersion`, `M.m.p`). Both come from `Version`: `((M×100+m)×100+p)×100+s`, with `s` = 99 for a release and the prerelease number otherwise (D46). |
| **Release signing** | | Signing an app package with the project's own keys, which the release workflow reads from CI secrets only. Without them a package is still built: signed with a throwaway key (Android's debug key) or not signed (Linux); the install guide says what the user then sees (spec 21 §6.7, D46). |
| **Release asset** | | A file of a GitHub Release, listed in its `SHA256SUMS`: the server archives `otomo-server-<version>-<rid>.tar.gz` (`.zip` for Windows), the app packages, and the SBOMs (`*.spdx.json`). `scripts/release.sh` makes and names them (spec 22 §9.1, D52). |
| **Server archive** | | The release asset `otomo-server-<version>-<rid>.tar.gz` (`.zip` for Windows) for running otomo without Docker or a desktop app: the self-contained `otomo-server` with its native libraries and the built SPA in `wwwroot/`, which a server-mode start serves by default (D52, D53). |
| **Service unit** | | The systemd unit `otomo-server install-service` writes for a bare-metal install (`/etc/systemd/system/otomo.service`): the server archive's `otomo-server` as user `otomo` with the `docker` group, its data in `/var/lib/otomo`, bound to loopback, with systemd's sandboxing options (D54). |
| **Service environment file** | | `/etc/otomo/otomo.env`, owned by root and readable only by it (0600), which systemd reads before it starts the service unit: the `OTOMO__*` settings of a bare-metal install, starting with the setup token `install-service` generates (D54). |
| **Deployment guide** | | One of the install and operation guides in `docs/guides/` (`deploy-*.md`, `backup-restore.md`): Docker Compose on a VPS, bare metal with systemd, Tailscale, Caddy, the desktop, PostgreSQL, backups. `scripts/test-guides.sh` runs their commands in containers (spec 22 DP-07). |
| **Release dry run** | | A release without publishing: `release.yml` started by hand, or `scripts/release.sh dry-run` locally, builds the binaries, packages, SBOMs, `SHA256SUMS` and the notes for a version, and pushes no image, creates no release and deploys nothing (D51). |

## Agents & conversations

| Term | Type | Meaning |
|---|---|---|
| **Agent** | `Agent` | A configured AI worker with its own instructions, model, tools, skills, MCPs, knowledge, sandbox, output type and policies. |
| **Agent version** | `AgentVersion` | An immutable snapshot of an agent's configuration (`AgentConfig`). Editing an agent creates a new version. Runs record which version they used. |
| **Harness kind** | `HarnessKind` | How an agent thinks: `Native` (otomo's own loop on `IChatClient`, spec 06) or `ExternalCli` (an official vendor CLI such as Claude Code, Codex or Vibe running in the sandbox, spec 08). |
| **Thread** | `Thread` | One conversation with one agent. An agent has many threads. Backed 1:1 by a durable **Conversation**. (In C#, `AgentThread` avoids a clash with `System.Threading.Thread`.) |
| **Entry** | `Entry` | One immutable item in a thread's transcript: user message, assistant message, tool call, tool result, input request, notice, error, and so on. Entries are append-only. |
| **Message image** | `MessageImage` | otomo's copy of a workspace image that an assistant or guest message shows with markdown, made when the message is sealed (spec 06 §9.1). |
| **Submission** | `Submission` | Queued input for a thread (user message, job prompt, delegation). Carries a client-generated `RequestId`, so resubmitting is idempotent. |
| **Run** | `Run` | Everything an agent does in response to one Submission, until it yields back (completed, failed, cancelled). A run consists of steps. |
| **Step** | `RunStep` | One model call (generation) plus the tool calls it requested. |
| **Tool** | `ToolDescriptor` | A function an agent can call. Sources: `Builtin`, `Mcp`, `Workspace` (workspace-control tools). |
| **Tool call** | `ToolCall` | One invocation of a tool inside a step, with arguments, status and result. |
| **Tool risk** | `ToolRisk` | How dangerous a tool is, used by the approval gate: `ReadOnly`, `Write`, `External`, `Destructive` (spec 06 §5.3, spec 15 §6.1). |
| **Approval key** | | The part of a tool call that approval patterns match against: the shell command, the URL host, the file path (spec 15 §6.2). |
| **Run task** / **Tool task** | `RunTaskDefinition` / `ToolTaskDefinition` | The durable tasks behind a run (`otomo.run`: generate, tools, compact, finish) and behind each tool call (`otomo.tool`: gate, execute, resume) (spec 06 §6). |
| **Compaction** | `CompactionPayload` | Replacing the older part of a thread's history in the model context with a model-written summary, recorded as a `compaction` entry. The transcript itself keeps every entry. |
| **Plan** | `PlanDoc` | The checklist an agent keeps with `update_plan`, stored in the thread's `thread.plan` state doc and shown in the chat. |
| **Steering** | | Sending a message while a run is active; it is added to the run before its next model call. The alternative is **queueing** (runs after the active run). |
| **Approval policy** | `ApprovalPolicy` | Per-agent rule that decides whether a tool call needs human approval: mode `Ask`, `Auto` or `Never`, plus allow and block lists. |
| **Input request** | `InputRequest` | A durable request for human input. Kind `Question` (from the `ask_user` tool), `Approval` (from the approval gate) or `Secret` (from `request_secret`, spec 30). Answered through a Signal. |
| **Inbox** | | The UI list of pending input requests across all agents. |
| **Approval pattern** | `ApprovalPattern` | An allow or block rule: a tool name or glob, optionally with a glob on the approval key, `tool(keyGlob)` (spec 15 §6.2). |
| **Notification channel** | `StoredChannel` | Where external notifications go besides Web Push: ntfy, Gotify, Telegram or a generic webhook. Its URL and token are secrets (spec 15 §6.5). |
| **Presence** | `PresenceTracker` | Which thread each realtime connection is viewing (`SetPresence`); notifications about it skip external channels. |
| **Delegation** | | One agent starting a **child run** on another agent (spec 17). |
| **Child run** / **child thread** | `Run.ParentRunId`, `AgentThread.ParentThreadId` | The run a delegation starts on another agent, in a new thread with `Origin = Delegation` that points back to the delegating thread. In `wait` mode the child run's task is a child task of the `delegate_to_agent` tool task (D26). |
| **Delegatable agent** | `DelegatableAgent` | An agent another agent may delegate to: enabled, not archived, native harness, not the caller, and in the caller's `Delegation.AllowedAgentIds` (empty = any) (spec 17 §6.2). |
| **Delegation chain** | | A run and its ancestors over `ParentRunId`; depth and cycle checks walk it (D30). |
| **Current activity** | `AgentRuntimeState.CurrentActivity` | Short text of what an agent's active run does now ("Thinking…", "Running shell: npm test", "Waiting for approval"), projected from run, tool and input events (spec 17 §5.1). |
| **Workspace control** | `WorkspaceControl`, `ToolSource.Workspace` | Tools that change otomo's configuration (agents, jobs, skills, knowledge bases, messages to agents); every call by an agent asks the user (spec 17 §5.3). |
| **Always-ask tool** | `ToolDescriptor.AlwaysAsk` | A tool whose agent calls ask in every approval mode, over allow lists and overrides, like workspace-control tools; block lists still deny first (D32). |
| **Approval summary** | `ApprovalPayload.Summary`, `IApprovalSummary` | One sentence from the tool on the approval card saying what the call does, e.g. which agents it involves. |
| **External CLI agent** | `ExternalCliConfig`, `HarnessKind.ExternalCli` | An agent that thinks with an official vendor CLI (Claude Code, Codex CLI, Mistral's Vibe CLI) running in its sandbox, signed in with the user's subscription or an API key (spec 08). |
| **External run task** | `ExternalCliRunTaskDefinition` | The durable task behind an external CLI agent's run (`otomo.external-run`: start, launch, stream, finish); it starts the CLI as a sandbox process once and maps its output to entries from a stored byte offset (spec 08 §6.2). |
| **CLI adapter** | `IExternalCliAdapter` | What otomo knows about one vendor CLI: install, status check, start command, and how its output events map to entries (spec 08 §5). |
| **Vendor session** | `AgentThread.ExternalSessionId` | The CLI's own conversation ID; each thread resumes its vendor session on the next message (spec 08 §3). |
| **CLI status** | `ExternalCliStatus` | Whether an external agent's CLI is installed (and which version) and signed in; signed in means only that the credential file exists, otomo never reads it (spec 08 §6.1). |
| **Terms acknowledgment** | `Agent.ExternalCliTermsAcknowledgedAt` | When a user confirmed the terms-of-service notice of an external CLI agent (spec 08 §8); runs of the agent need it. |
| **Permission prompt** | `permission_prompt` | The otomo MCP tool Claude Code calls (`--permission-prompt-tool`) when it needs permission for a tool; it becomes an approval input request (spec 08 §6.4). |
| **Terminal launch** | `TerminalLaunch` | A command the server registers for the next opening of a sandbox terminal session, such as the CLI's login command or `claude --resume` (spec 08 §6.1, §6.6). |
| **Agent status** | `AgentStatus` | Live state of an agent: `Idle`, `Running`, `WaitingForInput`, `Error`, `Disabled`. |

## Agents first (spec 23)

| Term | Type | Meaning |
|---|---|---|
| **Avatar seed** | `AgentAppearance.AvatarSeed` | The string avatomo derives an agent's face, colors, shape, hair and motion traits from; the same seed gives the same face everywhere. Defaults to the agent's ID; renaming an agent keeps its face (spec 23 §4.1, D65). |
| **Living avatar** / **static avatar** | `AgentAvatar` | An avatar animated by avatomo (breathes, blinks, looks around, follows the cursor, reacts), or avatomo's `toSVG` snapshot of one mood with no animation. Small and listed avatars are static; at most 40 living ones per page (spec 23 §6.3, D64). |
| **Avatar look** | `appearance.avatarLook`, `avatarOutline` | How avatars are drawn, one of avatomo's looks in the app's colors: shaded (default) or flat in each agent's colors, optionally outlined in the text color; mono ("Ink", silhouettes with the faces cut out) or outline ("Line") in the accent's deep tone. A look never changes a face's identity (spec 23 §6.3). |
| **Expression** | `AgentExpression` | The mood, gaze, talking state and one-shot reactions an avatar shows, computed from the agent's real status, current activity and stream; never shows work that is not happening (spec 23 §6.2). |
| **Rail** | | The app's left column: the otomo logo, every agent's avatar in the user's order, "New agent", then Inbox, Library and Settings. Replaces the feature sidebar (spec 23 §7.1, D63). |
| **Room** | | The home page `/`: all agents grouped as Needs you, Working, Around and Resting, a crew composer, and the widget board below (spec 23 §7.2). |
| **Agent space** | | An agent's pages under `/agents/[id]`: header with its living avatar and the tabs Chat, Profile, Computer, Activity, Settings (spec 23 §7.3). |
| **Profile** | `AgentProfileDto` | An agent's character sheet: who it is, what it knows, can do and makes, its routines, who it works with and its computer, with quick changes that save a new agent version (spec 23 §7.4). |
| **Library** | | `/library`: the shared resources in one place (artifacts, knowledge, skills, jobs, and links to output types, MCP servers, sandbox templates, usage and logs), each item showing the agents that use or made it (spec 23 §7.7). |
| **Mention** | `MentionRef` | `@slug` in a message the user writes, which addresses that agent: it answers. Only user-authored messages are parsed (spec 23 §6.4, D66). |
| **Host** / **guest** | `ThreadGuest` | The agent a thread belongs to, and another agent mentioned in it. |
| **Guest turn** | `guest.turn`, `guest.message` | One answer of a guest to one mention: worked out in its guest thread with its own configuration, then posted into the host thread (spec 23 §6.5). |
| **Guest thread** | `ThreadOrigin.Mention` | The guest's own thread for one host thread (`ParentThreadId` = the host thread), reused by every later turn of that guest there. |
| **Mention task** | `MentionTaskDefinition` | The durable task `otomo.mention` behind one user message that addresses guests: starts the guest turns as child tasks, posts each answer, then starts the host's run if the host was mentioned too (spec 23 §6.5). |
| **Colleagues section** | `ColleaguesConfig` | The system-prompt section that lists the other agents by `@slug`, name and description and says how this agent can involve them; on by default (spec 23 §6.7, D67). |

## Home designs (spec 26)

| Term | Type | Meaning |
|---|---|---|
| **Pack** | `HomePack` | The unit of storage and sharing for home customization: a folder with a manifest `pack.json` (`otomo.pack/v1`), themes, home designs, script blocks, assets and preview images. Every save makes a new immutable `HomePackVersion`. Kinds: the built-in pack `otomo/otomo`, the workspace's local pack `local/local`, and installed packs (spec 26 §4, D72). |
| **Local pack** | | The pack that holds everything the user and agents make. Editing a design from another pack first copies it here (**clone to customize**), so installed packs stay unchanged and can be updated. |
| **Theme** | | The look of a home design: **tokens** (validated values for the SPA's theme variables, fonts, radius, density) plus optional surface CSS, a background and fonts. Only tokens can apply app-wide (`appearance.appTheme`); CSS never leaves the home surface (D70). |
| **Home design** | | What the home page `/` shows: a theme reference and a layout of kind `grid` (blocks on a 12-column grid) or `template` (Liquid and HTML with `<otomo-block>` elements). Referenced as `<pack key>#<name>`; the default is `otomo/otomo#room`. |
| **Home surface** | | The element that renders a home design, right of the rail. Theme CSS and template HTML apply only inside it (`contain: paint`, selectors scoped); the rail, the phone tabs and approval dialogs are outside it (D70). |
| **Home draft** | | A change to the local pack (`local/local`) that touches no file of a design on the user's home page (home or phone), its theme, script blocks or assets. Agents write drafts without approval; changing what the user sees, choosing a design and installing packs ask (D71, spec 26 §6.10). |
| **Block** | | One unit of content in a home design. **Built-in blocks** are SPA components (`room`, `board`, `agents`, `screen`, `delegations`, `thread`, `knowledge-base`, the spec 20 widgets, …); **script blocks** are HTML and JavaScript from a pack in a sandboxed frame without network (spec 26 §5.4, §5.6). |
| **Block protocol** | | The `postMessage` contract between the home page and a script block (`homeApi` 1): `init`, `data`, `theme`, `asset`, `storage`, `intent` messages and the `otomo-block.js` SDK (spec 26 §5.6). |
| **Home data** | `HomeDataDto` | The read-only data model templates and script blocks see, in scopes (`agents`, `inbox`, `threads`, `delegations`, `jobs`, `artifacts`, `knowledge`, `prompts`, `usage`, …); never secrets (spec 26 §5.3). |
| **Intent** | | What a template link or script block asks the home page to do: `navigate`, `compose` (prefills the composer, the user sends), `openUrl` (after a host dialog), `copy`, `notify`. No intent acts for the user (spec 26 §6.6, D70). |
| **Safe mode** | | The Room design with the default theme regardless of the `home` preference, for one tab: `/?safe`, `Ctrl/Cmd+Shift+H`, or automatically when a design fails to render. |
| **Kiosk mode** | | A home design full-screen without the rail, for wall displays: `/?kiosk`; only the user turns it on, `Esc` leaves it (spec 26 §6.5). |
| **Gallery index** | | A JSON file (`otomo.gallery/v1`) listing packs with previews, download URLs and checksums. The server reads the indexes in `Otomo:Home:GalleryIndexes`; none is built in (spec 26 §6.9). |

## Generative UI (spec 27)

| Term | Type | Meaning |
|---|---|---|
| **OpenUI Lang** | | The line-oriented language agents write UI in (`name = expression`, starting at `root`), from thesysdev/openui; otomo implements version 1.x and checks itself against the upstream fixtures (D75, D76). |
| **UI program** | | The OpenUI Lang text of one UI: an `openui` block in an assistant message, the `ui` of a question, or `index.oui` of an `openui` artifact. |
| **`openui` block** | `OpenUiBlock` | A fenced block with the info string `openui` in an assistant message; rendered in the page while it streams (spec 27 §6.1). |
| **Component library** | `otomoLibrary`, `otomo.spec.json` | The components, functions, actions and query tools a program may use, defined with Zod in `web/src/lib/openui/library/` and versioned; it only grows compatibly within a version (D75). |
| **UI section** | `Prompts/openui.md` | The system-prompt section "Interactive UI", generated from the library at build time; in the context when `AgentConfig.Ui.Inline` is on or the output kind is `openui`. |
| **UI action** | `UiActionPayload` | A click or form submit in a program that sends a message to the agent: a user message marked with the control's label, form state and context, shown to the model as `<ui_action>` (D77). |
| **Query tool** | | A read-only data source a program can bind to: `home.<scope>` (spec 26 home data) or `file` (an artifact's data files). There are no mutations (D77). |

## CLI accounts (spec 28)

| Term | Type | Meaning |
|---|---|---|
| **CLI account** | `CliAccount` | One sign-in of a vendor CLI (Claude Code, Codex, Vibe by key only) made once for the workspace in Settings → Model providers, by subscription or API key, and used by the external CLI agents that choose it (or by all, when it is their CLI's **default account**) (D80). |
| **Vibe CLI** | `ExternalCliKind.Vibe` | Mistral's coding agent CLI (`vibe`, PyPI `mistral-vibe`), the third external CLI; installed with uv, signed in only by a key from its Vibe CLI page (spec 33, D93). |
| **Mistral allowance** | | One of the two monthly budgets of a Mistral plan: the Vibe allowance (Vibe CLI, Vibe Code) and the API allowance (API keys used by apps such as a `Mistral` provider connection); used up → `QuotaExceeded` (spec 33 §3). |
| **Account volume** | `CliAccount.VolumeName` | The Docker volume `otomo-cliacct-<id>` with the account's credential, its CLI install and `account.json`; mounted at `/otomo/accounts/<cli>`. The server never reads the credential on it. |
| **Account sandbox** | `Sandbox.Purpose = CliAccount` | A small container of a CLI account with only its account volume, where sign-in, sign-out, status and limit checks run through `otomo-cli-account`; stopped after 5 idle minutes (spec 28 §6.6). |
| **Account helper** | `otomo-cli-account` | The script in otomo's sandbox base image that is the only code handling an account's credential: install, login, status, limits, logout; it prints JSON without secrets (spec 28 §5.3). |
| **Credential link** | `CliAccountSpec` | How an agent's sandbox uses a mounted account: env files and links per CLI, settled by spec 28 CA-01. |
| **Environment file** | `ProcessStart.EnvFiles` | A variable sandboxd sets for one process from a file inside the container; the value never leaves that process (spec 28 §5.2). |
| **Limit window** | `LimitWindow` | One rolling usage limit of a subscription (5-hour, weekly, weekly per model): used percentage, reset time and state `Ok`, `Warning` or `Reached`. |
| **Limit snapshot** | `CliLimitSnapshot` | A CLI account's last known limit windows, observed in a run or by a check, merged window by window (D81). |
| **Value at API prices** | `UsageRecord.ValueMicroUsd` | What a subscription account's usage would have cost on the vendor's API; shown as a value, never counted as spend. |
| **Provider balance** | `ProviderConnection.Balance` | The credit a provider reports for an API key (OpenRouter in v1). |
| **Tested versions** | `IExternalCliAdapter.TestedVersions` (`CliVersionRange`) | The oldest and newest CLI version an adapter's arguments and event mapping were checked against; bumped when the fixtures are checked against a new release (spec 28 §6.12). |
| **CLI compatibility** | `CliCompatibility` | Where an account's installed CLI version stands against its adapter's tested versions: `Tested`, `NewerThanTested`, `OlderThanSupported` or `Unknown`. |
| **Release check** | `CliReleaseFeed` | The server's daily question to the npm registry for each CLI's `latest` dist-tag; it never installs anything (spec 28 §6.12, D89). |
| **Side-by-side install** | `cli/versions/<version>` | An account's CLI versions each in their own npm prefix on the account volume; `cli/current` points at the active one and `cli/bin` points through it, so an update or rollback is one atomic link switch (D89). |
| **Update policy** | `CliUpdatePolicy` | How an account's CLI is kept current: `AutomaticTested` (default; up to the tested versions), `Automatic` (latest), `Manual`, `Pinned` (spec 28 §6.13, D90). |
| **Update window** | `WorkspaceSettings.CliUpdates` | The daily time span (start and hours, workspace time zone) in which automatic CLI updates run. |
| **Update task** | `otomo.cli.update` | The durable task per CLI account that waits for the update window and an idle account, then installs the policy's target version. |
| **Agent pin** | `ExternalCliConfig.CliVersion` | The CLI version an external agent installs in its own sandbox; installed side by side like an account's, never updated automatically; "Update pin" moves it to the latest release (spec 28 §6.14, D91). |
| **CLI version source** | `CliVersionSource` | Whose CLI an external agent runs: `Agent` (its own install in `~/.local`) or `Account` (a mounted account's `cli/bin`). |
| **Rollback** | `POST /api/cli-accounts/{id}/rollback` | Switching an account's CLI back to the version that was active before the last update (`PreviousCliVersion`). |

## Speech (spec 29)

| Term | Type | Meaning |
|---|---|---|
| **Voice input** | | Recording speech with the microphone button in the composer and putting its transcript into the message box for the user to send (spec 29 §6.6, D83). |
| **Speech settings** | `SpeechSettings` | The workspace's choice of speech engine (`SpeechMode`: `Off`, `Local`, `Hosted`), the local model, the hosted `ModelRef` and an optional language hint; part of `WorkspaceSettings`, changed in Settings → Speech (spec 29 §4.1). |
| **Local speech engine** | `ILocalSpeechEngine` | whisper.cpp inside `otomo-server` through Whisper.net (CPU), running a local speech model (spec 29 §6.2). |
| **Local speech model** | `LocalSpeechModel` | A Whisper model in ggml format from the built-in catalog (`tiny`, `base`, `small`, `medium`, `large-v3-turbo`), downloaded into `<DataDir>/speech/models/` and checked against its pinned SHA-256 (spec 29 §4.2). |
| **Hosted speech model** | | A transcription model on a provider connection of a kind that offers it (`OpenAI`, `OpenAICompatible`), used through `ISpeechToTextClient` (spec 29 §5.3). |
| **Transcription** | `TranscriptionDto` | One synchronous request that turns one recording (WAV, 16-bit PCM, mono, 16 kHz) into text; neither audio nor text is stored (spec 29 §6.4). |
| **Speech readiness** | | Whether the speech settings can transcribe now, or the reason they cannot (`speech_off`, `speech_model_missing`, `speech_local_unavailable`, …); the composer shows the microphone button only when ready (spec 29 §6.1). |

## Session secrets (spec 30)

| Term | Type | Meaning |
|---|---|---|
| **Secret request** | `InputRequest` (kind `Secret`) | An input request created by the `request_secret` tool: the agent names an environment variable and says why; the user types the value into a password card. The response records only whether it was provided, never the value (spec 30 §4). |
| **Session secret** | `SessionSecretInfo` | A value the user gave through a secret request, keyed by thread, agent and name, held only in the server's memory until it expires, is forgotten, the thread is deleted or the server restarts. Agents use it but never see it (D87). |
| **Session secret placeholder** | | `{{secret:NAME}}` in a `web_fetch` header; the server fills in the session secret after the approval gate, only for the secret's allowed hosts (spec 30 §6.5). Not the same as a workspace package's secret placeholder. |
| **Agent secret variable** | `SandboxSettings.SecretEnv` | An environment variable name in an agent's config mapped to a workspace `Secret`; the value is decrypted for each of the agent's `shell` commands and CLI launches, never set in the container (spec 32, D92). |
| **Output redaction** | `ISecretRedactor` | Replacing session secret values (and their common encodings) in tool output, CLI events, logs and errors with `[secret:NAME]` before anything stores or shows them (spec 30 §6.6). |

## Memory (spec 31)

| Term | Type | Meaning |
|---|---|---|
| **Memory** | | All memory items of one agent: what it learned in earlier conversations. Context, not permission (D16, D88). Not the same as knowledge (spec 11), which holds documents the user adds. |
| **Memory item** | `MemoryItem` | One short statement (≤ 300 characters) with a type (`User`, `Preference`, `Project`, `Fact`, `Reference`, `Feedback`), scope, status (`Active`, `Suggested`, `Stale`), source (`Tool`, `Capture`, `Reflect`, `User`), trust (`Stated`, `Inferred`), pinned flag and provenance: the thread, entry and run it came from (spec 31 §4). |
| **Memory scope** | `MemoryScope`, `MemoryScopeKey` | Who an item is about: `User` items are only in that user's runs, `Agent` items in everyone's. Runs without a user see `Agent` items only (spec 31 §6.1). |
| **Memory capture** | `otomo.memory.capture` | The task that starts after a completed user run and asks the memory model for the few things worth keeping, with a user message as evidence; it saves them (`Auto`) or puts them up for review (`Suggest`) (spec 31 §6.5). |
| **Reflection** | `otomo.memory.reflect`, `MemoryReflection` | The nightly pass (or "Reflect now") over an agent's conversations since its watermark: extract, consolidate with the existing items, apply, report. Runs only while the agent is idle (spec 31 §6.6). |
| **Memory block** | | The `<memory>` context message before the latest user message: pinned items, then items recalled for that message, within the agent's token budget, marked as context, not instructions (spec 31 §6.4). |

## Durable execution (spec 07)

| Term | Type | Meaning |
|---|---|---|
| **Harness** | `DurableHarness` | The durable execution engine: one storage plus a scheduler. All state changes go through atomic commits. |
| **Conversation** | `Conversation` | The durable transcript behind a thread: an ordered log of entries plus state docs. |
| **Commit** | `CommitBuilder` | One atomic transaction that can append entries, change state docs, create or update tasks, and enqueue events. |
| **State doc** | `StateDoc` | A named, typed JSON document attached to a conversation (for example `agent`, `live`, `usage`). Changed only inside commits. Called "documents" in pi-durable; renamed here to avoid confusion with knowledge documents. |
| **Durable task** | `DurableTask` | A persisted state machine with named **phases**. Each phase ends with a **checkpoint**. After a crash, the current phase reruns from its start. |
| **Task definition** | `TaskDefinition<TState>` | Code that defines a task kind: name, version, initial state, phases. |
| **Signal** | `SignalDefinition<T>` | A typed external event (answer, approval, cancel, child finished) delivered to a sleeping task by key. |
| **Sleep** | | A task phase can end asleep until a time or a signal. A sleeping task holds no thread or process. |
| **Lease** | | A time-limited claim a scheduler holds on a runnable task, so only one worker runs it. |
| **Replay** | `ToolReplay` | What happens to a tool call interrupted by a crash: `Safe` (rerun it) or `Interrupted` (report an `interrupted` error to the model). |

## Computer (sandbox, browser)

| Term | Type | Meaning |
|---|---|---|
| **Sandbox** | `Sandbox` | An agent's isolated computer: a container plus a persistent volume, managed by a sandbox provider. |
| **Sandbox template** | `SandboxTemplate` | A reusable recipe: base image, Dockerfile fragment, setup scripts, env vars, secret references, repos to clone. |
| **Template revision** | `SandboxTemplate.Revision` | A hash of everything in a template that changes the sandbox (image, scripts, env vars, secret variables, repos). A new revision means a new template image, "update available" on existing sandboxes, and one more run of the setup script after rebuild (spec 09 §9.1). |
| **Sandbox engine** | `SandboxEngine` | The container engine the sandbox provider talks to (Docker, or Podman's Docker API), with its detected status `available`, `disabled` or `unavailable` (Settings → Sandbox engine). |
| **Install identity** | `SandboxTokenStore.InstanceId` | A random ID of one otomo installation, set as a label on its containers, volumes, networks and images, so two installations on one engine never touch each other's sandboxes (spec 09 §9.1). |
| **Port preview** | | A port that a program in the sandbox listens on, opened through otomo at `/api/sandboxes/{id}/ports/{port}/` with `Content-Security-Policy: sandbox` (spec 09 §6.7). |
| **Computer page** | | `/agents/[id]/computer`: an agent's sandbox status and actions with its terminal, files, ports and browser live view. |
| **Sandbox provider** | `ISandboxProvider` | The swappable backend that runs sandboxes (`Docker` in v1). |
| **sandboxd** | `otomo-sandboxd` | The daemon inside each sandbox. Exposes exec, files, PTY, ports and browser control to the server over HTTP and WebSocket, with token auth. |
| **Host bridge** | | A WebSocket the server keeps open to sandboxd so processes in the sandbox can call otomo at `OTOMO_BRIDGE_URL` (otomo MCP server, `otomo` helper), authenticated as the agent, never as the user (spec 09 §5.4). |
| **Sandbox status** | `SandboxStatus` | `None`, `Provisioning`, `Running`, `Suspended`, `Stopped`, `Failed`, `Deleting`. |
| **Terminal** | | An interactive PTY session in a sandbox, shown in the UI with xterm.js. The chat's "fallback to terminal". |
| **Browser** | | Chromium inside the sandbox, driven by Playwright. Mode `Off`, `Headless` or `Headful`. |
| **Browser service** | `otomo-browser` | The small Node service in the full image that drives Chromium with Playwright (over a pipe, no debugging port) and listens only on a Unix socket for sandboxd (spec 10 §5.1). |
| **Element ref** | | An ID like `e12` that a browser snapshot (`[ref=e12]`) gives an element of the page; the action tools take it instead of a CSS selector. Refs belong to the latest snapshot (spec 10 §9.1). |
| **Live view** | | The streamed screen of a headful sandbox desktop in the UI. |
| **Driver lease** | `IBrowserLeaseService` | The rule that only one actor (agent or human) controls a browser at a time. Human takeover blocks agent actions. |
| **Driver** | `BrowserDriver` | Who holds an agent's driver lease: `None`, `Agent` (during a browser tool call) or `User` (after "Take control", until "Give control back" or 10 minutes without input, the **idle release**). |

## Capabilities

| Term | Type | Meaning |
|---|---|---|
| **Provider connection** | `ProviderConnection` | A configured model provider account: kind (`OpenAI`, `Anthropic`, `OpenRouter`, `OpenAICompatible`, `Ollama`), endpoint, secret reference. |
| **Model ref** | `ModelRef` | `{ connectionId, modelId }`. Identifies one model on one connection. |
| **Secret** | `Secret` | An encrypted value (API key, token, password). Referenced by ID, never shown in full after creation. |
| **Skill** | `Skill` | A folder in the Agent Skills format: `SKILL.md` (frontmatter `name`, `description`) plus optional scripts and resources (D11). |
| **Built-in skill** | `SkillSource.BuiltIn` | A read-only skill shipped with the server (`sandbox/skills/`), seeded into every workspace; "Duplicate" makes an editable copy (spec 12 §6). |
| **Skills index** | | The context section that lists an agent's enabled skills by name and description; the model calls `load_skill` to read one (spec 12 §5.2). |
| **Skill sync** | `SkillSync` | Copying an agent's skills into its sandbox at `~/.otomo/skills/<name>/`, driven by a manifest of content hashes (spec 12 §6). |
| **MCP server** | `McpServer` | A Model Context Protocol server definition: transport `Stdio` (runs in the sandbox) or `Http` (remote). |
| **MCP client pool** | `IMcpClientPool` | The server's live MCP sessions, one per agent and server; idle sessions close after 10 minutes, and a changed definition or secret reconnects (spec 13 §6.2). |
| **Elicitation** | | A request from an MCP server, during a tool call, for information from the user; it becomes an input request (`Question`, source `mcp_elicitation`) and the call waits for the answer (spec 13 §6.4). |
| **otomo MCP server** | `OtomoMcpServer` | otomo's own MCP endpoint `/mcp`: users (device token or cookie) get workspace tools; agents reach it through the host bridge, get only their own tools, and their calls pass the approval gate (spec 13 §6.5). |
| **In-process input request** | `InProcessInputs` | An input request whose asker waits in the server process instead of a sleeping durable task (elicitation, bridge calls); a server restart ends the wait (spec 13 §9.1). |
| **Knowledge base** | `KnowledgeBase` | A collection of documents indexed for retrieval. Maps to one LiteGraph graph. Attachable to many agents. |
| **Knowledge document** | `KnowledgeDocument` | One uploaded or fetched source file in a knowledge base. |
| **Chunk** | | A retrievable text span of a knowledge document, stored as a LiteGraph node with a vector. |
| **Entity** | | A named thing (person, organization, concept) extracted from chunks, stored as a LiteGraph node. Entities are linked by relation edges (GraphRAG). |
| **Ingestion task** | `KnowledgeIngestTaskDefinition` | The durable task `otomo.knowledge.ingest` that turns one knowledge document into graph nodes: extract, chunk, embed, write, graph, finalize (spec 11 §6.1). |
| **Document extractor** | `IDocumentExtractor` | The one in-process xberg wrapper that turns documents (PDF, DOCX, HTML, ...) into markdown or text with size, time and archive limits; used by ingestion and `web_fetch` (spec 11 §9.1). |
| **Public HTTP fetcher** | `PublicHttpFetcher` | The server's SSRF-guarded http(s) client for content named by agents or users (`web_fetch`, knowledge "Add URL"): every connection's resolved address must be public (spec 11 §9.1). |
| **Auto-retrieval** | | Knowledge search with the latest user message before a model call, injected as delimited `<knowledge>` blocks (spec 11 §6.3). |
| **Output type** | `OutputType` | A definition of what an agent must produce: kind, prompt contract, optional template, validator, renderer. |
| **Output delivery** | `OutputDelivery` | How the result is handed over: `Message` (in the final answer) or `Artifact` (published files) (spec 14 §4). |
| **Output contract** | | The system-prompt section an output type adds: kind, delivery, its contract text with `{{template.path}}` filled in, and for `Artifact` delivery the instruction to call `publish_artifact` (spec 14 §6). |
| **Output template** | `TemplateSync` | A zip attached to an output type (`TemplateFileId`), synced into the sandbox at `~/.otomo/templates/<slug>/` before runs, like skills (spec 14 §5.3). The slug comes from the output type's name. |
| **Output validator** | `IOutputValidator` | Checks a run's result against its output type in `RunTask.finish`; on failure the run gets feedback and another try, up to `MaxRetries` (spec 14 §5.2). |
| **Auto-publish** | | For `Message` delivery with `AutoPublishMessage`: the output extracted from the final answer is published as an artifact, a new version per run in the same thread (spec 14 §9.1). |
| **Agent package** | | A zip/folder (`agent.yaml`, `instructions.md`, optional skills/output type/template) that exports or imports an agent without secrets (spec 05 §5.2). |
| **Agent template** | | A built-in agent package offered in the "New agent" gallery (spec 05 §6.6). |
| **Artifact** | `Artifact` | A produced deliverable (markdown, code, chart, PDF, docx, ...) with versions (`ArtifactVersion`) and stored files. |
| **Artifact preview** | `ArtifactPreviewTaskDefinition` | A PDF made from a Word, Excel or PowerPoint artifact version with LibreOffice inside the agent's sandbox (`otomo.artifact.preview`), stored as `PreviewFileId` (spec 14 §5.4). |
| **Job** | `Job` | An automation: an agent, a prompt template, one or more **triggers**, and a target thread policy. |
| **Trigger** | `JobTrigger` | What starts a job: `Cron`, `Webhook`, `Manual`. |
| **Job run** | `JobRun` | One execution of a job. Links to the run it started. |
| **Occurrence key** | `JobRun.OccurrenceKey` | What makes one start of a job unique: the UTC instant of a cron occurrence, the webhook's `X-Otomo-Delivery` ID (or a new ID), or `manual:<requestId>`. A job never has two job runs with the same key (spec 16 §3). |
| **Prompt template** | `JobTemplate` | A job's prompt with `{{name}}` placeholders and no logic; built-in variables, run variables and `{{payload}}` (spec 16 §4). |
| **Thread policy** | `JobThreadPolicy` | Where a job run talks to its agent: `NewThreadPerRun` or `FixedThread`. |
| **Concurrency policy** | `JobConcurrencyPolicy` | What a new job run does while another run of the same job is active: `Skip`, `Queue` or `Allow`. |
| **Job slots** | `JobSlotsDoc` | The durable state doc `job.slots` of a job: its active and waiting job runs. Every trigger and every end of a job run changes it with a version check, so concurrency decisions never race (spec 16 §9.1). |
| **Missed occurrence** | | A cron occurrence that passed while the server was down. On wake, a trigger more than `MissedFireWindowMinutes` late fires once with `trigger.missed = true` and skips older ones (spec 16 §6.1). |
| **Webhook token** | `JobTrigger.WebhookTokenHash` | The 32 random bytes (base64url) in a webhook trigger's URL. Only its SHA-256 is stored; the URL is shown once and can be rotated (spec 16 §6.2). |
| **Workspace-control tools** | | Tools (and an MCP server) that let agents manage otomo itself: create agents, edit jobs, change layout. Always gated by approval. |
| **Preference** | `UserPreference` | A per-user JSON document under a key (`appearance`, `chat`, `layout`, `home`), validated against its JSON Schema in `Otomo.Server/Preferences/Schemas/` (spec 20 §4.1). A key nobody saved is its default. |
| **Layout** | `layout` preference | The user's customizable UI arrangement: sidebar items, pinned agents and the overview dashboard's widgets (spec 20 §4.1); version 2 holds the rail, the room options and the widget board instead (spec 23 §4.5). Agents change it only through `update_layout`, with approval. |
| **Widget** | | One tile of the overview dashboard (`agentGrid`, `inbox`, `runningNow`, `upcomingJobs`, `usage`, `pinnedArtifacts`, `artifact`, `markdown`, `quickPrompt`, `jobStatus`), with a size and options. Unknown types from a newer server are ignored. The board of widgets is the `board` block of a home design (spec 26). |
| **Approval preview** | | The before/after view an approval card shows for a change an agent asks to make, computed when the approval is asked for (first used by `update_layout`, D34). |
| **Slash command** | `SlashCommand` | A chat shortcut. Built-in (`/new`, `/terminal`, ...) or user-defined: a prompt template with `{{input}}`, `{{date}}` and `{{agent.name}}`, for all agents or one (spec 20 §6.3). |
| **Backup** | | A `.tar.gz` archive of the database, knowledge store and files, plus the Data Protection keys only when a passphrase encrypts it (AES-256-GCM, `docs/guides/backup-format.md`). Restored offline with `otomo-server restore` (spec 20 §6.4). |
| **Fresh authentication** | | Having entered the password again in the last 10 minutes (`POST /api/auth/confirm`); required for sensitive actions such as downloading a backup (D35). |
| **Workspace package** | `WorkspacePackage` | The configuration export of a workspace: agents (as agent packages), skills, output types, sandbox templates, MCP servers, jobs, slash commands and preferences, without secret values or webhook tokens. Import matches items by name (spec 20 §6.5). |
| **Secret placeholder** | `SecretPlaceholder` | How a workspace package refers to a secret: by its name. On import the name is looked up; a missing secret is listed, and what needs it is imported without it. |
| **Third-party license list** | | `src/Otomo.Server/About/third-party-licenses.json`, generated by `scripts/gen-licenses.mjs` from the shipped NuGet and npm packages and checked in CI; shown on the About page (spec 20 ST-10). |

## Observability

| Term | Type | Meaning |
|---|---|---|
| **Trace** | | The OpenTelemetry trace of a run: spans for each step, model call and tool call. |
| **Usage record** | `UsageRecord` | Tokens and cost of one model call. Aggregated per run, agent and day. |
| **Log event** | `LogEvent` | A structured log line linked to a workspace, and optionally an agent, run or sandbox. |
| **Run trace** | `RunTraceDto` | The timeline of one run built from its stored rows (steps, model calls, tool calls, input requests, restarts, errors) with totals; shown as a waterfall at `/runs/{id}` and in the chat's Trace panel (spec 18). Not the OpenTelemetry trace, which is only exported. |
| **Diagnostics bundle** | | A zip of the diagnostics, the last 24 hours of log events and a readme, with secret values redacted; downloaded from Settings → Diagnostics after a fresh authentication (spec 18). |
| **Event** | `OtomoEvent` | A realtime notification pushed to clients over SignalR (spec 03). |
| **Fake provider** | `ProviderKind.Fake` | Test-only model provider with scripted responses, enabled by `Otomo:Testing:EnableFakeProvider` (spec 04 §10). |
