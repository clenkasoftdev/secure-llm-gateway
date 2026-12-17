# Private registry for the signed images (ADR-0014). The pipeline copies each verified image here
# by digest; the apps pull with the runtime identity (AcrPull from the bootstrap). Admin account
# and anonymous pull stay off; Azure Policy denies turning them on (bootstrap.sh).
resource "azurerm_container_registry" "main" {
  name                = "crslg${local.suffix}"
  location            = var.location
  resource_group_name = data.azurerm_resource_group.app.name
  sku                 = "Basic"
  admin_enabled       = false
  tags                = local.tags
}
