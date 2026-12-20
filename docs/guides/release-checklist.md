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

`release.yml` does the release (spec 22 §5.5, D51, D52); these are the checks around it.

- [ ] **Once per repository:** the environments exist (Settings → Environments).
  - `release` (only with the Android app, D78): deployment rule "tags `v*`" only. Optional Android signing secrets:
    `ANDROID_KEYSTORE_BASE64`, `ANDROID_KEYSTORE_PASSWORD`, `ANDROID_KEY_ALIAS`, `ANDROID_KEY_PASSWORD` (all four or
    none, D46). The Android job runs only when the repository variable `RELEASE_ANDROID` is `true`.
  - `production` (only for the optional deployment): required reviewers, deployment rule "tags `v*`", the
    `PRODUCTION_*` secrets and variables listed in `.github/workflows/deploy.yml`, and the repository variable
    `PRODUCTION_DEPLOY=true`. Its VM's `.env` names `ghcr.io/<owner>/otomo-server:latest`.
- [ ] **A dry run** of the release commit passed: Actions → Release → Run workflow, on the branch you will tag, with a
      version such as `0.1.0-rc.1`. It builds the server binaries, the AppImage, the debug-key APK (with
      `RELEASE_ANDROID`), the SBOMs,
      `SHA256SUMS` and the notes, and uploads them as the artifact `release-<version>`, without images or a release.
      Locally, the Linux part:

  ```bash
  scripts/release.sh --fetch-tools syft git-cliff
  ```
  ```bash
  scripts/release.sh dry-run --tag v0.1.0 --skip-android
  ```

- [ ] CI is green for the release commit, including the compose smoke test and e2e. `release.yml` checks this itself
      (a run of `ci.yml` for the commit, started by a push or by hand) and waits up to 60 minutes for a running one. For a
      commit that was never pushed to `main`, start CI on it by hand first.
- [ ] The tag has D46's form: `vM.m.p` or `vM.m.p-<label>.<n>`, without build metadata or leading zeros. `release.yml`
      sets `Version` in `Directory.Build.props` and `web/package.json` from the tag in its own checkout (nothing is
      committed). Raise the version on `main` afterwards, so `edge` builds report the next version.
- [ ] Server and sandbox images of the release use the same version tag, and the server image's default sandbox image
      is `otomo-sandbox-full:<version>` (spec 22 §5.4).
- [ ] The release notes list the image digests, and the release has every file: the four `otomo-server-<version>-*`
      archives, the AppImage, the Android APK (release-signed, or `-debugkey`; only with `RELEASE_ANDROID`, D78), the
      `*.spdx.json` SBOMs and `SHA256SUMS`.
      `sha256sum -c SHA256SUMS` passes in a folder with all of them.
