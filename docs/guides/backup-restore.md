# Backups and restore

How to back up an otomo server and bring a backup back, for [Docker Compose](deploy-compose.md),
[bare metal](deploy-bare-metal.md), the [desktop app](deploy-desktop.md) and [PostgreSQL](deploy-postgres.md)
(spec 20 §6.4). What is inside an archive and how it is encrypted is in [backup-format.md](backup-format.md).

## What to keep

- **otomo's backup archive:** the database and knowledge store (SQLite), the files (`blobs/`), and, only when made with a
  passphrase, the keys that decrypt stored secrets (API keys, tokens). Without the keys, secrets must be entered again
  after a restore. **Use a passphrase**, and keep it in a password manager: an encrypted backup without its passphrase
  cannot be opened by anyone.
- **PostgreSQL:** the two databases, with `pg_dump` (below). otomo's archive has the files and keys but not them.
- **Not in a backup:** sandboxes (their home folders, CLI logins, installed packages). Export a sandbox's home folder
  with `POST /api/sandboxes/{id}/export` if it holds something you need; the export can contain credentials.
- **Settings outside otomo:** `.env` (compose) or `/etc/otomo/otomo.env` (bare metal), your Caddyfile.

## Making backups

- **By hand:** Settings → Storage & backup → back up now, with a passphrase.
- **Every day:** Settings → Storage & backup → Daily backups, with a time, how many to keep (default 7) and a passphrase
  (stored as a secret). A server that was off at that time makes it when it is back.
- **With the API:** `POST /api/backup` with `{ "passphrase": "…" }`, then `GET /api/backup/{id}` until it is
  `Completed`.

Backups are written to `backups/` in the data folder: `/var/lib/otomo/backups` in the container or on bare metal, the
app-data folder's `backups/` on a desktop. A backup on the same disk is no backup: copy them elsewhere regularly.
Downloading one from Settings needs your password again if you did not enter it in the last 10 minutes.

**Copy them off the server:**

- Docker Compose (in the folder of `docker-compose.yml`):
  ```bash
  docker compose cp otomo:/var/lib/otomo/backups ./otomo-backups
  ```
- Bare metal: `sudo cp -a /var/lib/otomo/backups /some/other/disk/`, or `rsync` them to another machine.

## Restore

A restore runs **while the server is stopped**; there is no restore endpoint (spec 20 §6.4). `otomo-server restore`
unpacks the archive into a staging folder first, so a wrong passphrase or a damaged file leaves the data folder as it
was (exit code 1). With `--force` it replaces the databases, the files and, if the archive has them, the keys of a
data folder that is in use; `sandboxes/`, `logs/` and `backups/` stay. The passphrase is read from standard input
(`--passphrase-file /dev/stdin`), so it never appears on a command line; for a backup without a passphrase leave the
option out. A backup of an older version restores into a newer server: migrations run at the next start.

In the commands below, replace `<backup file>` with the file name, for example
`otomo-20261216-071500.tar.gz.enc`. Read the passphrase once, without echo:

```bash
read -rsp "Passphrase: " P && echo
```

### Docker Compose

In the folder of `docker-compose.yml`, stop the server:

```bash
docker compose stop otomo
```

If the backup is not in the server's volume any more (it came from your other disk), copy it back in first, as the
server's own user so it can read it (`docker compose cp` would make it root's):

```bash
docker compose run --rm --no-deps -T --entrypoint tee otomo /var/lib/otomo/backups/<backup file> < ./<backup file> > /dev/null
```

Restore it into the volume with the server image's own `otomo-server`, then start the server again:

```bash
printf '%s\n' "$P" | docker compose run --rm --no-deps -T otomo restore /var/lib/otomo/backups/<backup file> --passphrase-file /dev/stdin --data-dir /var/lib/otomo --force
```
```bash
docker compose start otomo
```

### Bare metal

```bash
sudo systemctl stop otomo
```
```bash
printf '%s\n' "$P" | sudo /opt/otomo/otomo-server restore /var/lib/otomo/backups/<backup file> --passphrase-file /dev/stdin --data-dir /var/lib/otomo --force && sudo chown -R otomo:otomo /var/lib/otomo
```
```bash
sudo systemctl start otomo
```

