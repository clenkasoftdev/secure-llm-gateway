#!/usr/bin/env bash
# Puts the gateway's secrets into Key Vault (ADR-0014): the pepper (once) and one API key.
# The Azure counterpart of services/gateway/tools/compose-key.sh: same algorithm, same file names.
#
# Usage, in WSL, signed in with `az login` as a user with "Key Vault Secrets Officer":
#   eval "$(bash infra/tools/azure-key.sh)"                       # client ID "local-dev"
#   eval "$(bash infra/tools/azure-key.sh team-a)"                # another client ID
#   eval "$(bash infra/tools/azure-key.sh team-a --rotate-pepper)" # new pepper (all keys become invalid)
#   ... --ip 203.0.113.7                                           # if your address cannot be detected
#
# What it does:
#   1. Opens the vault's firewall for your current IPv4 address only, and ALWAYS closes it again
#      on exit (also on errors and Ctrl+C). Your address is taken from the vault's own refusal
#      ("Client address: ..."), not from a third-party "what is my IP" service.
#   2. Pepper: keeps the existing one; creates one only if none exists, or with --rotate-pepper.
#   3. Creates a new API key and stores key ID, client ID and HMAC hash. Index 0 only: running the
#      script again REPLACES the key, the old one stops working (one client in v0.7, see ADR-0014).
#   4. Prints the API key once, as an "export KEY=..." line for eval. Only its hash is stored.
#
# Secret values never appear as command-line arguments (the process list shows those): they are
# written to files in a private temporary folder, handed to az with --file, and deleted on exit.
# Key: slg_<16 hex>.<43 base64url>; stored hash: HMAC-SHA256(pepper, secret), lowercase hex (ADR-0011).
set -euo pipefail
umask 077
export AZURE_CORE_COLLECT_TELEMETRY=no

resource_group="rg-slg-prod-platform"
client_id="local-dev"
rotate_pepper=false
ip=""
while [ $# -gt 0 ]; do
  case "$1" in
    --rotate-pepper) rotate_pepper=true ;;
    --ip) ip="${2:?--ip needs an IPv4 address}"; shift ;;
    -*) echo "Unknown option: $1" >&2; exit 2 ;;
    *) client_id="$1" ;;
  esac
  shift
done

log() { printf '==> %s\n' "$*" >&2; }

vault="$(az keyvault list --resource-group "$resource_group" --query '[0].name' -o tsv)"
[ -n "$vault" ] || { echo "No Key Vault in $resource_group (run the Terraform apply first)." >&2; exit 1; }

work="$(mktemp -d)"
rule_added=""
cleanup() {
  # Runs on every exit. Closing the firewall again is the important part; a failure here is shown.
  if [ -n "$rule_added" ]; then
    log "closing the firewall again for $rule_added"
    az keyvault network-rule remove --name "$vault" --resource-group "$resource_group" \
      --ip-address "$rule_added" --output none \
      || echo "WARNING: could not remove $rule_added from $vault; remove it by hand (az keyvault network-rule remove)." >&2
  fi
  rm -rf "$work"
}
trap cleanup EXIT
trap 'exit 130' INT TERM

# Data-plane access works? (Listing returns names and IDs only, never values.)
reachable() { az keyvault secret list --vault-name "$vault" --query 'length(@)' -o tsv > /dev/null 2>&1; }

if ! reachable; then
  if [ -z "$ip" ]; then
    # The refusal names the address the vault sees, i.e. the one that has to be allowed.
    refusal="$(az keyvault secret list --vault-name "$vault" -o none 2>&1 || true)"
    ip="$(grep -oE 'Client address: [0-9.]+' <<<"$refusal" | head -1 | cut -d' ' -f3 || true)"
    [ -n "$ip" ] || { echo "Could not detect your IPv4 address from the vault's answer; use --ip." >&2; printf '%s\n' "$refusal" >&2; exit 1; }
  fi
  case "$ip" in *:*) echo "Key Vault firewall rules take IPv4 only; use --ip with your IPv4 address." >&2; exit 1 ;; esac
  log "opening the firewall of $vault for $ip/32 (removed again on exit)"
  az keyvault network-rule add --name "$vault" --resource-group "$resource_group" \
    --ip-address "$ip/32" --output none
  rule_added="$ip/32"

  # Rules take effect after a short delay; wait up to two minutes instead of failing at once.
  for _ in $(seq 1 24); do reachable && break; sleep 5; done
  reachable || { echo "The vault is still not reachable from $ip after two minutes." >&2; exit 1; }
fi

# set_secret <name> <value>: through a private file, never as an argument.
set_secret() {
  printf '%s' "$2" > "$work/value"
  az keyvault secret set --vault-name "$vault" --name "$1" --file "$work/value" --encoding utf-8 \
    --content-type "text/plain" --tags managed-by=azure-key.sh "client-id=$client_id" --output none
  rm -f "$work/value"
}

pepper_name="authentication--apikeys--pepper"
pepper_exists="$(az keyvault secret list --vault-name "$vault" \
  --query "length([?name=='$pepper_name'])" -o tsv)"
if [ "$pepper_exists" = "0" ] || [ "$rotate_pepper" = true ]; then
  if [ "$pepper_exists" = "0" ]; then
    log "creating the pepper"
  else
    log "ROTATING the pepper: every existing API key stops working"
  fi
  pepper="$(openssl rand -base64 32)"
  set_secret "$pepper_name" "$pepper"
else
  log "keeping the existing pepper"
  # Read into memory only: the new key's hash is computed with it.
  pepper="$(az keyvault secret show --vault-name "$vault" --name "$pepper_name" --query value -o tsv)"
fi

key_id="$(openssl rand -hex 8)"
secret="$(openssl rand 32 | base64 | tr '+/' '-_' | tr -d '=\n')"
pepper_hex="$(printf '%s' "$pepper" | base64 -d | od -An -v -tx1 | tr -d ' \n')"
hash="$(printf '%s' "$secret" | openssl dgst -sha256 -mac HMAC -macopt "hexkey:$pepper_hex" | awk '{print $NF}')"
unset pepper pepper_hex

log "storing API key $key_id for client '$client_id' (hash only)"
set_secret authentication--apikeys--keys--0--keyid "$key_id"
set_secret authentication--apikeys--keys--0--clientid "$client_id"
set_secret authentication--apikeys--keys--0--secrethash "$hash"

log "done. A new revision reads these values. A running one only after Container Apps refreshes them (up to 30 minutes) and its revision restarts."
echo "export KEY=slg_${key_id}.${secret}"
