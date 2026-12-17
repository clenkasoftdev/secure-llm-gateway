#!/bin/sh
# Logs cosign in to Azure Container Registry with this job's GitLab ID token: no stored secret,
# no Azure CLI (ADR-0014). Two documented exchanges:
#   1. GitLab ID token -> Entra ID access token of id-slg-deploy, valid for ACR only
#      (client credentials with a federated assertion; the identity trusts only main of this project)
#   2. Entra ID access token -> ACR refresh token (the registry's /oauth2/exchange endpoint)
# cosign then logs in with the fixed user name ACR expects for token logins.
#
# Tokens never appear as command-line arguments (visible in the process list) and are never
# printed: they go to curl and cosign on stdin. Error responses contain no tokens and are shown.
#
# Needs: AZURE_ID_TOKEN (id_tokens, aud api://AzureADTokenExchange), AZURE_CLIENT_ID,
# AZURE_TENANT_ID (protected CI variables), AZURE_REGISTRY; curl, jq, cosign.
set -eu

: "${AZURE_ID_TOKEN:?missing (id_tokens in the job)}"
: "${AZURE_CLIENT_ID:?missing (protected CI variable)}"
: "${AZURE_TENANT_ID:?missing (protected CI variable)}"
: "${AZURE_REGISTRY:?missing (CI variable)}"

fail() {  # fail <step> <response body>
  echo "ACR login failed at: $1" >&2
  printf '%s\n' "$2" | jq -r '.error_description // .errors // .' >&2 2>/dev/null || printf '%s\n' "$2" >&2
  exit 1
}

# 1. Scope: the registry's audience only, not Azure Resource Manager, so this token is useless for
#    anything but registry access, should it ever leak.
entra="$(printf '%s' "$AZURE_ID_TOKEN" | curl --silent --show-error --fail-with-body \
  --data-urlencode "client_id=$AZURE_CLIENT_ID" \
  --data-urlencode "grant_type=client_credentials" \
  --data-urlencode "scope=https://containerregistry.azure.net/.default" \
  --data-urlencode "client_assertion_type=urn:ietf:params:oauth:client-assertion-type:jwt-bearer" \
  --data-urlencode "client_assertion@-" \
  "https://login.microsoftonline.com/$AZURE_TENANT_ID/oauth2/v2.0/token")" \
  || fail "Entra ID token" "$entra"
access_token="$(printf '%s' "$entra" | jq -r '.access_token // empty')"
[ -n "$access_token" ] || fail "Entra ID token (no access_token)" "$entra"

# 2. The registry checks the identity's role (AcrPush on the resource group) and returns its own token.
acr="$(printf '%s' "$access_token" | curl --silent --show-error --fail-with-body \
  --data-urlencode "grant_type=access_token" \
  --data-urlencode "service=$AZURE_REGISTRY" \
  --data-urlencode "tenant=$AZURE_TENANT_ID" \
  --data-urlencode "access_token@-" \
  "https://$AZURE_REGISTRY/oauth2/exchange")" \
  || fail "ACR exchange" "$acr"
refresh_token="$(printf '%s' "$acr" | jq -r '.refresh_token // empty')"
[ -n "$refresh_token" ] || fail "ACR exchange (no refresh_token)" "$acr"

printf '%s' "$refresh_token" | cosign login "$AZURE_REGISTRY" \
  --username 00000000-0000-0000-0000-000000000000 --password-stdin
