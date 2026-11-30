# ADR-0004: Never persist prompts or completions

- **Status:** Accepted
- **Date:** 2026-11-30

## Context

Audit and cost reporting require a record of every request. Prompts and completions, however, can contain personal data, trade secrets or credentials — even after redaction, because detectors are never perfect. Storing them would turn the gateway into the most sensitive data store in the organisation and bring GDPR obligations (retention, deletion, access requests).

## Decision

- The audit event contains **metadata only**: client id, provider, model, token counts, cost, decision, finding *types and counts*, latency, trace id.
- Prompt and completion content is never written to logs, traces, metrics or audit events.
- Request/response body logging is disabled in all environments, including development.
- Automated tests assert that known sensitive test values do not appear in captured log and telemetry output.

## Alternatives considered

- **Store redacted content** — redaction has false negatives; the residual risk does not justify the value.
- **Store content encrypted with short retention** — still a high-value target and a compliance burden; debugging needs are covered by traces without content.

## Consequences

- Positive: drastically smaller attack surface and compliance scope.
- Negative: no replay of past requests for debugging or evaluation. Accepted; teams that need evaluation datasets must collect them with explicit consent outside the gateway.
