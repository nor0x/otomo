# otomo on a VPS with Docker Compose

Runs the otomo server image (spec 22 §5.2) with [`deploy/docker-compose.yml`](../../deploy/docker-compose.yml) on a
Linux server: its data in a Docker volume, its sandboxes on the same Docker engine, the web UI on `127.0.0.1:8080`
behind [Tailscale](deploy-tailscale.md) or [Caddy](deploy-caddy.md). For a server without Docker Compose see
[bare metal with systemd](deploy-bare-metal.md); for PostgreSQL see [deploy-postgres.md](deploy-postgres.md).

[`scripts/install.sh`](../../scripts/install.sh) does sections 1 to 3 in one go (the readme's quick start); this guide
is the same by hand.

> **Read [`docs/security.md`](../security.md) first.** The server gets the host's Docker socket to start sandboxes, which
> is root-equivalent on that host (T4). Give otomo a VM or machine of its own, not one that runs other services.

## 1. The machine

- A Linux VM with Docker Engine and the compose plugin ([Docker's install guide](https://docs.docker.com/engine/install/)),
  amd64 or arm64. Ubuntu 24.04 or Debian 13 are what the guides assume.
- A user that may run `docker`: the commands below run without `sudo`. Docker's install guide does not do that; its
  [post-installation steps](https://docs.docker.com/engine/install/linux-postinstall/) do
  (`sudo usermod -aG docker $USER`, then log in again). Membership in the `docker` group is root-equivalent (T4), like
  the server's own access to the socket; otherwise run each `docker` command with `sudo`.
- 2 CPUs and 4 GB of memory for the server and a few sandboxes; 30 GB of disk (the default sandbox image is about 4.3 GB,
  and every sandbox keeps a volume).
- Only SSH open to the internet. otomo itself listens on `127.0.0.1` and is reached through Tailscale or a reverse proxy.

## 2. Files and settings

Download the compose file and the settings template of the release you install (replace `0.1.0`):

```bash
mkdir -p ~/otomo && cd ~/otomo
```
```bash
curl -fsSL -o docker-compose.yml https://raw.githubusercontent.com/nor0x/otomo/v0.1.0/deploy/docker-compose.yml && curl -fsSL -o .env https://raw.githubusercontent.com/nor0x/otomo/v0.1.0/deploy/.env.example && chmod 600 .env
```

Edit `.env` (every setting is explained in it):

- `OTOMO_IMAGE`: pin the version, for example `ghcr.io/nor0x/otomo-server:0.1` (patch updates) or `:0.1.0`.
- `DOCKER_GID`: the group of the Docker socket, so the server (uid 10001) can start sandboxes. Fill it in with
  ```bash
  sed -i "s/^DOCKER_GID=.*/DOCKER_GID=$(stat -c %g /var/run/docker.sock)/" .env
  ```
- `OTOMO_SETUP_TOKEN`: leave it empty and the server generates a new one at every start (step 3), or set your own long
  random value. It protects the setup page: whoever completes setup owns the server. After setup it is not needed any
  more, though the server still prints a new one at each start.
- `OTOMO_PUBLIC_BASE_URL`: the `https://` address people use, once you have one ([Tailscale](deploy-tailscale.md) or
  [Caddy](deploy-caddy.md)). Webhook URLs, pairing links and notification links use it.
- `OTOMO_PROXY_TRUSTED=true` only behind Caddy on this machine; keep `false` with `tailscale serve`.
- `OTOMO_UPDATES_CHECK=false` stops the server from looking for new releases (an anonymous request to `api.github.com`
  every 6 hours, [spec 25](../specs/25-server-updates.md)).

`.env` holds secrets (the setup token, a database password): keep it `0600` and never commit it.

## 3. Start

```bash
docker compose up -d
```
```bash
docker compose ps
```

`otomo` should show `healthy` within two minutes. Check it from the server:

```bash
curl -fsS http://127.0.0.1:8080/health/ready
```

prints `Healthy`. The port is published on `127.0.0.1` only (`ss -ltn` shows `127.0.0.1:8080`). With an empty
`OTOMO_SETUP_TOKEN`, read the generated token:

```bash
docker compose logs otomo | grep "setup token"
```

The token is on the line `otomo setup token: ots_…`; every start prints a new one, so after a restart use the last.

## 4. Set up

Until Tailscale or Caddy is in place, reach the server through an SSH tunnel from your own computer:

```bash
ssh -L 8080:127.0.0.1:8080 <server>
```

Open `http://localhost:8080`, enter the setup token, your name, email and password. Then add a model provider in
**Settings → Model providers** and create an agent. The first sandbox pulls the sandbox image (about 4.3 GB), which
takes a few minutes once.

How sandboxes work here: the server notices that it runs in a container and gives each sandbox its own Docker network
(`otomo-sbx-<id>-net`), which the server's container joins (`ContainerNetwork` mode, spec 09 §6.4). No sandbox port is
published on the host.

## 5. Every day

- **Logs:** `docker compose logs -f otomo`; the server also keeps log events in **Settings → Diagnostics**.
- **Updates:** otomo tells you when a new release is out: a banner, and **Settings → About → Server updates** with the
  commands for this server. It never updates itself. To update, change `OTOMO_IMAGE` if you pinned a full version, then
  ```bash
  docker compose pull && docker compose up -d
  ```
  Migrations run at start. The data volume `otomo-data` (and `pg-data`) and the sandbox volumes `otomo-sbx-*` stay.
  Make a backup first ([backup-restore.md](backup-restore.md)).
- **Backups:** [backup-restore.md](backup-restore.md).

## 6. Uninstall

```bash
docker compose down
```

stops and removes the containers and keeps the volumes. `docker compose down -v` also deletes the data volumes and
cannot be undone. Sandboxes are containers and volumes of the host's engine, not of the compose project; list them with
`docker ps -a --filter name=otomo-sbx-` and `docker volume ls --filter name=otomo-sbx-` before removing anything.

## Rootless Docker and Podman

The compose file mounts `/var/run/docker.sock`. With rootless Docker or Podman the socket is
`$XDG_RUNTIME_DIR/docker.sock` or `$XDG_RUNTIME_DIR/podman/podman.sock`; mount that path at `/var/run/docker.sock` in the
container and set `DOCKER_GID` to the socket's group. Not checked by `scripts/test-guides.sh`.

## What `scripts/test-guides.sh` checks

The `compose` phase starts this compose file with an image built from the checkout and an `.env` made as above: healthy
within the start period, `Healthy` on `127.0.0.1` only, the server as uid 10001, a setup token required and printed in
the logs, the sandbox engine reachable through the socket, one knowledge document indexed and found, and
`docker compose down` keeping the data (the document is still found). The knowledge check uses the test-only Fake model
provider, which the script turns on in its own `docker-compose.override.yml` (`OTOMO__TESTING__ENABLEFAKEPROVIDER=true`);
this guide never sets it. It does not
start a sandbox (the DP-02 checklist in [`deploy/README.md`](../../deploy/README.md) does, on a real VM).
