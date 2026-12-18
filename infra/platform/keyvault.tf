# Key Vault for the gateway's secrets (pepper, API key hashes). Terraform creates only the vault;
# the values are set by hand with `az keyvault secret set` and never pass through Terraform, so
# neither the state nor a plan contains them (ADR-0014).
resource "azurerm_key_vault" "main" {
  name                = "kv-slg-${local.suffix}"
  location            = var.location
  resource_group_name = data.azurerm_resource_group.platform.name
  tenant_id           = data.azurerm_client_config.current.tenant_id
  sku_name            = "standard"

  # RBAC only (Azure Policy denies access policies): who may read secrets is decided by role
  # assignments, which only the bootstrap makes. Runtime identity: Key Vault Secrets User.
  rbac_authorization_enabled = true

  # Soft delete keeps a deleted vault and its secrets for 90 days; purge protection guarantees it:
  # nobody, not even an Owner, can delete them for good before that, and the name stays reserved
  # for that time. Cannot be switched off again once on.
  soft_delete_retention_days = 90
  purge_protection_enabled   = true

  # Firewall: only the apps subnet (service endpoint, network.tf) reaches the secrets. Terraform and
  # the pipeline only use Azure Resource Manager, which the firewall does not affect. No bypass for
  # "trusted Azure services": nothing here needs it. To set a secret, infra/tools/azure-key.sh adds
  # your current IP for the duration of the script and removes it again.
  network_acls {
    default_action             = "Deny"
    bypass                     = "None"
    virtual_network_subnet_ids = [azurerm_subnet.apps.id]
    ip_rules                   = []
  }

  tags = local.tags

  # Deleting it would take the secrets and, with purge protection, block its name for 90 days.
  lifecycle {
    prevent_destroy = true
  }
}

# Every access to the vault (who read which secret, when) goes to Log Analytics. The counterpart
# to the accepted risk that whoever can deploy could read the secrets: such a read is visible.
resource "azurerm_monitor_diagnostic_setting" "key_vault" {
  name                           = "audit-to-log-analytics"
  target_resource_id             = azurerm_key_vault.main.id
  log_analytics_workspace_id     = azurerm_log_analytics_workspace.main.id
  log_analytics_destination_type = "Dedicated"

  enabled_log {
    category_group = "audit"
  }
}
