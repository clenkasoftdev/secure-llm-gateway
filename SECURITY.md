# Security Policy

## Reporting a vulnerability

Please **do not** open a public issue. Report vulnerabilities by e-mail to **security@clenkasoft.com**, or as a GitLab confidential issue (tick *"This issue is confidential"*). You will receive an acknowledgement within 5 working days.

## Security design summary

- Guardrails **fail closed** — no inspection, no egress ([ADR-0005](docs/adr/0005-guardrails-fail-closed.md)).
- Prompts and completions are **never persisted**; audit events hold metadata only ([ADR-0004](docs/adr/0004-no-prompt-persistence.md)).
- Telemetry carries **no message content** either: OpenTelemetry spans, metrics and logs hold types, counts, decisions, model names, token numbers and IDs. Errors are recorded by exception type only, because a message can echo the prompt; guardrails catches inspection errors itself so the HTTP instrumentation never records their message. Tests in both services send personal data and injection text and search every span and metric for it ([ADR-0016](docs/adr/0016-observability-with-opentelemetry.md)).
- In Azure, telemetry goes to Application Insights with **Entra ID only**: each app authenticates with its managed identity, local authentication is off and an Azure Policy denies turning it on. The connection string the apps receive is therefore an address, not a credential. The exporters' own usage reporting to Microsoft ("statsbeat") is switched off.
- Guardrails service is internal-only; not reachable from the internet (Azure: internal ingress; compose: an internal network without a route out).
- In Azure the model is **Azure OpenAI** in a Data Zone Standard deployment, so prompts are processed in the EU data zone and not used for training. No API key exists: local authentication is off, an Azure Policy denies turning it on, and the gateway uses a short-lived Entra ID token of its managed identity, whose role allows inference only. The account accepts requests only from the apps' subnet. The provider's error messages, which can quote the prompt, never reach logs, spans or audit events ([ADR-0017](docs/adr/0017-azure-openai-provider.md)).
- No long-lived deployment credentials; CI uses OIDC workload identity federation ([ADR-0008](docs/adr/0008-keyless-deploy-gitlab-oidc.md)). Only pipelines on `main` of this project obtain an Azure token: the trust names the numeric project ID, which unlike a project path cannot be renamed or re-registered. Merge request pipelines never get Azure access. Nobody can set pipeline variables in this project, which could override any CI variable; the only manual parameter is the tear-down confirmation, a job input.
- The deploy identity can change resources but **cannot assign roles**; all role assignments are made once by the subscription owner. Azure Policy assignments with effect *Deny* block the settings it could otherwise weaken (registry admin user, anonymous pull, Key Vault access policies, container apps without managed identity, keys on Azure AI services) ([ADR-0014](docs/adr/0014-azure-container-apps-deployment.md)).
- Secrets never pass through code, CI variables, Terraform state or logs. The pepper and API key hashes are written directly to Key Vault (RBAC only, purge protection, firewall: only the apps' subnet, every access logged to Log Analytics); Container Apps mounts them as files, read with a managed identity.
- In Azure the gateway is the only public endpoint, HTTPS only. A network security group limits the apps' outbound traffic to the Azure services they need and denies the rest of the internet.
- Containers run as non-root (numeric UID) on chiseled / distroless images with no shell and no package manager. Under `docker compose` they also get a read-only root file system and no capabilities ([ADR-0013](docs/adr/0013-container-images-and-supply-chain.md)); Azure Container Apps cannot enforce these (see below).
- Every image is scanned (Trivy) before it can be signed; the pipeline fails on fixable vulnerabilities rated High or above. Each image carries a CycloneDX SBOM.
- Images built on `main` are signed keyless with cosign (Sigstore); the SBOM is attached as a signed attestation. Release tags promote exactly these images after verifying their signature, without rebuilding. Only signed images are copied to the Azure registry, with signature and SBOM, verified again there and deployed by digest. See [Verifying an image](#verifying-an-image).
- Dependencies and base images are pinned (lock files, central package versions, image digests) and kept current by Renovate through merge requests that pass the full pipeline. The bot's token lives in a separate project; this one holds no API token.
- Every merge request must pass CI: tests with coverage gates, dependency audits (`pip-audit`, `dotnet list package --vulnerable`), SAST, Secret Detection and IaC scanning (Terraform, Dockerfiles, compose). A security gate fails the pipeline on any detected secret and on SAST or IaC findings rated High or above; accepted IaC findings are marked in the code with their reason ([ADR-0012](docs/adr/0012-ci-quality-and-security-gates.md)). New CVEs in dependencies are reported by Renovate's vulnerability alerts as fix merge requests.

## Verifying an image

Released images are in this project's container registry, tagged with the version. A valid signature proves that the image was built by this project's pipeline on `main`:

```bash
image=registry.gitlab.com/clenkasoft/secure-llm-gateway/gateway:v1.0.0   # or .../guardrails:v1.0.0
identity='https://gitlab.com/clenkasoft/secure-llm-gateway//.gitlab-ci.yml@refs/heads/main'

cosign verify "$image" \
  --certificate-identity "$identity" --certificate-oidc-issuer https://gitlab.com

# the SBOM, signed by the same identity
cosign verify-attestation "$image" --type cyclonedx \
  --certificate-identity "$identity" --certificate-oidc-issuer https://gitlab.com
```

Without `cosign` installed, the same check runs in a throwaway container with Alpine's `cosign` package, the way the pipeline does it:

```bash
docker run --rm -e image="$image" -e identity="$identity" alpine:3.22 sh -c '
  apk add --no-cache -q cosign &&
  cosign verify "$image" --certificate-identity "$identity" --certificate-oidc-issuer https://gitlab.com >/dev/null &&
  cosign verify-attestation "$image" --type cyclonedx --certificate-identity "$identity" --certificate-oidc-issuer https://gitlab.com >/dev/null &&
  echo "signature and SBOM attestation valid"'
```

Pulling and verifying need no GitLab login. The certificate identity pins the project path, the pipeline file and the branch: an image signed by a fork, another branch or another project fails verification.

## Known limitations

- PII detection is deterministic (e-mail, IBAN, card numbers, phone). Names and free-form postal addresses are **not** detected in v1 ([ADR-0009](docs/adr/0009-deterministic-pii-detectors-first.md)).
- Phone numbers are detected only with a phone-specific signal (`+`, a leading trunk `0`, an area code in parentheses, or the North American `555-123-4567` layout). Plain digit runs are not treated as phone numbers, to avoid flagging order numbers and references.
- Prompt-injection detection is heuristic and can be bypassed; it reduces risk, it does not eliminate it. Downstream systems must not grant LLM output elevated trust.
- Rate limits and token budgets are held in memory per gateway replica: with N replicas a client can get up to N times its allowance, and a restart resets budget usage. A shared store (e.g. Redis) behind the same interfaces is the documented next step.
- Per-IP rate limiting of unauthenticated requests needs the real client address. The gateway reads `X-Forwarded-For` only from configured proxy networks (in Azure: the apps' subnet), and only the entry the proxy added. Behind another proxy that is not configured, all such requests share the proxy's bucket.
- API keys are bearer credentials: whoever holds a key can use it until it is removed from configuration. Rotating the pepper invalidates all keys ([ADR-0011](docs/adr/0011-api-key-authentication.md)). In Azure a changed key or pepper takes effect only after the gateway restarts.
- SAST (Semgrep) cannot fully parse C# 12 primary constructors; a few declarations are only partly analysed. The .NET analyzers in the build cover C# with the real compiler.
- Secret Detection scans each merge request's commits, not the whole history. Before the project became public, Gitleaks scanned every commit on every branch, tag and merge request ref, and the issues, merge requests and their comments, without findings (December 2026). That scan is not repeated automatically.
- There is no scheduled re-scan. New CVEs in transitive NuGet packages and in the OS packages of released images surface at the next pipeline (any merge request or base-image update), not when they are published ([ADR-0013](docs/adr/0013-container-images-and-supply-chain.md)).
- The container scan ignores vulnerabilities without an available fix; they are listed in the scanner output and the SBOM, but do not fail the pipeline.
- The GitHub mirror is pushed by GitLab with an SSH deploy key that can write to that one repository and nothing else; GitLab generated the key and holds its private half. Whoever obtained it could alter the mirror, not this project, its images or the deployment: images and signatures exist only here, and a mirror cannot produce a valid signature for this project's identity. The key has no expiry and is replaced once a year ([runbook](docs/runbooks/github-mirror.md)). Every commit with content carries its author's SSH signature, which GitLab and GitHub both verify; the merge commits GitLab creates are unsigned.
- Signatures are recorded in Sigstore's public transparency log: the project path, branch, commit and pipeline ID of each signed image are public.
- Azure Container Apps has no security context: a read-only root file system and dropped capabilities cannot be enforced there. Both images run as numeric non-root users and write nothing, but the platform does not guarantee it.
- The outbound rules use Azure service tags, which cover a whole service: `Storage.WestEurope` includes other customers' storage accounts, and `CognitiveServicesManagement`, the tag that contains the Azure OpenAI endpoint, covers Azure AI services in every region, as it has no regional variant. The rules keep out the open internet; they are not a complete exfiltration barrier. That would need private endpoints (registry Premium tier) and a firewall.
- Azure OpenAI may keep prompts and completions temporarily for abuse monitoring, in the EU data zone, with possible human review of flagged content. Switching this off needs Microsoft's approval and has not been requested. What it can keep has been redacted by the gateway, apart from personal data the detectors do not recognise.
- Whoever can deploy to `main` can run code with the apps' identity and therefore read the gateway's secrets. Branch protection and the manual apply limit this; Key Vault's audit log records every read.
- Tearing down the platform (registry, Key Vault, network) is a manual Owner action, not a pipeline job. The Key Vault cannot be deleted for good for 90 days (purge protection); its name stays reserved, and a rebuild in the same resource group needs an Owner to recover it ([runbook](docs/runbooks/azure-from-scratch.md), part C, not yet tested).
- The Python Azure Monitor exporter (`azure-monitor-opentelemetry-exporter`) is still a beta release, and it pins the OpenTelemetry SDK version guardrails can use. Both are pinned by the lock file and updated together; Microsoft's own stable distribution depends on the same beta.
- Telemetry contains the API client ID (a configured name, e.g. `local-dev`) as a metric attribute, for token usage per client. It identifies a client application, not a person.
- The local observability backend (`compose.observability.yaml`, development only) gives anonymous **Editor** access to Grafana on `127.0.0.1:3000`, and Grafana downloads one plugin at startup; its usage reporting and update checks are off. It is not part of the hardened stack and not deployed.
- Pipeline logs show Azure identifiers (tenant, subscription, client ID). They are not secrets, but job logs and artifacts are visible to project members only.

The threats behind these decisions, their mitigations and the remaining risks are in the [threat model](docs/threat-model.md) (STRIDE). The [OWASP Top 10 for LLM Applications 2026 mapping](docs/owasp-llm-top-10.md) checks the LLM-specific risks against it.
