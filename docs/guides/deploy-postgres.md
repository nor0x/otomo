# otomo with PostgreSQL

otomo stores its data in SQLite by default, which needs nothing else and suits one person (D7). PostgreSQL is the
choice for a server where you already run and back up PostgreSQL, or want to. otomo uses two databases on the same
PostgreSQL server: `otomo` (everything) and `otomo_knowledge` (the knowledge graph, with the `pgvector` extension).
Files stay in the data folder either way.

**Choose before setup.** There is no tool that moves an existing SQLite installation to PostgreSQL. A
workspace export (spec 20 §6.5) carries agents, skills, jobs and settings over, but not threads, knowledge or
artifacts.

## Docker Compose: the bundled PostgreSQL

The compose file has a `postgres` service (`pgvector/pgvector:pg17`) behind the profile `postgres`. In `.env`
([deploy-compose.md](deploy-compose.md)) set the provider, uncomment the three lines and give the password a long
random value (`openssl rand -hex 24` prints one), the same in both places:

```bash
OTOMO_DATABASE_PROVIDER=Postgres
COMPOSE_PROFILES=postgres
PG_PASSWORD=<password>
OTOMO_DATABASE_CONNECTIONSTRING=Host=postgres;Database=otomo;Username=otomo;Password=<password>
```

Then `docker compose up -d` starts PostgreSQL first and otomo once it is healthy. The data is in the volume `pg-data`;
PostgreSQL is reachable only inside the compose network (no published port). otomo creates `otomo_knowledge` when the
first knowledge base is created (the bundled user may create databases).

## An existing PostgreSQL server

PostgreSQL 15 or later with the [pgvector](https://github.com/pgvector/pgvector) extension. Debian 13 has both in its
own archive (`sudo apt-get install postgresql-17 postgresql-17-pgvector`); Ubuntu 24.04 has PostgreSQL 16 with
`postgresql-16-pgvector` (universe), and PostgreSQL 17 with `postgresql-17-pgvector` comes from the PostgreSQL apt
repository. As a superuser (`sudo -u postgres psql`), create a role and both databases, and the extension (which only a
superuser may create):

```sql
CREATE ROLE otomo LOGIN PASSWORD '<password>';
CREATE DATABASE otomo OWNER otomo;
CREATE DATABASE otomo_knowledge OWNER otomo;
\c otomo_knowledge
CREATE EXTENSION IF NOT EXISTS vector;
```

Point otomo at it, for [bare metal](deploy-bare-metal.md) in `/etc/otomo/otomo.env`:

```bash
OTOMO__DATABASE__PROVIDER=Postgres
OTOMO__DATABASE__CONNECTIONSTRING=Host=localhost;Database=otomo;Username=otomo;Password=<password>
```

and `sudo systemctl restart otomo`. Migrations run at start. A knowledge database with another name or on another
server goes into `OTOMO__KNOWLEDGE__CONNECTIONSTRING`. The connection string is a secret: keep it in the `0600`
environment file, never on a command line.

## Backups

otomo's own backups (Settings → Storage & backup) contain the files and keys but not the PostgreSQL databases; back
those up with `pg_dump`. [backup-restore.md](backup-restore.md#postgresql) has the commands for both setups and the
restore.

## What `scripts/test-guides.sh` checks

The `postgres` phase starts the compose file with the profile and the four lines above (a throwaway password), checks
that otomo is healthy on PostgreSQL (its tables are there, setup and sign-in work) and that PostgreSQL publishes no
port, creates a knowledge base (otomo then creates `otomo_knowledge`), indexes and finds one document, and runs the
`pg_dump`/`pg_restore` round trip of [backup-restore.md](backup-restore.md#postgresql), after which the document is
found again. The embeddings come from the test-only Fake model provider, turned on by the script's own compose override
(`OTOMO__TESTING__ENABLEFAKEPROVIDER=true`), never by this guide. The "existing server" part is not run (it would need
PostgreSQL installed on the host).
