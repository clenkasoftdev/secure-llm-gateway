#!/usr/bin/env bash
# Finds cosign signature (.sig) and attestation (.att) tags in this project's GitLab container
# registry whose image no longer exists, and optionally deletes them. Run by hand, at each
# release (docs/runbooks/release.md). Without --delete it only reports and changes nothing.
#
# Why orphans appear: the image tag on main is the commit SHA. A pipeline rerun on the same
# commit builds a new image under the same tag; the old manifest loses its tag and its .sig and
# .att are left behind. The registry cleanup policy keeps every sha256-* tag on purpose, because
# it cannot tell the signatures of release images from others.
#
# A cosign tag is named sha256-<hex>.sig or sha256-<hex>.att after the digest of the image it
# belongs to. It is an orphan when no other tag in the same repository points at the manifest
# sha256:<hex>. Signatures of images that still exist are never touched: public verification
# and the pipeline's verify steps need them.
#
# Usage (WSL, with a short-lived personal access token, revoked afterwards):
#   read -rs GITLAB_TOKEN && export GITLAB_TOKEN   # scope read_api to report, api to delete
#   bash infra/tools/registry-orphans.sh           # report only
#   bash infra/tools/registry-orphans.sh --delete  # delete the orphans it reports
#   unset GITLAB_TOKEN
set -euo pipefail

API="https://gitlab.com/api/v4/projects/89643401"
: "${GITLAB_TOKEN:?Set GITLAB_TOKEN first: read -rs GITLAB_TOKEN && export GITLAB_TOKEN}"
DELETE=false
[[ ${1:-} == --delete ]] && DELETE=true

umask 077
WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT
# Token in a header file, not on the command line, so it does not show in ps.
# Every curl retries with backoff: GitLab answers 429 when the per-tag lookups come too
# fast, and curl honours its Retry-After header.
printf 'PRIVATE-TOKEN: %s\n' "$GITLAB_TOKEN" > "$WORK/auth"

# Fetches every page of a GitLab list endpoint and prints one JSON array.
fetch_all() {
  local url=$1 sep='?' page=1 n=0
  [[ $url == *\?* ]] && sep='&'
  rm -f "$WORK"/page-*.json
  while [[ -n $page ]]; do
    n=$((n + 1))
    curl -sSf --retry 8 --retry-max-time 300 -H @"$WORK/auth" -D "$WORK/headers" \
      "${url}${sep}per_page=100&page=${page}" -o "$WORK/page-$n.json"
    page=$(grep -i '^x-next-page:' "$WORK/headers" | tr -d '\r' | awk '{print $2}')
  done
  jq -s 'add' "$WORK"/page-*.json
}

COSIGN_TAG='^sha256-[0-9a-f]{64}\.(sig|att)$'
total_orphans=0

for repo in $(fetch_all "$API/registry/repositories" | jq -r '.[] | "\(.id)=\(.name)"'); do
  repo_id=${repo%%=*}
  repo_name=${repo#*=}
  fetch_all "$API/registry/repositories/$repo_id/tags" | jq -r '.[].name' > "$WORK/tags"

  # Digests of all images that exist: every tag that is not a cosign tag. The list endpoint
  # does not return digests, so each image tag is looked up once. The loops read from files,
  # not from a pipe, so they run in this shell and a failed lookup ends the whole script:
  # a missing digest would make a valid signature look like an orphan.
  grep -Ev "$COSIGN_TAG" "$WORK/tags" > "$WORK/image-tags" || true
  grep -E "$COSIGN_TAG" "$WORK/tags" > "$WORK/cosign-tags" || true
  : > "$WORK/image-digests"
  while read -r tag; do
    if ! digest=$(curl -sSf --retry 8 --retry-max-time 300 -H @"$WORK/auth" \
        "$API/registry/repositories/$repo_id/tags/$tag" | jq -er '.digest'); then
      echo "Lookup of $repo_name:$tag failed; nothing reported, nothing deleted." >&2
      exit 1
    fi
    echo "$digest" >> "$WORK/image-digests"
    sleep 0.5   # stay below GitLab's rate limit for the registry API
  done < "$WORK/image-tags"

  # Every image tag must have produced a digest, or the comparison below is not safe.
  if [[ $(wc -l < "$WORK/image-digests") -ne $(wc -l < "$WORK/image-tags") ]]; then
    echo "Digest count does not match image tag count for $repo_name; stopping." >&2
    exit 1
  fi

  # Orphans: cosign tags whose sha256:<hex> is not among the image digests.
  : > "$WORK/orphans"
  while read -r tag; do
    hex=${tag#sha256-}
    hex=${hex%.*}
    grep -qx "sha256:$hex" "$WORK/image-digests" || echo "$tag" >> "$WORK/orphans"
  done < "$WORK/cosign-tags"

  images=$(sort -u "$WORK/image-digests" | wc -l)
  cosign=$(wc -l < "$WORK/cosign-tags")
  orphans=$(wc -l < "$WORK/orphans")
  total_orphans=$((total_orphans + orphans))
  echo "== $repo_name: $(wc -l < "$WORK/tags") tags, $images image digests, $cosign cosign tags, $orphans orphans"
  sed 's/^/   /' "$WORK/orphans"

  if $DELETE; then
    while read -r tag; do
      curl -sSf --retry 8 --retry-max-time 300 -X DELETE -H @"$WORK/auth" "$API/registry/repositories/$repo_id/tags/$tag" >/dev/null
      echo "   deleted $tag"
      sleep 0.5
    done < "$WORK/orphans"
  fi
done

$DELETE || echo "Report only. $total_orphans orphans found; run with --delete to remove them."
