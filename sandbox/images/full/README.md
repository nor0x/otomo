# otomo sandbox full image

The base image plus Chromium with Playwright, Xvfb and a minimal window manager, LibreOffice (headless) and Noto fonts
(spec 09 §5.5). Capabilities: `shell,office-gen,office-convert,browser,desktop`. The built-in `default` template uses it.

```bash
docker build -t otomo-sandbox-full:dev --build-arg BASE_IMAGE=otomo-sandbox-base:dev sandbox/images/full
```
