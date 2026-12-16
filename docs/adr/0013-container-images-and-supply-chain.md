# ADR-0013: Container images and supply chain

- **Status:** Accepted (v0.6.0)
- **Date:** 2026-12-16 (written alongside the milestone from 2026-12-15)

## Context

Until v0.5.0, CI checked our *code*. What we ship are container images, and they bring their own risks: base image packages with CVEs, tools an attacker can use after a break-in, secrets baked into layers or passed in plain sight, and images nobody can prove were built by our pipeline. Both services must run in Azure Container Apps (v0.7.0) and, for the home lab, on Kubernetes, so the images must satisfy common runtime policies (non-root, read-only root file system, no capabilities).

## Decision

### Images (tasks 1 and 2)

| | Gateway | Guardrails |
|---|---|---|
| Build stage | .NET SDK 10.0 (Ubuntu 24.04) | uv 0.13, Python 3.13 (Debian 13) |
| Runtime base | `aspnet:10.0-noble-chiseled` | `distroless/python3-debian13:nonroot` |
| User | UID 1654 (numeric) | UID 65532 (numeric) |
| Shell / package manager | none / none | none / none |
| Health check | none in the image (orchestrator probes HTTP) | `HEALTHCHECK` with Python's `urllib` |
| Size (measured) | 185 MB | 115 MB |

- **Multi-stage builds.** SDKs, compilers, package caches and source code never reach the runtime image.
- **Chiseled / distroless runtimes.** No shell, no package manager: after a code-execution bug, an attacker finds no tools, and the image scanner has far fewer packages to report.
- **Numeric users.** Kubernetes can only enforce `runAsNonRoot` when the image's user is a number.
- **Read-only root file system.** Both images need no writes at runtime: the gateway runs with `DOTNET_EnableDiagnostics=0` (no diagnostic IPC files in `/tmp`); guardrails' bytecode is compiled at build time and `PYTHONDONTWRITEBYTECODE=1` is set.
- **Allowlist `.dockerignore`.** Only the files the build needs enter the build context; tests, tools, local build output and stray files cannot end up in an image.
- **Locked, hash-verified Python dependencies.** The image installs exactly `uv.lock`'s runtime set with `--require-hashes`, into a plain directory: a virtual environment would point to the build stage's interpreter, which does not exist in the runtime image.

### Local stack (task 3)

- **`compose.yaml`** runs both images with the same hardening as in the cloud: `read_only`, `cap_drop: [ALL]`, `no-new-privileges`, memory and process limits.
- **Two networks.** Guardrails is only on an `internal` network: no published port, no route out. Even a compromised guardrails container cannot send data anywhere. The gateway joins `internal` and `edge`, and is published on `127.0.0.1` only.
- **Secrets as files, not environment variables.** Environment variables are visible through `docker inspect` and process listings. The gateway reads `/run/secrets` with ASP.NET Core's key-per-file configuration, which is part of the shared framework (file name = key, content = value). The same mechanism works for Container Apps and Kubernetes secret volumes later.
- **Local keys created in WSL** by `tools/compose-key.sh` (openssl, same algorithm as `tools/new-api-key.cs`; cross-checked against an independent HMAC implementation). Files are readable only by the user and by the one host UID the container user maps to (rootless Docker, userns-remap or plain Docker are detected).

### Images in CI (task 4a)

- **Image jobs live in the parent pipeline**, not in the service children: GitLab does not support keyless signing (OIDC `id_tokens`) in child pipelines. They use the same "did this service change?" rules as the service pipelines (`!reference`), so an MR that touches only one service builds only that image.
- **Daemonless, rootless builds** with BuildKit (`moby/buildkit:rootless`, `buildctl-daemonless.sh`): no Docker daemon and no root inside the build container. GitLab.com's hosted runners are privileged anyway; the build does not depend on that, so it also runs on hardened self-managed runners.
- **Every image is pushed as `<service>:<commit SHA>`** with OCI labels for revision and build time, and its digest is recorded (BuildKit metadata → dotenv artifact) for signing by digest in task 4b. MR images are pushed too, because the scanner pulls from the registry; a registry cleanup policy removes them.
- **Layer cache in the registry** (`<service>:buildcache`): restore and dependency layers are reused across pipelines.
- **Container Scanning (Trivy, GitLab Free)** scans each image and writes a CycloneDX SBOM, kept 90 days with the pipeline. `CS_IGNORE_UNFIXED`: only vulnerabilities with an available fix are reported. A CVE without a fix cannot be acted on; reporting it would only keep the pipeline red and train everyone to ignore the gate.
- **The security gate also evaluates the container reports** (`CONTAINER_FAIL_SEVERITY`, default High) and now runs last, in its own `gate` stage. Container findings are listed by package and version, which is what one needs to fix them.
- **First full CI run** (15 Dec 2026): both images built rootless, pushed and scanned; 0 fixable vulnerabilities in either image, 0 secrets, 0 SAST findings at High or above. OS packages per SBOM: gateway 8 (glibc, OpenSSL, C++ runtime, CA certificates), guardrails 38 (the Python runtime and its libraries).
- **The first SBOMs listed OS packages only.** GitLab's container scanning skips language packages by default (Ultimate's dependency scanning covers them), so neither NuGet nor Python packages appeared. `CS_DISABLE_LANGUAGE_VULNERABILITY_SCAN: "false"` makes the image scan and the SBOM cover the application's own libraries as they are in the image.

