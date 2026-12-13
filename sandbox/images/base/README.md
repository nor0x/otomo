# otomo sandbox base image

Debian stable slim with the tools agents use most (spec 09 §5.5): bash, git, ripgrep, fd, jq, tmux, vim, build tools,
Python 3 with `uv` and office libraries, Node.js and npm, `sandboxd` (Native AOT) at `/opt/otomo/sandboxd` and the
`otomo` helper. Capabilities: `shell,office-gen`.

The build context is the repository root (sandboxd is compiled in the image build):

```bash
docker build -f sandbox/images/base/Dockerfile -t otomo-sandbox-base:dev .
```

`./scripts/dev.sh` builds it as `otomo-sandbox-base:dev`. `scripts/publish-sandboxd.sh` exports only the sandboxd
binaries (stage `sandboxd`).
