# Shared lookups and names. Resource group and runtime identity are created by the bootstrap
# (with an Owner's rights), so Terraform only reads them.

data "azurerm_client_config" "current" {}

data "azurerm_resource_group" "app" {
  name = var.resource_group_name
}

data "azurerm_user_assigned_identity" "runtime" {
  name                = var.runtime_identity_name
  resource_group_name = data.azurerm_resource_group.app.name
}

locals {
  # Registry and Key Vault names are global. A suffix derived from the subscription keeps them
  # unique and stable: the same subscription always yields the same names, so a destroyed and
  # re-created Key Vault is recovered from soft delete instead of colliding with it.
  suffix = substr(sha256(data.azurerm_client_config.current.subscription_id), 0, 8)

  tags = {
    project    = "secure-llm-gateway"
    managed-by = "terraform"
    repository = "gitlab.com/clenkasoft/secure-llm-gateway"
  }
}
