# Gateway (.NET 10)

Public API of the system. For every request it authenticates the caller, applies the caller's rate limit and token budget, sends all messages through guardrails in one call, calls the LLM provider with the redacted messages, inspects the output, and writes an audit event. Any guardrails problem fails closed.

## Structure

```
services/gateway/
├── Gateway.slnx
├── global.json                  # pinned SDK feature band
├── Directory.Build.props        # net10.0, nullable, warnings as errors, analyzers
├── Directory.Packages.props     # central package versions
├── testconfig.json              # coverage settings (coverlet.MTP)
├── Dockerfile                   # runtime image (chiseled, non-root)
├── src/
│   ├── Gateway.Core/            # domain: ChatService, outcomes, budgets, audit event — no framework deps
│   ├── Gateway.Infrastructure/  # guardrails client + resilience, Mock provider, API keys, budgets, audit sink
│   └── Gateway.Api/             # minimal API, authentication, rate limiting, problem details
├── tests/
│   ├── Gateway.UnitTests/       # ChatService, guardrails client, API keys, budgets, audit, Mock provider
│   └── Gateway.ApiTests/        # in-memory host: endpoints, both auth schemes, limits, budgets, audit, log privacy
└── tools/
    ├── new-api-key.cs           # generate an API key + its configuration entry
    ├── dev-key.sh               # one-step local key in user secrets
    └── compose-key.sh           # local key as files for docker compose
```

Dependencies point inward: `Api → Infrastructure → Core`. `Core` references nothing but the base library.

## Request pipeline

```
request → authenticate → rate limit → validate → resolve model → reserve budget → guardrails (input)
        → provider → commit budget → guardrails (output) → audit event → response
```

| Status | Meaning | Problem `type` |
|---|---|---|
| `200` | Completion; `guardrails` lists finding types and counts per direction | — |
| `400` | Validation failed, unknown field, or malformed JSON | RFC 9110 / validation |
| `400` | Requested `model` is not in the catalog; `available_models` in the body | `…:model-not-available` |
| `401` | Missing or invalid credentials. Identical for every reason | — |
| `422` | Blocked by guardrails policy; `direction` and `reasons` in the body | `…:blocked` |
| `422` | Refused by the LLM provider's own content policy; `direction` and `reason` in the body | `…:provider-refused` |
| `422` | `max_tokens` used up before the model produced an answer (reasoning counts against it); `max_tokens` in the body. Raise it, or leave it out for the default | `…:output-limit-reached` |
| `429` | Rate limit hit; retry after `Retry-After` seconds | `…:rate-limited` |
| `429` | Daily token budget used up; `resets_at` in the body | `…:budget-exceeded` |
| `502` | LLM provider failed (timeout, throttled, unavailable, invalid answer) | `…:provider-failed` |
| `503` | Guardrails unavailable or invalid — **fail closed** | `…:guardrails-unavailable` |

All problem types are prefixed `urn:secure-llm-gateway:problem:`.

## Authentication

One header for both schemes: `Authorization: Bearer <token>`. A policy scheme routes by token shape.

- **API keys** (`slg_<keyId>.<secret>`, [ADR-0011](../../docs/adr/0011-api-key-authentication.md)): stored only as key ID, client ID and HMAC-SHA256 hash with a server-side pepper. Create one with `tools/new-api-key.cs`.
- **Entra ID app tokens** (any other bearer token): validated against the tenant's signing keys, RS256 only. The calling app (`azp`/`appid`) becomes the client ID, and it must hold the app role `Gateway.Invoke`. Enabled only when `TenantId` and `Audience` are configured.

Every endpoint requires an authenticated client by default (fallback policy); only `/healthz` and `/readyz` are anonymous.

## Rate limits and budgets

- **Rate limit:** token bucket per client (default burst 20, then 5 per 10 s). Requests without valid credentials share a stricter bucket per IP address, which throttles key guessing.
- **Token budget:** per client per UTC day (default 200,000 tokens, overridable per client). The worst case (input estimate + `max_tokens`) is reserved before the call; actual usage is charged afterwards; nothing is charged if the request is blocked or fails before the provider answers. Blocked *output* is charged: the provider already produced it. So is an answer that ran out of `max_tokens` (`output-limit-reached`): the provider billed the tokens.

Both live in memory per replica; see [SECURITY.md](../../SECURITY.md).

## Audit

One structured log entry per `/v1/chat` request in the category `Gateway.Audit`: outcome, client, model, token counts, finding types and counts, block reasons, duration, trace ID. The event type has no field for message content ([ADR-0004](../../docs/adr/0004-no-prompt-persistence.md)); a test pins its field list.

