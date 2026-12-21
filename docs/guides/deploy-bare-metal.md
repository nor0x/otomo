# otomo on bare metal with systemd

Runs the self-contained `otomo-server` from a release's server archive as a systemd service on a Linux server or VM,
without Docker Compose (spec 22 §5.3). Sandboxes still need a container engine on the same machine (Docker Engine; see
the end for rootless Podman). The server listens on `127.0.0.1:8080`; reach it through [Tailscale](deploy-tailscale.md)
or [Caddy](deploy-caddy.md).

> **Read [`docs/security.md`](../security.md) first.** Membership in the `docker` group is root-equivalent on the host
> (T4): the service runs as its own user, but that user can start any container. Use a VM or machine of its own.

## 1. What the machine needs

- Linux with systemd and glibc, x86-64 (`linux-x64`) or ARM64 (`linux-arm64`).
- ICU and the CA certificates; OpenSSL 3 is part of every current distribution. On Debian and Ubuntu:
  ```bash
  sudo apt-get install -y ca-certificates curl libgomp1 "$(apt-cache search --names-only '^libicu[0-9]+$' | cut -d' ' -f1 | sort -V | tail -n 1)"
  ```
  (`libicu76` on Debian 13, `libicu74` on Ubuntu 24.04.) `libgomp1` is for voice input on this server
  ([voice input](voice-input.md)); without it, Settings → Speech offers only a provider.
