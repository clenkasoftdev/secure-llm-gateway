# Key Vault for the gateway's secrets (pepper, API key hashes). Terraform creates only the vault;
# the values are set by hand with `az keyvault secret set` and never pass through Terraform, so
# neither the state nor a plan contains them (ADR-0014).
resource "azurerm_key_vault" "main" {
  name                = "kv-slg-${local.suffix}"
  location            = var.location
  resource_group_name = data.azurerm_resource_group.app.name
  tenant_id           = data.azurerm_client_config.current.tenant_id
  sku_name            = "standard"

  # RBAC only (Azure Policy denies access policies): who may read secrets is decided by role
  # assignments, which only the bootstrap makes. Runtime identity: Key Vault Secrets User.
  rbac_authorization_enabled = true

  # Soft delete keeps a deleted vault and its secrets recoverable for 90 days. Purge protection
  # stays off: with it, a destroyed vault could not be purged or re-created under its name for
  # 90 days, which would block the destroy/apply cycle used to save costs.
  soft_delete_retention_days = 90
  purge_protection_enabled   = false

  tags = local.tags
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
