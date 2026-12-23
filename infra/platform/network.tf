# Virtual network for the Container Apps environment, with outbound traffic restricted by a
# network security group (ADR-0014). Inbound needs no custom rule: with workload profiles, public
# ingress goes through the environment's public endpoint, not through this subnet, and the
# default NSG rules already allow the platform's load balancer probes and traffic inside the VNet.

# DDoS Network Protection costs about 3,000 $/month; Azure's always-on infrastructure protection
# covers the public endpoint. Accepted in ADR-0014 (audit findings).
# kics-scan ignore-line
resource "azurerm_virtual_network" "main" {
  name                = "vnet-slg-prod"
  location            = var.location
  resource_group_name = data.azurerm_resource_group.platform.name
  address_space       = [var.vnet_address_space]
  tags                = local.tags
}

resource "azurerm_subnet" "apps" {
  name                 = "snet-apps"
  resource_group_name  = data.azurerm_resource_group.platform.name
  virtual_network_name = azurerm_virtual_network.main.name
  address_prefixes     = [var.apps_subnet_prefix]

  # Workload profile environments require the subnet to be delegated to Container Apps.
  delegation {
    name = "container-apps"
    service_delegation {
      name    = "Microsoft.App/environments"
      actions = ["Microsoft.Network/virtualNetworks/subnets/join/action"]
    }
  }

  # No implicit internet access for the subnet; the environment brings its own outbound path,
  # which the NSG below restricts.
  default_outbound_access_enabled = false

  # Key Vault sees requests from this subnet as coming from the subnet (not from a public IP), so
  # its firewall can admit exactly this subnet (keyvault.tf). Free; Container Apps fetches Key
  # Vault references through the environment's network.
  service_endpoint {
    service = "Microsoft.KeyVault"
  }

  # The same for Azure OpenAI (openai.tf): its firewall admits exactly this subnet. Free.
  service_endpoint {
    service = "Microsoft.CognitiveServices"
  }
}

# Outbound allow list: exactly what Microsoft documents as required for a workload profile
# environment, plus Key Vault for secret references and Azure OpenAI for the gateway's model calls
# (ADR-0017). Everything else to the internet is denied.
#
# Honest limit: these are service tags, i.e. all addresses of a service in Azure, not just our
# instances. "Storage.WestEurope" includes every storage account in the region, so a compromised
# container could still reach a storage account an attacker owns. Closing that needs private
# endpoints (registry Premium tier) and a firewall; see ADR-0014. What the NSG does guarantee: no
# connection to the open internet. The one external service an app calls, Azure OpenAI, is itself
# an Azure service with a tag.
locals {
  # Rule name => priority and destination service tag.
  #   microsoft-container-registry, front-door-first-party: platform images (and their dependency)
  #   entra-id: tokens for the managed identity; azure-monitor: logs and metrics
  #   container-registry, registry-storage: our images in ACR and their layers
  #   key-vault: secret references
  #   azure-openai: the gateway's model calls (ADR-0017). Which tag covers the account was checked,
  #     not assumed: the account's FQDN resolved to an address that lies in AzureCloud,
  #     AzureCloud.westeurope and CognitiveServicesManagement of Microsoft's published service tag
  #     list (checked 22 Dec 2026). CognitiveServicesManagement is the narrowest of the three; it has
  #     no regional variant, so it covers Azure AI services accounts in every region. The account's
  #     own firewall (openai.tf: deny, except this subnet) is what admits only ours.
  outbound_allow = {
    "microsoft-container-registry" = { priority = 100, tag = "MicrosoftContainerRegistry" }
    "front-door-first-party"       = { priority = 110, tag = "AzureFrontDoor.FirstParty" }
    "entra-id"                     = { priority = 120, tag = "AzureActiveDirectory" }
    "azure-monitor"                = { priority = 130, tag = "AzureMonitor" }
    "container-registry"           = { priority = 140, tag = "AzureContainerRegistry" }
    "registry-storage"             = { priority = 150, tag = "Storage.WestEurope" }
    "key-vault"                    = { priority = 160, tag = "AzureKeyVault" }
    "azure-openai"                 = { priority = 170, tag = "CognitiveServicesManagement" }
  }
}

resource "azurerm_network_security_group" "apps" {
  name                = "nsg-slg-apps"
  location            = var.location
  resource_group_name = data.azurerm_resource_group.platform.name
  tags                = local.tags

  dynamic "security_rule" {
    for_each = local.outbound_allow
    content {
      name                       = "allow-out-${security_rule.key}"
      priority                   = security_rule.value.priority
      direction                  = "Outbound"
      access                     = "Allow"
      protocol                   = "Tcp"
      source_address_prefix      = var.apps_subnet_prefix
      source_port_range          = "*"
      destination_address_prefix = security_rule.value.tag
      destination_port_range     = "443"
    }
  }

  # Must come after the allows (higher number = lower priority). Azure DNS (168.63.129.16) is not
  # affected: NSGs do not apply to it, and it must never be denied explicitly, or the environment
  # stops working. Traffic inside the VNet stays allowed by the default rule AllowVnetOutBound.
  security_rule {
    name                       = "deny-out-internet"
    priority                   = 4000
    direction                  = "Outbound"
    access                     = "Deny"
    protocol                   = "*"
    source_address_prefix      = "*"
    source_port_range          = "*"
    destination_address_prefix = "Internet"
    destination_port_range     = "*"
  }
}

resource "azurerm_subnet_network_security_group_association" "apps" {
  subnet_id                 = azurerm_subnet.apps.id
  network_security_group_id = azurerm_network_security_group.apps.id
}
