# ADR-0014: Deployment to Azure Container Apps

- **Status:** Accepted (released with v0.7.0, 2026-12-18); single state and resource group, and the tear-down, superseded by [ADR-0015](0015-platform-and-app-layers.md)
- **Date:** 2026-12-16

## Context

Since v0.6.0 both services ship as signed images. v0.7.0 runs them in Azure, deployed by the pipeline, under the rules the project already follows: no long-lived credentials ([ADR-0008](0008-keyless-deploy-gitlab-oidc.md)), secrets never in configuration or CI variables, least privilege, and guardrails without a route to the outside ([ADR-0013](0013-container-images-and-supply-chain.md)). Constraints: GitLab Free (no protected environments, no deployment approvals), a private project until v1.0, and a small budget.

## Decision

Both services run as Azure Container Apps in **West Europe**, in an environment inside its own virtual network. Terraform describes the infrastructure; the pipeline applies it from `main`, after a manual step, with a managed identity it reaches through GitLab OIDC.

```
GitLab main pipeline ── OIDC token ──► Entra ID ──► id-slg-deploy
  build → scan → sign → copy to ACR → terraform plan → [manual] apply
                                                       │
rg-slg-prod ◄──────────────────────────────────────────┘
├─ Container Registry       signed images, pulled by digest with id-slg-runtime
├─ Key Vault (RBAC)         pepper and API key hashes
├─ VNet + NSG               outbound: Azure platform services only
└─ Container Apps environment + Log Analytics
   ├─ gateway     external ingress (HTTPS)
   └─ guardrails  internal ingress only
rg-slg-tfstate: Terraform state, id-slg-deploy (delete lock)
```

### Identity and trust (task 1)

- **Deploy from `main` only.** The federated credential has a fixed subject (`project_id:<id>:ref_type:branch:ref:main`). Tags or merge request branches would need wildcard subjects, which Entra ID offers only as *flexible* federated credentials, still in preview, and documented inconsistently for managed identities. Release tags keep marking images (ADR-0013); a deployment promotes the signed state of `main`.
- **An immutable subject.** GitLab's default subject starts with the project path. A path can be renamed, transferred, and later registered by someone else, who would then match the trust ("subject recycling"). The project is configured (`ci_id_token_sub_claim_components`) to lead the subject with its numeric ID, which is never reused.
- **Merge request pipelines never get an Azure token.** They check the Terraform code without credentials (format, validate, IaC scanning).
- **Two managed identities.** `id-slg-deploy` for the pipeline, `id-slg-runtime` for the apps. User-assigned rather than app registrations: no client secret can even exist, and they need no rights in Entra ID itself.
- **All role assignments are made once by a subscription Owner** (`infra/bootstrap/bootstrap.sh`), not by Terraform. The deploy identity has `Contributor` and `AcrPush` on the app resource group and data access to the state container, but no right to assign roles: a stolen pipeline token can change the app's resources, but cannot grant itself or anyone else further access.
- **Bootstrap by script, not by Terraform.** The resources the pipeline needs in order to log in and to store its state cannot be created by that pipeline. A short, idempotent `az` script has no state of its own to store and is easy to review.
- **Azure Policy guards what `Contributor` could weaken.** Built-in policies with effect Deny on the app resource group reject a registry with an admin account or anonymous pull, a Key Vault with access policies instead of RBAC (with access policies, `Contributor` could grant itself access to secrets), and container apps without a managed identity. The deploy identity cannot remove policy assignments.

### State (task 1)

- Azure Storage, **account keys disabled**: access only through Entra ID, so the pipeline's OIDC identity is the only automated principal with access.
- Versioning and 30 days of soft delete; a `CanNotDelete` lock on its resource group.
- The state holds no secret values: secrets are set directly in Key Vault (see below), Terraform only creates the vault and its access.

### Base infrastructure (task 2)

