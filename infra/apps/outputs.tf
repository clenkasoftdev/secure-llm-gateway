output "gateway_url" {
  description = "Public URL of the gateway."
  value       = "https://${azurerm_container_app.gateway.ingress[0].fqdn}"
}

output "environment_default_domain" {
  description = "Default domain of the Container Apps environment. New with every start of the environment (ADR-0018)."
  value       = azurerm_container_app_environment.main.default_domain
}
