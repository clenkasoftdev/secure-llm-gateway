# Infrastructure (Azure)

Terraform for the Azure deployment of both services ([ADR-0014](../docs/adr/0014-azure-container-apps-deployment.md)). The pipeline deploys from `main` without any stored Azure credential: GitLab issues a short-lived OIDC token, Entra ID exchanges it for an access token of the managed identity `id-slg-deploy` ([ADR-0008](../docs/adr/0008-keyless-deploy-gitlab-oidc.md)).

```
infra/
├── bootstrap/
│   ├── gitlab-oidc-subject.sh   # once: GitLab ID tokens with an immutable subject
│   └── bootstrap.sh             # once: Azure setup by a subscription Owner
├── tools/
│   └── azure-key.sh             # the gateway's pepper and API key into Key Vault
├── versions.tf, providers.tf    # Terraform and azurerm versions, state backend, provider settings
├── main.tf, variables.tf        # lookups of what the bootstrap created, names, inputs
├── network.tf                   # VNet, delegated subnet, NSG with the outbound allow list
├── registry.tf                  # Azure Container Registry (Basic)
├── keyvault.tf                  # Key Vault (RBAC) and its audit log
├── monitoring.tf                # Log Analytics workspace
├── environment.tf               # Container Apps environment and its logs
├── apps.tf                      # the two container apps: gateway (public), guardrails (internal)
├── outputs.tf
└── .terraform.lock.hcl          # exact provider version and hashes
```

## What lives where

| Resource group | Contents | Managed by |
|---|---|---|
| `rg-slg-tfstate` | Terraform state (storage account, container `tfstate`), identity `id-slg-deploy` and its GitLab trust | `bootstrap.sh`, protected by a delete lock |
| `rg-slg-prod-platform` | Platform: network, registry, Key Vault, logs, Container Apps environment; identity `id-slg-runtime` | resources: Terraform (pipeline); group, identity, roles: `bootstrap.sh` |
| `rg-slg-prod-apps` | The two container apps | resources: Terraform (pipeline); group and roles: `bootstrap.sh` |

