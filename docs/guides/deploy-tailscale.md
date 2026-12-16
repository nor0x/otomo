# Reaching otomo through Tailscale

The recommended way to reach a home server, a VPS or a desktop from your phone and laptops (spec 22 §5.3): otomo stays
on `127.0.0.1`, [Tailscale](https://tailscale.com) gives the machine an `https://<machine>.<tailnet>.ts.net` address
with a real certificate, and only devices in your tailnet can open it. No port is opened to the internet.

Works the same for [Docker Compose](deploy-compose.md) (port 8080), [bare metal](deploy-bare-metal.md) (port 8080) and
the [desktop app](deploy-desktop.md) (port 5280 while "Allow other devices to connect" is on).

## 1. Tailscale on the server

Install Tailscale on the machine that runs otomo, on the host itself and not in a container
([Tailscale's install guide](https://tailscale.com/kb/1031/install-linux)), and sign in:

```bash
sudo tailscale up
```

In the Tailscale admin console, turn on **MagicDNS** and **HTTPS certificates** (DNS page) once for the tailnet.

## 2. Serve otomo over HTTPS

```bash
sudo tailscale serve --bg 8080
```

`tailscale serve` takes HTTPS on port 443 of the machine's tailnet address and passes it to `http://127.0.0.1:8080`,
also after reboots (`--bg`). `tailscale serve status` shows the address; `sudo tailscale serve reset` removes it. Use
`5280` instead of `8080` for a desktop.

Do not use `tailscale funnel`: it publishes the server on the internet. For a public address use
[Caddy](deploy-caddy.md).

## 3. Tell otomo its address

otomo puts its public address into pairing links, webhook URLs and notification links. Keep `Proxy:Trusted` off with
`tailscale serve`.

- **Docker Compose:** in `.env`, `OTOMO_PUBLIC_BASE_URL=https://<machine>.<tailnet>.ts.net` and
  `OTOMO_PROXY_TRUSTED=false`, then `docker compose up -d`.
- **Bare metal:** in `/etc/otomo/otomo.env`, `OTOMO__PUBLICBASEURL=https://<machine>.<tailnet>.ts.net`, then
  `sudo systemctl restart otomo`.
- **Desktop:** Settings → This device → "Allow other devices to connect", and choose the `https://…ts.net` address as
  the address other devices use (D48). Without `tailscale serve`, the app also offers the machine's Tailscale IP
  (`http://100.x.y.z:5280`), which phones accept after a warning that the connection is not encrypted by otomo
  (Tailscale encrypts it in between).

Check it: `curl -fsS https://<machine>.<tailnet>.ts.net/api/meta` from another device in the tailnet shows your address
in `publicBaseUrl`.

## 4. Pair your phone

Install the app ([installing-apps.md](installing-apps.md)) and join the phone to the tailnet with the Tailscale app.

- **A desktop:** Settings → This device → **Pair a device** shows a QR code; scan it in the phone's app.
- **A server (compose or bare metal):** the web UI has no pairing page yet (Settings → Devices & pairing is still to be
  built, spec 20 §6.1). Until then, create a pairing link with the API from any computer in the tailnet, as below, and
  paste it into the app's connect screen, which accepts a pasted `otomo://pair?…` link. The link works once, for 5
  minutes.

The commands need `curl` and `jq`. The password is read without echo and reaches `jq` through the environment, never
on a command line:

```bash
OTOMO_URL=https://<machine>.<tailnet>.ts.net
```
```bash
read -rp "Email: " OTOMO_EMAIL && read -rsp "Password: " OTOMO_PASSWORD && echo && export OTOMO_EMAIL OTOMO_PASSWORD
```

Sign in (the session cookie goes into the file `otomo-cookies`):

<!-- test-guides: pair-login -->
```bash
jq -n '{email: env.OTOMO_EMAIL, password: env.OTOMO_PASSWORD}' | curl -fsS -c otomo-cookies -H 'X-Otomo-Client: curl' -H 'Content-Type: application/json' --data-binary @- "$OTOMO_URL/api/auth/login" && unset OTOMO_PASSWORD
```
<!-- test-guides: end -->

Create the pairing link, and remove the cookie file:

<!-- test-guides: pair-code -->
```bash
curl -fsS -b otomo-cookies -H 'X-Otomo-Client: curl' -H 'Content-Type: application/json' -d '{}' "$OTOMO_URL/api/devices/pairing" | jq -r .qrPayload; rm -f otomo-cookies
```
<!-- test-guides: end -->

The phone keeps the address it paired with; if the machine's tailnet name changes, pair again.

## What `scripts/test-guides.sh` checks, and what it cannot

Tailscale needs an account and a tailnet, so the script never runs `tailscale`. Its `tailscale` phase checks the part
that is otomo's: the compose server on loopback, reached through a local HTTPS proxy (Caddy with its own local CA) that
otomo does not trust, as it does not trust `tailscale serve`, with `PublicBaseUrl` set to an `https://…ts.net` address.
`/api/meta` over HTTPS reports that address, and the two pairing commands above, run as written, sign in and print a
pairing link whose `url` is that address, then remove the cookie file. Only a real tailnet shows the certificate,
MagicDNS, `tailscale serve` itself and a phone pairing over it.