### Signing and release (task 4b)

- **Keyless signing with cosign (Sigstore).** GitLab issues the sign job a short-lived OIDC token (`id_tokens`, audience `sigstore`); Sigstore's Fulcio turns it into a certificate valid for minutes that names exactly this project, this CI file and this branch. There is no signing key to store, leak or rotate.
- **Only images built on `main` are signed**, after their service's tests, the image scan and the security gate passed. MR images stay unsigned on purpose: "signed" means "accepted into main".
- **Signed by digest, never by tag**: a tag can be moved to other content, a digest cannot.
- **The SBOM is attached as a signed CycloneDX attestation**, so anyone who pulls an image can verify who built it and what is in it (`cosign verify-attestation --type cyclonedx`).
- **Every signature is verified in the same job**, against the expected identity (`<project URL>//.gitlab-ci.yml@refs/heads/main`, issuer `https://gitlab.com`), before the job reports success.
- **Release tags promote, they do not rebuild.** A version tag (`vX.Y.Z`) adds the version to the images main built for that commit, after verifying their signature; an image whose signature does not verify cannot become a release. What is released is bit for bit what was tested.
- **Accepted trade-off: the public transparency log.** Signatures and certificates are recorded in Sigstore's public Rekor log. It contains no code and no image content, but the project path, branch, commit SHA and pipeline ID become public, before the project itself is (v1.0).

### Pins and automated updates (task 5)

- **Renovate keeps every dependency current through MRs**: NuGet (central package versions), Python (`uv.lock`, dev tools, the `hatchling` build backend), base images in both Dockerfiles and all images in the CI files. Each proposal is an MR that runs the full pipeline; a person merges it.
- **Images are pinned by digest** (`docker:pinDigests`): tag for readability, digest for immutability. Renovate adds the digests and refreshes them weekly, in one grouped MR. Images used by GitLab's own security templates (Semgrep, Gitleaks, Trivy) are GitLab's and stay unpinned.
- **A dedicated bot account, not a person's token.** On GitLab.com Free there are no project access tokens, and Renovate needs the `api` scope. A separate user `clenkasoft-bot` (display name "Clenkasoft Renovate Bot") with Developer rights on the maintained projects only holds that token; a leak reaches these projects, not everything its owner can access.
- **Renovate runs from its own project, `clenkasoft/renovate-runner`**, daily. A run there costs about two minutes; inside this project, every run had triggered the full pipeline. The bot's token is a masked, protected variable of the runner project only: this project, which builds and signs the images, holds no API token at all.
- **Updates in batches, rebases only on conflicts.** Regular updates are proposed on Monday mornings (`schedule`), and open MRs are only updated then too (`updateNotScheduled: false`): by default Renovate refreshes existing MRs at any time, and each refresh starts a pipeline. Vulnerability fixes found via OSV come at any time. MRs are rebased only when they conflict (`rebaseWhen: conflicted`): with fast-forward merges, rebasing every open MR after each merge started a full pipeline per MR. To merge, rebase the one MR in GitLab.
- **Supply-chain delay:** a release must be 3 days old before Renovate proposes it (`minimumReleaseAge`); compromised releases are usually withdrawn within hours. Vulnerability fixes found via OSV are proposed regardless.
- **Guard rails in the config:** .NET packages and images stay below version 11 (lesson from the KeyPerFile finding); the uv build image stays on Python 3.13 to match the distroless runtime; the .NET test stack and the .NET servicing packages are updated as groups, because partial updates break them.
- **New CVEs between commits: Renovate's vulnerability alerts, no scheduled re-scan.** This project has no scheduled pipeline since Renovate moved out. On each daily run, Renovate checks dependencies against the OSV database (`osvVulnerabilityAlerts`, still marked experimental in Renovate) and proposes fix MRs; its default settings for vulnerability fixes have no schedule and no minimum release age. Coverage, per Renovate's documentation: *direct* NuGet and Python dependencies, plus the complete `uv.lock` (uv projects are the one exception to "direct only"). Container images are not checked. A weekly audit-only pipeline was considered and left out for now (see Alternatives and Consequences).
- **`hatchling` is pinned exactly** in `pyproject.toml`: it runs code in every build, including the image build, and `uv.lock` does not cover build backends.

## Findings while building

