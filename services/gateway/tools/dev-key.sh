#!/usr/bin/env bash
# Creates a local development API key and stores it in .NET user secrets (outside the repository).
#
# Usage, from services/gateway inside the dev container:
#   eval "$(tools/dev-key.sh)"            # client ID "local-dev"
#   eval "$(tools/dev-key.sh team-a)"     # any other client ID
#
# Afterwards $KEY holds the key in your shell; restart the gateway so it loads the new secrets.
# Every run generates a NEW pepper and key and replaces all user secrets of the gateway project.
# The key is printed only as an "export" line for eval; nothing is written into the repository.
set -euo pipefail

cd "$(dirname "$0")/.."
client_id="${1:-local-dev}"
project="src/Gateway.Api"

pepper="$(openssl rand -base64 32)"
output="$(API_KEY_PEPPER="$pepper" dotnet run tools/new-api-key.cs -- "$client_id")"

field() { grep -o "\"$1\": \"[^\"]*" <<<"$output" | cut -d'"' -f4; }
key="$(grep -o 'slg_[A-Za-z0-9._-]*' <<<"$output")"

dotnet user-secrets clear --project "$project" >/dev/null
dotnet user-secrets set "Authentication:ApiKeys:Pepper" "$pepper" --project "$project" >/dev/null
dotnet user-secrets set "Authentication:ApiKeys:Keys:0:KeyId" "$(field KeyId)" --project "$project" >/dev/null
dotnet user-secrets set "Authentication:ApiKeys:Keys:0:ClientId" "$client_id" --project "$project" >/dev/null
dotnet user-secrets set "Authentication:ApiKeys:Keys:0:SecretHash" "$(field SecretHash)" --project "$project" >/dev/null

echo "Development key for '$client_id' stored in user secrets. Restart the gateway to load it." >&2
echo "export KEY=$key"
