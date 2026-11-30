# ADR-0003: HTTP/JSON with an OpenAPI contract between services

- **Status:** Accepted
- **Date:** 2026-11-30

## Context

The gateway (.NET) and guardrails (Python) need a stable, versioned interface that both sides can verify independently in CI.

## Decision

- HTTP/JSON, specified contract-first in [`contracts/guardrails.openapi.yaml`](../../contracts/guardrails.openapi.yaml).
- The contract is the source of truth. The Python service validates that its generated schema matches it; the .NET client is tested against it.
- Breaking changes require a new path version (`/v2/...`); additive changes only within a version. `additionalProperties: false` is used to catch drift early.

## Alternatives considered

- **gRPC** — better performance and code generation, but adds HTTP/2 and protobuf tooling to both stacks, is harder to inspect and debug, and the payloads here are small. Can be revisited if inspection latency becomes material.
- **Code-first (generate spec from FastAPI)** — couples the contract to one implementation; the consumer would then follow the provider's accidental changes.

## Consequences

- Positive: language-neutral, readable, easy to debug with `curl`; contract tests on both sides catch drift before deployment.
- Negative: JSON serialisation overhead. Negligible at these payload sizes.
