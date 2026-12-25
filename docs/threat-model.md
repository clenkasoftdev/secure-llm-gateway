# Threat model

- **Method:** STRIDE per element on a data flow diagram, a short privacy review borrowed from LINDDUN, and a separate mapping against the OWASP Top 10 for LLM Applications. See [Methods](#methods) below.
- **System version:** v1.1.0 (December 2026), with Azure OpenAI as the provider in Azure ([ADR-0017](adr/0017-azure-openai-provider.md)), and run locally with `docker compose` and the Mock provider.
- **Review:** with every ADR that changes a component, a data flow or a trust boundary, and at least once per release. Last review: 2026-12-25.

Every mitigation below points to its **evidence**: the ADR that decided it, and the code, configuration or test that shows it exists. A mitigation without evidence is marked as such.

## Methods

**STRIDE** is a threat classification from Microsoft. Each letter names a way an attacker violates one security property:

| Letter | Threat | Property violated | Example here |
|---|---|---|---|
| S | Spoofing | Authenticity | Calling the API with a stolen key |
| T | Tampering | Integrity | Altering an image before it is deployed |
| R | Repudiation | Non-repudiation | A client denying it sent a request |
| I | Information disclosure | Confidentiality | Personal data reaching the provider |
| D | Denial of service | Availability | Flooding the gateway |
| E | Elevation of privilege | Authorization | A pipeline granting itself more rights |

*STRIDE per element* means drawing the system as a data flow diagram and asking, for every process, data store, data flow and trust boundary, which of the six apply. It is systematic and easy to review, which is why it is used here. More: [Microsoft Threat Modeling Tool: STRIDE categories](https://learn.microsoft.com/en-us/azure/security/develop/threat-modeling-tool-threats), [OWASP Threat Modeling Cheat Sheet](https://cheatsheetseries.owasp.org/cheatsheets/Threat_Modeling_Cheat_Sheet.html).

**LINDDUN** is the privacy counterpart to STRIDE, from KU Leuven. Its categories are Linking, Identifying, Non-repudiation, Detecting, Data disclosure, Unawareness and unintervenability, and Non-compliance. STRIDE asks how an attacker harms the system; LINDDUN asks how the system, even working as intended, harms the people whose data passes through it. Because the gateway's purpose is to keep personal data away from providers, section 6 applies its questions briefly rather than in full. More: [linddun.org](https://linddun.org/).

**OWASP Top 10 for LLM Applications** is the OWASP GenAI Security Project's list of the most critical risks specific to applications built on large language models, such as prompt injection, sensitive information disclosure and excessive agency. STRIDE was designed for classic software and does not name these risks: prompt injection, for example, is spread across tampering and elevation of privilege. The [mapping against the 2026 edition](owasp-llm-top-10.md) checks that nothing LLM-specific was missed, and gives reviewers the reference they usually ask for. It refers back to the threat IDs here. More: [genai.owasp.org/llm-top-10](https://genai.owasp.org/llm-top-10/).

## 1. System and scope

secure-llm-gateway sits between business applications and LLM providers: it authenticates clients, limits their rate and token budget, sends every prompt and every completion through the guardrails service for PII redaction and injection detection, and writes a metadata-only audit trail. Architecture: [architecture.md](architecture.md).

**In scope**

- At runtime, as deployed in Azure: the client's connection, the gateway, guardrails, the call to Azure OpenAI and its account configuration (authentication, network rules, deployment), Key Vault, the container registry, Log Analytics and Application Insights.
- The local stack (`compose.yaml`, `compose.observability.yaml`) where it differs.
- The delivery chain: GitLab CI, dependencies and base images, signing, publishing, Terraform with OIDC, Renovate.

**Out of scope**

- The Azure platform itself and GitLab.com's infrastructure (shared responsibility; we rely on their controls).
- The internals of the LLM provider: what Azure OpenAI does with redacted prompts is governed by Microsoft's terms, not by this system; the part those terms leave open is an accepted risk (T-PR-07).
- The business applications calling the gateway, and what they do with completions.
- Developer workstations (WSL, dev container). They are hardened separately; this model assumes a developer's machine is not compromised. A compromised workstation is equivalent to attacker X6 (section 3).
- Further providers: Claude in Microsoft Foundry is planned for v1.2 and gets its threats with its ADR.

## 2. Assets

| ID | Asset | Why it matters |
|---|---|---|
| A1 | Prompts and completions in transit, and the personal data in them | The core promise: nothing sensitive leaves unredacted, nothing is kept |
| A2 | API keys, their pepper and hashes | Whoever holds a valid key can spend its budget and send data through the gateway |
| A3 | Token budgets | Directly money: Azure OpenAI bills per token |
| A4 | Audit trail | Accountability: who sent what kind of request, with which outcome |
| A5 | Signing identity and published images | What runs must be what was built and tested on `main` |
| A6 | Deploy identity (`id-slg-deploy`) and Terraform state | Control over the whole Azure deployment |
| A7 | Runtime identity (`id-slg-runtime`) | Reads the secrets, pulls images, calls Azure OpenAI, writes telemetry |
| A8 | Availability of the gateway and of guardrails | Applications depend on it; fail closed means guardrails down = gateway down |
| A9 | Telemetry | Needed to detect and investigate incidents; must itself not leak A1 |

## 3. Attackers

| ID | Attacker | Capabilities assumed |
|---|---|---|
| X1 | Anonymous internet user | Can reach the gateway's public HTTPS endpoint; no key |
| X2 | Legitimate client misbehaving | Holds a valid key; sends what it likes, including injection attempts and large requests |
| X3 | Holder of a stolen key | Same as X2, but not the key's owner |
| X4 | Malicious content in a completion | Whatever the provider returns: injected instructions, personal data from elsewhere, oversized output |
| X5 | Supply chain | A compromised dependency, base image, CI image or GitHub Action–like component |
| X6 | Someone who can merge into `main` | Can change code, pipeline and infrastructure definitions; today one person |
| X7 | Someone with read access to telemetry or logs | Sees what the observability backends hold |

## 4. Data flow diagram and trust boundaries

```mermaid
flowchart LR
    subgraph internet[Internet]
        client([Client app<br/>X1 X2 X3])
    end

    subgraph env[Azure Container Apps environment]
        gw[Gateway<br/>.NET]
        subgraph internal[Internal ingress only]
            gr[Guardrails<br/>Python]
        end
    end

    subgraph external[Azure OpenAI · EU data zone]
        provider([Model deployment<br/>X4])
    end

    subgraph azure[Azure services, reached with managed identity]
        kv[(Key Vault<br/>pepper, key hashes)]
        appi[(Application Insights<br/>Log Analytics)]
        acr[(Container Registry<br/>signed images)]
    end

    subgraph gitlab[GitLab CI, main only]
        ci[Pipeline<br/>build, scan, sign, deploy]
    end

    deps([Dependencies, base images<br/>X5])

    client -->|"1 HTTPS, key or JWT · TB1"| gw
    gw -->|"2 segments · TB2"| gr
    gr -->|"3 redacted segments, findings · TB2"| gw
    gw -->|"4 redacted prompt, Entra ID token · TB3"| provider
    provider -->|"5 completion · TB3"| gw
    gw -->|"6 completion, redacted · TB1"| client
    kv -.->|"7 secrets as files · TB4"| gw
    gw -.->|"8 telemetry, audit · TB6"| appi
    gr -.->|"8 telemetry · TB6"| appi
    acr -.->|"9 images by digest · TB4"| gw
    acr -.->|"9 images by digest · TB4"| gr
    deps -->|10| ci
    ci -->|"11 OIDC: plan, apply · TB5"| env
    ci -->|"11 signed images · TB5"| acr
```

Each zone is a trust domain. Every arrow that crosses from one zone into another is labelled with the trust boundary it crosses.

| Boundary | Between | Enforced by |
|---|---|---|
| TB1 | Internet and the gateway | Container Apps ingress (HTTPS only), gateway authentication and rate limits |
| TB2 | Gateway and guardrails | Guardrails' internal ingress; locally an internal Docker network without a route out |
| TB3 | Gateway and Azure OpenAI | Everything sent is redacted first; Entra ID token of the runtime identity (no key exists); the account admits only the apps' subnet (service endpoint), the NSG only the service tag |
| TB4 | Apps and Azure services (Key Vault, registry, Application Insights) | Managed identity with RBAC roles; Key Vault firewall; network security group |
| TB5 | CI and Azure | OIDC workload identity federation, trusted only for `main` of this project |
| TB6 | Services and telemetry backends | Content-free signals; Entra ID ingestion |

## 5. Threats

Status: **M** mitigated, **P** partly mitigated (residual risk in section 7), **A** accepted.

### 5.1 Client → gateway (flows 1, 6; TB1)

| ID | STRIDE | Threat | Mitigation | Evidence | Status |
|---|---|---|---|---|---|
| T-GW-01 | S | X1 calls the API without credentials | Fallback policy: every endpoint requires an authenticated client unless explicitly anonymous; API keys or Entra ID JWT with app role `Gateway.Invoke` | [ADR-0011](adr/0011-api-key-authentication.md), `AuthenticationSetup.cs`, `AuthenticationTests.cs`, `EntraIdAuthenticationTests.cs` | M |
| T-GW-02 | S | X1 guesses or brute-forces API keys | 256-bit random secrets; unauthenticated requests share a strict per-IP token bucket (429); constant-time comparison so timing does not reveal valid key IDs | [ADR-0011](adr/0011-api-key-authentication.md), `ApiKeyValidator.cs` (`FixedTimeEquals`), `RateLimitingSetup.cs`, `RateLimitingTests.cs` | M |
| T-GW-03 | S | X3 uses a stolen key | A key is a bearer credential. It can be replaced (`azure-key.sh`), rotating the pepper invalidates all keys; per-client rate limit and budget bound the damage; the audit trail shows the client's use | [ADR-0011](adr/0011-api-key-authentication.md), `infra/tools/azure-key.sh`, `BudgetTests.cs`, `AuditTests.cs` | P |
| T-GW-04 | S | X1 spoofs `X-Forwarded-For` to dodge per-IP limits or pose as another address | Forwarded headers trusted only from the apps' subnet, one hop only | [ADR-0014](adr/0014-azure-container-apps-deployment.md), `ForwardedHeadersSetup.cs`, `ForwardedHeadersTests.cs` | M |
| T-GW-05 | T, I | Network attacker reads or alters traffic between client and gateway | HTTPS only; plain HTTP is redirected, insecure connections disabled on the ingress | `infra/apps/apps.tf` (`allow_insecure_connections = false`), runbook A8 (`301`) | M |
| T-GW-06 | D | X1 floods the endpoint | Per-IP token bucket for unauthenticated requests; replicas limited to 2 so cost is bounded; Container Apps platform protection | `RateLimitingSetup.cs`, `infra/apps/apps.tf` (`max_replicas`) | P |
| T-GW-07 | D | X2 sends oversized or numerous requests to exhaust budget or CPU | Request limits before any expensive work (50 messages, 200,000 characters, `max_tokens` ≤ 4,096); per-client rate limit; daily token budget reserved before the provider call | `ChatRequestValidator.cs`, `RateLimitingTests.cs`, `BudgetTests.cs` | M |
| T-GW-08 | R | A client denies having sent a request | One audit event per request: client ID, outcome, model, token counts, finding types, block reasons, trace ID; requests without a valid key cannot be attributed | [ADR-0004](adr/0004-no-prompt-persistence.md), `AuditTests.cs` | M |
| T-GW-09 | I | Error responses reveal internals | Problem details without stack traces; provider failures reported by exception type only | `ChatEndpoints.cs`, `ProviderFailureTests.cs` | M |
| T-GW-10 | E | X2 calls with another client's identity or a higher limit | The client ID comes from the validated key or token, never from the request body; limits are keyed by that ID | `ApiKeyAuthenticationHandler.cs`, `RateLimitingTests.cs` | M |

### 5.2 Gateway process

| ID | STRIDE | Threat | Mitigation | Evidence | Status |
|---|---|---|---|---|---|
| T-GW-11 | T | X2 injects instructions to manipulate the model (prompt injection) | Guardrails heuristics block known patterns (422); the gateway grants model output no extra trust; downstream systems must not either | [ADR-0009](adr/0009-deterministic-pii-detectors-first.md), `test_injection.py` | P |
| T-GW-12 | I | Personal data in the prompt reaches the provider | Every request is inspected before the provider call; detected values replaced by typed placeholders; one call for all messages so numbering is consistent | [ADR-0009](adr/0009-deterministic-pii-detectors-first.md), `test_redaction.py`, `ChatEndpointTests.cs` | P |
| T-GW-13 | D, I | Guardrails unavailable: the gateway would forward unredacted text | Fail closed: no inspection, no provider call; 503; short timeouts, one retry, circuit breaker | [ADR-0005](adr/0005-guardrails-fail-closed.md), `ChatEndpointTests.cs` (`Unavailable_guardrails_return_503`) | M |
| T-GW-14 | T | Guardrails answers with a mismatched result (fewer segments, wrong shape) | Segment count verified; any mismatch is a failure and fails closed | [architecture.md](architecture.md) §4, `ChatService.cs`, `ChatServiceTests.cs` (`Segment_count_mismatch_fails_closed`) | M |
| T-GW-15 | I | Secrets leak through configuration or environment | Pepper and key hashes mounted as files from Key Vault, never environment variables, CI variables or Terraform state | [ADR-0014](adr/0014-azure-container-apps-deployment.md), `MountedSecrets.cs`, `MountedSecretsTests.cs` | M |
| T-GW-16 | E | A compromised gateway process escalates on the host | Chiseled image without shell or package manager, numeric non-root user; under compose also read-only root file system and no capabilities | [ADR-0013](adr/0013-container-images-and-supply-chain.md), `services/gateway/Dockerfile`, `compose.yaml` | P |

### 5.3 Gateway ↔ guardrails (flows 2, 3; TB2)

| ID | STRIDE | Threat | Mitigation | Evidence | Status |
|---|---|---|---|---|---|
| T-GR-01 | S | Someone other than the gateway calls guardrails | Internal ingress only (404 from outside); locally an internal network. Guardrails has **no authentication of its own**: any app inside the environment could call it | [ADR-0002](adr/0002-polyglot-gateway-and-guardrails.md), `infra/apps/apps.tf`, runbook A8 (`404`) | P |
| T-GR-02 | T, I | Traffic between the services is read or altered | HTTPS through the environment's internal ingress in Azure; locally HTTP on an isolated network | `infra/apps/apps.tf` (`Guardrails__BaseAddress`), `compose.yaml` | M |
| T-GR-03 | D | Oversized input exhausts guardrails | 2 MiB body limit (413); a character limit per request blocks with `MAX_CHARS_EXCEEDED`; inspection runs in the thread pool so probes keep answering | `services/guardrails/src/guardrails/api.py`, `service.py`, `test_api.py` | M |
| T-GR-04 | D | Regular expressions with catastrophic backtracking | Detectors use simple patterns plus checksums (mod-97, Luhn); input size is bounded (T-GR-03); every detector and the injection check has a test that must finish adversarial input within one second | [ADR-0009](adr/0009-deterministic-pii-detectors-first.md), `tests/detectors/test_*.py` and `test_injection.py` (`test_runs_in_linear_time_on_adversarial_input`) | M |
| T-GR-05 | I | A detector error reveals the inspected text | Exceptions caught in the endpoint; 500 without detail; span and log carry the exception type only | [ADR-0016](adr/0016-observability-with-opentelemetry.md), `test_telemetry.py` (`test_a_failing_inspection_records_the_error_type_only`) | M |
| T-GR-06 | E | A compromised guardrails process reaches the internet | No outbound route locally; in Azure outbound limited by the NSG to Azure service tags | `compose.yaml`, `infra/platform/network.tf` | P |

### 5.4 Gateway ↔ LLM provider (flows 4, 5; TB3)

| ID | STRIDE | Threat | Mitigation | Evidence | Status |
|---|---|---|---|---|---|
| T-PR-01 | I | The provider keeps or trains on prompts | Prompts are redacted before they leave; placeholders are not re-hydrated, so no mapping exists to leak. Azure OpenAI does not use prompts or completions to train models; Data Zone Standard keeps processing in the EU data zone | [ADR-0004](adr/0004-no-prompt-persistence.md), [ADR-0017](adr/0017-azure-openai-provider.md), `infra/platform/openai.tf` (`DataZoneStandard`), [architecture.md](architecture.md) §4 | P |
| T-PR-02 | T, I | X4: the completion carries personal data or injected instructions | Every completion is inspected (direction `output`) and personal data in it is redacted; size limits apply. Output is **not** checked for injection: instructions in a completion are aimed at whoever acts on it, so downstream systems must treat model output as untrusted | [ADR-0005](adr/0005-guardrails-fail-closed.md), `test_service.py` (`test_output_is_redacted_too`, `test_does_not_check_output_for_injection`) | P |
| T-PR-03 | D | Provider slow, throttling or down | 60 s per attempt, 120 s in total, 2 retries honouring `Retry-After`, circuit breaker; the library's own retries are off, so attempts do not multiply. Failures map to 502 by kind; the reservation is released when nothing was billed | [ADR-0017](adr/0017-azure-openai-provider.md), `AzureOpenAIRegistration.cs`, `AzureOpenAIRegistrationTests.cs`, `ProviderFailureTests.cs`, `ChatServiceTests.cs` | M |
| T-PR-04 | S | The gateway talks to an impostor provider | HTTPS only (an `http` endpoint stops the app at startup); the endpoint is the account's own, read by Terraform from Azure's management plane, not typed in; TLS validates `*.openai.azure.com` | [ADR-0017](adr/0017-azure-openai-provider.md), `AzureOpenAIOptions.cs` (validator), `AzureOpenAIOptionsValidatorTests.cs`, `infra/apps/main.tf` | M |
| T-PR-05 | I | Provider credentials leak | None exist: the account has local authentication disabled, an Azure Policy denies enabling it, and Terraform refuses to deploy against an account that accepts keys. The gateway gets a short-lived Entra ID token for its managed identity, whose role allows inference only | [ADR-0017](adr/0017-azure-openai-provider.md), `infra/platform/openai.tf`, `bootstrap.sh` (`deny-ai-local-auth`, `Cognitive Services OpenAI User`), `infra/apps/main.tf` (postcondition), `AzureOpenAIRegistrationTests.cs` | M |
| T-PR-06 | I | The provider's error messages, which can quote the prompt, reach logs, spans or audit events | The adapter translates every exception into a failure kind and HTTP status, without the message and without the original as inner exception; a content-filter decision is read from the error **code** only | [ADR-0004](adr/0004-no-prompt-persistence.md), `AzureOpenAIErrors.cs`, `AzureOpenAIProviderTests.cs` (a sentinel in every error body never appears in an exception) | M |
| T-PR-07 | I | Azure retains redacted prompts and completions temporarily for abuse monitoring, with possible human review of flagged content | Only redacted content can be retained; it stays in the EU data zone. Switching abuse monitoring off needs Microsoft's approval and is not requested | [ADR-0017](adr/0017-azure-openai-provider.md) | A |
| T-PR-08 | D | X2 or X3 drives up the provider bill ("denial of wallet") | Per-client daily token budget, reserved before the call and charged with the provider's actual usage, including tokens billed without an answer (refusals, `output-limit-reached`); the deployment's capacity (10,000 tokens per minute) is a hard ceiling on Azure's side | [ADR-0017](adr/0017-azure-openai-provider.md), `BudgetTests.cs`, `ChatServiceTests.cs`, `infra/platform/variables.tf` (`openai_capacity_k_tpm`) | M |
| T-PR-09 | T | The model changes underneath the gateway (a new version with other behaviour) | `NoAutoUpgrade`: a model or version change is a merge request to the infrastructure; clients name an alias, never a deployment | [ADR-0017](adr/0017-azure-openai-provider.md), `infra/platform/openai.tf`, `ModelCatalogTests.cs` | M |
| T-PR-10 | E, I | A compromised container calls the model directly, bypassing guardrails, or reaches another tenant's Azure AI account through the service tag | The runtime identity may call our account; nothing in the network prevents a compromised gateway or guardrails process from doing so. The NSG admits the whole `CognitiveServicesManagement` tag, in every region | `infra/platform/network.tf` | P |

### 5.5 Key Vault and secrets (flow 7; TB4)

| ID | STRIDE | Threat | Mitigation | Evidence | Status |
|---|---|---|---|---|---|
| T-KV-01 | I | Secrets read by an unauthorised party | RBAC only (access policies denied by Azure Policy); firewall allows only the apps' subnet; runtime identity has `Key Vault Secrets User` only | [ADR-0014](adr/0014-azure-container-apps-deployment.md), `infra/platform/keyvault.tf`, `infra/bootstrap/bootstrap.sh` (`deny-kv-access-pol`) | M |
| T-KV-02 | T | Secrets deleted or replaced | Soft delete with purge protection; only the owner holds `Key Vault Secrets Officer`; the pipeline cannot write secrets | `infra/platform/keyvault.tf`, `infra/README.md` | M |
| T-KV-03 | R | Secret access cannot be traced | Key Vault audit logs in Log Analytics | `infra/platform/keyvault.tf` (diagnostic setting) | M |
| T-KV-04 | E | X6 deploys code that reads the secrets with the runtime identity | Branch protection, merge requests with a passing pipeline, manual apply; access shows in the audit log. Not prevented: whoever can deploy can read | [ADR-0014](adr/0014-azure-container-apps-deployment.md), SECURITY.md | A |

### 5.6 Images and registry (flow 9; TB4)

| ID | STRIDE | Threat | Mitigation | Evidence | Status |
|---|---|---|---|---|---|
| T-IM-01 | T | A modified image is deployed | Images built on `main`, scanned, signed keyless (Sigstore); signature verified before copying to the Azure registry and again there; Terraform deploys by digest only (validated) | [ADR-0013](adr/0013-container-images-and-supply-chain.md), `.gitlab-ci.yml` (`sign-*`, `publish-*`), `infra/apps/variables.tf` | M |
| T-IM-02 | S | Pulling from the registry with a static password, or anonymously | Admin user and anonymous pull denied by Azure Policy; pull with the runtime identity (`AcrPull`) | `infra/bootstrap/bootstrap.sh` (`deny-acr-admin-user`, `deny-acr-anonymous`) | M |
| T-IM-03 | E | A known vulnerability in an image | Trivy scan on every build; the gate fails on fixable findings rated High or above; SBOM attached and signed | [ADR-0012](adr/0012-ci-quality-and-security-gates.md), `ci/scripts/security_gate.py` | P |

### 5.7 Delivery chain (flows 10, 11; TB5)

| ID | STRIDE | Threat | Mitigation | Evidence | Status |
|---|---|---|---|---|---|
| T-CI-01 | S | A pipeline from another project or branch obtains Azure access | Federated credential trusts exactly `project_id:89643401:ref_type:branch:ref:main`; the numeric project ID cannot be renamed or re-registered; MR pipelines get no token | [ADR-0008](adr/0008-keyless-deploy-gitlab-oidc.md), `infra/bootstrap/gitlab-oidc-subject.sh`, `bootstrap.sh` | M |
| T-CI-02 | E | The pipeline grants itself more rights or weakens security settings | The deploy identity cannot assign roles; Deny policies on registry, Key Vault, Application Insights and container apps | [ADR-0014](adr/0014-azure-container-apps-deployment.md), `infra/README.md` | M |
| T-CI-03 | T | X5: a compromised dependency or base image | Lock files with hashes, central package versions, image digests; Renovate with a 3-day minimum release age; `pip-audit`, `dotnet list package --vulnerable`, OSV alerts | [ADR-0013](adr/0013-container-images-and-supply-chain.md), `renovate.json`, service CI files | P |
| T-CI-04 | T | X6 merges malicious code | Protected `main`, merge requests with a passing pipeline (tests, SAST, secrets, IaC, image scans); apply is manual after reading the plan. One maintainer: no second reviewer | [ADR-0012](adr/0012-ci-quality-and-security-gates.md) | P |
| T-CI-05 | I | Secrets committed to the repository | Secret Detection on every MR; the gate fails on any finding; full-history scan before going public | [ADR-0012](adr/0012-ci-quality-and-security-gates.md), `security_gate.py` | P |
| T-CI-06 | I | Pipeline logs reveal identifiers | Only identifiers, no secrets (Azure IDs as visible CI variables by design); job logs to be restricted to members before going public | SECURITY.md | P |
| T-CI-07 | T | The Terraform state is altered or read | State storage with Entra ID only (shared keys disabled), versioning, soft delete, delete lock; only the deploy identity has data access | [ADR-0014](adr/0014-azure-container-apps-deployment.md), `infra/bootstrap/bootstrap.sh` | M |
| T-CI-08 | D | Tear-down leaves the pipeline unable to redeploy | Destroy limited to the app layer (environment and apps, [ADR-0018](adr/0018-environment-on-demand.md)); `prevent_destroy` on registry, Key Vault, workspace and the Azure OpenAI account; runbook tested from zero | [ADR-0015](adr/0015-platform-and-app-layers.md), [runbook](runbooks/azure-from-scratch.md) | M |

### 5.8 Telemetry and audit (flow 8; TB6)

| ID | STRIDE | Threat | Mitigation | Evidence | Status |
|---|---|---|---|---|---|
| T-TE-01 | I | X7: prompts or personal data in spans, metrics or logs | No content in any signal; errors by type only; tested by searching every span and metric for sent personal data | [ADR-0016](adr/0016-observability-with-opentelemetry.md), `TelemetryTests.cs`, `test_telemetry.py` | M |
| T-TE-02 | S | Forged telemetry sent to Application Insights | Entra ID ingestion only; local authentication denied by Azure Policy | [ADR-0016](adr/0016-observability-with-opentelemetry.md), `infra/platform/monitoring.tf`, `bootstrap.sh` (`deny-appi-local-auth`) | M |
| T-TE-03 | D | X1 floods the API to exhaust the daily ingestion cap (0.5 GB), blinding telemetry and the audit trail for the rest of the day | The per-IP limit slows a single source; a distributed flood is not stopped | `infra/platform/monitoring.tf` | P |
| T-TE-04 | T, R | Audit records altered or deleted | Stored in Log Analytics; deletion needs privileged roles (purge). Not tamper-evident: no hash chain or external copy | `infra/platform/monitoring.tf` | A |
| T-TE-05 | I | Product telemetry from tools sends data to vendors | Statsbeat off; Grafana analytics off; Semgrep metrics off; Azure CLI telemetry off in the scripts | [ADR-0016](adr/0016-observability-with-opentelemetry.md), `compose.observability.yaml`, `.gitlab-ci.yml` | M |

## 6. Privacy review

Borrowed from LINDDUN: where could a person become identifiable, linkable or exposed?

- **Content** (names, e-mail addresses, IBANs in prompts and completions) exists only in memory for the duration of one request. It is not logged, not audited, not in telemetry, not stored: T-GW-12, T-TE-01, [ADR-0004](adr/0004-no-prompt-persistence.md).
- **Detected values** never leave guardrails: findings carry type and count only.
- **Undetected values** (free-form names and addresses, see section 7) reach the provider. This is the main privacy gap.
- **At the provider**, Azure OpenAI may keep prompts and completions temporarily for abuse monitoring, in the EU data zone (T-PR-07). What it can keep is what the gateway sent: redacted, apart from the undetected values above.
- **Client identifiers** appear in audit events and metrics. They identify an application, not a person.
- **IP addresses** are used in memory for rate limiting and masked by Application Insights; they are not part of audit events.
- **Linkability:** the trace ID links an audit event to its spans and log lines, all of them content-free.

## 7. Residual risks, ranked

| Rank | Risk | Threats | Why it remains | Next step |
|---|---|---|---|---|
| 1 | Prompt injection is detected heuristically and can be bypassed; completions are not checked for it | T-GW-11, T-PR-02 | No detector catches all injection; the gateway reduces risk, it does not remove it | Downstream systems must treat model output as untrusted; classifier-based detection as an option |
| 2 | Personal data the detectors do not know (names, free-form addresses) reaches the provider, and may be retained there for abuse monitoring | T-GW-12, T-PR-01, T-PR-07 | Deterministic detectors by design; abuse monitoring is Microsoft's default | Named-entity detection behind the same interface; modified abuse monitoring for a production tenant |
| 3 | API keys are bearer credentials | T-GW-03 | Whoever holds one can use it until it is replaced | Entra ID tokens for clients that can use them; key expiry |
| 4 | Whoever can deploy can read the secrets; one maintainer | T-KV-04, T-CI-04 | Inherent to deploying code that uses secrets; no second reviewer | Required approvals once there is a team |
| 5 | Telemetry and audit can be blinded by exhausting the daily cap | T-TE-03 | A distributed flood is not stopped at the gateway | An alert on the cap; a separate audit sink |
| 6 | Guardrails trusts any caller inside the environment | T-GR-01 | Internal ingress only, no service authentication | Service-to-service authentication (managed identity token) |
| 7 | Rate limits and budgets are per replica, in memory | T-GW-06, T-GW-07 | Up to two replicas, reset on restart | Shared store behind the same interfaces |
| 8 | Outbound rules use service tags, not private endpoints: `Storage.WestEurope` and `CognitiveServicesManagement` (all regions) include other customers' accounts | T-GR-06, T-PR-10 | Private endpoints need the registry's Premium tier and cost a monthly fee each | Private endpoints and a firewall at team scale |
| 9 | Audit records are not tamper-evident | T-TE-04 | Stored in Log Analytics only | An immutable copy (storage with a retention policy) |
| 10 | Container Apps cannot enforce a read-only root file system or dropped capabilities | T-GW-16 | Platform limitation | — |

## 8. Maintenance

- A change to a component, a data flow, a trust boundary or an asset updates this document in the same merge request.
- New mitigations need evidence before their status becomes **M**.
- A new provider gets its own threats (`T-PR-…`) with its ADR, before it is deployed.