- Docker Engine for sandboxes ([Docker's install guide](https://docs.docker.com/engine/install/)), which creates the
  `docker` group. Install it before the service: the unit runs the server with that group, and without the group
  systemd does not start it (`status=216/GROUP`; `install-service` warns). Without Docker, write the unit with
  `install-service --no-docker` (step 3); the server then runs, and **Settings → Sandbox templates & engine** says that
  no engine is available.

## 2. Install the server

Download the archive for your machine and `SHA256SUMS` from the release (replace `0.1.0`; use `linux-arm64` on ARM64),
and check it ([installing-apps.md §1](installing-apps.md#1-check-the-download)):

```bash
VERSION=0.1.0 RID=linux-x64
```
```bash
curl -fsSLO "https://github.com/nor0x/otomo/releases/download/v$VERSION/otomo-server-$VERSION-$RID.tar.gz" && curl -fsSLO "https://github.com/nor0x/otomo/releases/download/v$VERSION/SHA256SUMS" && sha256sum -c SHA256SUMS --ignore-missing
```

Unpack it into `/opt/otomo` (the archive has one top folder; the files belong to root, and the service can read but not
change them):

```bash
sudo mkdir -p /opt/otomo && sudo tar -xzf "otomo-server-$VERSION-$RID.tar.gz" -C /opt/otomo --strip-components=1 --no-same-owner
```

The folder holds `otomo-server`, its native libraries, `appsettings.json` and the web UI in `wwwroot/`, which the
server serves by default (D53).

## 3. The service

`install-service` writes the systemd unit and, the first time, `/etc/otomo/otomo.env` with a new setup token (D54). It
creates no user and starts nothing:

```bash
sudo /opt/otomo/otomo-server install-service
```

Then create the service user, and start the service now and at every boot:

```bash
getent passwd otomo >/dev/null || sudo useradd --system --user-group --home-dir /var/lib/otomo --no-create-home --shell /usr/sbin/nologin otomo
```
```bash
sudo systemctl daemon-reload && sudo systemctl enable --now otomo
```

Check it:

```bash
systemctl status otomo
```
```bash
curl -fsS http://127.0.0.1:8080/health/ready
```

prints `Healthy`. Read the setup token (systemd reads the file as root; nothing else can):

```bash
sudo grep SETUPTOKEN /etc/otomo/otomo.env
```

Reach the server through an SSH tunnel for now (`ssh -L 8080:127.0.0.1:8080 <server>`, then `http://localhost:8080`),
or set up [Tailscale](deploy-tailscale.md) or [Caddy](deploy-caddy.md) first, and complete the setup page with the
token.

`install-service` options: `--data-dir` (default `/var/lib/otomo`), `--urls` (default `http://127.0.0.1:8080`),
`--user`, `--name`, `--docker-group` or `--no-docker`, `--env-file`, `--unit-dir`, `--exec`, `--print` (show the
unit, write nothing) and `--force` (replace the unit; the environment file is never replaced). `otomo-server
install-service --help` lists them.

### The unit

This is what `install-service` writes with the defaults (`sudo /opt/otomo/otomo-server install-service --print` shows
yours). To write it by hand, save it as `/etc/systemd/system/otomo.service`, create `/etc/otomo/otomo.env` (mode `0600`)
with `OTOMO__AUTH__SETUPTOKEN=<long random value>`, and continue with `useradd` above.

<!-- test-guides: unit -->
```ini
# otomo server, bare metal (docs/guides/deploy-bare-metal.md). Written by otomo-server install-service (D54);
# regenerate it with install-service --force rather than editing it. Settings and the setup token: /etc/otomo/otomo.env
[Unit]
Description=otomo server
Documentation=https://github.com/nor0x/otomo/blob/main/docs/guides/deploy-bare-metal.md
Wants=network-online.target
After=network-online.target docker.service

[Service]
Type=exec
User=otomo
Group=otomo
# The Docker socket's group, for sandboxes. Root-equivalent on this host (docs/security.md, T4).
SupplementaryGroups=docker
WorkingDirectory=/opt/otomo
ExecStart=/opt/otomo/otomo-server --data-dir /var/lib/otomo --urls http://127.0.0.1:8080
EnvironmentFile=-/etc/otomo/otomo.env
Environment=ASPNETCORE_ENVIRONMENT=Production DOTNET_NOLOGO=true DOTNET_CLI_TELEMETRY_OPTOUT=true
StateDirectory=otomo
StateDirectoryMode=0750
ReadWritePaths=/var/lib/otomo
UMask=0027
Restart=on-failure
RestartSec=5
# The server drains running work for up to 30 s on SIGTERM (spec 03 §6).
TimeoutStopSec=40
NoNewPrivileges=yes
ProtectSystem=strict
ProtectHome=yes
PrivateTmp=yes
PrivateDevices=yes
ProtectKernelTunables=yes
ProtectKernelModules=yes
ProtectKernelLogs=yes
ProtectControlGroups=yes
ProtectClock=yes
ProtectHostname=yes
RestrictNamespaces=yes
RestrictRealtime=yes
RestrictSUIDSGID=yes
LockPersonality=yes
RestrictAddressFamilies=AF_UNIX AF_INET AF_INET6 AF_NETLINK
SystemCallArchitectures=native
SystemCallFilter=@system-service
SystemCallErrorNumber=EPERM
CapabilityBoundingSet=
AmbientCapabilities=
# Not MemoryDenyWriteExecute: the .NET JIT writes code at run time.

[Install]
WantedBy=multi-user.target
```
<!-- test-guides: end -->

`ProtectSystem=strict` makes the whole file system read-only for the server except its data folder; the Docker socket
still works (connecting to a socket is not a write). `MemoryDenyWriteExecute` is left out because the .NET JIT needs
it off. `systemd-analyze security otomo` rates the unit's exposure.

## 4. Settings

Every `Otomo:*` setting goes into `/etc/otomo/otomo.env` as `OTOMO__<SECTION>__<KEY>=value` (the file has examples):
`OTOMO__PUBLICBASEURL`, `OTOMO__PROXY__TRUSTED` (behind Caddy), the database ([deploy-postgres.md](deploy-postgres.md)).
After a change:

```bash
sudo systemctl restart otomo
```

The data folder is `/var/lib/otomo` (database, files, keys, logs, backups), owned by `otomo` and `0750`.

## 5. Every day

- **Logs:** `journalctl -u otomo -f`; log events also in **Settings → Diagnostics**.
- **Updates:** otomo tells you when a new release is out (a banner, and **Settings → About → Server updates**); it never
  updates itself. `OTOMO__UPDATES__CHECK=false` in `/etc/otomo/otomo.env` turns the check off (an anonymous request to
  `api.github.com` every 6 hours). To update, make a backup ([backup-restore.md](backup-restore.md)), download and check
  the new archive as in step 2,
  then replace the program folder and restart:
  ```bash
  sudo systemctl stop otomo && sudo rm -rf /opt/otomo && sudo mkdir -p /opt/otomo && sudo tar -xzf "otomo-server-$VERSION-$RID.tar.gz" -C /opt/otomo --strip-components=1 --no-same-owner && sudo systemctl start otomo
  ```
  The unit and the environment file stay. Migrations run at start.
- **Backups and restore:** [backup-restore.md](backup-restore.md).

## 6. Uninstall

```bash
sudo systemctl disable --now otomo && sudo rm /etc/systemd/system/otomo.service && sudo systemctl daemon-reload
```

`/opt/otomo`, `/etc/otomo`, the user `otomo` and the data in `/var/lib/otomo` stay until you remove them
(`sudo rm -rf /var/lib/otomo` deletes every thread, file and secret and cannot be undone). Sandboxes are containers and
volumes named `otomo-sbx-*` on the Docker engine.

## Rootless Podman instead of Docker

Not checked by `scripts/test-guides.sh`; an outline for people who know rootless Podman. Run the engine as the service
user so no root-equivalent group is needed: give `otomo` subordinate IDs (`/etc/subuid`, `/etc/subgid`), enable its user
manager with `sudo loginctl enable-linger otomo`, enable its socket with
`sudo systemctl --user -M otomo@ enable --now podman.socket`, then regenerate the unit with
`sudo /opt/otomo/otomo-server install-service --no-docker --force` and add
`OTOMO__SANDBOX__DOCKERENDPOINT=unix:///run/user/<uid of otomo>/podman/podman.sock` to `/etc/otomo/otomo.env`.

## What `scripts/test-guides.sh` checks

The `systemd` phase runs this guide in a throwaway Debian 13 container with systemd as PID 1 (rootless Podman, nothing
of the host mounted): the archive in `/opt/otomo`, `install-service`, the user, `systemctl enable --now`, `Healthy` on
loopback, the web UI from `wwwroot/`, the process running as `otomo` with the `docker` group, the token in a `0600` file,
writes only under `/var/lib/otomo`, one knowledge document indexed and found (also after the restore and the restart),
a stop → restore → start of a backup, and a container restart standing in for a reboot. The knowledge check uses the
test-only Fake model provider, turned on by the script's own drop-in
(`/etc/systemd/system/otomo.service.d/test-guides.conf`), not by this guide. `systemd-analyze verify` and `systemd-analyze security` check the unit, and the unit above must equal the one
`install-service` writes. There is no Docker engine inside, so no sandbox starts; a real machine shows that.
