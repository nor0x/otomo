# Sandbox templates and the sandbox security model

This guide is for people who run an otomo server and want to give agents tools, languages and repositories in their
sandboxes. The behavior is specified in [spec 09](../specs/09-sandboxes.md); this guide explains how to use it and
what the sandbox does and does not protect against.

## What a sandbox is

Every agent with **Sandbox** turned on gets its own container:

- The image comes from the agent's **sandbox template**.
- `/home/agent` is a Docker volume that belongs to that sandbox. It survives stops, restarts and rebuilds. Only
  "Delete sandbox data" removes it.
- The working directory is `/home/agent/workspace`. The file tools, the terminal and the file browser start there.
- The container is created on first use and stopped after the agent's idle time ("Suspend after", 30 minutes by
  default). An active run or an open terminal keeps it running.

The engine is Docker (Docker Desktop, OrbStack or Docker Engine) or Podman with its Docker-compatible API, on the
machine the otomo server runs on. **Settings → Sandbox engine** shows what otomo found. otomo looks again every
minute, and "Check again" looks right away.

## Templates

**Settings → Sandbox templates** lists the templates. The built-in `default` template uses the full image (base image
plus Chromium, LibreOffice and fonts). It is read-only. Use **Copy** to start your own from it. An agent picks its
template under **Agent settings → Sandbox & browser**. If none is picked, the default is used.

A template has these parts:

| Part | When it runs | Runs as | Notes |
|---|---|---|---|
| Base image | – | – | An image with `sandboxd` in it: `otomo-sandbox-base` or `otomo-sandbox-full`, or your own image built `FROM` one of them. |
| Dockerfile fragment | When the template image is built | root | Appended after `FROM <base image>` and `USER root`; the image ends with `USER agent`. |
| Setup script | Once in a new sandbox, after the repositories are cloned | `agent`, in `/home/agent/workspace` | Runs again only for a new revision (see below). It runs with `bash`; a non-zero exit fails provisioning with `setup_failed`. |
| Startup script | Every time the container starts | `agent` | Failures are logged and do not stop the sandbox. |
| Environment variables | Set on the container | – | Plain values. Names starting with `OTOMO_` are reserved. At most 100 variables in total, secret ones included. |
| Secret environment variables | Set on the container | – | Kept in otomo's secret store and never returned by the API. Read the warning below. |
| Repositories | Cloned on first setup, before the setup script | `agent` | Into `/home/agent/workspace/<folder>`. A repository that is already cloned is skipped. |

### Template variables or agent variables?

There are two places to give a sandbox a secret that lasts:

| | Template secret environment variables | Agent secret variables |
|---|---|---|
| Where | **Settings → Sandbox templates** | **Agent settings → Sandbox & browser** |
| Who gets them | Every agent using the template | That agent only |
| When they are set | On the container, when it is created | For each `shell` command and CLI launch, never on the container |
| Visible to | Everything in the container, all the time (`env`, `/proc`, `docker inspect`) | Only the command that runs, while it runs |
| A change applies | After a rebuild | To the next command |
| Output scrubbing | Setup output and logs | All tool output, CLI events and logs of the agent's conversations |

