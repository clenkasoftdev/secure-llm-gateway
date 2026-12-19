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
    application_insights {
      # Otherwise Azure adds a "Failure Anomalies" alert rule next to Application Insights at
      # creation: a resource outside Terraform, with e-mail notifications nobody configured.
      disable_generated_rule = true
    }

    key_vault {
      # The vault is never destroyed by Terraform (prevent_destroy in keyvault.tf). Should it be
      # deleted by hand, it goes into soft delete and is never purged from here; an apply in the
      # same group then recovers it, secrets included (needs rights on deleted vaults, ADR-0015).
      purge_soft_delete_on_destroy    = false
      recover_soft_deleted_key_vaults = true
    }
    log_analytics_workspace {
      permanently_delete_on_destroy = false
    }
  }
}
