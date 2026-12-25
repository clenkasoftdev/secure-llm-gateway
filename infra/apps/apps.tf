# The two services as Container Apps (ADR-0014): the app layer (ADR-0015). Everything they run on
# comes from the platform layer (infra/platform) and is only read here (main.tf).
#   gateway     external HTTPS ingress, secrets from Key Vault as files in /run/secrets
#   guardrails  internal ingress only: reachable from apps in this environment, not from outside
# Both: images by digest from ACR, pulled with id-slg-runtime; scale to zero; single revision.
# The gateway calls Azure OpenAI (ADR-0017) with the same identity.
#
# Not available in Container Apps: a security context (read-only root file system, enforced
# non-root user, dropped capabilities) as under docker compose. Both images already run as numeric
# non-root users and write nothing; the platform just cannot enforce it (ADR-0014).

locals {
  # The gateway's secrets in Key Vault, set by infra/tools/azure-key.sh. Each becomes an app secret
  # (a reference: the platform fetches the value with the runtime identity) and, through the
  # "secrets" volume, a file of the same name in /run/secrets. Versionless references: the latest
  # version is picked up within 30 minutes.
  gateway_secrets = [
    "authentication--apikeys--pepper",
    "authentication--apikeys--keys--0--keyid",
    "authentication--apikeys--keys--0--clientid",
    "authentication--apikeys--keys--0--secrethash",
  ]

  # Internal FQDN of guardrails. HTTPS, not http://guardrails: with insecure connections off, the
  # environment redirects HTTP to HTTPS, and HttpClient would turn the redirected POST into a GET.
  guardrails_url = "https://guardrails.internal.${data.azurerm_container_app_environment.main.default_domain}/"
}

resource "azurerm_container_app" "guardrails" {
  name                         = "guardrails"
  container_app_environment_id = data.azurerm_container_app_environment.main.id
  resource_group_name          = data.azurerm_resource_group.apps.name
  revision_mode                = "Single"
  workload_profile_name        = "Consumption"
  tags                         = local.tags

  identity {
    type         = "UserAssigned"
    identity_ids = [data.azurerm_user_assigned_identity.runtime.id]
  }

  registry {
    server   = data.azurerm_container_registry.main.login_server
    identity = data.azurerm_user_assigned_identity.runtime.id
  }

  ingress {
    # Only apps in this environment; requests from outside get 404 from the environment's proxy.
    external_enabled           = false
    target_port                = 8000
    transport                  = "http"
    allow_insecure_connections = false

    traffic_weight {
      latest_revision = true
      percentage      = 100
    }
  }

  template {
    min_replicas = 0
    max_replicas = 2

    # Scale back to zero 10 minutes after the last request instead of the default 5: during a test
    # session, pauses between calls rarely cost a cold start (about 70 s for both apps), and an idle
    # app still costs nothing after that.
    cooldown_period_in_seconds = 600

    container {
      name   = "guardrails"
      image  = var.guardrails_image
      cpu    = 0.25
      memory = "0.5Gi"

      # Telemetry (TelemetrySetup.cs, telemetry.py; ADR-0016): with a connection string set, the app
      # exports to Azure Monitor with its managed identity; AZURE_CLIENT_ID names which one. The
      # connection string is not a credential here: Application Insights accepts Entra ID tokens
      # only. Terraform marks it sensitive, so plans do not print it.
      env {
        name  = "APPLICATIONINSIGHTS_CONNECTION_STRING"
        value = data.azurerm_application_insights.main.connection_string
      }

      env {
        name  = "AZURE_CLIENT_ID"
        value = data.azurerm_user_assigned_identity.runtime.client_id
      }

      # The Azure Monitor exporters also report their own usage ("statsbeat") to Microsoft by
      # default. Off, like every other product telemetry in this project.
      env {
        name  = "APPLICATIONINSIGHTS_STATSBEAT_DISABLED_ALL"
        value = "true"
      }

      # Generous on start (cold start after scale to zero), strict afterwards.
      startup_probe {
        transport               = "HTTP"
        port                    = 8000
        path                    = "/healthz"
        interval_seconds        = 2
        failure_count_threshold = 30
      }

      liveness_probe {
        transport = "HTTP"
        port      = 8000
        path      = "/healthz"
      }

      readiness_probe {
        transport = "HTTP"
        port      = 8000
        path      = "/readyz"
      }
    }
  }
}

