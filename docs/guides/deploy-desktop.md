# otomo on your desktop

The desktop app runs its own otomo server in the background (embedded mode, D2), so there is nothing to deploy: install
the app, give it a container engine for sandboxes, and optionally let your phone connect to it (spec 22 §5.3, spec 21).

## 1. Install the app

[installing-apps.md](installing-apps.md) has the downloads, the checksum check and what an unsigned package shows. Today
that is the Linux AppImage; the Windows and macOS apps are not built yet (spec 21 NA-10). The app keeps its data (the
server's database, files and keys, and its own settings) in its app-data folder: `~/.local/share/otomo` on Linux
(`$XDG_DATA_HOME/otomo`). Updating the app keeps it.

## 2. A container engine for sandboxes

Agents run commands, browsers and CLIs in sandboxes, which need a Docker-compatible engine on the same computer. The
server looks for one in this order (spec 09 §6.1) and uses the first that answers: `DOCKER_HOST`,
`/var/run/docker.sock`, `~/.docker/run/docker.sock`, `~/.orbstack/run/docker.sock`,
`$XDG_RUNTIME_DIR/podman/podman.sock`, and on Windows Docker Desktop's pipe.

- **Linux, rootless Podman (recommended).** No root-equivalent group: install Podman from your distribution and turn on
  its user socket:
  ```bash
  systemctl --user enable --now podman.socket
  ```
- **Linux, Docker Engine.** Being in the `docker` group is root-equivalent on the computer ([security.md](../security.md),
  T4); prefer rootless Podman or rootless Docker.
- **macOS:** Docker Desktop or OrbStack. **Windows:** Docker Desktop.

**Settings → Sandbox templates & engine** shows the engine otomo found. The first sandbox pulls the sandbox image
(about 4.3 GB) once. Without an engine otomo works, but agents have no computer.

## 3. Keep it running, and let other devices in

In **Settings → This device** (desktop app only, D48, D49):

- **Keep the server running when the app is closed:** jobs, webhooks and agents keep working after you close the window;
  the app reconnects on its next start.
- **Allow other devices to connect:** the server listens on every interface on a fixed port (default 5280) so a phone
  or laptop can use this computer's otomo. It asks for a password for your account first, because other devices sign
  in with it or pair. Choose the address other devices use:
  - your [Tailscale](deploy-tailscale.md) address, `https://<machine>.<tailnet>.ts.net` after
    `sudo tailscale serve --bg 5280` (recommended: encrypted, and only your devices reach it), or the
    `http://100.x.y.z:5280` address the app lists;
  - a LAN address, `http://192.168.x.y:5280`: unencrypted, so only on a network you trust. A firewall on this computer
    may block the port; the app never changes firewall rules.
- **Pair a device** shows a QR code and an `otomo://pair` link for the phone's app.

## 4. Backups

**Settings → Storage & backup** makes backups (with a passphrase, they include the keys that decrypt your stored
secrets) and can make one every day. They are saved in `backups/` of the app-data folder: copy them somewhere else.
Restoring runs while the app and its server are stopped; [backup-restore.md](backup-restore.md#desktop-app) shows how.

## What `scripts/test-guides.sh` checks

Nothing of this guide: the desktop app is tested headless by `scripts/test-native-linux.sh` (starting the bundled
server, keep-running, sharing on a private network namespace with LAN and Tailscale addresses, pairing), see
[native-testing.md](native-testing.md). Windows, macOS, a real phone and Docker Desktop or OrbStack need real machines.
