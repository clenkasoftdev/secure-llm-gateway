# Architecture

## 1. Goals and non-goals

**Goals**

- One controlled egress point for LLM traffic, with consistent authentication, rate limiting and cost control.
- Sensitive data is redacted **before** it reaches a third-party provider.
- Nothing about a request is stored except metadata needed for audit and billing.
- Runs locally with zero credentials; deploys to Azure without stored secrets.

**Non-goals**

- No UI, no chat history, no conversation state.
- No model hosting or fine-tuning.
- Not a full DLP product: detectors are deliberately deterministic and explainable (see [ADR-0009](adr/0009-deterministic-pii-detectors-first.md)).

## 2. System context

```mermaid
flowchart TB
    dev[Application team] -->|calls /v1/chat| sys[secure-llm-gateway]
    sec[Security / platform team] -->|configures policies, reviews audit| sys
    sys -->|HTTPS| aoai[Azure OpenAI]
    sys -->|HTTPS| anth[Anthropic API]
    sys -->|OTLP| obs[Observability backend]
    sys -->|managed identity| kv[Azure Key Vault]
```

## 3. Containers

| Container | Tech | Exposure | Responsibility |
|---|---|---|---|
| **Gateway** | .NET 10, ASP.NET Core minimal APIs | Public (HTTPS) | AuthN/Z, rate limiting, budgets, provider routing, audit events |
| **Guardrails** | Python 3.13, FastAPI, Pydantic v2 | Internal only | Stateless inspection: PII detection/redaction, injection heuristics, size limits |
| **OTel collector** | OpenTelemetry Collector | Internal | Receives traces/metrics/logs, exports to backend |

The split and its trade-offs are recorded in [ADR-0002](adr/0002-polyglot-gateway-and-guardrails.md). The interface between the two services is [`contracts/guardrails.openapi.yaml`](../contracts/guardrails.openapi.yaml).

## 4. Request flow

```mermaid
sequenceDiagram
    autonumber
    participant C as Client app
    participant G as Gateway (.NET)
    participant R as Guardrails (Python)
    participant P as LLM provider

    C->>G: POST /v1/chat (API key / JWT)
    G->>G: Authenticate, rate limit, pre-check budget
    G->>R: POST /v1/inspect (direction=input)
    alt guardrails unavailable or decision=block
        R-->>G: block / timeout
        G-->>C: 422 blocked / 503 fail-closed
    else allow
        R-->>G: allow + redacted content + findings (types, counts)
        G->>P: redacted prompt
        P-->>G: completion + token usage
        G->>R: POST /v1/inspect (direction=output)
        R-->>G: allow + redacted completion
        G->>G: Commit token usage to budget, emit audit event (metadata only)
        G-->>C: 200 completion + guardrail summary
    end
```

### Redaction semantics

- Detected values are replaced with typed, numbered placeholders: `<EMAIL_1>`, `<IBAN_1>`, `<EMAIL_2>`.
- All messages of a request are inspected in **one** call (as `segments`), so numbering is consistent across the conversation: the same address is `<EMAIL_1>` in every message, and a different one is `<EMAIL_2>`. Inspecting messages one by one would reuse `<EMAIL_1>` for different values and mislead the model.
- The gateway verifies that guardrails returns exactly as many segments as it sent; any mismatch is treated as a failure and fails closed.
- Placeholders are **not** re-hydrated in the response. Re-hydration would require holding the original values in memory across the provider call and creates a mapping that is itself sensitive. Callers that need originals already have them.
- Findings returned to the gateway contain **type and count only**, never the matched value, so sensitive data cannot leak via logs or audit events.

## 5. Cross-cutting concerns

| Concern | Approach |
|---|---|
| **Authentication** | One `Authorization: Bearer` header, routed by a policy scheme: `slg_…` API keys (HMAC-SHA256 with a server-side pepper, [ADR-0011](adr/0011-api-key-authentication.md)) or Entra ID app tokens (RS256, app role `Gateway.Invoke`). Both resolve to a `client_id` claim. Fallback policy: every endpoint requires a client unless marked anonymous. |
| **Rate limiting** | ASP.NET Core `RateLimiter`, token bucket per `client_id`; unauthenticated requests share a stricter bucket per IP (throttles key guessing). 429 with `Retry-After`. *Known limitation:* in-memory, so limits are per replica; a distributed limiter is the next step. |
| **Budgets** | Daily token budget per client behind `ITokenBudget`: reserve the worst case before the call, commit actual usage after, release when nothing reached the provider. Blocked output is still charged. In-memory per replica by default. |
| **Resilience** | Guardrails call: short timeout (2 s), one retry on transient errors, circuit breaker; **fails closed** ([ADR-0005](adr/0005-guardrails-fail-closed.md)). Provider call: timeout + retry with jitter via `Microsoft.Extensions.Http.Resilience`. |
| **Observability** | OpenTelemetry in both services; W3C `traceparent` propagated gateway → guardrails, so one trace covers the whole request. Metrics: requests, blocks by reason, findings by type, tokens and cost by client. |
| **Audit** | `AuditEvent` per request via `IAuditSink`, written as structured log in category `Gateway.Audit`: outcome, client, model, token counts, finding types/counts, block reasons, duration, trace id. No content by construction ([ADR-0004](adr/0004-no-prompt-persistence.md)). Cost per request is a follow-up once real providers and prices exist. |
| **Configuration** | 12-factor: environment variables; secrets from Key Vault via managed identity in Azure. No secrets in the repository or CI variables for deployment ([ADR-0008](adr/0008-keyless-deploy-gitlab-oidc.md)). |

## 6. Deployment view (Azure)

```mermaid
flowchart LR
    subgraph rg[Resource group]
        subgraph env[Container Apps environment]
            gw[gateway<br/>external ingress]
            gr[guardrails<br/>internal ingress]
            col[otel-collector<br/>internal]
        end
        kv[Key Vault]
        acr[Container Registry]
        law[Log Analytics]
        mi[User-assigned<br/>managed identity]
    end
    gl[GitLab CI] -->|OIDC id_token → federated credential| mi
    gw --> gr
    gw -->|managed identity| kv
    env -->|pull via managed identity| acr
    col --> law
```

- Guardrails has **internal ingress only**; it is unreachable from the internet.
- Images are pulled from ACR via managed identity (no admin user, no registry passwords).
- GitLab authenticates to Azure through workload identity federation; CI holds no Azure secret.

## 7. Quality attributes and how they are verified

| Attribute | Verification |
|---|---|
| Correctness | Unit tests per service; integration tests with Testcontainers; contract tests against the OpenAPI spec on both sides |
| Security | GitLab SAST, dependency, secret and container scanning; non-root distroless images; SBOM + signed images |
| Privacy | Tests assert that no detected value appears in logs, audit events or the provider request |
| Operability | Health (`/healthz`) and readiness (`/readyz`) endpoints; end-to-end trace visible in local Grafana |
