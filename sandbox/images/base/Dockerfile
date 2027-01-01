# syntax=docker/dockerfile:1
# otomo sandbox base image (spec 09 §5.5). Build from the repository root:
#   docker build -f sandbox/images/base/Dockerfile -t otomo-sandbox-base:dev .
# Multi-arch: docker buildx build --platform linux/amd64,linux/arm64 -f sandbox/images/base/Dockerfile .

ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:11.0
ARG DEBIAN_IMAGE=debian:trixie-slim

# --- sandboxd: Native AOT, cross-compiled on the build machine for the target architecture --------------------------
FROM --platform=$BUILDPLATFORM ${DOTNET_SDK_IMAGE} AS sandboxd-build
ARG TARGETARCH
ARG BUILDARCH
# The release version (spec 22 §5.4): sandboxd reports it in /v1/health. Empty uses Directory.Build.props.
ARG OTOMO_VERSION=
RUN apt-get update \
 && apt-get install -y --no-install-recommends clang lld llvm \
 && if [ "$TARGETARCH" != "$BUILDARCH" ]; then \
      case "$TARGETARCH" in \
        arm64) apt-get install -y --no-install-recommends binutils-aarch64-linux-gnu gcc-aarch64-linux-gnu libc6-dev-arm64-cross ;; \
        amd64) apt-get install -y --no-install-recommends binutils-x86-64-linux-gnu gcc-x86-64-linux-gnu libc6-dev-amd64-cross ;; \
      esac; \
    fi \
 && rm -rf /var/lib/apt/lists/*
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/Otomo.Sandbox/Contracts/SandboxdContracts.cs src/Otomo.Sandbox/Contracts/ScreenInputCommands.cs src/Otomo.Sandbox/Contracts/
COPY src/Otomo.Sandboxd/ src/Otomo.Sandboxd/
RUN case "$TARGETARCH" in amd64) rid=linux-x64; objcopy=x86_64-linux-gnu-objcopy ;; arm64) rid=linux-arm64; objcopy=aarch64-linux-gnu-objcopy ;; *) echo "unsupported $TARGETARCH"; exit 1 ;; esac \
 && extra="" && if [ "$TARGETARCH" != "$BUILDARCH" ]; then extra="-p:ObjCopyName=$objcopy"; fi \
 && if [ -n "$OTOMO_VERSION" ]; then extra="$extra -p:Version=$OTOMO_VERSION"; fi \
 && dotnet publish src/Otomo.Sandboxd -c Release -r "$rid" -o /out $extra \
 && test -x /out/otomo-sandboxd

# `--target sandboxd --output type=local,dest=…` exports just the binary (scripts/publish-sandboxd.sh).
FROM scratch AS sandboxd
COPY --from=sandboxd-build /out/otomo-sandboxd /otomo-sandboxd

# uv (Python package manager) from its official image, pinned by version and digest (spec 33 §6.5, D93): the CLI account
# helper installs CLIs published on PyPI (Mistral's Vibe CLI) with it. Update both together.
FROM ghcr.io/astral-sh/uv:0.14.0@sha256:63f073253f2826c7776cfd6072c08003422c4ada0ed87c7edc734ad2358f2c7f AS uv

# --- the base image --------------------------------------------------------------------------------------------------
FROM ${DEBIAN_IMAGE} AS base
ARG DEBIAN_FRONTEND=noninteractive
RUN apt-get update \
 && apt-get install -y --no-install-recommends \
      tini sudo bash ca-certificates curl wget git openssh-client gnupg locales \
      ripgrep fd-find jq tmux vim-nox less procps psmisc libcap2-bin file zip unzip xz-utils \
      build-essential pkg-config \
      python3 python3-pip python3-venv python3-dev \
      python3-docx python3-openpyxl python3-reportlab python3-matplotlib python3-pandas \
      nodejs npm \
 && pip install --no-cache-dir --break-system-packages python-pptx \
 && ln -s /usr/bin/fdfind /usr/local/bin/fd \
 && sed -i 's/^# *en_US.UTF-8/en_US.UTF-8/' /etc/locale.gen && locale-gen \
 && rm -rf /var/lib/apt/lists/*
COPY --from=uv /uv /uvx /usr/local/bin/

# The agent user (uid 1000) with passwordless sudo; its home becomes the sandbox volume.
RUN useradd --create-home --uid 1000 --shell /bin/bash agent \
 && echo 'agent ALL=(ALL) NOPASSWD:ALL' > /etc/sudoers.d/agent && chmod 0440 /etc/sudoers.d/agent \
 && mkdir -p /home/agent/workspace /home/agent/.otomo /run/otomo /opt/otomo /otomo/accounts/claude-code /otomo/accounts/codex /otomo/accounts/vibe \
 && chown -R agent:agent /home/agent /run/otomo /otomo/accounts \
 && printf '%s\n' '# Login shells (sandboxd runs bash -lc): keep sbin and ~/.local/bin (uv, pip --user) on PATH.' \
      'export PATH="$HOME/.local/bin:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin"' > /etc/profile.d/otomo-path.sh

COPY --from=sandboxd /otomo-sandboxd /opt/otomo/sandboxd
COPY --chmod=0755 sandbox/images/base/otomo /usr/local/bin/otomo
# CLI accounts (spec 28 §5.3, §6.5): the helper that handles an account's sign-in inside its own container, and the
# login-shell snippet that offers mounted accounts to the agent's terminal. Account volumes mount at /otomo/accounts/<cli>
# (the folders exist so a new volume takes the agent user as its owner).
COPY --chmod=0755 sandbox/images/base/otomo-cli-account /usr/local/bin/otomo-cli-account
COPY --chmod=0644 sandbox/images/base/otomo-cli-accounts.sh /etc/profile.d/otomo-cli-accounts.sh

ENV LANG=en_US.UTF-8 \
    HOME=/home/agent \
    OTOMO_BRIDGE_URL=http://127.0.0.1:7001 \
    OTOMO_CAPABILITIES=shell,office-gen \
    PATH=/home/agent/.local/bin:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
LABEL io.otomo.capabilities=shell,office-gen \
      org.opencontainers.image.title="otomo sandbox (base)"
USER agent
WORKDIR /home/agent/workspace
EXPOSE 7000
ENTRYPOINT ["/usr/bin/tini", "--", "/opt/otomo/sandboxd"]
