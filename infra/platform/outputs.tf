output "registry_login_server" {
  description = "Login server of the container registry: the CI variable AZURE_REGISTRY."
  value       = azurerm_container_registry.main.login_server
}

output "key_vault_name" {
  description = "Name of the Key Vault; infra/tools/azure-key.sh sets the gateway's secrets here."
  value       = azurerm_key_vault.main.name
}

output "application_insights_name" {
  description = "Application Insights; the apps send their telemetry there (Entra ID only)."
  value       = azurerm_application_insights.main.name
}

output "environment_default_domain" {
  description = "Default domain of the Container Apps environment; the gateway's URL is https://gateway.<this>."
  value       = azurerm_container_app_environment.main.default_domain
}

output "openai_endpoint" {
  description = "Endpoint of the Azure OpenAI account; the gateway calls <this>openai/v1/ with Entra ID."
  value       = azurerm_cognitive_account.openai.endpoint
}

output "openai_deployment_name" {
  description = "Name of the model deployment the gateway's allowlist points to."
  value       = azurerm_cognitive_deployment.chat.name
}
