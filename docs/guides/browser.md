# The agent's browser, the live view and logging in for an agent

This guide is for people who give agents a browser. The behavior is specified in [spec 10](../specs/10-browser.md);
this guide explains how to use it, how to log in to a site for an agent, and what to watch out for.

## Turning it on

The browser runs inside the agent's sandbox, so the agent needs **Sandbox** turned on and a template based on the
**full** image (the built-in `default` template is). Pick a mode under **Agent settings → Sandbox & browser → Browser**:

| Mode | What it is | Live view |
|---|---|---|
| Off | No browser tools. | — |
| Headless | Chromium without a screen. Fast and light. | No; "Show last screenshot" instead |
| With live view | Chromium on a virtual screen (1280×800) that you can watch and take control of. | Yes |

The browser starts on the agent's first browser step (or when you open the live view of an agent with a live view)
and stops when the sandbox suspends.

## What the agent can do

The agent gets the `browser_*` tools: open pages, read them as an accessibility snapshot with element refs, click,
type, select, press keys, scroll, take screenshots, manage tabs, download files into `workspace/downloads/`, upload
files from the sandbox, and evaluate JavaScript in the page.

Every browser tool goes through the approval gate, in every approval mode:

- `browser_navigate`, `browser_tabs` and `browser_download` use the **host** of the URL as their approval key. Rules
  like `browser_navigate(*.github.com)` (allow) or `browser_*(*.example.com)` (block) work on hosts.
- `browser_evaluate` always asks, even in Auto mode, unless you set its approval differently yourself.
- Block lists always win, auto-approve included.

Host rules cover the addresses the agent asks for. They do not cover where a page sends the browser by itself
(redirects, links a click follows, scripts). Use them to steer the agent, not as a network firewall.

Agents that run Claude Code or Codex (external CLI agents) get the same tools through otomo's MCP server, which the
CLI lists as `otomo`. The rules above apply to them unchanged: write them with the tool's own name
(`browser_navigate(*.github.com)`), not the CLI's name for it (`mcp__otomo__browser_navigate`). Their screenshots are
stored like any other agent's, but the CLI's tool card in the chat shows only the text line, not the picture.

## Watching and taking control

Open the live view from the chat header (the globe button) or from **Computer → Browser**. The badge says who drives:

- **Agent is driving** — a browser step is running right now.
- **Nobody is driving** — the agent will take the browser on its next browser step.
- **You are driving** — you took control. Your clicks and keys go to the browser. The agent's browser steps fail
  right away with `browser_taken_over` until you give control back.

**Take control** works at any time; a step that is already running finishes first. Only the person who drives can
type in the URL bar, switch tabs and send input; otomo's server checks this, not only the page. **Give control back**
when you are done. If you do not touch the browser for 10 minutes, control goes back to the agent by itself and the
live view says so.

On a phone or tablet, tap to click and drag to drag. The keyboard button opens the phone's keyboard.

## Saving a screenshot for the agent

The camera button in the live view (next to full screen; for headless agents next to "Show last screenshot") saves a
screenshot of the active tab into the agent's sandbox, in `workspace/screenshots/screenshot-<UTC time>.png`. The
arrow next to it chooses between the visible area and the full page. You do not need to take control: it works while
the agent drives. The notice that follows offers **Open in Files**, **Copy path** and **Add to message**, which puts
the path into your message box (it is not sent), for example "look at `/home/agent/workspace/screenshots/…png`, the
button is misaligned". The agent learns about a screenshot only when you send it. otomo never deletes these files.

## Logging in for an agent

Agents should never get your passwords. When a site needs a login, a CAPTCHA or a second factor, let the agent ask
you and do that part yourself in the live view:

1. The agent runs into the login page and calls `ask_user`, for example: "Please log in to GitHub in the browser
   live view, then press Done."
2. You open the live view, press **Take control**, log in (including any 2FA prompt), and press **Give control back**.
3. You answer the question ("Done"). The agent continues, now logged in.

Put the pattern into the agent's instructions so it uses it, for example:

> When a site asks you to log in, solve a CAPTCHA or confirm a code, do not try to get past it yourself. Call
> `ask_user` and ask me to do it in the browser live view, then wait for my answer.

Headless agents have no live view. Give such an agent a live view for the login (switch its mode to **With live
view**, log in, switch back): both modes use the same profile, so the login stays.

## The profile and "Reset browser profile"

The browser keeps a profile on the sandbox volume (`/home/agent/.otomo/browser/profile`): cookies, logins, site
settings. It survives stops, restarts and rebuilds of the sandbox, which is what makes the login hand-off useful.

**Agent settings → Sandbox & browser → Reset browser profile** stops the browser and deletes that folder, and only
that folder: the agent is logged out of every site. Downloads and other files stay. It cannot be undone. While a browser
step of the agent is running, otomo refuses it; try again when the step is done. Deleting the sandbox data removes the profile too.

otomo never shows cookies or profile contents through its API.

## Security notes

- Pages, snapshots, evaluate results, downloads and screenshots are untrusted data. The agent sees them as tool output,
  and they cannot change approvals, tool availability or block lists. A page can still try to talk the agent into
  something; approvals are how you stay in charge.
- A logged-in profile is a powerful thing. otomo warns when the browser is on for an agent that can also control the
  workspace or delegate to other agents: a hostile page could try to misuse both. Prefer separate agents for browsing
  logged in and for workspace control.
- Chromium is driven over a pipe, not a debugging port, and the browser service listens only on a Unix socket inside
  the container. Nothing of the browser is published outside the sandbox except the live view, which goes through the
  otomo server with your sign-in and only to people in your workspace.
- Model API keys never go into sandboxes; the browser does not change that.
