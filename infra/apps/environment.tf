# Container Apps environment in the platform's subnet (workload profiles, Consumption plan: pay
# per use, scale to zero). Owned by this layer since ADR-0018: while it exists, Azure keeps a
# Standard load balancer and two public IPs for it (in its managed group ME_<name>_...), about
# 20 EUR a month with or without replicas. apps-destroy removes it with the apps, apps-apply
# creates it again; its default domain, and with it the gateway's URL, is new each time.
resource "azurerm_container_app_environment" "main" {
  name                     = var.environment_name
  location                 = data.azurerm_resource_group.apps.location
  resource_group_name      = data.azurerm_resource_group.apps.name
  infrastructure_subnet_id = data.azurerm_subnet.apps.id

  # Public ingress stays possible (the gateway is the public API); guardrails has internal
  # ingress only. The internal load balancer mode would hide the gateway as well.
  internal_load_balancer_enabled = false

  # Logs through Azure Monitor and the diagnostic setting below, with Entra ID, instead of the
  # Log Analytics shared key (which the workspace does not accept).
  logs_destination = "azure-monitor"

  workload_profile {
    name                  = "Consumption"
    workload_profile_type = "Consumption"
  }

  # No depends_on on the network security group: it is not in this layer. The platform creates
  # the subnet and associates its NSG in the same apply, so the subnet never exists without it,
  # and the first container already runs with the outbound restrictions.

  tags = local.tags
}

resource "azurerm_monitor_diagnostic_setting" "environment" {
  name                       = "logs-to-log-analytics"
  target_resource_id         = azurerm_container_app_environment.main.id
  log_analytics_workspace_id = data.azurerm_resources.log_analytics.resources[0].id

  # No log_analytics_destination_type: Azure does not keep "Dedicated" for this resource type,
  # so Terraform would report a change on every plan. The logs land in the default tables.
  enabled_log {
    category_group = "allLogs"
  }
}
