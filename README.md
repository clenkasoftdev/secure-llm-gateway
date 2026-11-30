# secure-llm-gateway

A small, production-grade gateway that sits between business applications and LLM providers and enforces **security, privacy and cost controls** before any prompt leaves the organisation.

> **Why this exists:** teams adopting LLMs typically call provider APIs directly from each app. That scatters API keys, leaks PII into third-party logs, and makes cost and abuse invisible. This gateway centralises those concerns behind one API, with guardrails that **fail closed**.

[![pipeline](https://gitlab.com/clenkasoft/secure-llm-gateway/badges/main/pipeline.svg)](https://gitlab.com/clenkasoft/secure-llm-gateway/-/pipelines)
[![coverage](https://gitlab.com/clenkasoft/secure-llm-gateway/badges/main/coverage.svg)](https://gitlab.com/clenkasoft/secure-llm-gateway/-/graphs/main/charts)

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
.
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

> Runs fully offline with the **Mock** provider — no API keys required.

```bash
docker compose up --build
curl -s http://localhost:8080/v1/chat \
  -H "Authorization: Bearer demo-key" \
  -H "Content-Type: application/json" \
  -d '{"messages":[{"role":"user","content":"Mail jane@example.com about IBAN DE89370400440532013000"}]}'
```

The provider receives `Mail <EMAIL_1> about IBAN <IBAN_1>`; the response includes a `guardrails` section listing finding *types and counts* — never the values.

## Roadmap

- [x] Architecture, ADRs, service contract
- [ ] Gateway core API + Mock provider + tests
- [ ] Guardrails service + tests
- [ ] Authentication, rate limiting, budgets
- [ ] GitLab CI: parent/child pipelines, SAST, dependency, secret & container scanning
- [ ] Hardened images, SBOM (CycloneDX), cosign signing
- [ ] Terraform for Azure Container Apps, keyless deploy via GitLab OIDC
- [ ] Observability stack (OTel collector + Grafana) in `docker compose`
- [ ] Threat model (STRIDE) and OWASP LLM Top 10 mapping

## Security

See [SECURITY.md](SECURITY.md). This is a reference implementation; review it against your own threat model before production use.

## License

[MIT](LICENSE), except `.devcontainer/` — see [NOTICE.md](NOTICE.md).
