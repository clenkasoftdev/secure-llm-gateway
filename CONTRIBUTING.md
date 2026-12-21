# Contributing

Thank you for your interest. This project is developed on **GitLab**: [gitlab.com/clenkasoft/secure-llm-gateway](https://gitlab.com/clenkasoft/secure-llm-gateway). The [GitHub repository](https://github.com/clenkasoftdev/secure-llm-gateway) is a read-only mirror that GitLab overwrites on every change, so pull requests and issues there cannot be merged or answered; please use GitLab instead.

## Security issues

Do **not** open an issue or merge request for a vulnerability. Write to **security@clenkasoft.com** or open a *confidential* issue on GitLab, as described in [SECURITY.md](SECURITY.md).

## Questions, bugs and ideas

Open an [issue on GitLab](https://gitlab.com/clenkasoft/secure-llm-gateway/-/issues). For anything larger than a small fix, please open an issue before writing code: the design decisions behind the project are recorded in [docs/adr/](docs/adr/), and a change that contradicts one needs a new ADR first.

## Merge requests

1. Fork the project on GitLab and create a branch named after the issue, for example `fix/42-short-description`.
2. Run the checks of the service you changed locally (see below). The merge request pipeline runs the same checks, plus SAST, secret detection, IaC and container scanning; it must pass before anything is merged.
3. Write commit messages in the [Conventional Commits](https://www.conventionalcommits.org/) style, `type(scope): summary` (for example `fix(gateway): …`, `docs: …`), and refer to the issue in the body: `Refs #42`. Signed commits are welcome.
4. Open the merge request against `main` and describe what changed and why. If the change touches a component, a data flow or a trust boundary, update the [threat model](docs/threat-model.md) in the same merge request.

Pipelines of merge requests from forks run in the fork and never receive access to this project's Azure deployment; only pipelines on this project's `main` branch can deploy.

## Local checks

**Gateway** (`services/gateway`, .NET 10):

```bash
dotnet format whitespace . --folder --verify-no-changes
dotnet build Gateway.slnx --configuration Release     # warnings are errors
dotnet test
```

**Guardrails** (`services/guardrails`, Python 3.13 with uv):

```bash
uv run ruff format --check .
uv run ruff check .
uv run mypy
uv run pytest --cov            # fails below 90 % coverage
```

**Both services together:** `docker compose up --build -d`, as described in the [README](README.md#quick-start).

## License

By contributing you agree that your contribution is licensed under the project's [MIT license](LICENSE).
