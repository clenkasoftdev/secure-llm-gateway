#!/usr/bin/env bash
# Switches the project's CI ID tokens to an immutable subject (ADR-0014):
#   before: project_path:clenkasoft/secure-llm-gateway:ref_type:branch:ref:main
#   after:  project_id:<id>:ref_type:branch:ref:main
# A path can be renamed, transferred and later registered by someone else; the numeric
# project ID is never reused. Azure then trusts the ID, not the path.
#
# Run once, in WSL, before bootstrap.sh, which needs the project ID this script prints:
#   bash infra/bootstrap/gitlab-oidc-subject.sh
#
# Needs a personal access token with scope "api" of a Maintainer or Owner of the project.
# Create it with a short expiry and revoke it afterwards. The token is read without echo and
# handed to curl on stdin: it appears neither in the shell history nor in the process list.
set -euo pipefail

project="clenkasoft/secure-llm-gateway"
api="https://gitlab.com/api/v4/projects/${project//\//%2F}"

read -rsp "GitLab personal access token (scope api): " token; echo >&2

# PUT returns the updated project as JSON; nothing in it is secret.
response="$(printf 'PRIVATE-TOKEN: %s\n' "$token" | curl --silent --show-error --fail-with-body \
  -H @- --request PUT --header 'Content-Type: application/json' \
  --data '{"ci_id_token_sub_claim_components": ["project_id", "ref_type", "ref"]}' "$api")"
unset token

printf '%s' "$response" | python3 -c '
import json, sys
p = json.load(sys.stdin)
components = p.get("ci_id_token_sub_claim_components")
if components != ["project_id", "ref_type", "ref"]:
    sys.exit(f"Setting not applied, GitLab reports: {components!r}")
pid = p["id"]
print(f"Subject of ID tokens on main from now on: project_id:{pid}:ref_type:branch:ref:main")
print(f"Project ID for bootstrap.sh: {pid}")
'
