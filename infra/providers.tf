provider "azurerm" {
  # Authentication comes from the environment in CI: ARM_USE_OIDC, ARM_OIDC_TOKEN (GitLab ID
  # token), ARM_CLIENT_ID, ARM_TENANT_ID, ARM_SUBSCRIPTION_ID. Nothing is configured here, so the
  # same code also runs locally with `az login`.

  # Resource providers are registered once by the bootstrap; the deploy identity has no
  # subscription-wide rights to register them (and v5's default is "none" anyway).
  resource_provider_registrations = "none"

  # Data-plane access to storage via Entra ID, never via account keys.
  storage_use_azuread = true

  features {
    key_vault {
      # On destroy, Key Vault goes into soft delete (with its secrets) instead of being purged:
      # the deploy identity may not purge, and a later apply recovers the vault, pepper included.
      purge_soft_delete_on_destroy    = false
      recover_soft_deleted_key_vaults = true
    }
    log_analytics_workspace {
      permanently_delete_on_destroy = false
    }
  }
}
