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
    sys -->|HTTPS, managed identity| aoai[Azure OpenAI<br/>EU data zone]
    sys -.->|planned, v1.2| claude[Claude in<br/>Microsoft Foundry]
    sys -.->|traces, metrics, logs<br/>no content| obs[Observability backend<br/>Grafana · Application Insights]
    sys -->|managed identity| kv[Azure Key Vault]
```

## 3. Containers

| Container | Tech | Exposure | Responsibility |
|---|---|---|---|
| **Gateway** | .NET 10, ASP.NET Core minimal APIs | Public (HTTPS) | AuthN/Z, rate limiting, budgets, model catalog and provider call (Mock locally, Azure OpenAI in Azure), audit events |
| **Guardrails** | Python 3.13, FastAPI, Pydantic v2 | Internal only | Stateless inspection: PII detection/redaction, injection heuristics, size limits |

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

Not every provider answer is a completion. The provider's own content filter refusing the prompt or the completion ends the request with **422** `provider-refused`; a completion that used the whole `max_tokens` without any text, which happens with reasoning models, with **422** `output-limit-reached`; a provider that fails or does not answer in time with **502**. Billed tokens are charged in every case where the provider reports them.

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
| **Resilience** | Guardrails call: short timeouts (locally 2 s per attempt, 5 s in total; in Azure 30 s and 60 s, because guardrails may first have to start from zero, which took about 25 s), one retry on transient errors, circuit breaker; **fails closed** ([ADR-0005](adr/0005-guardrails-fail-closed.md)). Provider call to Azure OpenAI: 60 s per attempt, 120 s in total, 2 retries honouring `Retry-After`, circuit breaker, all in `Microsoft.Extensions.Http.Resilience`; the OpenAI library's own retries and timeout are off, so one pipeline owns them ([ADR-0017](adr/0017-azure-openai-provider.md)). |
| **Observability** | OpenTelemetry in both services ([ADR-0016](adr/0016-observability-with-opentelemetry.md)); W3C `traceparent` propagated gateway → guardrails, so one trace covers the whole request. Our own spans for both inspections and the provider call (GenAI semantic conventions); metrics for requests by outcome, findings by type, blocks by reason, inspection time and tokens by client. No signal carries message content; errors are recorded by type only. Exported to Azure Monitor (Entra ID only) in Azure, over OTLP locally, or not at all. |
| **Audit** | `AuditEvent` per request via `IAuditSink`, written as structured log in category `Gateway.Audit`: outcome, client, model, token counts, finding types/counts, block reasons, duration, trace id. No content by construction ([ADR-0004](adr/0004-no-prompt-persistence.md)). Cost per request is a follow-up once real providers and prices exist. |
| **Configuration** | 12-factor: environment variables for settings; secrets as files in `/run/secrets` (Azure: Key Vault references that Container Apps resolves with the runtime identity and mounts; compose: mounted files; local development: .NET user secrets). No secrets in the repository, in CI variables or in Terraform state ([ADR-0008](adr/0008-keyless-deploy-gitlab-oidc.md), [ADR-0014](adr/0014-azure-container-apps-deployment.md)). |

## 6. Deployment view (Azure)

Details and the reasons behind each choice: [ADR-0014](adr/0014-azure-container-apps-deployment.md), [ADR-0015](adr/0015-platform-and-app-layers.md), [ADR-0017](adr/0017-azure-openai-provider.md), [ADR-0018](adr/0018-environment-on-demand.md); setup: [infra/README.md](../infra/README.md); step by step: [runbook](runbooks/azure-from-scratch.md).

```mermaid
flowchart LR
    gl[GitLab CI<br/>main only] -->|OIDC ID token →<br/>federated credential| dep

    subgraph tf[rg-slg-tfstate]
        dep[id-slg-deploy]
        st[(Terraform state<br/>platform · apps)]
    end

    subgraph platform[rg-slg-prod-platform · long-lived]
        acr[Container Registry<br/>signed images]
        kv[Key Vault<br/>RBAC, purge protection]
        law[Log Analytics]
        appi[Application Insights<br/>Entra ID only]
        aoai[Azure OpenAI<br/>Data Zone Standard EU<br/>Entra ID only]
        rt[id-slg-runtime]
        vnet[VNet · subnet snet-apps<br/>NSG: Azure services only]
    end

    subgraph apps[rg-slg-prod-apps · only during test sessions]
        env[Container Apps environment<br/>in snet-apps]
        gw[gateway<br/>external HTTPS ingress]
        gr[guardrails<br/>internal ingress]
    end

    client[Client app] -->|HTTPS| gw
    gw -->|HTTPS, internal| gr
    gw -.->|runs in| env
    gr -.->|runs in| env
    env -.->|uses| vnet
    dep -->|plan / apply| platform
    dep -->|plan / apply / destroy| apps
    dep -->|copy signed images| acr
    dep --- st
    env -->|pull by digest, as id-slg-runtime| acr
    env -->|secret references, as id-slg-runtime<br/>via service endpoint| kv
    env -.->|logs| law
    kv -.->|audit log| law
    gw -->|redacted prompt, as id-slg-runtime<br/>via service endpoint| aoai
    gw -.->|telemetry, as id-slg-runtime| appi
    gr -.->|telemetry, as id-slg-runtime| appi
    appi -.->|stored in| law
```

- **Two layers** with their own Terraform state and resource group: the **platform** (network, registry, Key Vault, logs, Azure OpenAI) changes rarely and has no destroy job; the **apps** layer (the Container Apps environment and both apps) exists only during test sessions, because the environment costs money even without replicas, and is the only layer the pipeline tears down ([ADR-0018](adr/0018-environment-on-demand.md)). The apps find the platform by name and never read its state.
- **Pipeline:** build → scan → sign → copy the signed image (with signature and SBOM) to the registry → `terraform plan` per layer → manual `apply` of that plan. Merge requests only check the Terraform code, without Azure access.
- **Identities:** `id-slg-deploy` (pipeline) may change resources in both layers but not assign roles; `id-slg-runtime` (both apps) lives in the platform group and may only pull images, read secrets, call the model (inference only) and publish telemetry. Roles and Deny policies are set by the subscription owner through the bootstrap.
- **Network:** the subnet has no default outbound access; the NSG allows the Azure service tags the platform needs (for Azure OpenAI: `CognitiveServicesManagement`) and denies the rest of the internet. Key Vault and the Azure OpenAI account accept requests only from this subnet, through service endpoints.
- **Guardrails** has internal ingress only; requests from outside the environment get `404`.
- **Scaling:** both apps scale from 0 to 2 replicas; startup, liveness and readiness probes on `/healthz` and `/readyz`.

## 7. Quality attributes and how they are verified

| Attribute | Verification |
|---|---|
| Correctness | Unit tests per service; integration tests with Testcontainers; contract tests against the OpenAPI spec on both sides |
| Security | GitLab SAST, dependency, secret and container scanning; non-root distroless images; SBOM + signed images |
| Privacy | Tests assert that no detected value appears in logs, audit events, spans, metrics or the provider request |
| Operability | Health (`/healthz`) and readiness (`/readyz`) endpoints, used by the Container Apps probes and checked after every apply; the end-to-end trace in Grafana (locally) and Application Insights (Azure) |