- **Network:** one VNet, a subnet delegated to Container Apps (workload profile environment, Consumption plan) without implicit internet access, and a network security group. Outbound it allows exactly the service tags Microsoft documents as required (Microsoft's registries and their dependency, Entra ID, Azure Monitor, Azure Container Registry, `Storage.WestEurope` for the registry's layers) plus Key Vault, and denies everything else to the internet. Honest limit: a service tag covers the whole service, so `Storage.WestEurope` includes storage accounts of others; the NSG rules out the open internet, it is not a complete exfiltration barrier. That would take private endpoints (registry Premium tier) and a firewall.
- **Key Vault:** RBAC only; soft delete with 90 days' retention. Purge protection was left off here, on a wrong assumption; corrected in task 3b.
- **Every vault access is logged** (diagnostic setting, category group `audit`, into Log Analytics): the counterpart to the accepted risk that whoever can deploy could read the secrets.
- **Log Analytics with Entra ID only** (`local_authentication_enabled = false`): its shared keys cannot be used. The environment therefore sends logs through Azure Monitor and a diagnostic setting instead of the shared key. 30 days' retention and a daily ingestion cap (0.5 GB) keep the cost bounded; when the cap is reached, logging pauses until the next day.
- **Registry Basic**, admin account off (and denied by policy); Basic has no anonymous pull.
- **Pipeline:** `infra-check` in merge requests without any Azure access; on `main` an automatic `plan` with the saved plan as an artifact (Developer access only), and a manual `apply` of exactly that plan after the security gate. A manual `destroy` job was part of this step and removed before the release (see *Tear-down* below). All Azure jobs are serialized (GitLab `resource_group`) and never cancelled midway.
- **Terraform 1.17, azurerm 5.x** with the lock file committed and `init -lockfile=readonly` in CI: provider version and package hashes are exactly as reviewed. azurerm 5 no longer registers resource providers by default, which matches the bootstrap doing it. Terraform rather than OpenTofu: the common choice in Azure projects.

### Gateway configuration for Azure (task 3a)

- **Secret files use `--` as section separator** (`authentication--apikeys--pepper`). Container Apps allows only lowercase letters, digits and dashes in secret names, and mounts each secret as a file of that name; azurerm cannot map secrets to other file names, and mounting single files with `sub_path` would, as in Kubernetes, stop updates from reaching them. `--` is also the convention of .NET's Key Vault configuration provider. One convention everywhere: compose (`compose-key.sh`), Key Vault and Container Apps. Considered: secrets as environment variables (`secretRef`), which allow `__`, but are inherited by child processes and end up in crash dumps; reading Key Vault from the app, which would tie the app to Azure (and the home lab runs Kubernetes).
- **Forwarded headers from trusted networks only.** The gateway takes the client address from `X-Forwarded-For` only if the connection comes from a configured network (Azure: the apps subnet), and only the last entry, the one the proxy added. Without configuration no proxy is trusted. Trusting every sender would let anyone choose their address and slip past the per-IP limit.

### Registry and Key Vault hardening (task 3b)

- **Signed images into ACR, signature included.** On `main`, after signing, `publish-<service>-image` verifies the image's signature in GitLab's registry, copies image, signature and SBOM attestation by digest with `cosign copy`, and verifies both again in ACR. The login needs no secret and no Azure CLI: `ci/scripts/acr_login.sh` exchanges the job's GitLab ID token for an Entra ID access token of `id-slg-deploy` whose audience is the registry only (not Azure Resource Manager), and that for a registry token through ACR's documented `/oauth2/exchange` endpoint; tokens pass on stdin only, never as arguments or in the log. First attempt: cosign's built-in ACR credential helper with `AZURE_FEDERATED_TOKEN`, which needs no code of our own; the cosign 2.4 from Alpine's packages did not authenticate (`UNAUTHORIZED` on the first push), so the exchange is done explicitly. Considered: the Azure CLI image (large, cosign would have to be added to it). Each job hands its digest on as `TF_VAR_<service>_image`, so later jobs get both images under distinct names.
- **Key Vault firewall:** `default_action = Deny`, no bypass for "trusted Azure services", only the apps subnet admitted through a service endpoint (free). Container Apps fetches Key Vault references through the environment's network (Microsoft's documentation requires the `AzureKeyVault` service tag on an egress firewall for this), so the apps keep working; Terraform and the pipeline use only Azure Resource Manager, which the firewall does not affect. Setting a secret needs a temporary IP rule (task 3c).
- **Purge protection on.** Correction of task 2, which left it off on the assumption that it would block rebuilding after a tear-down. It does not: a soft-deleted vault can be *recovered* with its secrets, which purge protection allows; it only rules out deleting the vault and its secrets for good within 90 days. It cannot be switched off again, which is the point.
- **Recovery is an Owner step, untested:** deleted vaults live at subscription scope (`…/locations/westeurope/deletedVaults/…`), where the deploy identity has no rights, so after a tear-down the Owner runs `az keyvault recover --name <vault>` before the next apply (`infra/README.md`). A custom role with only that permission is the alternative. With the planned layer split (below) the vault is no longer part of any tear-down.

