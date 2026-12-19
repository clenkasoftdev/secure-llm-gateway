variable "resource_group_name" {
  description = "Resource group of the app layer, created by bootstrap.sh."
  type        = string
  default     = "rg-slg-prod-apps"
}

variable "platform_resource_group_name" {
  description = "Resource group of the platform layer (infra/platform), created by bootstrap.sh."
  type        = string
  default     = "rg-slg-prod-platform"
}

variable "runtime_identity_name" {
  description = "User-assigned identity created by bootstrap.sh in the platform group (AcrPull, Key Vault Secrets User)."
  type        = string
  default     = "id-slg-runtime"
}

# The following three must match the names in infra/platform.
variable "environment_name" {
  description = "Container Apps environment of the platform layer."
  type        = string
  default     = "cae-slg-prod"
}

variable "virtual_network_name" {
  description = "Virtual network of the platform layer."
  type        = string
  default     = "vnet-slg-prod"
}

variable "subnet_name" {
  description = "Subnet of the Container Apps environment."
  type        = string
  default     = "snet-apps"
}

variable "application_insights_name" {
  description = "Application Insights of the platform layer; both apps send their telemetry there."
  type        = string
  default     = "appi-slg-prod"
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
