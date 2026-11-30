# ADR-0002: .NET gateway + Python guardrails service

- **Status:** Accepted
- **Date:** 2026-11-30

## Context

The system has two distinct concerns:

1. **Edge concerns** — authentication, rate limiting, budgets, resilient outbound HTTP, high request concurrency. These need a mature, fast, strongly typed web stack.
2. **Text inspection** — PII detection, redaction and prompt-injection heuristics. The strongest ecosystem for this (Microsoft Presidio, spaCy, transformer-based classifiers) is Python.

Inspection logic also changes at a different pace from the edge (new detectors, tuned heuristics) and may later need heavier dependencies (NLP models) that should not bloat or destabilise the gateway.

## Decision

- **Gateway:** .NET 10 (LTS), ASP.NET Core minimal APIs.
- **Guardrails:** Python 3.13, FastAPI, Pydantic v2; stateless, internal-only.
- The services communicate over a versioned contract ([ADR-0003](0003-http-openapi-contract.md)).

## Alternatives considered

- **Single .NET service with in-process detectors** — lowest latency and simplest to operate, but locks inspection into a weaker NLP ecosystem and couples release cycles.
- **Single Python service** — viable, but the .NET stack gives better built-in rate limiting, resilience (`Microsoft.Extensions.Http.Resilience`) and identity integration (Entra ID) for the edge.
- **Guardrails as a library called from both** — impossible across runtimes without a native bridge.

## Consequences

- Positive: each concern uses the best-fit ecosystem; guardrails can scale and release independently; heavy NLP dependencies stay isolated.
- Negative: an extra network hop (two per request: input and output inspection). Mitigated by internal networking, keep-alive connections and a tight timeout budget; measured via trace spans.
- Negative: two toolchains in CI. Mitigated by per-service child pipelines ([ADR-0007](0007-monorepo-child-pipelines.md)).
- Negative: a new failure mode (guardrails unavailable). Handled by [ADR-0005](0005-guardrails-fail-closed.md).
