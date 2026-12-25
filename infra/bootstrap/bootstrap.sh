#!/usr/bin/env bash
# One-time Azure bootstrap for secure-llm-gateway (ADR-0014, ADR-0015).
#
# Creates what the pipeline cannot create for itself: the resource groups, the Terraform state
# storage, the two managed identities, the GitLab trust (federated credential) and all role
# assignments. Everything else is Terraform, run by the pipeline.
#
# Three resource groups, one per lifecycle (ADR-0015):
#   rg-slg-tfstate        state and deploy identity; outlives everything, delete lock
#   rg-slg-prod-platform  platform: network, registry, Key Vault, logs, environment, runtime identity
#   rg-slg-prod-apps      the container apps; disposable, the only layer the pipeline tears down
#
# Run once, in WSL, signed in with an Owner of the subscription, after gitlab-oidc-subject.sh
# (which switches GitLab to the immutable subject and prints the project ID):
#   az login
#   bash infra/bootstrap/bootstrap.sh <subscription-id> <gitlab-project-id>
#
# Idempotent: running it again changes nothing that already exists and prints the same values.
# After a change to this script (e.g. a new resource group), simply run it again.
# No secret is created or printed: GitLab authenticates with short-lived OIDC tokens.
set -euo pipefail

subscription="${1:?usage: bootstrap.sh <subscription-id> <gitlab-project-id>}"
project_id="${2:?usage: bootstrap.sh <subscription-id> <gitlab-project-id>}"
case "$project_id" in ''|*[!0-9]*) echo "GitLab project ID must be a number: $project_id" >&2; exit 1 ;; esac

# ---- Names and trust ------------------------------------------------------------------------
location="westeurope"
state_rg="rg-slg-tfstate"          # state + deploy identity; never managed by Terraform
platform_rg="rg-slg-prod-platform" # platform layer (infra/platform) and the runtime identity
apps_rg="rg-slg-prod-apps"         # app layer (infra/apps): the two container apps
deploy_identity="id-slg-deploy"    # used by the pipeline (plan/apply)
runtime_identity="id-slg-runtime"  # used by the container apps (pull images, read secrets)
state_container="tfstate"

gitlab_issuer="https://gitlab.com"
# Exact subject, no wildcard: only pipelines of this project on the protected main branch
# get a token for the deploy identity. Merge request pipelines never touch Azure (ADR-0014).
# Led by the numeric project ID, not the path: a path can be renamed and later registered by
# someone else, an ID is never reused. Requires gitlab-oidc-subject.sh to have run first.
gitlab_subject="project_id:${project_id}:ref_type:branch:ref:main"
gitlab_audience="api://AzureADTokenExchange"

export AZURE_CORE_COLLECT_TELEMETRY=no   # no Azure CLI telemetry from this script
az account set --subscription "$subscription"
tenant="$(az account show --query tenantId -o tsv)"
me="$(az ad signed-in-user show --query id -o tsv)"

# Storage account names are global, 3-24 lowercase letters and digits. Derived from the
# subscription ID instead of random, so a second run finds the same account.
state_account="stslgtf$(printf '%s' "$subscription" | sha256sum | cut -c1-12)"

log() { printf '==> %s\n' "$*" >&2; }

# Role assignment only if it does not exist yet (az would fail or duplicate otherwise).
# Object IDs with an explicit principal type: no Microsoft Graph lookup, so a freshly created
# identity works before it has replicated through Entra ID.
assign() {  # assign <principal-id> <principal-type> <role> <scope>
  local existing
  # Filtered by principal ID in the query, not with --assignee, which looks the ID up in Graph.
  existing="$(az role assignment list --role "$3" --scope "$4" \
    --query "length([?principalId=='$1'])" -o tsv)"
  if [ "$existing" = "0" ]; then
    log "role '$3' for $1 on ${4##*/}"
    az role assignment create --assignee-object-id "$1" --assignee-principal-type "$2" \
      --role "$3" --scope "$4" --output none
  fi
}

# ---- Resource providers (subscription scope; the deploy identity cannot register them) -------
# Microsoft.Insights: Application Insights and the diagnostic settings (ADR-0016).
# Microsoft.CognitiveServices: Azure OpenAI (ADR-0017).
for ns in Microsoft.App Microsoft.OperationalInsights Microsoft.Insights Microsoft.ContainerRegistry \
          Microsoft.KeyVault Microsoft.Network Microsoft.ManagedIdentity Microsoft.Storage \
          Microsoft.CognitiveServices; do
  log "provider $ns"
  az provider register --namespace "$ns" --wait --output none
