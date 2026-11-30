# ADR-0007: Monorepo with per-service child pipelines

- **Status:** Accepted
- **Date:** 2026-11-30

## Context

Two services in two languages share one contract and one deployment. They must stay consistent, but a change to one should not rebuild and retest the other.

## Decision

- Single repository.
- Root `.gitlab-ci.yml` is a thin **parent pipeline** that triggers **child pipelines** (`services/gateway/.gitlab-ci.yml`, `services/guardrails/.gitlab-ci.yml`) using `rules:changes`.
- Changes under `contracts/` trigger **both** child pipelines, because both sides must re-run contract tests.
- Shared job definitions (scanning, image build, signing) live in `ci/templates/` and are reused via `include:` and `extends:`.
- Deployment runs in the parent pipeline after both children succeed.

## Alternatives considered

- **Repository per service** — contract changes need coordinated merge requests across repos; harder to review as one unit.
- **Single flat pipeline with `rules:changes` per job** — works, but becomes a large, hard-to-read file as jobs multiply.

## Consequences

- Positive: atomic changes across contract and both services; fast, focused pipelines; readable per-service CI.
- Negative: `rules:changes` needs care for the first pipeline on a new branch and for merged-result pipelines. Documented in the CI files.