## Build and test

```bash
cd services/gateway
dotnet build
dotnet test                                    # all test projects

# one project with coverage, as in CI (report under TestResults/)
dotnet test --project tests/Gateway.UnitTests --results-directory TestResults/Gateway.UnitTests \
  -- --coverlet --config-file "$PWD/testconfig.json"
```

Tests run on Microsoft.Testing.Platform 2 (`"test": {"runner": ...}` in `global.json`): each test project is its own executable, and options for it follow `--`. Coverage settings are in `testconfig.json`; [ADR-0012](../../docs/adr/0012-ci-quality-and-security-gates.md) explains them.

## Container image

`Dockerfile` builds a multi-stage image: SDK stage for restore and publish, runtime on `aspnet:10.0-noble-chiseled` (no shell, no package manager), numeric user `1654`, read-only root file system. Run it together with guardrails via `compose.yaml` at the repository root (see the [quick start](../../README.md#quick-start)); configuration secrets are read from files in `/run/secrets`. Image hardening, scanning and signing: [ADR-0013](../../docs/adr/0013-container-images-and-supply-chain.md).

## Run locally

```bash
# once per container (and after every rebuild): create a key in user secrets, $KEY in your shell
eval "$(tools/dev-key.sh)"

dotnet run --project src/Gateway.Api            # http://localhost:8080

curl -s localhost:8080/v1/chat -H "Authorization: Bearer $KEY" \
  -H 'Content-Type: application/json' -d '{"messages":[{"role":"user","content":"hi"}]}'
```

The guardrails service must run on `Guardrails:BaseAddress` (default `http://localhost:8000/`); otherwise requests fail closed with `503`.

## Configuration

| Key | Default | Notes |
|---|---|---|
| `Guardrails:BaseAddress` | `http://localhost:8000/` | Required; validated at startup |
| `Guardrails:MaxChars` | `16000` | Sent as policy; total characters across all messages |
| `Guardrails:AttemptTimeout` / `TotalTimeout` | `00:00:02` / `00:00:05` | Total must exceed attempt |
| `Authentication:ApiKeys:Pepper` | — | **Secret.** Base64, ≥ 32 bytes. User secrets locally, Key Vault in Azure. Required |
| `Authentication:ApiKeys:Keys` | `[]` | `KeyId`, `ClientId`, `SecretHash` per key |
| `Authentication:EntraId:TenantId` / `Audience` | empty | Both set → Entra ID tokens accepted |
| `Authentication:EntraId:RequiredRole` | `Gateway.Invoke` | App role a calling app must hold |
| `RateLimiting:Clients` / `Anonymous` | 20 / 5 per 10 s, 10 / 1 per 10 s | `TokenLimit`, `TokensPerPeriod`, `ReplenishmentPeriod` |
| `Budgets:DailyTokenLimit` | `200000` | Per client per UTC day |
| `Budgets:Clients:<clientId>` | — | Per-client override |
| `Llm:Provider` | `Mock` | `Mock` (local, tests) or `AzureOpenAI` (ADR-0017); anything else stops the app at startup |
| `Llm:Models:<alias>` | `default` → `mock-echo` | Public model names clients may send, each mapped to a provider-side model or deployment. `default` is required and used when a request names no model (ADR-0017) |
| `Llm:AzureOpenAI:Endpoint` | — | Required for `AzureOpenAI`; the account endpoint, `https` only. `openai/v1/` is appended |
| `Llm:AzureOpenAI:ManagedIdentityClientId` | `AZURE_CLIENT_ID` | Client ID of the user-assigned managed identity; no API key is ever used |
| `Llm:AzureOpenAI:TokenScope` | `https://cognitiveservices.azure.com/.default` | Entra ID scope for the token; `https://ai.azure.com/.default` is also accepted |
| `Llm:AzureOpenAI:ReasoningEffort` | `low` | Sent as `reasoning_effort`; empty sends none |
| `Llm:AzureOpenAI:AttemptTimeout` / `TotalTimeout` | `00:01:00` / `00:02:00` | Per attempt and per call including retries; total must exceed attempt |
| `Llm:AzureOpenAI:MaxRetries` | `2` | 1–5, on 429 (honouring `Retry-After`), 5xx and timeouts. A retried call can be billed again |

Invalid values stop the app at startup. Environment variables use `__` as separator, e.g. `Budgets__DailyTokenLimit=50000`.
