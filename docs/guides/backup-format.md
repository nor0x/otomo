# Backup format and restore

otomo writes backups to `DataDir/backups` (spec 20 §6.4): from **Settings → Storage & backup**, with
`POST /api/backup`, or daily on a schedule. This guide describes the archive and how to restore it.

## What is in a backup

A backup is a `.tar.gz` archive whose paths mirror the data folder:

| Path | Content |
|---|---|
| `manifest.json` | `format` (`otomo-backup`), `version` (1), `createdAt`, `serverVersion`, `databaseProvider` (`Sqlite` or `Postgres`), `includesKeys`, `scheduled` |
| `otomo.db` | SQLite only: the main database, copied with the SQLite online backup API, so it is consistent although the server keeps running |
| `knowledge.db` | SQLite only: the knowledge graph store, copied the same way |
| `knowledge.hnsw/` | SQLite only: vector index files, copied as they are |
| `blobs/` | the content-addressed file store |
| `keys/` | the Data Protection key ring — **only in backups made with a passphrase** |
| `POSTGRESQL.md` | PostgreSQL only, instead of the database files: how to back the databases up with `pg_dump` |

Not included: sandbox volumes (export a sandbox with `POST /api/sandboxes/{id}/export`; it may contain CLI
credentials), CLI account volumes (sign in to each account again after a restore on another machine, spec 28 §8),
`logs/` and `backups/`.

**Without a passphrase** the archive is a plain `.tar.gz` without `keys/`. Secrets in the database (API keys,
tokens, passwords) are encrypted with the key ring, so after restoring such a backup they cannot be decrypted:
enter them again.

**With a passphrase** the archive includes `keys/` and is encrypted (file name ends in `.tar.gz.enc`).

## Encrypted archives

An encrypted backup is the `.tar.gz` above, sealed in chunks with AES-256-GCM:

```
header (42 bytes)
  magic        8 bytes   "OTOMOBK1"
  version      1 byte    1
  kdf          1 byte    1 = PBKDF2-HMAC-SHA256
  iterations   4 bytes   uint32 big-endian, 600000
  salt        16 bytes   random
  noncePrefix  8 bytes   random
  chunkSize    4 bytes   uint32 big-endian, 1048576
chunks
  ciphertext   chunkSize bytes (the last chunk: 0 … chunkSize-1 bytes)
  tag          16 bytes
```

- **Key**: PBKDF2-HMAC-SHA256 of the UTF-8 passphrase with the salt and iterations from the header, 32 bytes.
- **Nonce** of chunk `i` (counting from 0): `noncePrefix ‖ uint32 big-endian i` (12 bytes).
- **Associated data** of chunk `i`: `header ‖ uint64 big-endian i ‖ final`, where `final` is 1 for the last chunk
  and 0 for the others.
- Every chunk but the last has exactly `chunkSize` bytes of plaintext; the last one has fewer (possibly none). A
  reader therefore knows the last chunk by its length, and the final flag in the associated data makes a file that
  was cut off at a chunk boundary fail to decrypt, as does any reordering or change.

A wrong passphrase fails on the first chunk.

## Restore

Restore runs **offline**, while the server is stopped; there is no restore endpoint.

```bash
otomo-server restore <archive> [--passphrase-file <file>] --data-dir <dir> [--force]
```

- `--passphrase-file`: a file with the passphrase (one line). Needed for encrypted archives.
- `--data-dir`: the data folder to restore into. It must be empty unless `--force` is given; with `--force` the
  databases, `knowledge.hnsw/` and `blobs/` are replaced, and `keys/` too if the archive has it. `sandboxes/`,
  `logs/` and `backups/` stay.
- The archive is unpacked into a staging folder first: a wrong passphrase or a damaged archive leaves the data
  folder unchanged. Exit code 0 on success, 1 when the restore failed, 2 for wrong arguments.

Then start otomo with `Otomo:DataDir` pointing at the restored folder. Migrations run as usual, so a backup of an
older version restores into a newer server.

### PostgreSQL

In PostgreSQL mode the archive has `blobs/` and (with a passphrase) `keys/`, but not the databases. Back them up
with `pg_dump` next to the otomo backup:

```bash
pg_dump --format=custom --file=otomo.dump "$OTOMO_DATABASE_URL"
pg_dump --format=custom --file=otomo_knowledge.dump "$OTOMO_KNOWLEDGE_DATABASE_URL"
```

To restore: `otomo-server restore` the archive into the data folder, `pg_restore` both dumps into empty databases,
then start otomo.

## Scheduled backups

**Settings → Storage & backup → Daily backups** starts a backup every day at a set time in the workspace's time
zone and keeps the last N scheduled backups (default 7); backups created by hand are kept until deleted. A
passphrase for scheduled backups is stored as a secret (`backup/scheduled-passphrase`); without one, scheduled
backups have no `keys/`. If the server was off at the scheduled time, the backup runs once when it is back.

Downloading a backup needs the password again if it was not entered in the last 10 minutes (D35).
