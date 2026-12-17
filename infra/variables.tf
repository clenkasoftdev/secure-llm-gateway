variable "location" {
  description = "Azure region for all resources."
  type        = string
  default     = "westeurope"
}

variable "resource_group_name" {
  description = "Resource group created by bootstrap.sh; the deploy identity's only write scope."
  type        = string
  default     = "rg-slg-prod"
}

variable "runtime_identity_name" {
  description = "User-assigned identity created by bootstrap.sh for the container apps (AcrPull, Key Vault Secrets User)."
  type        = string
  default     = "id-slg-runtime"
}

variable "vnet_address_space" {
  description = "Address space of the virtual network."
  type        = string
  default     = "10.20.0.0/16"
}

variable "apps_subnet_prefix" {
  description = "Subnet of the Container Apps environment. Cannot be resized after the environment exists; /27 is the minimum for workload profile environments, /24 leaves room for scaling and revisions."
  type        = string
  default     = "10.20.0.0/24"
}

variable "log_daily_quota_gb" {
  description = "Daily ingestion cap of the Log Analytics workspace, as a cost limit. When it is reached, logs (including Key Vault audit events) stop until the next day."
  type        = number
  default     = 0.5
}
