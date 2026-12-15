# secure-llm-gateway

A small, production-grade gateway that sits between business applications and LLM providers and enforces **security, privacy and cost controls** before any prompt leaves the organisation.

> **Why this exists:** teams adopting LLMs typically call provider APIs directly from each app. That scatters API keys, leaks PII into third-party logs, and makes cost and abuse invisible. This gateway centralises those concerns behind one API, with guardrails that **fail closed**.

[![pipeline](https://gitlab.com/clenkasoft/secure-llm-gateway/badges/main/pipeline.svg)](https://gitlab.com/clenkasoft/secure-llm-gateway/-/pipelines)

---

## Features

| Capability | Where |
|---|---|
| Single `POST /v1/chat` API, provider-agnostic (Azure OpenAI, Anthropic, **Mock**) | Gateway (.NET) |
| Client authentication: API keys (HMAC-hashed at rest) or Entra ID JWT | Gateway |
| Per-client rate limiting and token / cost budgets | Gateway |
| PII detection & redaction (e-mail, IBAN with mod-97, card numbers with Luhn, phone) | Guardrails (Python) |
| Prompt-injection heuristics, input/output size limits | Guardrails |
| Audit trail with **metadata only** — prompts and completions are never persisted | Gateway |
| OpenTelemetry traces & metrics across both services | Both |

## Architecture

```mermaid
flowchart LR
    app[Business app] -->|HTTPS + API key / JWT| gw

    subgraph boundary[Trust boundary]
        gw[Gateway<br/>.NET 10]
        gr[Guardrails<br/>Python 3.13]
        gw -->|inspect input / output<br/>internal only| gr
    end

    gw -->|redacted prompt| llm[(LLM provider<br/>Azure OpenAI / Anthropic / Mock)]
    gw -.->|traces, metrics, audit events| otel[(OpenTelemetry<br/>collector)]
    gr -.-> otel
```


Details: [docs/architecture.md](docs/architecture.md) · Decisions: [docs/adr/](docs/adr/)

## Repository layout

```
├── contracts/            # OpenAPI contracts — the source of truth between services
├── docs/
│   ├── architecture.md   # context, containers, request flow, deployment view
│   └── adr/              # architecture decision records
├── services/
│   ├── gateway/          # .NET 10 public API
│   └── guardrails/       # Python 3.13 internal inspection service
├── .devcontainer/        # hardened dev container: .NET 10, Python 3.13, Claude Code, egress firewall
└── infra/                # Terraform (Azure Container Apps) — added in a later step
```


## Quick start

> Runs fully offline with the **Mock** provider — no LLM provider account or provider keys required.

## Quick start

> Runs fully offline with the **Mock** provider. No API keys required.
> Prerequisites: .NET 10 SDK and [uv](https://docs.astral.sh/uv/), or simply the [dev container](.devcontainer/).
> A one-command `docker compose` setup follows in a later milestone.

```

# Terminal 1 — guardrails (internal service)
cd services/guardrails && uv sync && uv run uvicorn guardrails.api:app --port 8000

# Terminal 2 — create a local API key (stored in .NET user secrets, outside the repo; $KEY in this shell)
cd services/gateway && eval "$(tools/dev-key.sh)"

# Terminal 3 — gateway (public API), started after the key exists
cd services/gateway && dotnet run --project src/Gateway.Api      # http://localhost:8080

# Terminal 2 — a request with an e-mail address, an IBAN and a card number
curl -s http://localhost:8080/v1/chat -H "Authorization: Bearer $KEY" -H "Content-Type: application/json" -d '{
  "messages": [{"role": "user",
    "content": "Mail jane@example.com about IBAN DE89 3704 0044 0532 0130 00 and card 4111 1111 1111 1111"}]
}'
```

The Mock provider echoes what it received, so the response shows exactly what an LLM provider would have seen:

​```json
"content": "Echo: Mail <EMAIL_1> about IBAN <IBAN_1> and card <CARD_NUMBER_1>"
​```


The `guardrails` section of the response lists finding *types and counts* — never the values. Stop terminal 1 and send the request again: the gateway answers `503` and nothing reaches the provider (fail closed).

### With Docker (recommended)

Runs in WSL or any Linux/macOS shell with Docker Compose:

```bash
eval "$(bash services/gateway/tools/compose-key.sh)"   # local API key → .secrets/ (git-ignored), $KEY in your shell
docker compose up --build -d

curl -s http://localhost:8080/v1/chat -H "Authorization: Bearer $KEY" -H "Content-Type: application/json" -d '{
  "messages": [{"role": "user",
    "content": "Mail jane@example.com about IBAN DE89 3704 0044 0532 0130 00 and card 4111 1111 1111 1111"}]
}'
```

`docker compose stop guardrails` and the same request returns `503`: nothing reaches the provider (fail closed).

## Continuous integration

Every merge request runs a pipeline that must pass before merging ([ADR-0007](docs/adr/0007-monorepo-child-pipelines.md), [ADR-0012](docs/adr/0012-ci-quality-and-security-gates.md)):

| Stage | What runs |
|---|---|
| Scan (always) | SAST (Semgrep, C# and Python), Secret Detection, **security gate**: fails on any secret and on SAST findings rated High or above |
| Guardrails (if changed) | ruff lint and format, `mypy --strict`, `pip-audit`, pytest with ≥ 90 % coverage |
| Gateway (if changed) | format check, Release build with warnings as errors, vulnerable package check, tests with ≥ 90 % line and ≥ 80 % branch coverage |

`main` is protected, and a weekly scheduled pipeline re-runs the dependency audits. Test results, coverage and lint findings appear directly in the merge request.

## Roadmap

- [x] Architecture, ADRs, service contract
- [x] Gateway core API + Mock provider + tests
- [x] Guardrails service + tests
- [x] Authentication, rate limiting, budgets
- [x] GitLab CI: parent/child pipelines, SAST, dependency, secret & container scanning
- [ ] Hardened images, SBOM (CycloneDX), cosign signing
- [ ] Terraform for Azure Container Apps, keyless deploy via GitLab OIDC
- [ ] Observability stack (OTel collector + Grafana) in `docker compose`
- [ ] Threat model (STRIDE) and OWASP LLM Top 10 mapping

## Security

See [SECURITY.md](SECURITY.md). This is a reference implementation; review it against your own threat model before production use.

## License

[MIT](LICENSE), except `.devcontainer/` — see [NOTICE.md](NOTICE.md).
