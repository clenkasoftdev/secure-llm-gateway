# ADR-0013: Container images and supply chain

- **Status:** Proposed (written alongside milestone v0.6.0; accepted at its release)
- **Date:** 2026-12-15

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
- **Secrets as files, not environment variables.** Environment variables are visible through `docker inspect` and process listings. The gateway reads `/run/secrets` with ASP.NET Core's key-per-file configuration (file name = key, content = value). The same mechanism works for Container Apps and Kubernetes secret volumes later.
- **Local keys created in WSL** by `tools/compose-key.sh` (openssl, same algorithm as `tools/new-api-key.cs`; cross-checked against an independent HMAC implementation). Files are readable only by the user and by the one host UID the container user maps to (rootless Docker, userns-remap or plain Docker are detected).
- **Verified end to end in compose** (15 Dec 2026): `200` with redacted PII, `422` on prompt injection, `401` without key, `503` with guardrails stopped (fail closed); no secrets in `docker inspect`; guardrails cannot even resolve external names.

## Findings while building

- **Guardrails crashed when started from copied source.** It reads its version from the package metadata (single source: `pyproject.toml`), which only an installed package has. Found by running the image layout locally before the first Docker build; fixed by installing the service as a wheel in the image, not by changing the code.
- **DataProtection warnings in the gateway.** ASP.NET Core registers DataProtection with authentication; the gateway uses only bearer tokens (no cookies, no anti-forgery), so its in-memory keys are correct, but it warned three times on every start. Warnings that are always there train operators to ignore warnings; its log level is raised to `Error`.
- **`/readyz` stays 200 without guardrails, by design** (since v0.2.0): readiness tied to guardrails would pull every gateway replica out of the load balancer during a guardrails outage; requests fail closed with `503` instead.

## Alternatives considered

- **Alpine-based images** — smaller, but musl instead of glibc changes behaviour (DNS, performance, Python wheels) and the .NET chiseled images are maintained by Microsoft with the same release cadence as the runtime.
- **`python:3.13-slim` as Python runtime** — simpler, but brings a shell, `apt` and `pip` into production.
- **Environment variables for secrets** (`env_file`) — common, but visible to anyone who can run `docker inspect`.

## Consequences

- Positive: both images pass typical admission policies (non-root, read-only, no capabilities) without exceptions.
- Positive: debugging needs other tools (`docker cp`, ephemeral debug containers), because there is no shell to `exec` into. Accepted on purpose.
- Negative: the gateway image (185 MB) is larger than hoped; most of it is the ASP.NET runtime.
- Open (later tasks of this milestone): CI image builds, scanning, SBOM, signing; digest pins; `hatchling`, the guardrails build backend, is fetched unpinned at build time.