done

# ---- Resource groups ------------------------------------------------------------------------
log "resource groups"
for rg in "$state_rg" "$platform_rg" "$apps_rg"; do
  az group create --name "$rg" --location "$location" --output none
done
platform_rg_id="$(az group show --name "$platform_rg" --query id -o tsv)"
apps_rg_id="$(az group show --name "$apps_rg" --query id -o tsv)"

# ---- Terraform state storage ----------------------------------------------------------------
# No account keys (Entra ID only), no public blobs, TLS 1.2+. Versioning and soft delete:
# a corrupted or deleted state can be restored for 30 days.
log "state storage $state_account"
az storage account create --name "$state_account" --resource-group "$state_rg" \
  --location "$location" --sku Standard_LRS --kind StorageV2 \
  --allow-shared-key-access false --allow-blob-public-access false \
  --allow-cross-tenant-replication false --min-tls-version TLS1_2 --https-only true \
  --output none
az storage account blob-service-properties update --account-name "$state_account" \
  --resource-group "$state_rg" --enable-versioning true \
  --enable-delete-retention true --delete-retention-days 30 \
  --enable-container-delete-retention true --container-delete-retention-days 30 --output none
# container-rm: created through Azure Resource Manager, so no data-plane role and no key needed.
az storage container-rm create --storage-account "$state_account" --resource-group "$state_rg" \
  --name "$state_container" --public-access off --output none
# Every Terraform run adds versions of a state blob (taking and releasing the lock writes its
# metadata; an apply writes the state), and versioning keeps them forever unless told otherwise.
# Previous versions older than 90 days are deleted; the current version of a state never is.
# Applied through Azure Resource Manager like everything here: no data-plane access needed.
az storage account management-policy create --account-name "$state_account" \
  --resource-group "$state_rg" --output none --policy '{
    "rules": [{
      "enabled": true,
      "name": "expire-old-state-versions",
      "type": "Lifecycle",
      "definition": {
        "actions": { "version": { "delete": { "daysAfterCreationGreaterThan": 90 } } },
        "filters": { "blobTypes": ["blockBlob"], "prefixMatch": ["'"$state_container"'/"] }
      }
    }]
  }'
container_id="$(az storage account show --name "$state_account" --resource-group "$state_rg" \
  --query id -o tsv)/blobServices/default/containers/$state_container"

# ---- Identities -----------------------------------------------------------------------------
log "managed identities"
az identity create --name "$deploy_identity" --resource-group "$state_rg" --location "$location" --output none
# The runtime identity belongs to the platform: tearing down the apps must not delete it, or its
# role assignments would go with it and only an Owner could restore them.
az identity create --name "$runtime_identity" --resource-group "$platform_rg" --location "$location" --output none
deploy_client="$(az identity show --name "$deploy_identity" --resource-group "$state_rg" --query clientId -o tsv)"
deploy_principal="$(az identity show --name "$deploy_identity" --resource-group "$state_rg" --query principalId -o tsv)"
runtime_principal="$(az identity show --name "$runtime_identity" --resource-group "$platform_rg" --query principalId -o tsv)"

# ---- GitLab trust ---------------------------------------------------------------------------
existing_subject="$(az identity federated-credential show --name gitlab-main \
  --identity-name "$deploy_identity" --resource-group "$state_rg" --query subject -o tsv 2>/dev/null || true)"
if [ -z "$existing_subject" ]; then
  log "federated credential gitlab-main"
  az identity federated-credential create --name gitlab-main --identity-name "$deploy_identity" \
    --resource-group "$state_rg" --issuer "$gitlab_issuer" --subject "$gitlab_subject" \
    --audiences "$gitlab_audience" --output none
elif [ "$existing_subject" != "$gitlab_subject" ]; then
  # Never silently re-point the trust; changing it is a deliberate act (see infra/README.md).
  echo "Federated credential gitlab-main trusts '$existing_subject', expected '$gitlab_subject'." >&2
  exit 1
fi

