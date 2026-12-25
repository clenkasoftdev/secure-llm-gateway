# Release

How a version `vX.Y.Z` is released. A release builds nothing: it promotes the images that the `main` pipeline built, scanned and signed for the tagged commit, after verifying their signatures (`release-images` in `.gitlab-ci.yml`, [ADR-0013](../adr/0013-container-images-and-supply-chain.md)).

## 1. Before the tag

- All merge requests of the milestone are merged; the last one closes the milestone's issue (`Closes #N`), the others refer to it (`Refs #N`).
- The documents describe the version being released: README status and roadmap, the *System version* lines of the [threat model](../threat-model.md) and the [OWASP mapping](../owasp-llm-top-10.md), the known limitations in [SECURITY.md](../../SECURITY.md).
- The `main` pipeline of the commit to be tagged has passed, including `sign-*` and `publish-*`. Every `main` pipeline builds and signs both images and tags them with the commit SHA; that is what the release promotes.
- Do not retry the image jobs of that pipeline after tagging: a rebuild would put a new image under the same SHA tag.

## 2. Signed tag (in WSL, where the signing key is)

```bash
git switch main && git pull --ff-only
git log -1 --format='%H %s'             # must be the commit whose pipeline passed
git tag -s vX.Y.Z -m 'vX.Y.Z'
git push origin vX.Y.Z
```

## 3. Release pipeline

The tag pipeline runs `release-images`. For each service it looks up the image of the tagged commit, verifies its signature against this project's identity, and adds the version tag. Its log ends with one line per service:

```
Released registry.gitlab.com/clenkasoft/secure-llm-gateway/gateway:vX.Y.Z = sha256:…
Released registry.gitlab.com/clenkasoft/secure-llm-gateway/guardrails:vX.Y.Z = sha256:…
```

Keep the two digests for the release notes.

## 4. Verify like a stranger

Without a registry login, for both images:

```bash
docker logout registry.gitlab.com
for service in gateway guardrails; do
  docker run --rm \
    -e image="registry.gitlab.com/clenkasoft/secure-llm-gateway/$service:vX.Y.Z" \
    -e identity='https://gitlab.com/clenkasoft/secure-llm-gateway//.gitlab-ci.yml@refs/heads/main' \
    alpine:3.22 sh -c '
      apk add --no-cache -q cosign &&
      cosign verify "$image" --certificate-identity "$identity" --certificate-oidc-issuer https://gitlab.com >/dev/null &&
      cosign verify-attestation "$image" --type cyclonedx --certificate-identity "$identity" --certificate-oidc-issuer https://gitlab.com >/dev/null &&
      echo "$image: signature and SBOM attestation valid"'
done
```

## 5. Deploy to Azure

Every `main` pipeline builds new images, so Azure runs whatever the last `apps-apply` deployed. The environment exists only during test sessions ([ADR-0018](../adr/0018-environment-on-demand.md)), so this step is optional. To run exactly the release, use the `main` pipeline of the tagged commit: `apps-plan` either creates the environment and both apps (no session running) or changes only the two images' digests (a session running), then run `apps-apply`, and `apps-destroy` when done. If Terraform reports the saved plan as stale (the state changed after the plan), retry `apps-plan` in the same pipeline and apply again.

## 6. GitLab release

Deploy → Releases → **Create a new release**: tag `vX.Y.Z`, title `vX.Y.Z`, the milestone, and release notes with what changed, the two image digests from step 3 and a link to [Verifying an image](../../SECURITY.md#verifying-an-image).

## 7. Afterwards

- **Registry:** report orphaned signature tags, and delete them if there are any ([`infra/tools/registry-orphans.sh`](../../infra/tools/registry-orphans.sh), short-lived token, revoked afterwards).
- **Mirror:** Settings → Repository → Mirroring repositories shows a successful update after the tag push; the tag is on [GitHub](https://github.com/clenkasoftdev/secure-llm-gateway/tags) ([runbook](github-mirror.md)).
- **Milestone:** close it.
