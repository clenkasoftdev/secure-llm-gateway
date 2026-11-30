# ADR-0001: Record architecture decisions

- **Status:** Accepted
- **Date:** 2026-11-30

## Context

Design decisions in this project involve security and privacy trade-offs. Code shows *what* was built, not *why* or what was rejected. Reviewers, future maintainers and auditors need that reasoning.

## Decision

Significant decisions are recorded as ADRs in `docs/adr/`, using the template in this folder. An ADR is written in the same merge request as the change it justifies.

## Alternatives considered

- **Wiki pages** — drift from the code and are not reviewed in merge requests.
- **Comments in code** — too local; cross-cutting decisions have no natural home.

## Consequences

- Positive: decisions are versioned, reviewable and discoverable next to the code.
- Negative: small overhead per decision. Accepted.
