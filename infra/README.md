# Infrastructure (Azure)

Terraform for the Azure deployment of both services ([ADR-0014](../docs/adr/0014-azure-container-apps-deployment.md)), in two layers with their own state and resource group ([ADR-0015](../docs/adr/0015-platform-and-app-layers.md)). The pipeline deploys from `main` without any stored Azure credential: GitLab issues a short-lived OIDC token, Entra ID exchanges it for an access token of the managed identity `id-slg-deploy` ([ADR-0008](../docs/adr/0008-keyless-deploy-gitlab-oidc.md)).

```
infra/
├── bootstrap/
│   ├── gitlab-oidc-subject.sh   # once: GitLab ID tokens with an immutable subject
│   └── bootstrap.sh             # Azure setup by a subscription Owner (idempotent)
├── tools/
│   ├── azure-key.sh             # the gateway's pepper and API key into Key Vault
│   └── registry-orphans.sh      # finds (and on request deletes) orphaned signature tags in GitLab's registry
├── platform/                    # long-lived: everything the apps run on (state platform.tfstate)
│   ├── versions.tf, providers.tf, main.tf, variables.tf, outputs.tf
│   ├── network.tf               # VNet, delegated subnet, NSG with the outbound allow list
│   ├── registry.tf              # Azure Container Registry (Basic)
│   ├── keyvault.tf              # Key Vault (RBAC) and its audit log
│   ├── monitoring.tf            # Log Analytics workspace, Application Insights (Entra ID only)
│   ├── openai.tf                # Azure OpenAI account and model deployment
│   ├── environment.tf           # removed blocks: the environment moved to apps/ (ADR-0018)
│   └── .terraform.lock.hcl      # exact provider version and hashes
└── apps/                        # on demand: environment and the two apps (state apps.tfstate)
    ├── versions.tf, providers.tf, variables.tf, outputs.tf
    ├── main.tf                  # finds the platform by name, never reads its state
    ├── environment.tf           # Container Apps environment in the platform's subnet, and its logs
    ├── apps.tf                  # gateway (public, calls Azure OpenAI) and guardrails (internal)
    └── .terraform.lock.hcl
```

Step-by-step instructions for building everything from zero, tearing it down and rebuilding parts: [docs/runbooks/azure-from-scratch.md](../docs/runbooks/azure-from-scratch.md).

## What lives where

