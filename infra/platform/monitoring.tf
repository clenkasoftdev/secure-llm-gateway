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

# Application Insights for the apps' traces, metrics and logs (ADR-0016). Workspace-based: the data
# is stored in the workspace above, under its retention and daily cap, with no separate bill.
resource "azurerm_application_insights" "main" {
  name                = "appi-slg-prod"
  location            = var.location
  resource_group_name = data.azurerm_resource_group.platform.name
  workspace_id        = azurerm_log_analytics_workspace.main.id
  application_type    = "other"

  # Entra ID only: telemetry is accepted with a token of an identity that holds Monitoring Metrics
  # Publisher (id-slg-runtime, bootstrap.sh), never with the instrumentation key alone. That makes
  # the connection string the apps receive an address, not a credential. Azure Policy enforces it.
  local_authentication_enabled = false

  # Application Insights has a cap and a retention of its own; the same as the workspace's.
  daily_data_cap_in_gb = var.log_daily_quota_gb
  retention_in_days    = 30

  # Client IP addresses are masked before they are stored (the default, set as a statement).
  ip_masking_enabled = true

  tags = local.tags
}