*Migration in progress (#11, ADR-0015):* until the Terraform split lands, v0.7.0 still runs in the former single group `rg-slg-prod`, which is then deleted.

| Identity | Used by | Roles |
|---|---|---|
| `id-slg-deploy` | GitLab pipeline on `main` | `Contributor` on `rg-slg-prod-platform` and `rg-slg-prod-apps`; `AcrPush` on `rg-slg-prod-platform`; `Storage Blob Data Contributor` on the state container. **No** right to assign roles. |
| `id-slg-runtime` | both container apps | `AcrPull` and `Key Vault Secrets User` on `rg-slg-prod-platform` |
| you | setting secrets | `Key Vault Secrets Officer` on `rg-slg-prod-platform` (in addition to Owner) |

All role assignments are made once by the bootstrap. The pipeline can change resources in both groups, but cannot grant itself or anyone else access.

Built-in Azure Policies with effect **Deny** stop the pipeline from weakening settings it could otherwise change as `Contributor`. It cannot remove them: policy assignments need rights it does not have.

| Assignment | Rejects |
|---|---|
| `deny-acr-admin-user` | a container registry with the admin account (a static password) enabled |
| `deny-acr-anonymous` | anonymous pulls from the registry |
| `deny-kv-access-pol` | a Key Vault using access policies instead of RBAC (with access policies, `Contributor` could grant itself secret access) |
| `deny-ca-no-identity` | a container app without a managed identity (on both groups) |

The first three are assigned on `rg-slg-prod-platform`, where registry and Key Vault live.

## Bootstrap (once)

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

After the first `infra-apply`, one more, from its output `registry_login_server` (same settings):

| Variable | Meaning |
|---|---|
| `AZURE_REGISTRY` | login server of the Azure container registry, e.g. `crslg1234abcd.azurecr.io` |

### What it creates

- **Resource providers** registered on the subscription (`Microsoft.App`, `Microsoft.ContainerRegistry`, `Microsoft.KeyVault`, `Microsoft.Network`, …): the deploy identity has no subscription-wide rights to do that itself.
- **State storage** without account keys (Entra ID only), without public blob access, TLS 1.2 minimum, with versioning and 30 days of soft delete.
- **`id-slg-deploy`** with one federated credential: issuer `https://gitlab.com`, subject `project_id:<id>:ref_type:branch:ref:main`, audience `api://AzureADTokenExchange`. Only pipelines on `main` of this project can use it; merge request pipelines never get an Azure token.
- **`id-slg-runtime`** for the apps, the role assignments and the policy assignments listed above.
- **A `CanNotDelete` lock** on `rg-slg-tfstate`.

## Pipeline

| Job | When | Azure access | What it does |
|---|---|---|---|
| `infra-check` | merge requests that touch `infra/` or the CI file, and `main` | none | `terraform fmt -check`, `init -backend=false`, `validate` |
| `publish-*-image` | every `main` pipeline, after signing | `id-slg-deploy` via OIDC (`AcrPush`) | verifies the signature, copies image, signature and SBOM attestation by digest to ACR, verifies there again |
| `infra-plan` | every `main` pipeline | `id-slg-deploy` via OIDC | plan against the real state, with the images just published (by digest); saved as an artifact (Developer access only, 1 day) |
| `infra-apply` | `main`, **manual** | `id-slg-deploy` via OIDC | applies exactly the saved plan; needs the security gate to have passed; then checks that a new plan is empty and that the gateway's public `/healthz` answers |

The approval is the manual start of `infra-apply`: read the plan in the log of `infra-plan` first. Terraform refuses a saved plan if the state changed since it was made. All jobs against Azure share one GitLab resource group (`azure-prod`), so they never run at the same time.

There is no tear-down job: see [Stopping and tearing down](#stopping-and-tearing-down).

## Secrets for the gateway

Terraform creates the vault, never its contents. After the first `infra-apply`, in WSL:

```bash
eval "$(bash infra/tools/azure-key.sh)"        # client ID "local-dev"; $KEY is set in this shell
```

The script opens the vault's firewall for your current IPv4 address only while it runs, keeps an existing pepper (`--rotate-pepper` replaces it and invalidates all keys), stores a new API key's ID, client ID and hash, and prints the key once. Running it again replaces the key. Details and alternatives: ADR-0014.

## Working locally

No Terraform installation needed; Docker in WSL runs the same version as CI:

```bash
tf() { docker run --rm -v "$PWD/infra":/w -w /w -e CHECKPOINT_DISABLE=1 hashicorp/terraform:1.17.3 "$@"; }
tf providers lock -platform=linux_amd64   # after a provider version change: refresh .terraform.lock.hcl
tf fmt -recursive                          # format
tf init -backend=false && tf validate      # what infra-check runs
```

Plans and applies only run in the pipeline: locally you have no access to the state, on purpose.

## Changing or removing the bootstrap

The lock blocks every delete in `rg-slg-tfstate`, including deleting the federated credential or a role assignment there. To change something deliberately:

```bash
az lock delete --name protect-state --resource-group rg-slg-tfstate
# ... change ...
bash infra/bootstrap/bootstrap.sh <subscription-id> <gitlab-project-id>   # puts the lock back
```

To remove everything: tear down `rg-slg-prod` as described below, then delete the lock and `rg-slg-tfstate`.

## Stopping and tearing down

There is no tear-down job in the pipeline. Platform and apps share one Terraform state, so `terraform destroy` would also remove the container registry, and the next pipeline could not publish its images and therefore not redeploy. Separating the two is planned in [#11](https://gitlab.com/clenkasoft/secure-llm-gateway/-/issues/11) (ADR-0014, *Tear-down*).

**Day to day there is nothing to stop.** Both apps scale to zero replicas when idle, and the environment on the Consumption plan costs nothing without replicas. The fixed cost is the registry.

**Taking the public endpoint offline**, e.g. during an incident (as Owner, in WSL):

```bash
az containerapp ingress disable --name gateway --resource-group rg-slg-prod
```

The next `infra-plan` shows the ingress as a change, and `infra-apply` restores it.

**Complete tear-down** (as Owner; untested, done by hand on purpose):

```bash
az group delete --name rg-slg-prod     # all resources, id-slg-runtime, its roles and the policy assignments
```

Afterwards Key Vault is soft-deleted, and purge protection keeps its name reserved for 90 days; the Log Analytics workspace is soft-deleted for 14 days. To rebuild: run `bootstrap.sh` again (resource group, identity, roles, policies), recover the vault with its secrets (`az keyvault recover --name <vault>`: the deploy identity has no rights on deleted vaults, which live at subscription scope), then run a `main` pipeline and its `infra-apply`. Terraform's state still lists the deleted resources; the plan notices they are gone and creates them again. The environment gets a new default domain, so the gateway's URL changes.
