# GitHub mirror

GitLab is the source of truth. [github.com/clenkasoftdev/secure-llm-gateway](https://github.com/clenkasoftdev/secure-llm-gateway) is a read-only copy that GitLab pushes to after every change.

## How it is set up

- **GitLab:** Settings → Repository → Mirroring repositories: push mirror to `ssh://git@github.com/clenkasoftdev/secure-llm-gateway.git`, authentication *SSH public key*, user `git`, **Mirror only protected branches** on (so only `main`; tags are always mirrored), **Keep divergent refs** off (GitLab's state wins).
- **Credential:** an SSH key pair that GitLab generated for this mirror. The private key never leaves GitLab; the public key is a **deploy key with write access** on the GitHub repository, valid for that repository only.
- **Host key:** GitHub's host keys were checked against [GitHub's published fingerprints](https://docs.github.com/en/authentication/keeping-your-account-and-data-secure/githubs-ssh-key-fingerprints) when the mirror was created.
- **GitHub repository:** Issues, Projects, Discussions, Wiki and Actions are off; the description points to GitLab. Pull requests cannot be switched off on GitHub; the README says where contributions go.
- **Releases:** the mirror carries the version tags, not GitLab's release entries (notes, image digests); releases are published on GitLab only.
- **Contributions:** [CONTRIBUTING.md](../../CONTRIBUTING.md) sends contributors to GitLab, and `.github/pull_request_template.md` says the same to anyone who opens a pull request on GitHub.
- **Commit signatures:** GitHub verifies the authors' commits against the signing keys registered in the author's GitHub account, so every key used for signing must be registered there as a *Signing Key*, not only on GitLab. Merge commits created by GitLab's merge button are unsigned on both sides.

## Check

GitLab → Settings → Repository → Mirroring repositories shows *Last successful update*. A failing mirror is shown there and in an e-mail to the maintainer; the GitLab project is not affected.

## Rotate the key (yearly, next by December 2027)

The deploy key does not expire, so it is replaced on a schedule.

1. GitLab → Mirroring repositories: delete the mirror entry. Its key pair is deleted with it.
2. Add the mirror again with the same settings as above, and check the host key fingerprints again.
3. **Copy SSH public key** of the new entry.
4. GitHub → Settings → Deploy keys: add it with write access, title `gitlab-push-mirror (<date>, rotate by <date + 1 year>)`, then delete the old key.
5. GitLab: **Update now**; *Last successful update* must show the current time.

## If the mirror was tampered with

Delete the deploy key on GitHub, then push GitLab's state again by rotating the key as above. Because **Keep divergent refs** is off, the first update overwrites anything pushed to the mirror by someone else. Images are not affected: they are only in GitLab's registry and Azure, and their signatures name this project's GitLab pipeline.
