# The platform layer (ADR-0015): everything the apps run on, long-lived. The apps themselves are a
# separate layer (infra/apps) with its own state and resource group.
#
# The resource group is created by the bootstrap (with an Owner's rights), together with the
# runtime identity and its roles on this group; Terraform only reads the group.

data "azurerm_client_config" "current" {}

data "azurerm_resource_group" "platform" {
  name = var.resource_group_name
}

locals {
  # Registry and Key Vault names are global. The suffix comes from the platform resource group's
  # ID (subscription and group name), so the names stay the same for as long as the group is called
  # the same: a rebuild in the same group finds its recovered vault again. A platform in a group of
  # another name gets new names and cannot collide with a deleted vault whose name purge protection
  # still reserves (ADR-0015).
  suffix = substr(sha256(data.azurerm_resource_group.platform.id), 0, 8)

  tags = {
    project    = "secure-llm-gateway"
    managed-by = "terraform"
    repository = "gitlab.com/clenkasoft/secure-llm-gateway"
    layer      = "platform"
  }
}