# ---- Role assignments -----------------------------------------------------------------------
# Assigned here, by an Owner, so the deploy identity needs no right to assign roles itself:
# a stolen pipeline token can change the app's resources, but cannot grant anyone anything.
# Scopes are this project's resource groups; they contain nothing else.
#
# Deploy identity: Contributor on both layers. On the platform this also covers what the apps
# group needs from there: placing the environment in the platform's subnet and attaching the
# runtime identity (Microsoft.Network/virtualNetworks/subnets/join/action,
# Microsoft.ManagedIdentity/userAssignedIdentities/assign/action; ADR-0018).
assign "$deploy_principal"  ServicePrincipal "Contributor"                   "$platform_rg_id"
assign "$deploy_principal"  ServicePrincipal "Contributor"                   "$apps_rg_id"
assign "$deploy_principal"  ServicePrincipal "AcrPush"                       "$platform_rg_id"
assign "$deploy_principal"  ServicePrincipal "Storage Blob Data Contributor" "$container_id"
# Runtime identity: only on the platform, where the registry, Key Vault, Application Insights and
# Azure OpenAI are. "Monitoring Metrics Publisher" is the role Application Insights requires for
# Entra ID ingestion; despite its name it covers traces and logs too (ADR-0016).
# "Cognitive Services OpenAI User": inference calls only, no deployments, no keys (ADR-0017).
# Assigned on the group, before the account exists, like the others; the group holds one account.
assign "$runtime_principal" ServicePrincipal "AcrPull"                       "$platform_rg_id"
assign "$runtime_principal" ServicePrincipal "Key Vault Secrets User"        "$platform_rg_id"
assign "$runtime_principal" ServicePrincipal "Monitoring Metrics Publisher"  "$platform_rg_id"
assign "$runtime_principal" ServicePrincipal "Cognitive Services OpenAI User" "$platform_rg_id"
# You: to set the pepper and API key hashes in Key Vault (Owner alone cannot read or write secrets).
assign "$me"                User             "Key Vault Secrets Officer"     "$platform_rg_id"

# ---- Azure Policy: settings the pipeline must not weaken ------------------------------------
# Contributor may change resource settings. These built-in policies, with effect Deny, reject
# any request that would weaken them, also from Terraform. The deploy identity cannot remove
# a policy assignment (Contributor excludes Microsoft.Authorization writes).
# Assignment names are unique per scope, so the same name can exist on both groups.
policy() {  # policy <scope> <assignment-name> <built-in definition ID> <description>
  if ! az policy assignment show --name "$2" --scope "$1" --output none 2>/dev/null; then
    log "policy $2 on ${1##*/}"
    az policy assignment create --name "$2" --display-name "$4" --scope "$1" \
      --policy "$3" --params '{"effect": {"value": "Deny"}}' --output none
  fi
}
policy "$platform_rg_id" deny-acr-admin-user  dc921057-6b28-4fbe-9b83-f7bec05db6c2 "Container registries: local admin account disabled"
policy "$platform_rg_id" deny-acr-anonymous   9f2dea28-e834-476c-99c5-3507b4728395 "Container registries: anonymous pull disabled"
policy "$platform_rg_id" deny-kv-access-pol   12d4fa5e-1f9f-4c21-97a9-b99b3c6611b5 "Key Vault: RBAC permission model only"
policy "$platform_rg_id" deny-appi-local-auth 199d5677-e4d9-4264-9465-efe1839c06bd "Application Insights: Entra ID ingestion only"
policy "$platform_rg_id" deny-ai-local-auth   71ef260a-8f18-47b7-abcb-62d0673d94dc "Azure AI services (Azure OpenAI): Entra ID only, no keys"
# Where the apps live. Kept on the platform group too: no app should appear there without one.
policy "$apps_rg_id"     deny-ca-no-identity  b874ab2d-72dd-47f1-8cb5-4a306478a4e7 "Container Apps: managed identity required"
policy "$platform_rg_id" deny-ca-no-identity  b874ab2d-72dd-47f1-8cb5-4a306478a4e7 "Container Apps: managed identity required"

# ---- Protect the state ----------------------------------------------------------------------
# Nobody deletes the state or the deploy identity by accident. Remove the lock deliberately
# to change or delete something in this resource group (see infra/README.md).
if [ -z "$(az lock list --resource-group "$state_rg" --query "[?name=='protect-state'].id" -o tsv)" ]; then
  log "delete lock on $state_rg"
  az lock create --name protect-state --resource-group "$state_rg" --lock-type CanNotDelete \
    --notes "Terraform state and deploy identity of secure-llm-gateway" --output none
fi

# ---- Values for GitLab (identifiers, not secrets) --------------------------------------------
cat <<OUT

Bootstrap complete. Add these as CI/CD variables in clenkasoft/secure-llm-gateway
(Settings > CI/CD > Variables), each "Protected" (only pipelines on main get them),
"Visibility: Visible" (identifiers, not secrets):

  AZURE_TENANT_ID        $tenant
  AZURE_SUBSCRIPTION_ID  $subscription
  AZURE_CLIENT_ID        $deploy_client
  TF_STATE_ACCOUNT       $state_account
OUT
