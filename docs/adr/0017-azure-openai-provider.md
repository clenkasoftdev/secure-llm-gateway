# ADR-0017: Azure OpenAI as the first real provider

- **Status:** Accepted (2026-12-25, for v1.1.0; verified in Azure, see [Verification](#verification))
- **Date:** 2026-12-21

## Context

Up to v1.0.0 the gateway only knows the Mock provider. Every control works (authentication, limits, redaction, injection checks, fail-closed, audit, telemetry), but nothing real sits behind it, and the threat model lists the provider threats T-PR-04 (impostor provider) and T-PR-05 (provider credentials) as *future*.

The first real provider has to keep the project's promises:

- **No secrets:** no API key in Key Vault, configuration, CI or Terraform state; Entra ID wherever Azure allows it (ADR-0008, ADR-0014, ADR-0016).
- **Personal data stays under control:** the gateway exists so that prompts leave redacted; where the provider processes them matters as much. The project and its likely users are in the EU.
- **No extra fixed cost:** pay for use, nothing that runs up a bill while idle.
- **Least privilege and the existing layers:** long-lived resources in `infra/platform`, role assignments only in `bootstrap.sh`, because the deploy identity cannot assign roles (ADR-0015, T-CI-02).

## Decision

**Azure OpenAI, deployed as *Data Zone Standard* in the EU, reached with the runtime's managed identity only. The client's `model` must be on an allowlist that maps it to a deployment. Mock stays the default everywhere except Azure.**

### Where the data is processed

- **Deployment type `DataZoneStandard`** on an account in West Europe: inference is processed only within the EU data zone, billed per token, with no base fee. *Global Standard* may process data anywhere and is ruled out; regional *Standard* offers fewer models and no advantage for this project.
- **Model:** the smallest current chat model offered for Data Zone Standard in West Europe, chosen when the infrastructure is written and recorded in its variables. Model availability changes every few months, so it is checked from the source of truth rather than from documentation pages:

  ```bash
  az cognitiveservices model list --location westeurope \
    --query "[?model.skus[?name=='DataZoneStandard']].{model:model.name, version:model.version}" -o table
  ```

  Model name and version are configuration (Terraform variables, gateway allowlist), never code. `version_upgrade_option = "NoAutoUpgrade"`: a model change is a reviewed merge request, not something that happens to production.

### Authentication: managed identity only

- The account has **local authentication disabled** (`local_auth_enabled = false`) and a custom subdomain, which Entra ID requires.
- **Azure Policy** *Azure AI Services resources should have key access disabled* (`71ef260a-8f18-47b7-abcb-62d0673d94dc`) in **Deny** mode on the platform resource group, as for the registry, Key Vault and Application Insights: a key-enabled account cannot be created, not even by the pipeline.
- `id-slg-runtime` gets **Cognitive Services OpenAI User**: inference calls, nothing else (no deployments, no keys, no fine-tuning). Assigned in `bootstrap.sh` on the platform resource group, like its other roles, because the bootstrap runs before the account exists; the group holds exactly this one Azure AI account.
- The gateway uses `ManagedIdentityCredential` with the runtime identity's client ID, the same pattern as the Azure Monitor exporter (ADR-0016). No `DefaultAzureCredential`: in Azure there is exactly one acceptable credential, and probing others only widens the attack surface.
- `bootstrap.sh` also registers the resource provider `Microsoft.CognitiveServices`.

### Network path

- **Service endpoint `Microsoft.CognitiveServices`** on `snet-apps`, and on the account **network ACLs with `default_action = "Deny"`**, admitting only that subnet: the same, free pattern as the Key Vault firewall. The endpoint stays public in name, but only our subnet gets through, on top of Entra ID.
- **NSG:** one outbound allow rule for the service tag that contains the account's endpoint. Which tag that is (Microsoft's documentation names both `CognitiveServicesFrontend` and `CognitiveServicesManagement`) is checked, not assumed: resolve the account's host name and look the address up in `az network list-service-tags --location westeurope`. Result: **`CognitiveServicesManagement`** (see [Verification](#verification)).
- **Private endpoint: not now.** It would also hide the endpoint's public address, but it adds a monthly charge and a private DNS zone. Residual risk, as for the registry (ADR-0014): the service tag covers every customer's Azure OpenAI endpoint in the tag, so a compromised container could reach an attacker's account there. The NSG still blocks the open internet.

### Cost

- **Pay per token only.** The deployment's capacity (thousands of tokens per minute) is set small; it is a hard ceiling on Azure's side, independent of the gateway.
- The gateway's daily token budget per client stays the second ceiling. It already reserves the worst case and commits the provider's **actual** usage; with a real provider those numbers come from the response instead of the Mock's estimate.

### In the gateway

- **Provider selection** stays a startup setting (`Llm:Provider`): `Mock` or `AzureOpenAI`. Unknown values stop the app (as today). `AzureOpenAI` requires endpoint and model allowlist; missing values stop the app at startup.
- **SDK:** the official OpenAI .NET library against the Azure OpenAI **v1 endpoint** (`https://<account>.openai.azure.com/openai/v1/`), with an Entra ID bearer-token policy. The v1 API needs no `api-version` parameter; the library is the one Microsoft points to for chat completions.
- **Model allowlist:** `Llm:Models` maps the public names clients may send to deployment names, for example `"default": "<deployment>"`. A request for a name not on the list is rejected with **400** before any guardrails or provider work. Until now the name was passed through; with a real provider an arbitrary name would be an error at best, and the choice of model is a cost and policy decision, not the client's.
- **Content filter:** Azure applies its default content filter. A prompt rejected by it becomes a new outcome, *refused by provider* (**422**, problem type `provider-refused`, `direction` and `reason` = `content_filter`), audited as `provider_refused`; a completion cut by the filter (`finish_reason = content_filter`) is treated the same way, with direction `output`. A model that declines on its own (a refusal message instead of content) gets the reason `model_refusal`. Nothing of the provider's response text is kept (ADR-0004).
- **Output limit:** reasoning models spend part of `max_tokens` before they write. A completion that used all of it without any text (`finish_reason = length`) is the client's own limit, not a provider failure: **422**, problem type `output-limit-reached`, with the limit and a hint; the billed tokens are charged.
- **Failures** (timeouts, 429, 5xx) keep the existing mapping to 502, with the failure kind only: the library copies the provider's error text, which can quote the prompt, into its exceptions, so the adapter translates every exception without its message and without keeping it as inner exception. The resilience settings are set for a real model's latency: 60 s per attempt, 120 s in total, 2 retries honouring `Retry-After`, a circuit breaker; the library's own retries and timeout are switched off, so one pipeline owns them.
- **Telemetry:** `gen_ai.provider.name = azure.ai.openai`; requested and responded model names; token usage from the response. Still no content (ADR-0016).

### Where it does not run

- **CI never calls the model:** MR pipelines have no Azure access (ADR-0008), and a test that spends money or depends on a model's answer is not a test. The provider is tested against an HTTP-level fake that returns recorded response shapes (success, content filter, 429, 5xx, malformed).
- **Locally, Mock stays the default.** The dev container has no Azure identity by design.
- **In Azure**, `apps-apply` already checks `/healthz`; a manual chat request after the first deployment confirms the path end to end (runbook).

## Verification

In Azure, after the infrastructure and the gateway were deployed:

| What | How | Result |
|---|---|---|
| Model | `az cognitiveservices model list` (see above), 21 Dec 2026 | `gpt-5.4-mini`, version `2026-03-17`, Data Zone Standard, generally available, retirement 21 Sep 2027 |
| Service tag of the endpoint | The account's host name resolved, the address looked up in `az network list-service-tags --location westeurope`, 22 Dec 2026 | In `AzureCloud`, `AzureCloud.westeurope` and `CognitiveServicesManagement`; the last is the narrowest and has no regional variant |
| Token scope | First chat request through the gateway, 23 Dec 2026 | The default `https://cognitiveservices.azure.com/.default` works with the managed identity |
| End to end | The same request with an e-mail address in the prompt | `200`, model reported as `gpt-5.4-mini-2026-03-17`; guardrails reported `EMAIL` on input, so the model received `<EMAIL_1>` |
| Output limit | A request with `max_tokens: 200`, 25 Dec 2026 | Reasoning used the whole limit without text; reported as a 502 at the time, which led to the `output-limit-reached` outcome above |

## Alternatives considered

- **Global Standard deployment:** more models and capacity, but data may be processed outside the EU. Contradicts the reason the gateway exists.
- **API key** (Azure OpenAI or another provider's API): one more long-lived secret to store, rotate and leak. Rejected as everywhere else in the project.
- **Claude in Microsoft Foundry:** also keyless with Entra ID, but in December 2026 offered as Global Standard and US Data Zone only, with no EU data zone, and with Anthropic as an independent data processor. Planned as the second provider in v1.2, with routing by data residency per client.
- **Private endpoint now:** stronger network isolation, but a fixed monthly cost and a private DNS zone, for a risk the service endpoint plus Entra ID already narrows. Revisit at team scale together with the registry.
- **`Azure.AI.OpenAI` client library:** a companion package on top of the OpenAI library; with the v1 endpoint the base library is enough and one dependency fewer.
- **Letting clients choose any deployment name:** simpler, but it moves a cost and policy decision to the client and turns typos into provider errors.

## Consequences

- Positive:
  - The gateway protects real traffic; T-PR-04 and T-PR-05 move from *future* to mitigated.
  - Processing stays in the EU, with no key anywhere and no fixed cost.
  - Model choice is explicit, reviewed and auditable.
- Negative / accepted trade-offs:
  - **Abuse monitoring:** Azure may retain prompts and completions temporarily for abuse monitoring, within the data zone; switching it off (*modified abuse monitoring*) needs Microsoft's approval and is not self-service. Earlier versions of Microsoft's documentation named up to 30 days; the current one names no period. What it can retain has already been redacted by the gateway. Recorded as an accepted risk in the threat model (T-PR-07).
  - **Content filter outages:** Azure's filter can reject legitimate requests (false positives); visible to the client as 422 with its own reason, and in the metrics.
  - **Model retirement:** models in the EU data zone are retired on Microsoft's schedule; changing the model is a merge request touching infrastructure and allowlist.
  - **Service tag breadth:** as for the registry, the outbound rule admits the whole service tag, not just our account; `CognitiveServicesManagement` has no regional variant, so it covers Azure AI services in every region.
- Implemented in v1.1.0: account, deployment, network ACL, NSG rule (`infra/platform`); role, policy and provider registration (`bootstrap.sh`); the app settings (`infra/apps`); the provider, allowlist, refusal and output-limit outcomes with tests (`services/gateway`); threat model, OWASP mapping, architecture, README, SECURITY.md; runbook A8.
- Follow-up: v1.2, Claude as second provider with residency-based routing.
