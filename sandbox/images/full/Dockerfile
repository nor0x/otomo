# syntax=docker/dockerfile:1
# otomo sandbox full image (spec 09 §5.5): base + browser, desktop and office conversion. Build:
#   docker build -t otomo-sandbox-full:dev --build-arg BASE_IMAGE=otomo-sandbox-base:dev sandbox/images/full
ARG BASE_IMAGE=otomo-sandbox-base:dev
FROM ${BASE_IMAGE}

USER root
ARG DEBIAN_FRONTEND=noninteractive
RUN apt-get update \
 && apt-get install -y --no-install-recommends \
      chromium xvfb xauth openbox x11-utils \
      libreoffice-core libreoffice-writer libreoffice-calc libreoffice-impress \
      fonts-noto-core fonts-noto-cjk fonts-noto-color-emoji fonts-liberation2 fontconfig \
 && rm -rf /var/lib/apt/lists/*

# Playwright (Node) drives the distribution's Chromium; no browser download.
ENV PLAYWRIGHT_SKIP_BROWSER_DOWNLOAD=1 \
    OTOMO_CHROMIUM=/usr/bin/chromium \
    OTOMO_CAPABILITIES=shell,office-gen,office-convert,browser,desktop
RUN npm install -g --no-audit --no-fund playwright \
 && npm cache clean --force

# The screen streamer (spec 10) is added with the browser work.
LABEL io.otomo.capabilities=shell,office-gen,office-convert,browser,desktop \
      org.opencontainers.image.title="otomo sandbox (full)"
USER agent
WORKDIR /home/agent/workspace
