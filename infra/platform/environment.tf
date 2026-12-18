# Container Apps environment in our subnet (workload profiles, Consumption plan: pay per use,
# scale to zero). The container apps are the app layer (infra/apps), in their own resource group.
resource "azurerm_container_app_environment" "main" {
  name                     = "cae-slg-prod"
  location                 = var.location
  resource_group_name      = data.azurerm_resource_group.platform.name
  infrastructure_subnet_id = azurerm_subnet.apps.id

  # Public ingress stays possible (the gateway is the public API); guardrails will get internal
  # ingress only. The internal load balancer mode would hide the gateway as well.
  internal_load_balancer_enabled = false

  # Logs through Azure Monitor and the diagnostic setting below, with Entra ID, instead of the
  # Log Analytics shared key (which the workspace no longer accepts).
  logs_destination = "azure-monitor"

  workload_profile {
    name                  = "Consumption"
    workload_profile_type = "Consumption"
  }

  tags = local.tags

  # The subnet must have its NSG before apps start, so the first container already runs with
  # the outbound restrictions.
  depends_on = [azurerm_subnet_network_security_group_association.apps]

  # Replacing the environment changes its default domain, i.e. the gateway's URL, and needs the
  # apps removed first. Any change that would replace it stops the plan instead (ADR-0015).
  lifecycle {
    prevent_destroy = true
  }
}

resource "azurerm_monitor_diagnostic_setting" "environment" {
  name                       = "logs-to-log-analytics"
  target_resource_id         = azurerm_container_app_environment.main.id
  log_analytics_workspace_id = azurerm_log_analytics_workspace.main.id

  # No log_analytics_destination_type: Azure does not keep "Dedicated" for this resource type,
  # so Terraform would report a change on every plan. The logs land in the default tables.
  enabled_log {
    category_group = "allLogs"
  }
}