### Secrets into Key Vault (task 3c)

- **`infra/tools/azure-key.sh`, run by a person with `Key Vault Secrets Officer`.** It creates the pepper once (kept on later runs, replaced only with `--rotate-pepper`), creates an API key with the same algorithm as `compose-key.sh`, stores key ID, client ID and HMAC hash, and prints the key once for the caller. Only the hash is stored.
- **Through the firewall for the duration of the script only.** It adds the caller's IPv4 address as a rule and removes it on every exit, including errors and Ctrl+C. The address comes from the vault's own refusal message, not from a third-party "what is my IP" service, which would add a dependency and learn when the vault is being changed. It waits until the rule is effective instead of failing on the propagation delay.
- **Values never as command-line arguments**: they go to `az` as files in a private temporary folder, deleted on exit. Secrets carry tags (`managed-by`, `client-id`) for traceability.
- Considered: generating the secrets in Terraform (values in state and plan); in a pipeline job (Key Vault write access for the pipeline, and the new API key would have to leave the job through a log or artifact); from inside the VNet (no firewall change, but costs a jump host or Cloud Shell storage); the portal's "add client IP" (manual, easy to forget to remove).
- **Open points:** expiry dates on secrets are recommended (Defender has a policy for it), but whether Container Apps still fetches an expired secret is untested, and the gateway would not start without it; to be tested before use. One API key (index 0) only: each further key needs its own secret entries in the app's Terraform definition; several clients are a follow-up.

### The two apps (task 3d)

- **gateway:** external HTTPS ingress, no plain HTTP; secrets as Key Vault references, mounted as files in `/run/secrets`; 0.5 vCPU, 1 GiB. **guardrails:** internal ingress only (requests from outside the environment get 404 from its proxy); 0.25 vCPU, 0.5 GiB. Both: image by digest from ACR (the variables reject anything else), pulled and secrets read with `id-slg-runtime`; single revision; 0 to 2 replicas; startup, liveness and readiness probes.
- **The gateway calls guardrails at `https://guardrails.internal.<environment domain>`**, not `http://guardrails`: with insecure connections off, the environment redirects HTTP to HTTPS, and .NET turns a redirected POST into a GET. TLS between the services comes with it.
- **Scale to zero, with longer guardrails timeouts in Azure** (attempt 10 s, total 20 s instead of 2 s and 5 s): a cold guardrails replica needs a few seconds before it answers. The gateway still fails closed with 503 if guardrails does not answer at all. Considered: one guardrails replica always on, which removes the cold start but costs money every hour.
- **No security context in Container Apps**: no read-only root file system, enforced non-root user or dropped capabilities as under compose. Both images run as numeric non-root users and write nothing, but the platform does not enforce it. A known difference to the local stack and to Kubernetes.
- **After every apply, the pipeline checks that a new plan is empty** (`plan -detailed-exitcode`) and that the public `/healthz` answers. Found by the first run of task 3b: a diagnostic setting attribute Azure does not keep produced a change in every plan; such perpetual diffs hide real changes and now fail the job.
- **The plan uses exactly the images published in the same pipeline** (`TF_VAR_*_image` from the publish jobs): what is deployed is what was tested, scanned, signed and copied, by digest.

### IaC scanning (task 4)