- **Guardrails crashed when started from copied source.** It reads its version from the package metadata (single source: `pyproject.toml`), which only an installed package has. Found by running the image layout locally before the first Docker build; fixed by installing the service as a wheel in the image, not by changing the code.
- **DataProtection warnings in the gateway.** ASP.NET Core registers DataProtection with authentication; the gateway uses only bearer tokens (no cookies, no anti-forgery), so its in-memory keys are correct, but it warned three times on every start. Warnings that are always there train operators to ignore warnings; its log level is raised to `Error`.
- **`/readyz` stays 200 without guardrails, by design** (since v0.2.0): readiness tied to guardrails would pull every gateway replica out of the load balancer during a guardrails outage; requests fail closed with `503` instead.
- **Gateway build failed only in CI (rootless BuildKit).** `dotnet restore` succeeded, but the step failed with "unable to remove container's cgroup: device or resource busy": the .NET CLI leaves MSBuild nodes and the build server running, and in rootless BuildKit without a process sandbox nothing stops them. The build stage now disables node reuse and build servers (`MSBUILDDISABLENODEREUSE`, `DOTNET_CLI_USE_MSBUILD_SERVER=0`, `--disable-build-servers`).
- **The complete SBOM revealed a framework mix.** KeyPerFile configuration had been added as a NuGet package, and `dotnet add package` picked 11.0.1, pulling `Microsoft.Extensions.*` 11.x into the .NET 10 app. Neither build nor tests noticed; the image SBOM did. Pinning it to 10.0.16 then failed with NU1510: KeyPerFile is part of the ASP.NET Core shared framework, so the package was never needed. It is removed; the gateway uses the framework's copy, always in step with the runtime. With language scanning on, the SBOMs list the NuGet packages of the gateway and 15 Python packages matching `uv.lock` exactly (guardrails).

- **Renovate's first pin MR pinned almost nothing.** Two independent causes, both silent: (1) with a minimum release age, Renovate by default holds updates that have no release timestamp forever, and only Docker Hub reports timestamps, so every digest pin for `mcr.microsoft.com`, `ghcr.io` and `gcr.io` waited indefinitely; docker updates now use `minimumReleaseAgeBehaviour: timestamp-optional`. (2) GitLab.com's runners run on Google Cloud, so Renovate's Google auth library found the VM's metadata server, failed to get a token and gave up on `gcr.io` instead of falling back to anonymous access; `METADATA_SERVER_DETECTION=none` disables that probe. Found by reading the pin MR's diff, not the green pipeline.

- **An update brought in a vulnerable transitive package.** The .NET 10 servicing update raised JwtBearer, whose IdentityModel dependency pulled `Microsoft.Bcl.Cryptography` 10.0.2, which has a known high-severity vulnerability (GHSA-jhxf-6qff-p2jg). NuGet's audit (NU1903, an error under warnings-as-errors) stopped the MR pipeline before anything was merged. Fixed with central transitive pinning (`CentralPackageTransitivePinningEnabled`) and a pinned patched version that Renovate maintains.
- **The free CI quota ran out on the first day of Renovate.** Renovate ran inside this project's scheduled pipeline, so each run, and each rebase of its five open MRs after every merge, ran the complete pipeline (tests, two image builds, scans). Moved Renovate to its own project, batched regular updates and limited rebases to conflicts (see above). Public projects get a far larger quota; the constraint mainly applies until v1.0.

## Alternatives considered

- **Alpine-based images** — smaller, but musl instead of glibc changes behaviour (DNS, performance, Python wheels) and the .NET chiseled images are maintained by Microsoft with the same release cadence as the runtime.
- **`python:3.13-slim` as Python runtime** — simpler, but brings a shell, `apt` and `pip` into production.
- **Environment variables for secrets** (`env_file`) — common, but visible to anyone who can run `docker inspect`.
- **A weekly audit-only pipeline** (`pip-audit`, `dotnet list package --vulnerable`, a re-scan of `main`'s images) — closes the two gaps listed under Consequences for a few CI minutes per week. Deferred: until v1.0 the project runs on the limited free CI quota, and the gaps are covered at the next pipeline of any MR.

## Consequences

- Positive: both images pass typical admission policies (non-root, read-only, no capabilities) without exceptions.
- Positive: debugging needs other tools (`docker cp`, ephemeral debug containers), because there is no shell to `exec` into. Accepted on purpose.
- Negative: the gateway image (185 MB) is larger than hoped; most of it is the ASP.NET runtime.
- Negative: with `CS_IGNORE_UNFIXED`, known but unfixed CVEs are invisible in the gate; they still appear in the full scanner output and the SBOM.
- Negative: the bot token expires (at most one year on GitLab.com) and must be rotated by hand; an expired token stops updates silently except for a failed job in the runner project.
- Negative: `cosign` and `crane` are installed from Alpine's package repository at job time; their versions follow the pinned Alpine image, not an exact pin of their own.
- Negative: without a scheduled re-scan, two kinds of new CVEs surface only at the next pipeline, not when they are published. (1) Transitive NuGet packages: there is no NuGet lock file, so Renovate does not see them; NuGet's audit fails the next build (as with `Microsoft.Bcl.Cryptography`). (2) OS packages in the released images: they are re-scanned when an image is rebuilt, which Renovate's weekly base-image digest updates trigger regularly, but not on a fixed schedule.
