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

variable "environment_name" {
  description = "Container Apps environment, created by this layer (ADR-0018)."
  type        = string
  default     = "cae-slg-prod"
}

# The following must match the names in infra/platform.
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

variable "openai_deployment_name" {
  description = "Model deployment the gateway's \"default\" alias maps to. Must match the deployment in infra/platform/openai.tf (its output openai_deployment_name)."
  type        = string
  default     = "chat"

  validation {
    condition     = can(regex("^[A-Za-z0-9._-]{1,64}$", var.openai_deployment_name))
    error_message = "openai_deployment_name must be 1 to 64 letters, digits, dots, hyphens or underscores."
  }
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
