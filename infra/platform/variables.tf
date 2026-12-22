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

variable "openai_model" {
  description = "Model behind the gateway's \"chat\" deployment. Must be offered as DataZoneStandard in the account's region (ADR-0017): az cognitiveservices model list --location <region>."
  type        = string
  default     = "gpt-5.4-mini"
}

variable "openai_model_version" {
  description = "Exact model version. Pinned: the deployment never upgrades on its own (ADR-0017). gpt-5.4-mini 2026-03-17 is generally available until 2027-09-21."
  type        = string
  default     = "2026-03-17"
}

variable "openai_capacity_k_tpm" {
  description = "Capacity of the deployment in thousands of tokens per minute: a hard ceiling on Azure's side. Billing is per token used, not per capacity."
  type        = number
  default     = 10

  validation {
    condition     = var.openai_capacity_k_tpm >= 1 && var.openai_capacity_k_tpm <= 100 && floor(var.openai_capacity_k_tpm) == var.openai_capacity_k_tpm
    error_message = "openai_capacity_k_tpm must be a whole number between 1 and 100 (thousand tokens per minute)."
  }
}
