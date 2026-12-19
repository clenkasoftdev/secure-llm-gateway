variable "location" {
  description = "Azure region for all resources."
  type        = string
  default     = "westeurope"
}

variable "resource_group_name" {
  description = "Resource group of the platform layer, created by bootstrap.sh."
  type        = string
  default     = "rg-slg-prod-platform"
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
