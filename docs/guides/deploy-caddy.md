# otomo behind Caddy

[Caddy](https://caddyserver.com) in front of otomo gives it a public `https://` address with an automatic Let's Encrypt
certificate, and passes WebSockets (live updates, terminals, the browser view) without extra settings (spec 22 §5.3).
Use it when otomo must be reachable from the internet; for your own devices only, [Tailscale](deploy-tailscale.md) is
simpler and exposes nothing.

Works the same for [Docker Compose](deploy-compose.md) and [bare metal](deploy-bare-metal.md): otomo listens on
`127.0.0.1:8080`, Caddy runs on the same host.

## 1. Before you start

- A domain name, for example `otomo.example.com`, with an `A` (and `AAAA`) record pointing at the server.
- Ports 80 and 443 open to the internet (Let's Encrypt checks port 80 or 443); everything else closed except SSH.
- otomo running and healthy on `127.0.0.1:8080`, with a **setup token**: until you complete setup, whoever reaches the
  setup page first could create the owner account, and the token is what stops them. Compose generates one when
  `OTOMO_SETUP_TOKEN` is empty; `install-service` writes one to `/etc/otomo/otomo.env`.

## 2. Caddy

Install Caddy from its package repository ([Caddy's install guide](https://caddyserver.com/docs/install#debian-ubuntu-raspbian)),
which also installs and starts its systemd service. Replace `/etc/caddy/Caddyfile` with:

<!-- test-guides: caddyfile -->
```caddy
otomo.example.com {
	reverse_proxy 127.0.0.1:8080
}
```
<!-- test-guides: end -->

and load it:

```bash
sudo systemctl reload caddy
```

Caddy gets the certificate on the first request, redirects `http://` to `https://`, upgrades WebSockets and sets
`X-Forwarded-For`, `X-Forwarded-Proto` and `X-Forwarded-Host`. Do not add security headers or a
`Content-Security-Policy` in Caddy: otomo sets its own per response (strict for the app, sandboxed for artifacts and
previews), and a second policy would break those pages.

## 3. Tell otomo it is behind a proxy

otomo must use the forwarded headers (the client's address for rate limits and lockout, `https` for secure cookies)
and know its address:

- **Docker Compose:** in `.env`, `OTOMO_PROXY_TRUSTED=true` and `OTOMO_PUBLIC_BASE_URL=https://otomo.example.com`, then
  `docker compose up -d`.
- **Bare metal:** in `/etc/otomo/otomo.env`, `OTOMO__PROXY__TRUSTED=true` and
  `OTOMO__PUBLICBASEURL=https://otomo.example.com`, then `sudo systemctl restart otomo`.

> otomo trusts `X-Forwarded-*` from **any** client once `Proxy:Trusted` is on. That is safe only while otomo's port is
> reachable from this host alone: keep it on `127.0.0.1` (the defaults of the compose file and of `install-service`)
> and never publish it on another interface.

## 4. Check it

```bash
curl -fsS https://otomo.example.com/health/ready
```

prints `Healthy`, and `curl -sI http://otomo.example.com` shows a redirect to `https://`. Open the address in a
browser, complete the setup page with the setup token, and sign in.

## What `scripts/test-guides.sh` checks, and what it cannot

Without a public domain there is no Let's Encrypt certificate, so the `caddy` phase runs Caddy 2.11 (the official
image, pinned by digest) with the Caddyfile above plus `tls internal` (Caddy's own local CA) for the name `otomo.test`,
in front of the compose server with `OTOMO_PROXY_TRUSTED=true`. It checks the redirect from `http://`, the web UI and
`/api/meta` over HTTPS, that setup still needs the token and then signs in with a `Secure` cookie (so the forwarded
`https` was used), and that a WebSocket upgrade to `/hubs/events` answers `101`. Only a real domain shows the
certificate from Let's Encrypt, DNS and the firewall.