resource "azurerm_container_app" "gateway" {
  name                         = "gateway"
  container_app_environment_id = data.azurerm_container_app_environment.main.id
  resource_group_name          = data.azurerm_resource_group.apps.name
  revision_mode                = "Single"
  workload_profile_name        = "Consumption"
  tags                         = local.tags

  identity {
    type         = "UserAssigned"
    identity_ids = [data.azurerm_user_assigned_identity.runtime.id]
  }

  registry {
    server   = data.azurerm_container_registry.main.login_server
    identity = data.azurerm_user_assigned_identity.runtime.id
  }

  dynamic "secret" {
    for_each = toset(local.gateway_secrets)
    content {
      name                = secret.value
      key_vault_secret_id = "${data.azurerm_key_vault.main.vault_uri}secrets/${secret.value}"
      identity            = data.azurerm_user_assigned_identity.runtime.id
    }
  }

  ingress {
    # The public API. HTTPS only; the environment's proxy terminates TLS and forwards to 8080.
    external_enabled           = true
    target_port                = 8080
    transport                  = "http"
    allow_insecure_connections = false

    traffic_weight {
      latest_revision = true
      percentage      = 100
    }
  }

  template {
    min_replicas = 0
    max_replicas = 2

    # Scale back to zero 10 minutes after the last request instead of the default 5: during a test
    # session, pauses between calls rarely cost a cold start (about 70 s for both apps), and an idle
    # app still costs nothing after that.
    cooldown_period_in_seconds = 600

    # All app secrets as files: /run/secrets/<secret name>, read by the gateway (MountedSecrets).
    volume {
      name         = "secrets"
      storage_type = "Secret"
    }

    container {
      name   = "gateway"
      image  = var.gateway_image
      cpu    = 0.5
      memory = "1Gi"

      volume_mounts {
        name = "secrets"
        path = "/run/secrets"
      }

      # Telemetry: as for guardrails above.
      env {
        name  = "APPLICATIONINSIGHTS_CONNECTION_STRING"
        value = data.azurerm_application_insights.main.connection_string
      }

      env {
        name  = "AZURE_CLIENT_ID"
        value = data.azurerm_user_assigned_identity.runtime.client_id
      }

      env {
        name  = "APPLICATIONINSIGHTS_STATSBEAT_DISABLED_ALL"
        value = "true"
      }

      env {
        name  = "Guardrails__BaseAddress"
        value = local.guardrails_url
      }

      # Scale to zero: the first request after idle waits while Container Apps starts a guardrails
      # replica. Measured 25 Dec 2026: replica scheduled at +0 s, image pulled and container started
      # at +18 s, then the app's own start. The former 10 s / 20 s gave up before it was ready.
      # 30 s / 60 s are the maximums the gateway accepts (GuardrailsOptions), and the retry now waits
      # for the same replica instead of giving up. Still fail closed: no answer means 503. Trade-off:
      # if guardrails is down rather than cold, callers wait up to 60 s for that 503 until the
      # circuit breaker opens.
      env {
        name  = "Guardrails__AttemptTimeout"
        value = "00:00:30"
      }

      env {
        name  = "Guardrails__TotalTimeout"
        value = "00:01:00"
      }

      # The model behind the API (ADR-0017): Azure OpenAI with the runtime identity. No key exists;
      # the gateway asks Entra ID for a token as AZURE_CLIENT_ID above. Clients send the alias
      # "default" (or no model) and get the deployment; the deployment name is not part of the API.
      env {
        name  = "Llm__Provider"
        value = "AzureOpenAI"
      }

      env {
        name  = "Llm__AzureOpenAI__Endpoint"
        value = data.azurerm_cognitive_account.openai.endpoint
      }

      env {
        name  = "Llm__Models__default"
        value = var.openai_deployment_name
      }

      # The environment's proxy runs in the apps subnet: trust X-Forwarded-For from there only.
      env {
        name  = "ForwardedHeaders__KnownNetworks__0"
        value = local.apps_subnet_prefix
      }

      startup_probe {
        transport               = "HTTP"
        port                    = 8080
        path                    = "/healthz"
        interval_seconds        = 2
        failure_count_threshold = 30
      }

      liveness_probe {
        transport = "HTTP"
        port      = 8080
        path      = "/healthz"
      }

      readiness_probe {
        transport = "HTTP"
        port      = 8080
        path      = "/readyz"
      }
    }
  }

  # Guardrails first: the gateway's first request must find it.
  depends_on = [azurerm_container_app.guardrails]
}
