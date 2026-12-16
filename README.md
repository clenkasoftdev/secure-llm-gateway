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
.
├── compose.yaml          # both services locally, hardened like in production
├── ci/                   # pipeline scripts (security gate)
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
> Prerequisites: Docker with Compose, `openssl` and `setfacl` (package `acl`), in a Bash shell on Linux or WSL.
> The dev container deliberately has no Docker access; run these commands on the host (e.g. WSL).

```bash
# once: create a local API key; files in .secrets/gateway (git-ignored), $KEY in this shell
eval "$(bash services/gateway/tools/compose-key.sh)"

# build and start both services; the gateway listens on 127.0.0.1:8080 only
docker compose up --build -d

# a request with an e-mail address, an IBAN and a card number
curl -s http://localhost:8080/v1/chat -H "Authorization: Bearer $KEY" -H "Content-Type: application/json" -d '{
  "messages": [{"role": "user",
    "content": "Mail jane@example.com about IBAN DE89 3704 0044 0532 0130 00 and card 4111 1111 1111 1111"}]
}'
```

The Mock provider echoes what it received, so the response shows exactly what an LLM provider would have seen:

```json
"content": "Echo: Mail <EMAIL_1> about IBAN <IBAN_1> and card <CARD_NUMBER_1>"
```

The `guardrails` section of the response lists finding *types and counts* — never the values. Run `docker compose stop guardrails` and send the request again: the gateway answers `503` and nothing reaches the provider (fail closed). Without the `Authorization` header it answers `401`. `docker compose down` stops everything.

Both containers run as non-root with a read-only file system and no capabilities; guardrails sits on an internal network with no route out, and the API key reaches the gateway as a mounted file, not an environment variable ([ADR-0013](docs/adr/0013-container-images-and-supply-chain.md)).

### Without Docker

With the .NET 10 SDK and [uv](https://docs.astral.sh/uv/), for example in the [dev container](.devcontainer/):

```bash
# Terminal 1 — guardrails (internal service)
cd services/guardrails && uv sync && uv run uvicorn guardrails.api:app --port 8000

# Terminal 2 — create a local API key (stored in .NET user secrets, outside the repo; $KEY in this shell)
cd services/gateway && eval "$(tools/dev-key.sh)"

# Terminal 3 — gateway (public API), started after the key exists
cd services/gateway && dotnet run --project src/Gateway.Api      # http://localhost:8080
```

Then send the same `curl` request from terminal 2. Stopping terminal 1 shows the `503`.

## Continuous integration

Every merge request runs a pipeline that must pass before merging ([ADR-0007](docs/adr/0007-monorepo-child-pipelines.md), [ADR-0012](docs/adr/0012-ci-quality-and-security-gates.md)):

| Stage | What runs |
|---|---|
| Scan (always) | SAST (Semgrep, C# and Python), Secret Detection, **security gate**: fails on any secret and on SAST findings rated High or above |
| Guardrails (if changed) | ruff lint and format, `mypy --strict`, `pip-audit`, pytest with ≥ 90 % coverage |
| Gateway (if changed) | format check, Release build with warnings as errors, vulnerable package check, tests with ≥ 90 % line and ≥ 80 % branch coverage |
| Images (if changed) | rootless BuildKit build, container scan (Trivy) with a CycloneDX SBOM; the security gate also fails on fixable image vulnerabilities rated High or above |
| Sign (`main` only) | keyless cosign signature and signed SBOM attestation, verified in the same job |
| Release (`vX.Y.Z` tags) | verifies the signatures, then tags the images `main` built for that commit — no rebuild |

`main` is protected. Test results, coverage and lint findings appear directly in the merge request. Dependencies and image digests are pinned and kept current by Renovate, which also opens fix MRs for known vulnerabilities ([ADR-0013](docs/adr/0013-container-images-and-supply-chain.md)). To verify a released image, see [SECURITY.md](SECURITY.md#verifying-an-image).

## Roadmap

- [x] Architecture, ADRs, service contract
- [x] Gateway core API + Mock provider + tests
- [x] Guardrails service + tests
- [x] Authentication, rate limiting, budgets
- [x] GitLab CI: parent/child pipelines, coverage gates, dependency audits, SAST and secret detection with a security gate
- [x] Hardened images, `docker compose`, container scanning, SBOM (CycloneDX), keyless cosign signing, digest pins with Renovate
- [ ] Terraform for Azure Container Apps, keyless deploy via GitLab OIDC
- [ ] Observability stack (OTel collector + Grafana) added to `docker compose`
- [ ] Threat model (STRIDE) and OWASP LLM Top 10 mapping

## Security

See [SECURITY.md](SECURITY.md). This is a reference implementation; review it against your own threat model before production use.

## License

[MIT](LICENSE), except `.devcontainer/` — see [NOTICE.md](NOTICE.md).
