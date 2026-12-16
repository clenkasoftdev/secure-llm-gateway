# ADR-0014: Deployment to Azure Container Apps

- **Status:** Proposed (written alongside milestone v0.7.0; accepted at its release)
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

### Planned for the following tasks

- **Images through Azure Container Registry.** The pipeline verifies the cosign signature and copies the image by digest, signature included, into ACR; the apps pull with `id-slg-runtime` (`AcrPull`). Pulling directly from GitLab's private registry would need a deploy token stored in Azure: a long-lived credential.
- **Secrets from Key Vault as files.** Container Apps references Key Vault secrets with the runtime identity and mounts them as files; the gateway reads them with key-per-file configuration exactly as under `docker compose`. Unversioned references pick up a new version within 30 minutes, so the pepper can be rotated without a deployment. Secret names must be checked against Container Apps' naming rules; if `__` is not allowed, the gateway gets a different key delimiter.
- **Egress restricted by a network security group.** Outbound only to what the platform needs (Microsoft's registries, Entra ID, Azure Monitor, our registry and its storage, Key Vault); everything else to the internet is denied. With the Mock provider neither app needs the internet, so in Azure the gateway has no route out either. Azure OpenAI can later be reached through a private endpoint without opening the internet.
- **Manual approval.** `plan` runs automatically on `main` and is shown in the job log; `apply` is a manual job that applies exactly that saved plan. GitLab's environment approvals (ADR-0008) are a Premium feature. A manual `destroy` job removes everything Terraform manages.
- **Real client addresses.** The gateway trusts the forwarded headers of the Container Apps ingress, so the per-IP rate limit for unauthenticated requests sees the client, not the ingress.
- **Checks without Azure access in merge requests:** `terraform fmt -check`, `validate`, a provider lock file with hashes, and GitLab's IaC scanning evaluated by the security gate.
- **Terraform** rather than OpenTofu: the common choice in Azure projects; the CI image is pinned by digest and kept current by Renovate.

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
- Negative: fixed costs of a few euros per month, mostly the container registry; the `destroy` job and a fresh `apply` allow tearing everything down in between.
- Follow-ups: a separate identity for `plan` with read-only rights would need a second subject, i.e. flexible federated credentials; revisit when they are generally available.
