# ADR-0010: Hardened dev container with egress allowlist

- **Status:** Accepted
- **Date:** 2026-11-30

## Context

Development uses an AI coding agent (Claude Code) with broad file and shell permissions.
A compromised dependency, a malicious file or a prompt injection could make the agent
exfiltrate source code or credentials. The toolchain (.NET 10, Python 3.13) must also be
identical for every contributor.

## Decision

- All development happens in the dev container in `.devcontainer/`, run under rootless Docker.
- Outbound traffic is default-deny. HTTPS is allowed only to host names on a baked-in
  allowlist, enforced by an SNI-filtering proxy; DNS only to the configured resolvers;
  SSH only to GitHub's published ranges. IPv6 and QUIC are blocked. Setup fails closed.
- The container runs as non-root `node`, with only `NET_ADMIN`/`NET_RAW` added; no `--privileged`.
- **No Docker socket is mounted.** Container-based integration tests and `docker compose`
  run in CI or directly in WSL.
- **Git push happens from WSL, not the container.** Push credentials never enter the
  environment where the agent runs.
- Base images and Claude Code are pinned by digest and version; auto-update is disabled.

## Alternatives considered

- **Mount the host Docker socket** — gives the container root-equivalent control of the
  Docker host and lets any process start an unfirewalled container. Rejected.
- **Docker-in-Docker** — needs `--privileged`. Rejected.
- **IP-based allowlist** — breaks on CDN address rotation; SNI filtering matches names instead.

## Consequences

- Positive: the agent can work autonomously while data can only reach allowlisted services.
- Negative: no local Testcontainers runs inside the container; integration tests run in CI
  or in WSL.
- Negative: domain fronting through an allowed CDN is not detected, because traffic is not
  decrypted. Accepted; documented in SecureAiDevSetup.
- Follow-up: the infrastructure step adds Terraform and Azure domains to the allowlist.
