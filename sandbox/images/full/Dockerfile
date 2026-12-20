# syntax=docker/dockerfile:1
# otomo sandbox full image (spec 09 §5.5, spec 10): base + browser, desktop and office conversion. Build from the
# repository root (it copies the browser service from sandbox/browser/):
#   docker build -f sandbox/images/full/Dockerfile -t otomo-sandbox-full:dev --build-arg BASE_IMAGE=otomo-sandbox-base:dev .
ARG BASE_IMAGE=otomo-sandbox-base:dev
FROM ${BASE_IMAGE}

USER root
ARG DEBIAN_FRONTEND=noninteractive
# Xvfb + openbox: the headful browser's display (:99). xdotool injects the live view's input; ffmpeg (x11grab) captures
# the display as MJPEG for the live view (spec 10 §5.3, §9.1).
RUN apt-get update \
 && apt-get install -y --no-install-recommends \
      chromium xvfb xauth openbox x11-utils xdotool ffmpeg \
      libreoffice-core libreoffice-writer libreoffice-calc libreoffice-impress \
      fonts-noto-core fonts-noto-cjk fonts-noto-color-emoji fonts-liberation2 fontconfig \
 && rm -rf /var/lib/apt/lists/*

# Playwright (Node) drives the distribution's Chromium; no browser download. NODE_PATH lets the browser service (and
# the agent's own scripts) require the global install.
ENV PLAYWRIGHT_SKIP_BROWSER_DOWNLOAD=1 \
    OTOMO_CHROMIUM=/usr/bin/chromium \
    NODE_PATH=/usr/local/lib/node_modules \
    OTOMO_CAPABILITIES=shell,office-gen,office-convert,browser,desktop
# As root with HOME=/root: under the image's HOME (/home/agent) npm would leave a root-owned ~/.npm that Docker copies
# into every new sandbox volume, and the agent's own npm (the external harness install, spec 08) then fails with EACCES.
RUN HOME=/root npm install -g --no-audit --no-fund playwright@1.66.0 \
 && rm -rf /root/.npm \
 && test ! -e /home/agent/.npm

# The browser service (spec 10 §5.1); sandboxd starts it on demand.
COPY sandbox/browser/package.json sandbox/browser/server.mjs sandbox/browser/browser.mjs /opt/otomo/browser/

LABEL io.otomo.capabilities=shell,office-gen,office-convert,browser,desktop \
      org.opencontainers.image.title="otomo sandbox (full)"
USER agent
WORKDIR /home/agent/workspace
