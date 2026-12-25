# The app layer reads everything it runs on from the platform layer (ADR-0015), except the
# Container Apps environment, which it owns since ADR-0018 (environment.tf). Only names cross
# the boundary: no data source here reads the platform's Terraform state, so the app layer can be
# planned, applied and destroyed without any access to it.

data "azurerm_resource_group" "apps" {
  name = var.resource_group_name
}

data "azurerm_resource_group" "platform" {
  name = var.platform_resource_group_name
}

data "azurerm_user_assigned_identity" "runtime" {
  name                = var.runtime_identity_name
  resource_group_name = data.azurerm_resource_group.platform.name
}

data "azurerm_subnet" "apps" {
  name                 = var.subnet_name
  virtual_network_name = var.virtual_network_name
  resource_group_name  = data.azurerm_resource_group.platform.name
}

# Registry and Key Vault have generated names (platform/main.tf). Instead of repeating that rule
# here, the app layer looks for the one registry and the one vault in the platform group, as
# infra/tools/azure-key.sh does. More than one, or none, stops the plan.
data "azurerm_resources" "registry" {
  type                = "Microsoft.ContainerRegistry/registries"
  resource_group_name = data.azurerm_resource_group.platform.name

  lifecycle {
    postcondition {
      condition     = length(self.resources) == 1
      error_message = "Expected exactly one container registry in the platform resource group; apply infra/platform first."
    }
  }
}

data "azurerm_resources" "key_vault" {
  type                = "Microsoft.KeyVault/vaults"
  resource_group_name = data.azurerm_resource_group.platform.name

  lifecycle {
    postcondition {
      condition     = length(self.resources) == 1
      error_message = "Expected exactly one Key Vault in the platform resource group; apply infra/platform first."
    }
  }
}

# Azure OpenAI (platform/openai.tf, ADR-0017), found the same way: the one Azure AI services
# account in the platform group.
data "azurerm_resources" "openai" {
  type                = "Microsoft.CognitiveServices/accounts"
  resource_group_name = data.azurerm_resource_group.platform.name

  lifecycle {
    postcondition {
      condition     = length(self.resources) == 1
      error_message = "Expected exactly one Azure OpenAI account in the platform resource group; apply infra/platform first."
    }
  }
}

# Management plane only (endpoint): not affected by the account's firewall. The data source reads
# the account's access keys only if local auth is enabled (azurerm 5.16.0, cognitive_account
# data_source.go); the postcondition makes sure it never is, so no key can reach this layer's
# state, and the gateway is never deployed against an account that would also accept keys.
data "azurerm_cognitive_account" "openai" {
  name                = data.azurerm_resources.openai.resources[0].name
  resource_group_name = data.azurerm_resource_group.platform.name

  lifecycle {
    postcondition {
      condition     = !self.local_auth_enabled
      error_message = "The Azure OpenAI account accepts API keys (local auth enabled); ADR-0017 requires Entra ID only."
    }
  }
}

data "azurerm_container_registry" "main" {
  name                = data.azurerm_resources.registry.resources[0].name
  resource_group_name = data.azurerm_resource_group.platform.name
}

# The workspace, for the environment's diagnostic setting (environment.tf). Found by type, like
# the registry, and NOT with the azurerm_log_analytics_workspace data source: that one always reads
# the workspace's shared keys (azurerm 5.16.0, log_analytics_workspace data_source.go) and would
# store them in this layer's state, even though the workspace does not accept them.
data "azurerm_resources" "log_analytics" {
  type                = "Microsoft.OperationalInsights/workspaces"
  resource_group_name = data.azurerm_resource_group.platform.name

  lifecycle {
    postcondition {
      condition     = length(self.resources) == 1
      error_message = "Expected exactly one Log Analytics workspace in the platform resource group."
    }
  }
}

data "azurerm_application_insights" "main" {
  name                = var.application_insights_name
  resource_group_name = data.azurerm_resource_group.platform.name
}

# Management plane only (name, URI): reading it is not affected by the vault's firewall.
data "azurerm_key_vault" "main" {
  name                = data.azurerm_resources.key_vault.resources[0].name
  resource_group_name = data.azurerm_resource_group.platform.name
}

locals {
  # The subnet the environment's proxy runs in: the gateway trusts X-Forwarded-For from there only.
  apps_subnet_prefix = data.azurerm_subnet.apps.address_prefixes[0]

  tags = {
    project    = "secure-llm-gateway"
    managed-by = "terraform"
    repository = "gitlab.com/clenkasoft/secure-llm-gateway"
    layer      = "apps"
  }
}
