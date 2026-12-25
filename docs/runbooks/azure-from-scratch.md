# Runbook: Azure from scratch

How to build the Azure deployment from nothing, tear it down and rebuild parts of it. Background and reasons: [infra/README.md](../../infra/README.md), [ADR-0014](../adr/0014-azure-container-apps-deployment.md), [ADR-0015](../adr/0015-platform-and-app-layers.md).

| Part | What | Last run |
|---|---|---|
| [A](#a-build-from-zero) | Build from zero: bootstrap, platform, secrets, apps | 2026-12-19 (v0.7.1), from A2; A1 done earlier |
| [B](#b-tear-down-and-rebuild-the-apps) | Tear down and rebuild the apps | 2026-12-19 (v0.7.1) |
| [C](#c-tear-down-everything) | Tear down everything, and rebuild after it | not yet |

Update the *Last run* column whenever you follow a part, and fix this document where reality differed.

## Before you start

- **Who:** an account that is **Owner** of the Azure subscription and **Maintainer** (or Owner) of the GitLab project.
- **Where:** WSL, in a clone of the repository on `main`. Never in the dev container: it has no Azure CLI and no Docker by design.
- **Tools:** Azure CLI, `curl`, `python3`, `openssl`. Azure CLI telemetry off, once per machine: `az config set core.collect_telemetry=no`.
- **Values you need:** the subscription ID and the GitLab project ID (`89643401`).
- **Pipelines "on main"** come from a merge, or from **Build → Pipelines → Run pipeline** with branch `main` (no commit needed). Both sign, publish and offer the apply jobs.
- **Time:** about 45 minutes for part A, most of it waiting for Azure.

---

## A. Build from zero

### A1. Immutable subject for GitLab's ID tokens (once per GitLab project)

A setting of the GitLab project, independent of Azure: skip it if it was done before (running it again is harmless).

```bash
bash infra/bootstrap/gitlab-oidc-subject.sh
```

It asks for a personal access token with scope `api`: create it with a one-day expiry, revoke it right afterwards.

### A2. Bootstrap

```bash
az login
bash infra/bootstrap/bootstrap.sh <subscription-id> 89643401
```

**Check:**

```bash
az group list --query "[?starts_with(name,'rg-slg')].name" -o tsv
az role assignment list --resource-group rg-slg-prod-platform --query "[].roleDefinitionName" -o tsv
az role assignment list --resource-group rg-slg-prod-apps --query "[].roleDefinitionName" -o tsv
az policy assignment list --resource-group rg-slg-prod-platform --query "[].name" -o tsv
az policy assignment list --resource-group rg-slg-prod-apps --query "[].name" -o tsv
```

| Expect | |
|---|---|
| Groups | `rg-slg-tfstate`, `rg-slg-prod-platform`, `rg-slg-prod-apps` |
| Roles, platform | `Contributor`, `AcrPush`, `AcrPull`, `Key Vault Secrets User`, `Monitoring Metrics Publisher`, `Key Vault Secrets Officer` |
| Roles, apps | `Contributor` |
| Policies, platform | `deny-acr-admin-user`, `deny-acr-anonymous`, `deny-kv-access-pol`, `deny-appi-local-auth`, `deny-ca-no-identity` |
| Policies, apps | `deny-ca-no-identity` |

### A3. CI/CD variables

The bootstrap prints four values. In GitLab, **Settings → CI/CD → Variables**, each **Protected** and **Visible** (identifiers, not secrets). Create them, or check that existing ones match: `AZURE_CLIENT_ID` changes only if `rg-slg-tfstate` was deleted (part C).

`AZURE_TENANT_ID` · `AZURE_SUBSCRIPTION_ID` · `AZURE_CLIENT_ID` · `TF_STATE_ACCOUNT`

### A4. Platform

Start a pipeline on `main` (merge, or **Run pipeline**). In it:

1. `platform-plan`: read its log. On a first build: **creates** VNet, subnet, NSG and its association, registry, Key Vault and its diagnostic setting, workspace, Application Insights, the Azure OpenAI account, its model deployment and its diagnostic setting. Nothing to change or destroy.
2. Start **`platform-apply`** by hand. A few minutes. It ends with the check that a new plan is empty.
3. Note from the end of its log (`Outputs:`): `registry_login_server`.

On a first build the publish jobs of this pipeline fail (no registry yet, or `AZURE_REGISTRY` still names an old one), and `apps-plan` is skipped. That is expected; A6 retries them.

### A5. Registry variable

Set `AZURE_REGISTRY` (Protected, Visible) to `registry_login_server` from A4, e.g. `crslg1234abcd.azurecr.io`. It changes only when the platform resource group is new under a different name.

### A6. Secrets

```bash
eval "$(bash infra/tools/azure-key.sh)"     # $KEY is set in this shell; keep it somewhere safe
```

The script opens the vault's firewall for your IPv4 address while it runs and closes it again. After a recovered vault (part C) the pepper and the old key are still there: the script keeps the pepper and replaces the key.

**Do this before A7.** A new revision reads the current values at its start. Changing a secret later takes effect only after Container Apps has refreshed its Key Vault references (up to 30 minutes) **and** the gateway's revision has restarted; a restart alone does not fetch them sooner.

`compose-key.sh` (local) also sets `$KEY`, for a different gateway with a different pepper: a `401` from Azure usually means the shell holds the local key. Keep the Azure key under its own name, e.g. `AZ_KEY=$KEY` right after the `eval`, and use that below.

### A7. Apps

In the same pipeline as A4: **Retry** `publish-gateway-image` and `publish-guardrails-image`. A retried job reads the CI variables anew, so it now copies to the new registry. Then:

1. `apps-plan` runs by itself: **creates** the Container Apps environment and its diagnostic setting, `guardrails` and `gateway`.
2. Start **`apps-apply`** by hand. 10 to 20 minutes, mostly the environment. It ends with the empty-plan check and `Gateway healthy: https://gateway.<domain>`; `Outputs:` lists `gateway_url` and `environment_default_domain`.

If `apps-plan` stays skipped, or the pipeline is too old to retry (artifacts expired), start a new one with **Run pipeline**: `platform-plan` then shows no changes, and publish and apps run normally.

### A8. Smoke test

```bash
domain=<environment_default_domain from A7>     # new with every start of the environment
url=https://gateway.$domain
curl -s -w '\nHTTP %{http_code}\n' "$url/v1/chat" -H "Authorization: Bearer $KEY" -H "Content-Type: application/json" \
  -d '{"messages":[{"role":"user","content":"Mail jane@example.com, IBAN DE89 3704 0044 0532 0130 00"}]}'
curl -s -o /dev/null -w '%{http_code}\n' "$url/v1/chat" -X POST                                  # no key
curl -s -o /dev/null -w '%{http_code}\n' "http://gateway.$domain/healthz"                       # plain HTTP
curl -s -o /dev/null -w '%{http_code}\n' "https://guardrails.$domain/healthz"
```

The first request after the start or after 10 idle minutes waits for both apps to start, about 70 seconds.

| Expect | |
|---|---|
| Request with key | `200` with the model's answer; `guardrails.input` lists `EMAIL` and `IBAN`: the model saw `<EMAIL_1>` and `<IBAN_1>`, never the values |
| Without key | `401` |
| Plain HTTP | `301` (redirect to HTTPS) |
| Guardrails from outside | `404`: internal ingress only |

**Telemetry**, a few minutes later, in the Azure portal: Application Insights `appi-slg-prod` → **Logs**:

```kusto
union requests, dependencies
| where timestamp > ago(15m)
| project timestamp, itemType, name, resultCode, cloud_RoleName, operation_Id
| order by timestamp desc
```

Expect, per chat request, rows from `[secure-llm-gateway]/gateway` and `secure-llm-gateway.guardrails` with the **same** `operation_Id`: `POST /v1/chat`, two `guardrails.inspect` with `POST /v1/inspect` on both sides, `inspect` and `chat`. The **Application map** shows gateway → guardrails. If nothing arrives, check the role `Monitoring Metrics Publisher` (A2): without it Application Insights refuses the data.

---

## B. Stop and start a test session

The environment and both apps exist only while you test ([ADR-0018](../adr/0018-environment-on-demand.md)): the environment's load balancer and public IPs cost about 20 EUR a month even with no replica running. Registry, Key Vault, network, logs and Azure OpenAI stay.

1. **Stop:** in any pipeline on `main`, open **`apps-destroy`** by its name (not the play button), set the input **`confirm`** to `destroy`, and select **Run job**. With the default (`no`) the job refuses. Removing the environment takes 20 minutes or more.
2. **Check**, as Owner in WSL: both commands print nothing.
   ```bash
   az resource list --resource-group rg-slg-prod-apps --query "[].name" -o tsv
   az group list --query "[?starts_with(name, 'ME_cae-slg-prod')].name" -o tsv   # the environment's managed group
   ```
3. **Start:** **Run pipeline** on `main`, then `apps-plan` (creates the environment and both apps) and **`apps-apply`**, as in A7. Then A8, with the **new** domain.

**If an apply or destroy job ends at its timeout** (`execution took longer than …`): Terraform stops waiting, but Azure finishes the operation it started, and the state still describes the moment before. Do **not** retry the job: its saved plan is stale. Instead:

1. Wait until Azure is done, as Owner in WSL. For the environment, this prints nothing once it is gone:
   ```bash
   az resource list --resource-type Microsoft.App/managedEnvironments --query "[].{name:name, group:resourceGroup, state:properties.provisioningState}" -o table
   ```
2. **Run pipeline** on `main`. Its plans read Azure anew: a resource that is gone is dropped from the state, one that was half created shows up as a change. Read the plan, then apply.

---

## C. Tear down everything

As Owner, by hand: no pipeline job can do this, on purpose.

```bash
az group delete --name rg-slg-prod-apps          # first the environment and the apps: they use the platform's subnet
az group delete --name rg-slg-prod-platform      # everything else, id-slg-runtime, roles, policies
az keyvault list-deleted --query "[].name" -o tsv
```

The vault is now **soft-deleted**: with purge protection nobody can delete it for good, and its name stays reserved for 90 days. The Log Analytics workspace is soft-deleted for 14 days. Nothing of this costs money.

Optionally also the trust and the state (then `AZURE_CLIENT_ID` changes in A3):

```bash
az lock delete --name protect-state --resource-group rg-slg-tfstate
az group delete --name rg-slg-tfstate
```

### Rebuild after C

*Not yet run: the steps follow from how Azure and Terraform behave, but have not been tested end to end. Expect to correct this part the first time.*

1. **A2** (bootstrap) and **A3** (variables).
2. **Recover the vault** within the 90 days, as Owner: the deploy identity has no rights on deleted vaults.
   ```bash
   az keyvault recover --name <vault from list-deleted>
   ```
   It comes back into `rg-slg-prod-platform` with its secrets and its firewall. Without this step `platform-apply` fails: the vault's name is still reserved.
3. **A4 to A8.** Terraform's state still lists the deleted resources; the plan notices that they are gone and creates them again, except the recovered vault. The workspace comes back from soft delete when it is created under the same name. A7 creates the environment and the apps again, under a new domain. The registry is new and empty, under the same name: `AZURE_REGISTRY` stays.

If `rg-slg-tfstate` was deleted too, the state is gone as well, and the plan creates everything; the recovered vault then exists outside Terraform's knowledge and must be imported first (`terraform import`, not covered here). Prefer keeping `rg-slg-tfstate`.
