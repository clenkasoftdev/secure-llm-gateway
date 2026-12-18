output "gateway_url" {
  description = "Public URL of the gateway."
  value       = "https://${azurerm_container_app.gateway.ingress[0].fqdn}"
}
