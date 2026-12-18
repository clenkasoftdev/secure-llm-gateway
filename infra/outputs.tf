output "registry_login_server" {
  description = "Login server of the container registry; the pipeline copies images here."
  value       = azurerm_container_registry.main.login_server
}

output "registry_name" {
  description = "Name of the container registry (for az acr login)."
  value       = azurerm_container_registry.main.name
}

output "key_vault_name" {
  description = "Name of the Key Vault; set the gateway's secrets here with az keyvault secret set."
  value       = azurerm_key_vault.main.name
}

output "key_vault_uri" {
  description = "URI of the Key Vault, for secret references."
  value       = azurerm_key_vault.main.vault_uri
}

output "container_app_environment_id" {
  description = "ID of the Container Apps environment."
  value       = azurerm_container_app_environment.main.id
}

output "runtime_identity_id" {
  description = "Resource ID of the runtime identity the apps will use."
  value       = data.azurerm_user_assigned_identity.runtime.id
}

output "gateway_url" {
  description = "Public URL of the gateway."
  value       = "https://${azurerm_container_app.gateway.ingress[0].fqdn}"
}