Use the template for things every agent of a kind needs, such as a package registry token. Use agent variables for
an agent's own credentials, such as its GitHub token. An agent variable with the same name as a template variable
wins for that agent's commands (the editor notes it). You can also keep a secret an agent asked for as one of its
variables, right from the chat ([session secrets](session-secrets.md#keep-a-secret-for-an-agent)).

### Where to install what

- **Tools and languages go in the Dockerfile fragment**, and outside `/home/agent`. The volume is mounted over
  `/home/agent`, so anything the image put there is hidden. Install system-wide (`apt-get`, `/usr/local`, `/opt`),
  like the editor's examples do:

  ```dockerfile
  ENV RUSTUP_HOME=/usr/local/rustup CARGO_HOME=/usr/local/cargo PATH=/usr/local/cargo/bin:$PATH
  RUN curl --proto "=https" --tlsv1.2 -sSf https://sh.rustup.rs | sh -s -- -y --profile minimal \
      && chmod -R a+w /usr/local/rustup /usr/local/cargo
  ```

  The editor's **Add example** menu adds fragments for PowerShell, the .NET SDK, Rust and Go.
- **Per-sandbox state goes in the setup script**: dependencies of the cloned project, config files in the home
  folder, a database's first migration. Write the script so that running it twice does no harm. Check before you
  create or install anything (`[ -d node_modules ] || npm ci`). If provisioning is interrupted, the script can run
  again.
- **Services go in the startup script**: things that must run while the container is up, such as a database server.
  Start them in the background and return.

### Revisions, builds and rebuilds

A template's **revision** is a hash of everything that affects the sandbox: base image, Dockerfile fragment, setup
and startup scripts, environment variables, secret variables (each name and the stored secret it points to) and repositories. Name and description do not count.

- A template with a Dockerfile fragment gets its own image, tagged with the revision. It is built when a sandbox
  first needs it, or ahead of time with **Build now**, which shows the build log as it runs. A template without a
  fragment uses the base image directly.
- When the revision changes, existing sandboxes keep running on their old image and show **Update available**.
  **Rebuild** replaces the container with one from the new image and keeps `/home/agent`. The setup script then runs
  once for the new revision. With `Otomo:Sandbox:AutoRebuild=true`, the server removes the container when it suspends an idle sandbox, and the next use creates one from the new image.
- Template images that no sandbox has used for 7 days are removed.

### Private repositories

Give a repository an access token (for example a fine-grained GitHub token with read access to that one
repository). The token is stored in the secret store. During the clone it is handed to git through a one-shot
`GIT_ASKPASS` helper, which is deleted afterwards. It is not written into the repository's config, and clone output
is redacted. After the first setup, the sandbox has no copy of it. If the agent needs to push, give it a credential
on purpose, as a secret variable.

## Security model

### What the sandbox protects

The container is the boundary. Everything inside it, including the agent, the code it writes and runs, and the
programs it installs, is treated as untrusted (decisions D5 and D16).

- **No access to the host's container engine**: no Docker socket is mounted, and the container is not privileged.
- **Reduced capabilities**: every Linux capability is dropped, then only `CHOWN`, `DAC_OVERRIDE`, `FOWNER`,
  `SETUID`, `SETGID`, `KILL`, `NET_BIND_SERVICE` and `AUDIT_WRITE` are added back. The `agent` user has `sudo`
  inside the container, for installing packages, but root inside the container cannot mount file systems, change
  the network, load kernel modules or trace other processes.
- **Resource limits**: CPUs, memory and the number of processes come from the agent's settings (defaults: 2 CPUs,
  4096 MB, 1024 processes). Disk use is not limited by otomo.
- **Sandboxes cannot reach each other**: either each sandbox has its own network, or they share one network with
  inter-container traffic turned off.
- **The control daemon is not exposed**: otomo talks to `sandboxd` inside the container on a loopback-only host port
  or a private network. Every request needs that sandbox's token, which only the server and the container have. Port
  previews and the terminal go through otomo, which checks that you are signed in.
- **The host bridge is narrow**: programs in the sandbox can call otomo only through `sandboxd`'s bridge port, and
  only on allowlisted routes (`/mcp`, `/bridge/v1/…`), with the identity of that agent. Everything else, the
  normal API included, answers `404`.
- **Model API keys never enter a sandbox**: a template secret that is a model provider's API key is refused when the
  sandbox starts (`model_key_in_sandbox`). The agent's model calls are made by the server.
- **Sandbox content is shown, not run, in otomo**: the file browser shows files as text or images. File downloads and
  port previews are served with `Content-Security-Policy: sandbox`, so a page from the sandbox cannot act as otomo or
  read its cookies.
- **Secrets stay out of logs**: setup output, error messages and logs are redacted against every secret value
  revealed for the sandbox.

### What it does not protect (v1)

- **Secret environment variables are visible to everything in the container.** The agent, any script it runs and
  any package it installs can read them (`env`, `/proc`). Anyone who can run `docker inspect` on the host can read
  them too. The template editor shows this warning next to the secret fields. Only add secrets the agent is allowed
  to use, with the narrowest scope and an expiry date. An egress proxy that keeps secrets out of the container is
  planned (spec 09 §11).
  An agent's own secret variables (above) are set only while its commands run, which narrows this but doesn't remove
  it.
- **Outbound network access is open.** A sandbox can reach the internet and anything the host's network can reach,
  other than other sandboxes. If your server sits in a private network, keep that in mind or restrict egress with
  the engine's or the host's firewall.
- **The home folder export may contain credentials.** "Export home folder" downloads `/home/agent` as it is,
  including tokens of CLIs the agent signed in with.
- **The container is not a VM.** It shares the host's kernel. For hostile code, run the engine in a VM (Docker
  Desktop and OrbStack already do) or use a runtime such as gVisor.
- **The server's engine access is powerful.** Access to the Docker API is equivalent to root on the host. Protect
  the otomo server accordingly (spec 22 covers VPS deployments).

### Port preview, current limitation

A preview page runs in an opaque origin. Its own requests for scripts, styles and data reach otomo without your
session cookie and are refused, so today only self-contained single pages render. Native apps cannot open previews
in a browser tab. A fix is proposed in spec 09 §9.1.