| Resource group | Contents | Managed by |
|---|---|---|
| `rg-slg-tfstate` | Terraform state (storage account, container `tfstate`), identity `id-slg-deploy` and its GitLab trust | `bootstrap.sh`, protected by a delete lock |
| `rg-slg-prod-platform` | Platform: network, registry, Key Vault, logs, Azure OpenAI with its model deployment; identity `id-slg-runtime` | resources: Terraform (pipeline); group, identity, roles: `bootstrap.sh` |
| `rg-slg-prod-apps` | The Container Apps environment (in the platform's subnet) and the two container apps, only while a test session runs ([ADR-0018](../docs/adr/0018-environment-on-demand.md)) | resources: Terraform (pipeline); group and roles: `bootstrap.sh` |

Platform resources carry `prevent_destroy`: registry, Key Vault, workspace and the Azure OpenAI account. A change that would delete or replace one of them stops the plan instead. The apps find the platform by its resource names (subnet, and the one registry, vault, workspace and Azure OpenAI account in the platform group), not by reading its Terraform state. They read only names, IDs and endpoints: data sources that would store keys in the apps state are avoided or guarded (`infra/apps/main.tf`).

| Identity | Used by | Roles |
|---|---|---|
| `id-slg-deploy` | GitLab pipeline on `main` | `Contributor` on `rg-slg-prod-platform` and `rg-slg-prod-apps`; `AcrPush` on `rg-slg-prod-platform`; `Storage Blob Data Contributor` on the state container. **No** right to assign roles. |
| `id-slg-runtime` | both container apps | `AcrPull`, `Key Vault Secrets User`, `Monitoring Metrics Publisher` (telemetry to Application Insights) and `Cognitive Services OpenAI User` (inference calls to Azure OpenAI, ADR-0017) on `rg-slg-prod-platform` |
| you | setting secrets | `Key Vault Secrets Officer` on `rg-slg-prod-platform` (in addition to Owner) |

All role assignments are made once by the bootstrap. The pipeline can change resources in both groups, but cannot grant itself or anyone else access.

Built-in Azure Policies with effect **Deny** stop the pipeline from weakening settings it could otherwise change as `Contributor`. It cannot remove them: policy assignments need rights it does not have.

| Assignment | Rejects |
|---|---|
| `deny-acr-admin-user` | a container registry with the admin account (a static password) enabled |
| `deny-acr-anonymous` | anonymous pulls from the registry |
| `deny-kv-access-pol` | a Key Vault using access policies instead of RBAC (with access policies, `Contributor` could grant itself secret access) |
| `deny-appi-local-auth` | Application Insights accepting telemetry without Entra ID (local authentication with the instrumentation key) |
| `deny-ai-local-auth` | an Azure AI services account (Azure OpenAI) that accepts API keys instead of Entra ID only |
| `deny-ca-no-identity` | a container app without a managed identity (on both groups) |

All but `deny-ca-no-identity` are assigned on `rg-slg-prod-platform`, where registry, Key Vault, Application Insights and Azure OpenAI live.

## Bootstrap

Prerequisites: Azure CLI, `curl` and `python3`, an account that is Owner of the subscription and Maintainer or Owner of the GitLab project. In WSL:

**1. Immutable subject for GitLab's ID tokens.** By default the token's subject starts with the project *path*. A path can be renamed, transferred and later registered by someone else, who would then match the trust. With this setting the subject starts with the numeric project ID, which is never reused:

```bash
bash infra/bootstrap/gitlab-oidc-subject.sh
```

It asks for a personal access token with scope `api` (create it with a one-day expiry and revoke it afterwards) and prints the project ID. The token is read without echo; it ends up neither in the shell history nor in the process list. After this, ID tokens of `main` have the subject `project_id:<id>:ref_type:branch:ref:main`. Cosign signing is not affected: it identifies the pipeline by `ci_config_ref_uri`, not by the subject. Check that the next `main` pipeline's `sign-*-image` jobs stay green.

**2. Azure:**

```bash
az config set core.collect_telemetry=no     # once per machine
az login
bash infra/bootstrap/bootstrap.sh <subscription-id> <gitlab-project-id>
```

The script is idempotent; running it again changes nothing that already exists. If the federated credential already exists with a different subject, it stops instead of re-pointing the trust. At the end it prints four values. Add them in GitLab under **Settings → CI/CD → Variables**, each **Protected** (only pipelines on protected branches receive them) and **Visible** (they are identifiers, not secrets):

| Variable | Meaning |
|---|---|
| `AZURE_TENANT_ID` | Entra ID tenant |
| `AZURE_SUBSCRIPTION_ID` | target subscription |
| `AZURE_CLIENT_ID` | client ID of `id-slg-deploy` |
| `TF_STATE_ACCOUNT` | storage account holding the Terraform state |

After the first `platform-apply`, one more, from its output `registry_login_server` (same settings). It changes only when the platform is rebuilt in a new resource group:

| Variable | Meaning |
|---|---|
| `AZURE_REGISTRY` | login server of the Azure container registry, e.g. `crslg1234abcd.azurecr.io` |

### What it creates

- **Resource providers** registered on the subscription (`Microsoft.App`, `Microsoft.ContainerRegistry`, `Microsoft.KeyVault`, `Microsoft.Network`, …): the deploy identity has no subscription-wide rights to do that itself.
- **State storage** without account keys (Entra ID only), without public blob access, TLS 1.2 minimum, with versioning and 30 days of soft delete. A lifecycle rule deletes previous state versions after 90 days; the current version of a state is never touched.
- **`id-slg-deploy`** with one federated credential: issuer `https://gitlab.com`, subject `project_id:<id>:ref_type:branch:ref:main`, audience `api://AzureADTokenExchange`. Only pipelines on `main` of this project can use it; merge request pipelines never get an Azure token.
- **The resource groups** `rg-slg-prod-platform` and `rg-slg-prod-apps`. They are not managed by Terraform: the deploy identity has no subscription-wide rights to create them.
- **`id-slg-runtime`** for the apps, in the platform group, so that tearing down the apps keeps it and its roles; the role assignments and the policy assignments listed above.
- **A `CanNotDelete` lock** on `rg-slg-tfstate`.

## Pipeline

| Job | When | Azure access | What it does |
|---|---|---|---|
| `infra-check` | merge requests that touch `infra/` or the CI file, and `main` | none | `terraform fmt -check`; `init -backend=false` and `validate` for both layers |
| `platform-plan` | every `main` pipeline | `id-slg-deploy` via OIDC | plan of the platform against its real state; saved as an artifact (Developer access only, 1 day) |
| `platform-apply` | `main`, **manual** | `id-slg-deploy` via OIDC | applies exactly the saved plan after the security gate; then checks that a new plan is empty |
| `publish-*-image` | every `main` pipeline, after signing | `id-slg-deploy` via OIDC (`AcrPush`) | verifies the signature, copies image, signature and SBOM attestation by digest to the registry in `AZURE_REGISTRY`, verifies there again |
| `apps-plan` | every `main` pipeline, after publishing | `id-slg-deploy` via OIDC | plan of the environment and the apps with the images just published (by digest); saved as an artifact |
| `apps-apply` | `main`, **manual** | `id-slg-deploy` via OIDC | applies exactly the saved plan after the security gate; then checks that a new plan is empty and that the gateway's public `/healthz` answers |
| `apps-destroy` | `main`, **manual** | `id-slg-deploy` via OIDC | removes the two apps and their environment, nothing else; refuses unless started with the input `confirm` set to `destroy` |

The approval is the manual start of an apply: read the plan in the log of the matching plan job first. Terraform refuses a saved plan if the state changed since it was made. All jobs against Azure share one GitLab resource group (`azure-prod`), so they never run at the same time.

The two layers are independent in the pipeline: `apps-plan` does not wait for `platform-apply`, so a normal release needs one approval, not two. When both layers change in the same pipeline, or on the first build, apply the platform first and then retry `apps-plan`.

## Secrets for the gateway

Terraform creates the vault, never its contents. After the first `platform-apply`, in WSL:

```bash
eval "$(bash infra/tools/azure-key.sh)"        # client ID "local-dev"; $KEY is set in this shell
```

The script opens the vault's firewall for your current IPv4 address only while it runs, keeps an existing pepper (`--rotate-pepper` replaces it and invalidates all keys), stores a new API key's ID, client ID and hash, and prints the key once. Running it again replaces the key. Details and alternatives: ADR-0014.

## Working locally

No Terraform installation needed; Docker in WSL runs the same version as CI:

```bash
tf() { docker run --rm -v "$PWD/infra":/w -w /w -e CHECKPOINT_DISABLE=1 hashicorp/terraform:1.17.3 "$@"; }
tf fmt -recursive                                                      # format both layers
tf -chdir=platform init -backend=false && tf -chdir=platform validate  # what infra-check runs,
tf -chdir=apps init -backend=false && tf -chdir=apps validate          # once per layer
tf -chdir=platform providers lock -platform=linux_amd64                # after a provider version change,
tf -chdir=apps providers lock -platform=linux_amd64                    # in both layers
```

Plans and applies only run in the pipeline: locally you have no access to the state, on purpose.

## Changing or removing the bootstrap

The lock blocks every delete in `rg-slg-tfstate`, including deleting the federated credential or a role assignment there. To change something deliberately:

```bash
az lock delete --name protect-state --resource-group rg-slg-tfstate
# ... change ...
bash infra/bootstrap/bootstrap.sh <subscription-id> <gitlab-project-id>   # puts the lock back
```

To remove everything: see the runbook, *Tear down everything*.

### Temporary access to the state

Only `id-slg-deploy` can read or write the state. If you ever need to look at or clean up the state container yourself, give yourself a role on that container only, and remove it again afterwards. Creating the assignment works despite the lock; **removing it needs the lock lifted for a moment**:

```bash
scope="$(az storage account show -n <state-account> -g rg-slg-tfstate --query id -o tsv)/blobServices/default/containers/tfstate"
me=$(az ad signed-in-user show --query id -o tsv)
az role assignment create --assignee-object-id "$me" --assignee-principal-type User \
  --role "Storage Blob Data Contributor" --scope "$scope" --output none
# ... wait a few minutes for the role to take effect, then use --auth-mode login ...
az lock delete --name protect-state --resource-group rg-slg-tfstate \
  && az role assignment delete --assignee "$me" --role "Storage Blob Data Contributor" --scope "$scope"
az lock create --name protect-state --resource-group rg-slg-tfstate --lock-type CanNotDelete \
  --notes "Terraform state and deploy identity of secure-llm-gateway" --output none
```

The last command runs on its own line, so the lock comes back even if removing the role fails.

## Test sessions: start and stop

**The environment is the cost, not the apps.** Both apps scale to zero replicas when idle (10 minutes after the last request) and then cost nothing. The Container Apps environment does not: in a virtual network, Azure keeps a Standard load balancer and two public IPs for it in its managed group (`ME_cae-slg-prod_…`), about 20 EUR a month whether anything runs or not. Earlier versions of this README said the environment costs nothing without replicas; Cost Management showed otherwise. So the environment exists only during test sessions ([ADR-0018](../docs/adr/0018-environment-on-demand.md)). What stays costs little or nothing idle: the registry (Basic, a fixed daily rate), Key Vault, network, logs within their cap, Azure OpenAI (pay per token).

- **Stop:** pipeline job `apps-destroy` with the input `confirm` = `destroy`. Removes both apps and the environment, with its load balancer and public IPs; 20 minutes or more.
- Both take long enough to need the jobs' 60-minute timeout, and each session costs CI runner minutes (roughly 30 to 45 for start and stop). If a job ends at its timeout anyway, see the runbook, part B.
- **Start:** **Run pipeline** on `main`, then `apps-apply` once `apps-plan` shows the environment and both apps as created. 10 to 20 minutes, mostly the environment. The job's last line is the new URL (`Gateway healthy: https://gateway.<domain>`): **the domain is new with every start.**
- **Take the public endpoint offline quickly**, e.g. during an incident (as Owner, in WSL): `az containerapp ingress disable --name gateway --resource-group rg-slg-prod-apps`. The next `apps-plan` shows the ingress as a change, and `apps-apply` restores it. Or stop the session with `apps-destroy`.
- **Remove the platform:** not from the pipeline; an Owner action in the runbook. The Key Vault cannot be deleted for good for 90 days, and before a rebuild an Owner recovers it, secrets included (the deploy identity has no rights on deleted vaults).
