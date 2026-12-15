# Release security checklist

Work through this list before tagging a release (`vX.Y.Z`, spec 22 §6.4). Record the results and any accepted
exceptions in the release pull request or the release notes. A release goes out only when every item is checked or has
a documented exception with a reason and a follow-up issue.

## 1. Dependencies without known vulnerabilities

- [ ] **.NET:** no high or critical findings.

  ```bash
  dotnet restore otomo.slnx
  dotnet list otomo.slnx package --vulnerable --include-transitive
  ```

- [ ] **npm:** no high or critical findings in the shipped SPA.

  ```bash
  npm --prefix web ci
  npm --prefix web audit --audit-level=high
  ```

  Findings only in dev tooling (build, test, lint) that never ship in `web/build` may be documented as exceptions.

## 2. Images without critical findings

- [ ] **Sandbox images:** a `trivy` scan of the release candidates reports no critical vulnerabilities.

  ```bash
  trivy image --severity CRITICAL --exit-code 1 ghcr.io/nor0x/otomo-sandbox-base:<version>
  trivy image --severity CRITICAL --exit-code 1 ghcr.io/nor0x/otomo-sandbox-full:<version>
  ```

- [ ] **Server image:** the same scan of `ghcr.io/nor0x/otomo-server:<version>`.
- [ ] Critical findings without a fixed package version are documented (package, CVE, why it does not apply or when
      the base image fixes it).

## 3. Threat model review

- [ ] List the areas this release changed (`git log --oneline <last tag>..HEAD`, grouped by Conventional Commit scope).
- [ ] For each changed area, read its rows in [`docs/security.md`](../security.md) (T1–T12, the external CLI section and
      the HTTP headers) and confirm they are still true. Update the file in the release branch when they are not.
- [ ] New endpoints: authorization, workspace scoping, CSRF header for cookie requests, rate limits where they accept
      credentials, Problem Details without secrets.
- [ ] New tools: risk level, approval key, replay mode, untrusted-output delimiting (D16).
- [ ] New ways content reaches the browser: served from otomo's origin only when it is otomo's own UI; untrusted content
      gets `Content-Security-Policy: sandbox` and a sandboxed iframe. The SPA's CSP was not loosened for it.
- [ ] New settings or secrets: never logged, never returned by the API, not exported without a passphrase.

## 4. Secrets scan

- [ ] `gitleaks` is clean on the full history (the CI job `secrets` runs it on every push; check the run for the release
      commit), or locally:

  ```bash
  gitleaks detect --source . --redact
  ```

## 5. Release mechanics

- [ ] CI is green for the release commit, including the compose smoke test and e2e.
- [ ] `Version` in `Directory.Build.props` and `web/package.json` match the tag (set by `release.yml`).
- [ ] Server and sandbox images of the release use the same version tag, and the server image's default sandbox image
      is `otomo-sandbox-full:<version>` (spec 22 §5.4).
- [ ] The release notes list the image digests.
