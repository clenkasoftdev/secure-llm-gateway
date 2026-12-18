terraform {
  required_version = ">= 1.17.0, < 2.0.0"

  required_providers {
    azurerm = {
      # Exact version and package hashes: .terraform.lock.hcl (committed).
      source  = "hashicorp/azurerm"
      version = "~> 5.16"
    }
  }

  # State in the storage account created by infra/bootstrap/bootstrap.sh, one blob per layer
  # (platform.tfstate, apps.tfstate). The account name comes from the CI variable TF_STATE_ACCOUNT
  # (terraform init -backend-config=...); it is an identifier, but kept out of the code like the
  # other Azure IDs.
  backend "azurerm" {
    # use_oidc: log in with the GitLab ID token (ARM_OIDC_TOKEN), no secret.
    # use_azuread_auth: Entra ID also for the blob itself; the account has no usable keys.
    container_name   = "tfstate"
    key              = "platform.tfstate"
    use_oidc         = true
    use_azuread_auth = true
  }
}
