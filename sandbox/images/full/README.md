# otomo sandbox full image

The base image plus Chromium with Playwright and the browser service (`sandbox/browser/`, spec 10), Xvfb, openbox,
xdotool and ffmpeg for the headful browser and its live view, LibreOffice (headless) and Noto fonts (spec 09 §5.5).
Capabilities: `shell,office-gen,office-convert,browser,desktop`. The built-in `default` template uses it.

Build from the repository root, after the base image:

```bash
docker build -f sandbox/images/full/Dockerfile -t otomo-sandbox-full:dev --build-arg BASE_IMAGE=otomo-sandbox-base:dev .
```
