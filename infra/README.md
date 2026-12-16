# Infrastructure (Azure)

Terraform for the Azure deployment of both services ([ADR-0014](../docs/adr/0014-azure-container-apps-deployment.md)). The pipeline deploys from `main` without any stored Azure credential: GitLab issues a short-lived OIDC token, Entra ID exchanges it for an access token of the managed identity `id-slg-deploy` ([ADR-0008](../docs/adr/0008-keyless-deploy-gitlab-oidc.md)).

```
infra/
└── bootstrap/
    ├── gitlab-oidc-subject.sh   # once: GitLab ID tokens with an immutable subject
    └── bootstrap.sh             # once: Azure setup by a subscription Owner
```

## What lives where

| Resource group | Contents | Managed by |
|---|---|---|
| `rg-slg-tfstate` | Terraform state (storage account, container `tfstate`), identity `id-slg-deploy` and its GitLab trust | `bootstrap.sh`, protected by a delete lock |
| `rg-slg-prod` | Everything the services run on; identity `id-slg-runtime` | resources: Terraform (pipeline); group, identity, roles: `bootstrap.sh` |

| Identity | Used by | Roles |
|---|---|---|
| `id-slg-deploy` | GitLab pipeline on `main` | `Contributor` and `AcrPush` on `rg-slg-prod`; `Storage Blob Data Contributor` on the state container. **No** right to assign roles. |
| `id-slg-runtime` | both container apps | `AcrPull` and `Key Vault Secrets User` on `rg-slg-prod` |
| you | setting secrets | `Key Vault Secrets Officer` on `rg-slg-prod` (in addition to Owner) |

All role assignments are made once by the bootstrap. The pipeline can change resources in `rg-slg-prod`, but cannot grant itself or anyone else access.

Built-in Azure Policies with effect **Deny** on `rg-slg-prod` stop the pipeline from weakening settings it could otherwise change as `Contributor`. It cannot remove them: policy assignments need rights it does not have.

| Assignment | Rejects |
|---|---|
| `deny-acr-admin-user` | a container registry with the admin account (a static password) enabled |
| `deny-acr-anonymous` | anonymous pulls from the registry |
| `deny-kv-access-pol` | a Key Vault using access policies instead of RBAC (with access policies, `Contributor` could grant itself secret access) |
| `deny-ca-no-identity` | a container app without a managed identity |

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

### What it creates

- **Resource providers** registered on the subscription (`Microsoft.App`, `Microsoft.ContainerRegistry`, `Microsoft.KeyVault`, `Microsoft.Network`, …): the deploy identity has no subscription-wide rights to do that itself.
- **State storage** without account keys (Entra ID only), without public blob access, TLS 1.2 minimum, with versioning and 30 days of soft delete.
- **`id-slg-deploy`** with one federated credential: issuer `https://gitlab.com`, subject `project_id:<id>:ref_type:branch:ref:main`, audience `api://AzureADTokenExchange`. Only pipelines on `main` of this project can use it; merge request pipelines never get an Azure token.
- **`id-slg-runtime`** for the apps, the role assignments and the policy assignments listed above.
- **A `CanNotDelete` lock** on `rg-slg-tfstate`.

## Changing or removing the bootstrap

The lock blocks every delete in `rg-slg-tfstate`, including deleting the federated credential or a role assignment there. To change something deliberately:

```bash
az lock delete --name protect-state --resource-group rg-slg-tfstate
# ... change ...
bash infra/bootstrap/bootstrap.sh <subscription-id> <gitlab-project-id>   # puts the lock back
```

To remove everything: first destroy the Terraform-managed resources (pipeline job `destroy`), then delete the lock and both resource groups.