The restore runs as root, because the service user cannot open a pipe that your shell created (`/dev/stdin`); `chown`
then gives the restored files back to the service. The archive can be anywhere root can read, for example a path on
another disk instead of `/var/lib/otomo/backups/`.

### Desktop app

Quit the app, and if "Keep the server running when the app is closed" is on, stop that server too (turn the setting
off and quit, or end the `otomo-server` process). The app's own `otomo-server` is inside the AppImage; unpack it once
into a temporary folder and restore into the app-data folder (Linux, default location):

```bash
cd "$(mktemp -d)" && ~/Downloads/otomo-0.1.0-x86_64.AppImage --appimage-extract >/dev/null
```
```bash
printf '%s\n' "$P" | squashfs-root/usr/lib/otomo/server/linux-x64/otomo-server restore ~/.local/share/otomo/backups/<backup file> --passphrase-file /dev/stdin --data-dir ~/.local/share/otomo --force
```

Then start the app. (The server archive of the same version, `otomo-server-<version>-linux-x64.tar.gz`, works as well.)

### PostgreSQL

Back the two databases up next to otomo's archive. With the compose profile (in the folder of `docker-compose.yml`):

```bash
docker compose exec -T postgres pg_dump -U otomo --format=custom otomo > otomo.dump
```
```bash
docker compose exec -T postgres pg_dump -U otomo --format=custom otomo_knowledge > otomo_knowledge.dump
```

`otomo_knowledge` exists once the first knowledge base has been created; until then the second command says that the
database does not exist, and there is nothing to back up. On a PostgreSQL server of your own:
`sudo -u postgres pg_dump --format=custom otomo > otomo.dump`, and the same for `otomo_knowledge`. The dumps contain everything otomo stores (except files and keys), so keep them as safe as the
backups.

To restore, stop otomo, restore otomo's archive as above (it says that the databases come next), replace both
databases with empty ones, load the dumps, and start otomo. With the compose profile:

```bash
docker compose stop otomo
```
```bash
docker compose exec -T postgres dropdb -U otomo otomo && docker compose exec -T postgres createdb -U otomo otomo
```
```bash
docker compose exec -T postgres dropdb -U otomo otomo_knowledge && docker compose exec -T postgres createdb -U otomo otomo_knowledge
```
```bash
docker compose exec -T postgres pg_restore -U otomo -d otomo < otomo.dump
```
```bash
docker compose exec -T postgres pg_restore -U otomo -d otomo_knowledge < otomo_knowledge.dump
```
```bash
docker compose start otomo
```

`dropdb` deletes the current data for good: make sure the dumps are the ones you want first. On your own PostgreSQL
server, run the same `dropdb`, `createdb -O otomo` and `pg_restore` as the `postgres` user, and create the `vector`
extension in the new `otomo_knowledge` before `pg_restore` ([deploy-postgres.md](deploy-postgres.md)).

## Check your backups

A backup you never restored is a hope. Once in a while, restore the newest one into a scratch folder on another machine
(`--data-dir` pointing to an empty folder, no `--force`) and start a server on it with `--urls http://127.0.0.1:5999`.

## What `scripts/test-guides.sh` checks

- **Compose (SQLite):** a backup with a passphrase through the API, copying the backups off and one back in (as the
  server's user; `docker compose cp` makes it root's, which the restore cannot read), a wrong passphrase refused, the restore above, and that a secret created after the backup is gone afterwards and a knowledge document indexed before it is found again.
- **PostgreSQL:** the same with the `pg_dump`, `dropdb`/`createdb` and `pg_restore` commands above, for `otomo` and the
  `otomo_knowledge` database otomo created for a knowledge base; its document is found again after the restore.
- **Bare metal:** in the systemd container of [deploy-bare-metal.md](deploy-bare-metal.md), stop, the restore with the
  passphrase on standard input and the `chown`, and start (the files stay the service's, the knowledge document is found).

The knowledge document is indexed with the test-only Fake model provider (its embedding model `embed`), which the script
turns on in its own compose override and systemd drop-in (`OTOMO__TESTING__ENABLEFAKEPROVIDER=true`); never set it on a
real server.

The desktop commands and "your own PostgreSQL server" are not run.
