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

variable "gateway_image" {
  description = "Gateway image in ACR, by digest. Set by the pipeline (TF_VAR_gateway_image from publish-gateway-image)."
  type        = string

  validation {
    condition     = can(regex("@sha256:[0-9a-f]{64}$", var.gateway_image))
    error_message = "gateway_image must reference an image by digest (…@sha256:<64 hex>), never by tag."
  }
}

variable "guardrails_image" {
  description = "Guardrails image in ACR, by digest. Set by the pipeline (TF_VAR_guardrails_image from publish-guardrails-image)."
  type        = string

  validation {
    condition     = can(regex("@sha256:[0-9a-f]{64}$", var.guardrails_image))
    error_message = "guardrails_image must reference an image by digest (…@sha256:<64 hex>), never by tag."
  }
}
