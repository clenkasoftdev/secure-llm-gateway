# One workspace for app logs and the Key Vault audit log.
resource "azurerm_log_analytics_workspace" "main" {
  name                = "log-slg-prod"
  location            = var.location
  resource_group_name = data.azurerm_resource_group.platform.name
  sku                 = "PerGB2018"

  # 30 days is the minimum retention, and the cheapest; the daily cap limits the cost (variables.tf).
  retention_in_days = 30
  daily_quota_gb    = var.log_daily_quota_gb

  # Entra ID only: the workspace's shared keys cannot be used to write or read logs. The
  # Container Apps environment therefore sends its logs through a diagnostic setting
  # (environment.tf), not with the shared key.
  local_authentication_enabled = false

  tags = local.tags

  # Holds the Key Vault audit log: it should outlive anything it records.
  lifecycle {
    prevent_destroy = true
  }
}
