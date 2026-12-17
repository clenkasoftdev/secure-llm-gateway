#!/usr/bin/env bash
# Creates a local API key for the docker compose setup.
#
# Usage, in WSL (where Docker runs), from the repository root:
#   eval "$(services/gateway/tools/compose-key.sh)"            # client ID "local-dev"
#   eval "$(services/gateway/tools/compose-key.sh team-a)"     # any other client ID
#
# Writes one file per configuration key to .secrets/gateway/ (git-ignored). compose mounts that
# folder read-only at /run/secrets, where the gateway reads every file as a configuration value
# (file name = key with "--" as separator, content = value; the same names Key Vault uses in Azure,
# see src/Gateway.Api/Configuration/MountedSecrets.cs). Nothing goes into environment
# variables, which `docker inspect` would show to anyone with access to Docker.
#
# Every run creates a NEW pepper and key; restart the gateway afterwards. $KEY is printed only as
# an "export" line for eval. Same algorithm as tools/new-api-key.cs (ADR-0011):
# key = slg_<16 hex>.<43 base64url>, stored hash = HMAC-SHA256(pepper, secret), lowercase hex.
set -euo pipefail
umask 077   # files readable by you only; the container user gets access below, explicitly

repo="$(cd "$(dirname "$0")/../../.." && pwd)"
dir="$repo/.secrets/gateway"
client_id="${1:-local-dev}"

pepper="$(openssl rand -base64 32)"
key_id="$(openssl rand -hex 8)"
secret="$(openssl rand 32 | base64 | tr '+/' '-_' | tr -d '=\n')"
pepper_hex="$(printf '%s' "$pepper" | base64 -d | od -An -v -tx1 | tr -d ' \n')"
hash="$(printf '%s' "$secret" | openssl dgst -sha256 -mac HMAC -macopt "hexkey:$pepper_hex" | awk '{print $NF}')"

rm -rf "$dir"
mkdir -p "$dir"
write() { printf '%s' "$2" > "$dir/$1"; }   # no trailing newline: the content is the value
write authentication--apikeys--pepper "$pepper"
write authentication--apikeys--keys--0--keyid "$key_id"
write authentication--apikeys--keys--0--clientid "$client_id"
write authentication--apikeys--keys--0--secrethash "$hash"

# The gateway runs as UID 1654 inside the container. Which UID that is on this machine depends
# on how Docker maps users: rootless Docker maps container UID n to <your subuid base> + n - 1,
# userns-remap to <dockremap subuid base> + n, plain Docker not at all. Grant read access to
# exactly that one UID, nobody else.
container_uid=1654
subuid_base() {
  grep "^$1:" /etc/subuid | cut -d: -f2 | grep . \
    || { echo "No /etc/subuid entry for '$1'; cannot work out the container user's UID." >&2; exit 1; }
}
security="$(docker info --format '{{json .SecurityOptions}}' 2>/dev/null || true)"
if grep -q rootless <<<"$security"; then
  base="$(subuid_base "$(id -un)")"
  host_uid=$((base + container_uid - 1))
elif grep -q userns <<<"$security"; then
  base="$(subuid_base dockremap)"
  host_uid=$((base + container_uid))
else
  host_uid=$container_uid
fi
setfacl -m "u:$host_uid:rx" "$dir"
setfacl -m "u:$host_uid:r" "$dir"/*

echo "Key for '$client_id' written to .secrets/gateway (readable by host UID $host_uid). Restart the gateway." >&2
echo "export KEY=slg_${key_id}.${secret}"
