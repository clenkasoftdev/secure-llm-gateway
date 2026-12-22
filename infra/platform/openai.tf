# Azure OpenAI, the gateway's first real provider (ADR-0017).
#
# Reached only with Entra ID (no keys exist) and only from the apps subnet; inference is processed
# within the EU data zone. The runtime identity's role on it ("Cognitive Services OpenAI User") and
# the policy that forbids keys are set by the bootstrap, not here: the deploy identity cannot
# assign roles.
resource "azurerm_cognitive_account" "openai" {
  name                = "oai-slg-${local.suffix}"
  location            = var.location
  resource_group_name = data.azurerm_resource_group.platform.name
  kind                = "OpenAI"
  sku_name            = "S0" # the only SKU for Azure OpenAI: no base fee, billed per token

  # Entra ID authentication requires a custom subdomain (the account's own host name instead of
  # the regional endpoint). Global like the account name; the same value keeps both recognisable.
  custom_subdomain_name = "oai-slg-${local.suffix}"

  # No API keys at all: only Entra ID tokens are accepted (Azure Policy deny-ai-local-auth also
  # rejects an account that would allow keys, so this cannot be switched back by the pipeline).
  local_auth_enabled = false

  # Firewall: only the apps subnet (service endpoint in network.tf) gets through, as with Key Vault.
  # "Public network access" stays on because the subnet reaches the account through its public
  # endpoint, admitted by the service endpoint; the default action denies every other address.
  # No bypass for "trusted Azure services": nothing else needs to call it.
  public_network_access_enabled = true
  network_acls {
    default_action = "Deny"
    bypass         = "None"
    ip_rules       = []

    virtual_network_rules {
      subnet_id = azurerm_subnet.apps.id
    }
  }

  # The account itself makes no outbound calls (no data sources, no web search, no tools), so it
  # may not: an empty allow list blocks any outbound access the service could otherwise make.
  outbound_network_access_restricted = true
  fqdns                              = []

  tags = local.tags

  # A deleted account is kept in a soft-deleted state and blocks its name until it is purged;
  # deleting it would also cut the gateway off from its model.
  lifecycle {
    prevent_destroy = true
  }
}

# The model deployment the gateway calls. Its name is stable ("chat") so the gateway's model
# allowlist does not change with the model; which model runs behind it is decided here, in review.
resource "azurerm_cognitive_deployment" "chat" {
  name                 = "chat"
  cognitive_account_id = azurerm_cognitive_account.openai.id

  model {
    format  = "OpenAI"
    name    = var.openai_model
    version = var.openai_model_version
  }

  # DataZoneStandard on an account in an EU region: inference is processed only within the EU
  # data zone. Pay per token. Capacity is in thousands of tokens per minute: a hard ceiling on
  # Azure's side, independent of the gateway's own budgets.
  sku {
    name     = "DataZoneStandard"
    capacity = var.openai_capacity_k_tpm
  }

  # A model version changes only through a reviewed merge request, never on its own.
  version_upgrade_option = "NoAutoUpgrade"
}

# Audit events (audit category group) to Log Analytics, like the Key Vault audit.
# Only this group: request and trace logs stay off, so nothing about individual requests is kept
# here beyond what the gateway's own audit trail records (ADR-0004).
resource "azurerm_monitor_diagnostic_setting" "openai" {
  name                       = "audit-to-log-analytics"
  target_resource_id         = azurerm_cognitive_account.openai.id
  log_analytics_workspace_id = azurerm_log_analytics_workspace.main.id
  # No log_analytics_destination_type: Azure OpenAI has no resource-specific tables, its logs go
  # to AzureDiagnostics. Azure accepts "Dedicated" here but does not keep it, which would show up
  # as a change in every plan.

  enabled_log {
    category_group = "audit"
  }
}
