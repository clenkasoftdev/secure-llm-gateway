# ADR-0005: Guardrails fail closed

- **Status:** Accepted
- **Date:** 2026-11-30

## Context

If the guardrails service is slow or unavailable, the gateway can either forward the unredacted prompt (fail open) or reject the request (fail closed). Failing open would silently send personal data to a third party exactly when the protection is broken.

## Decision

- The gateway **fails closed**: if input inspection does not return a valid `allow` within its timeout budget, the request is rejected with `503 Service Unavailable` and a problem-details body. Output inspection failures also reject the response.
- Call policy: 2 s timeout, one retry on transient errors (connection reset, 502/503/504), circuit breaker opening after repeated failures.
- Fail-closed rejections are a dedicated metric and alert, distinct from policy blocks (`422`).

## Alternatives considered

- **Fail open with an audit flag** — the leak has already happened when the flag is written.
- **Per-client configurable fail mode** — invites "temporary" fail-open settings that become permanent. Can be reconsidered with an explicit ADR if a real use case appears.

## Consequences

- Positive: the privacy guarantee holds under failure.
- Negative: guardrails availability caps gateway availability. Mitigated by running at least two replicas, readiness probes, and keeping the service stateless and dependency-free at runtime.
