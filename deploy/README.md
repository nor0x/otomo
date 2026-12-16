# Running otomo with Docker Compose

`docker-compose.yml` runs the otomo server image (spec 22 §5.2) with its data in a Docker volume and access to the
host's Docker engine for sandboxes. Read [`docs/security.md`](../docs/security.md) first: giving the server the Docker
socket is root-equivalent on the host, so use a dedicated VM or host.

The full guides (spec 22 DP-07), checked in containers by `scripts/test-guides.sh`:

- [deploy-compose.md](../docs/guides/deploy-compose.md): a VPS with this compose file, step by step
- [deploy-tailscale.md](../docs/guides/deploy-tailscale.md) or [deploy-caddy.md](../docs/guides/deploy-caddy.md):
  HTTPS in front of it
- [deploy-postgres.md](../docs/guides/deploy-postgres.md): the `postgres` profile
- [backup-restore.md](../docs/guides/backup-restore.md): backups, `pg_dump`, and the offline restore
- [deploy-bare-metal.md](../docs/guides/deploy-bare-metal.md): without Docker Compose, with systemd
- [deploy-desktop.md](../docs/guides/deploy-desktop.md): the desktop app instead of a server

## Quick start

```bash
cp .env.example .env
# set DOCKER_GID (stat -c %g /var/run/docker.sock), OTOMO_PUBLIC_BASE_URL and OTOMO_SETUP_TOKEN
docker compose up -d
docker compose logs otomo | grep "setup token"   # only if OTOMO_SETUP_TOKEN is empty
```

The server listens on `127.0.0.1:8080` only. Reach it through Tailscale (`tailscale serve --bg 8080`) or a reverse
proxy with HTTPS (then set `OTOMO_PROXY_TRUSTED=true`), open it in a browser and complete the setup page with the setup
token.

Updates: `docker compose pull && docker compose up -d`. Data stays in the `otomo-data` volume (and `pg-data` with
PostgreSQL); sandbox volumes (`otomo-sbx-*`) belong to the host's Docker engine and survive server updates.

PostgreSQL: set `OTOMO_DATABASE_PROVIDER=Postgres` and uncomment `COMPOSE_PROFILES`, `PG_PASSWORD` and
`OTOMO_DATABASE_CONNECTIONSTRING` in `.env`.

## How sandboxes work here

The server detects that it runs in a container (`/.dockerenv`) and uses the `ContainerNetwork` mode (spec 09 §6.4):
each sandbox gets its own network `otomo-sbx-<id>-net`, the server container joins it and calls sandboxd by container
name. No sandbox port is published on the host. Sandbox images are pulled on first use.

## Acceptance checklist on a fresh VPS (DP-02)

Run once on a new Linux VM (Ubuntu or Debian, amd64 or arm64) with only Docker Engine and the compose plugin installed,
and record the date, distribution, architecture and image tag in the pull request.

1. [ ] Copy `deploy/docker-compose.yml` and `deploy/.env.example` to the VM; create `.env` with `DOCKER_GID` and
       `OTOMO_SETUP_TOKEN` set.
2. [ ] `docker compose up -d`; `docker compose ps` shows `otomo` as `healthy` within 2 minutes.
3. [ ] `curl -s http://127.0.0.1:8080/health/ready` answers `Healthy`; `ss -ltn` shows port 8080 on `127.0.0.1` only.
4. [ ] From your machine, `ssh -L 8080:127.0.0.1:8080 <vm>` (or Tailscale), open `http://localhost:8080`, complete the
       setup page with the setup token, and sign in.
5. [ ] Create an agent from the **Coder** template, open **Computer**, and wait for the sandbox to show **Running**
       (the first start pulls the sandbox image).
6. [ ] In the terminal run `whoami; echo ok` and see `agent` and `ok`.
7. [ ] On the VM: `docker port <sandbox container>` prints nothing, and
       `docker inspect otomo-otomo-1 -f '{{json .NetworkSettings.Networks}}'` lists `otomo-sbx-…-net`.
8. [ ] `docker compose restart otomo`, sign in again, and the terminal still shows the sandbox.
9. [ ] `docker compose down` (keeps volumes), `docker compose up -d`: the agent and its sandbox files are still there.