- **GitLab's IaC scanner (KICS, Free tier)** checks Terraform, Dockerfiles and `compose.yaml` in every pipeline; the security gate fails on findings at or above `IAC_FAIL_SEVERITY` (High), like SAST.
- Two pitfalls of the template, handled in the job extensions: it sets stage `test`, which this pipeline does not have, on its base job `iac-sast` (GitLab checks the stage of every job, even one that never runs, so the pipeline would not even be created); and it names its report `gl-sast-report.json` like Semgrep, so in the gate's folder one report would silently replace the other. The base job gets stage `scan`, the IaC report is renamed to `gl-iac-report.json`, and a missing report fails the gate.
- **Accepted findings are marked in the code**, with a `kics-scan ignore` comment and the reason next to the setting, and listed in the audit table below. No rule is switched off globally: every exception sits where a reviewer reads the code.

### Tear-down: removed before the release (task 5)

- **What was planned:** a manual `infra-destroy` job (`terraform destroy`, with a confirmation variable) and a later `apply` to rebuild, to keep costs down between demonstrations.
- **Why it was removed:** walking through it before the first run showed that it removes *everything* in the state, including the container registry. The next pipeline's publish jobs then have nowhere to copy the images to, so `plan` and `apply` cannot run: the pipeline cannot rebuild what it tore down. Recreating the environment would also change its default domain and with it the public URL, and Key Vault (purge protection) can only come back through the Owner. A job that leaves the pipeline unable to redeploy is worse than no job, so v0.7.0 ships without it.
- **The underlying mistake:** the resources have two lifecycles. Network, registry, Key Vault, logs and the Container Apps environment are a long-lived platform; the two apps are disposable. The bootstrap already separates the state storage, which outlives everything, into its own resource group; that principle was not carried through to platform and apps.
- **Decision for the next step ([#11](https://gitlab.com/clenkasoft/secure-llm-gateway/-/issues/11), v0.7.1):** two Terraform states and two resource groups, `rg-slg-prod` (platform, `prevent_destroy` on registry, Key Vault and workspace) and `rg-slg-prod-apps` (the apps, found by the platform's resource names through data sources, not by reading the platform's state). The tear-down job returns for the app layer only and is tested both ways. Considered: `terraform destroy -target` on the two apps in the current single state, which works but treats an exceptional Terraform option as routine and leaves platform and apps coupled.
- **Until then:** idle apps scale to zero, and the environment on the Consumption plan costs nothing without replicas, so there is little to save. A complete tear-down is a documented Owner action (`infra/README.md`), not a pipeline job.

### At team scale

The mechanisms above fit one person who is also the subscription owner. The principles stay the same at team scale (secrets never in Terraform, state, pipeline or logs; only key hashes stored; Key Vault behind a firewall; every access logged); the mechanisms would change:

1. **No standing access to production secrets.** Instead of a permanent `Key Vault Secrets Officer` assignment: just-in-time access with Entra ID Privileged Identity Management (P2 licence), time-boxed, with a reason and optional approval, every activation logged.
2. **The pepper never passes through a person.** Generated by a one-off automated step inside Azure, e.g. a job on a self-hosted runner in the VNet, written straight to Key Vault.
3. **Private networking instead of temporary firewall rules.** Self-hosted runners and administrative access inside the VNet; private endpoints for Key Vault and the registry (Premium tier). No public endpoint to open.
4. **API keys as data, not configuration.** An administrative API in the gateway that issues, rotates and revokes keys and stores their hashes in a database, with expiry per key and no redeployment per key. The pepper stays in Key Vault.

Plus separate subscriptions for dev, test and prod, four-eyes approval for `apply` (GitLab protected environments, Premium), and alerts, not only logs, when a person reads a secret. Each step costs licences or infrastructure; for a single-person showcase they are named here as the conscious boundary rather than half-built.

### Audit findings (Microsoft Cloud Security Benchmark)

Defender for Cloud's default initiative (`SecurityCenterBuiltIn`, audit only) reported six findings after task 2. Each is fixed or deliberately accepted:

| Finding | Decision | Reason |
|---|---|---|
| Key Vault: purge protection | **fixed** (task 3b) | see above; free |
| Key Vault: firewall | **fixed** (task 3b) | subnet-only access via service endpoint; free |
| Key Vault: private endpoint | accepted | about 7 €/month plus a private DNS zone; with firewall and service endpoint the remaining gain is small |
| Virtual network: DDoS Network Protection | accepted | about 3,000 $/month; Azure's always-on infrastructure protection covers the public endpoint |
| Container registry: vulnerability assessment (Defender for Containers) | accepted | paid; every image is scanned (Trivy) before it is signed, and only signed images reach the registry. Gap: no re-scan without a rebuild (ADR-0013) |
| Container registry: private link | accepted | needs the Premium tier (about 50 $ instead of 5 $/month); named above as the step towards a complete egress barrier |

IaC scanning (task 4) reported 28 findings, none at or above High: 2 Medium and 3 Info distinct issues once repeated lines are counted once. All are accepted and marked in the code with a `kics-scan ignore-line` comment and the reason directly above it, so that the report is empty and any new finding stands out:

| Finding (KICS) | Where | Reason |
|---|---|---|
| Virtual Network with DDoS Protection Plan disabled | `infra/network.tf` | the same decision as the Defender finding above (cost) |
| Healthcheck Not Set | `compose.yaml`, guardrails | the image defines a `HEALTHCHECK`, which compose uses; KICS only reads the compose file |
| Healthcheck Not Set | `compose.yaml`, gateway | the chiseled image has no shell or HTTP client to run a check; Container Apps probes `/healthz` from outside |
| Healthcheck Instruction Missing | `services/gateway/Dockerfile` | the same reason, in the image itself |
| Pip install Keeping Cached Packages | `services/guardrails/Dockerfile` | build stage only: the runtime image receives nothing but `/deps`, so no cache can reach it |
| Apt Get Install Pin Version Not Defined (20 packages), Healthcheck Instruction Missing | `.devcontainer/Dockerfile` | development environment, never deployed; the base image is pinned by digest, and pinning each Debian package would break rebuilds whenever the archive moves on |

## Alternatives considered

- **App registration with a client secret in CI variables** — the long-lived credential ADR-0008 rules out.
- **Flexible federated credentials** (wildcard subjects for tags or all branches) — preview; avoided at the root of trust.
- **Deploy identity with "Role Based Access Control Administrator"** (conditioned to a few roles) — would let Terraform manage role assignments, but a stolen token could still assign the allowed roles, including access to secrets. Assigning roles once by hand removes that path.
- **Pulling images from GitLab's registry** — needs a stored deploy token; see above.
- **Azure Firewall or NAT gateway for egress** — filtering by domain name would allow a single external LLM provider, but costs far more than everything else here together. Not needed while no app needs the internet.
- **Germany West Central** — data in Germany; West Europe chosen for price and feature availability. Both are in the EU.

## Consequences

- Positive: no Azure credential exists anywhere in GitLab; a token lives minutes and only `main` of this project can obtain one.
- Positive: the pipeline cannot escalate its own access or weaken the guarded settings; changes to identities, roles and policies need the Owner and the bootstrap.
- Negative: the network security group applies to the whole subnet, so both apps share one egress policy; per-app policies would need two environments.
- Negative: whoever can deploy can run code with the runtime identity and therefore read the app's secrets. This is inherent to any deployment right; it is limited by branch protection on `main` and the manual apply, and Key Vault's audit log records every read (task 2).
- Negative: roles are assigned on the resource group, not on the individual registry and vault, because those do not exist yet when the bootstrap runs. The group contains only this project.
- Negative: no deployment approvals in the GitLab sense (Premium); the manual job is the approval.
- Negative: fixed costs of a few euros per month, mostly the container registry, which runs whether or not the apps do. No tear-down from the pipeline until the layer split ([#11](https://gitlab.com/clenkasoft/secure-llm-gateway/-/issues/11)).
- Follow-ups: platform and app layers in separate states and resource groups, with a tear-down job for the apps ([#11](https://gitlab.com/clenkasoft/secure-llm-gateway/-/issues/11)). A separate identity for `plan` with read-only rights would need a second subject, i.e. flexible federated credentials; revisit when they are generally available.
