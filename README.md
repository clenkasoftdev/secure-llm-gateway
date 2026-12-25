# secure-llm-gateway

A small gateway, built to production standards, that sits between business applications and LLM providers and enforces **security, privacy and cost controls** before any prompt leaves the organisation.

> **Why this exists:** teams adopting LLMs typically call provider APIs directly from each app. That scatters API keys, leaks PII into third-party logs, and makes cost and abuse invisible. This gateway centralises those concerns behind one API, with guardrails that **fail closed**.

**Status:** v1.1, a reference implementation maintained by one person. The gateway, guardrails, CI, signed images and the Azure deployment are complete and tested. In Azure the gateway calls **Azure OpenAI** (EU data zone, managed identity, no key); locally it uses the **Mock** provider, so it runs without any LLM account. Its threats and remaining risks are documented in the [threat model](docs/threat-model.md).

This project lives on [GitLab](https://gitlab.com/clenkasoft/secure-llm-gateway); [GitHub](https://github.com/clenkasoftdev/secure-llm-gateway) has a read-only mirror. Issues and merge requests go to GitLab: see [CONTRIBUTING.md](CONTRIBUTING.md).

---

## Features

| Capability | Where |
|---|---|
| Single `POST /v1/chat` API behind a provider interface: **Azure OpenAI** in Azure (EU data zone, managed identity), **Mock** locally; Claude in Microsoft Foundry planned | Gateway (.NET) |
| Client authentication: API keys (HMAC-hashed at rest) or Entra ID JWT | Gateway |
| Per-client rate limiting and token / cost budgets | Gateway |
| PII detection & redaction (e-mail, IBAN with mod-97, card numbers with Luhn, phone) | Guardrails (Python) |
| Prompt-injection heuristics, input/output size limits | Guardrails |
| Audit trail with **metadata only** — prompts and completions are never persisted | Gateway |
| Deployment to Azure Container Apps with Terraform, keyless from the pipeline (GitLab OIDC) | `infra/` |
| OpenTelemetry traces, metrics and logs across both services, without message content; Grafana locally, Application Insights in Azure | Both |

## Architecture

```mermaid
flowchart LR
    app[Business app] -->|HTTPS + API key / JWT| gw

    subgraph boundary[Trust boundary]
        gw[Gateway<br/>.NET 10]
        gr[Guardrails<br/>Python 3.13]
        gw -->|inspect input / output<br/>internal only| gr
    end

    gw -->|redacted prompt| llm[(Azure OpenAI in Azure<br/>Mock locally)]
    gw -.->|traces, metrics, logs<br/>no content| otel[(Grafana locally ·<br/>Application Insights in Azure)]
    gr -.-> otel
```

Details: [docs/architecture.md](docs/architecture.md) · Decisions: [docs/adr/](docs/adr/)

## Repository layout

```
.
├── compose.yaml          # both services locally, hardened like in production
├── ci/                   # pipeline scripts (security gate, Azure registry login)
├── contracts/            # OpenAPI contracts — the source of truth between services
├── docs/
│   ├── architecture.md   # context, containers, request flow, deployment view
│   ├── threat-model.md   # STRIDE threat model, residual risks
│   ├── owasp-llm-top-10.md  # OWASP Top 10 for LLM Applications 2026 mapping
│   ├── adr/              # architecture decision records
│   └── runbooks/         # step-by-step operations: Azure from scratch, release, GitHub mirror
├── services/
│   ├── gateway/          # .NET 10 public API
│   └── guardrails/       # Python 3.13 internal inspection service
├── .devcontainer/        # hardened dev container: .NET 10, Python 3.13, Claude Code, egress firewall
└── infra/                # Terraform in two layers (platform, apps), bootstrap, operator tools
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

### Observability

Both services emit OpenTelemetry traces, metrics and logs. Nothing is exported unless a destination is configured; `compose.observability.yaml` adds one, [grafana/otel-lgtm](https://github.com/grafana/docker-otel-lgtm) (a development backend in one container):

```bash
docker compose -f compose.yaml -f compose.observability.yaml up --build -d
```

Grafana opens on http://127.0.0.1:3000 with the dashboard *secure-llm-gateway*: requests by outcome, findings by type, blocks by reason, latency, tokens by client, recent traces and logs. Selecting a trace ID shows one request across both services. No signal contains message content: spans, metrics and logs carry types, counts, decisions and IDs, and the tests check that for every span and metric ([ADR-0016](docs/adr/0016-observability-with-opentelemetry.md)).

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

## Deployment (Azure)

Both services run as Azure Container Apps in West Europe, deployed by the pipeline from `main` ([ADR-0014](docs/adr/0014-azure-container-apps-deployment.md), [ADR-0015](docs/adr/0015-platform-and-app-layers.md); setup in [infra/README.md](infra/README.md), step by step in the [runbook](docs/runbooks/azure-from-scratch.md)):

- **No stored Azure credential.** Each job exchanges its short-lived GitLab ID token for an Entra ID token of a managed identity that trusts only `main` of this project. The pipeline cannot assign roles; Azure Policy denies the settings it could otherwise weaken.
- **What runs is what was tested.** Only images signed on `main` are copied to the Azure registry, with their signature and SBOM, and Terraform deploys them by digest. `apply` is a manual step after reading the plan.
- **The gateway is the only public endpoint** (HTTPS only). Guardrails has internal ingress; the subnet's outbound traffic is limited to the Azure services the platform needs.
- **The model is reached without a key.** Azure OpenAI (Data Zone Standard, EU) accepts only Entra ID tokens, enforced by Azure Policy, and only from the apps' subnet; the gateway calls it with its managed identity ([ADR-0017](docs/adr/0017-azure-openai-provider.md)).
- **Secrets stay out of code, CI and Terraform state.** The pepper and API key hashes are written straight to Key Vault (RBAC, purge protection, reachable only from the apps' subnet, every access logged) and reach the gateway as mounted files.
- **Two layers, rebuildable from zero.** A long-lived platform (network, registry, Key Vault, logs, Azure OpenAI) and an on-demand layer (Container Apps environment and both apps), each with its own Terraform state and resource group. The environment exists only during test sessions, because it costs money even with no replica running ([ADR-0018](docs/adr/0018-environment-on-demand.md)); each start gets a new URL. The whole deployment has been rebuilt from the bootstrap by following the runbook.

The Azure deployment runs only during test sessions, under a URL that is new each time, so none is listed here. `/healthz` answers without a key, `/v1/chat` needs one and no keys are issued publicly: to try the API, run it locally as above.

## Continuous integration

Every merge request runs a pipeline that must pass before merging ([ADR-0007](docs/adr/0007-monorepo-child-pipelines.md), [ADR-0012](docs/adr/0012-ci-quality-and-security-gates.md)):

| Stage | What runs |
|---|---|
| Scan (always) | SAST (Semgrep, C# and Python), Secret Detection, IaC scanning (KICS: Terraform, Dockerfiles, compose), **security gate**: fails on any secret and on SAST or IaC findings rated High or above |
| Guardrails (if changed) | ruff lint and format, `mypy --strict`, `pip-audit`, pytest with ≥ 90 % coverage |
| Gateway (if changed) | format check, Release build with warnings as errors, vulnerable package check, tests with ≥ 90 % line and ≥ 80 % branch coverage |
| Images (if changed) | rootless BuildKit build, container scan (Trivy) with a CycloneDX SBOM; the security gate also fails on fixable image vulnerabilities rated High or above |
| Sign (`main` only) | keyless cosign signature and signed SBOM attestation, verified in the same job |
| Publish (`main` only) | verifies the signature, copies image, signature and SBOM to the Azure registry by digest, verifies again there |
| Infra | `terraform fmt`/`validate` of both layers in MRs that touch `infra/` (no Azure access); on `main` a plan per layer against its real state, then a **manual** apply of exactly that plan, followed by an empty-plan check (and for the apps a health check of the public endpoint); a manual, confirmed tear-down of the apps |
| Release (`vX.Y.Z` tags) | verifies the signatures, then tags the images `main` built for that commit — no rebuild |

`main` is protected. Test results, coverage and lint findings appear directly in the merge request. Dependencies and image digests are pinned and kept current by Renovate, which also opens fix MRs for known vulnerabilities ([ADR-0013](docs/adr/0013-container-images-and-supply-chain.md)). To verify a released image, see [SECURITY.md](SECURITY.md#verifying-an-image).

## Roadmap

- [x] Architecture, ADRs, service contract
- [x] Gateway core API + Mock provider + tests
- [x] Guardrails service + tests
- [x] Authentication, rate limiting, budgets
- [x] GitLab CI: parent/child pipelines, coverage gates, dependency audits, SAST and secret detection with a security gate
- [x] Hardened images, `docker compose`, container scanning, SBOM (CycloneDX), keyless cosign signing, digest pins with Renovate
- [x] Terraform for Azure Container Apps, keyless deploy via GitLab OIDC, IaC scanning
- [x] Separate platform and app layers in Azure, with a tear-down job for the apps; runbook from zero
- [x] OpenTelemetry in both services, without content; Grafana locally, Application Insights (Entra ID only) in Azure
- [x] Threat model (STRIDE) and OWASP Top 10 for LLM Applications 2026 mapping
- [x] Azure OpenAI as the first real provider: EU data zone, managed identity, model catalog, provider refusals and output limit as their own outcomes
- [x] The Container Apps environment only during test sessions, to avoid its idle cost

Next, taken from the [residual risks](docs/threat-model.md#7-residual-risks-ranked):

- [ ] Claude in Microsoft Foundry as second provider, with routing by data residency per client
- [ ] Named-entity detection for names and addresses, behind the same detector interface
- [ ] Service-to-service authentication between gateway and guardrails
- [ ] Rate limits and budgets in a shared store, so they hold across replicas

## Security

| Document | What it answers |
|---|---|
| [SECURITY.md](SECURITY.md) | How to report a vulnerability, the security design in short, how to verify an image, known limitations |
| [Threat model](docs/threat-model.md) | What can go wrong (STRIDE per element), what prevents it, with evidence, and what risk remains |
| [OWASP LLM Top 10 mapping](docs/owasp-llm-top-10.md) | How each of the ten LLM-specific risks applies to the gateway |
| [ADRs](docs/adr/) | Why each design decision was made, and what was rejected |

This is a reference implementation; review it against your own threat model before production use.

## License

[MIT](LICENSE), except `.devcontainer/` — see [NOTICE.md](NOTICE.md).
