# Architecture Decision Records

Format: lightweight [MADR](https://adr.github.io/madr/). One decision per file, numbered, immutable once accepted — a changed decision gets a new ADR that supersedes the old one.

| # | Decision | Status |
|---|---|---|
| [0001](0001-record-architecture-decisions.md) | Record architecture decisions | Accepted |
| [0002](0002-polyglot-gateway-and-guardrails.md) | .NET gateway + Python guardrails service | Accepted |
| [0003](0003-http-openapi-contract.md) | HTTP/JSON with an OpenAPI contract between services | Accepted |
| [0004](0004-no-prompt-persistence.md) | Never persist prompts or completions | Accepted |
| [0005](0005-guardrails-fail-closed.md) | Guardrails fail closed | Accepted |
| [0006](0006-mock-provider-default.md) | Mock provider as the default | Accepted |
| [0007](0007-monorepo-child-pipelines.md) | Monorepo with per-service child pipelines | Accepted |
| [0008](0008-keyless-deploy-gitlab-oidc.md) | Keyless deployment via GitLab OIDC | Accepted |
| [0009](0009-deterministic-pii-detectors-first.md) | Deterministic PII detectors first | Accepted |
| [0011](0011-api-key-authentication.md) | API keys as prefixed random tokens, stored as peppered HMAC | Accepted |
| [0012](0012-ci-quality-and-security-gates.md) | CI quality and security gates on the GitLab Free tier | Accepted |
| [0013](0013-container-images-and-supply-chain.md) | Container images and supply chain | Accepted |
| [0014](0014-azure-container-apps-deployment.md) | Deployment to Azure Container Apps | Accepted, partly superseded by 0015 |
| [0015](0015-platform-and-app-layers.md) | Platform and app layers | Accepted, partly superseded by 0018 |
| [0016](0016-observability-with-opentelemetry.md) | Observability with OpenTelemetry | Accepted |
| [0017](0017-azure-openai-provider.md) | Azure OpenAI as the first real provider | Accepted |
| [0018](0018-environment-on-demand.md) | Container Apps environment on demand | Accepted |

New ADRs: copy [`template.md`](template.md).
