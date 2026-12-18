# Private registry for the signed images (ADR-0014). The pipeline copies each verified image here
# by digest; the apps pull with the runtime identity (AcrPull from the bootstrap). Admin account
# and anonymous pull stay off; Azure Policy denies turning them on (bootstrap.sh).
resource "azurerm_container_registry" "main" {
  name                = "crslg${local.suffix}"
  location            = var.location
  resource_group_name = data.azurerm_resource_group.platform.name
  sku                 = "Basic"
  admin_enabled       = false
  tags                = local.tags

  # The publish jobs copy every release here; without it the pipeline cannot deploy (ADR-0015).
  lifecycle {
    prevent_destroy = true
  }
}
