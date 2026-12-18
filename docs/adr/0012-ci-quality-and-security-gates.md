# ADR-0012: CI quality and security gates on the GitLab Free tier

- **Status:** Accepted
- **Date:** 2026-12-15

## Context

ADR-0007 fixed the pipeline *structure* (parent pipeline, one child per service). This ADR records what the pipelines *enforce*, and how, given three constraints:

- The project runs on the **GitLab Free tier**. Dependency scanning, the MR security widget and security approval policies are Ultimate features. SAST and Secret Detection are available, but they only *report*: their jobs pass even when they find something.
- A merge must be blocked by anything we would not ship: failing tests, falling coverage, known-vulnerable dependencies, committed secrets, serious SAST findings.
- CI must check the same things, with the same tool versions, as the dev container. Otherwise "green locally" means nothing.

## Decision

**Merge protection.** `main` is protected (no direct pushes); MRs need a successful pipeline and resolved threads. Every MR has a pipeline, because the security jobs run unconditionally (a docs-only MR would otherwise have none and could not be merged).

**One pipeline per event.** MR pipelines for merge requests; full pipelines on `main`, tags and schedules (no schedule is configured since v0.6.0, see below). No duplicate branch pipelines. Service children run in MRs only when their service, the contract or the CI definition changed; on `main` everything runs.

**Quality gates per service**, defined next to the code they check:

| Gate | Guardrails (Python) | Gateway (.NET) |
|---|---|---|
| Format | `ruff format --check` | `dotnet format whitespace --folder` |
| Lint / analyzers | `ruff check` (incl. bandit rules) | build with analyzers, warnings as errors |
| Types | `mypy --strict` | compiler, nullable reference types |
| Tests | pytest, JUnit report | xUnit, JUnit report |
| Coverage gate | 90 % lines (`fail_under`) | 90 % lines, 80 % branches (ReportGenerator summary) |
| Dependencies | `pip-audit` on the locked, hashed set | `dotnet list package --vulnerable --include-transitive` |

New CVEs are published without any code change. Until v0.6.0 a weekly scheduled pipeline re-ran the audits; since then Renovate's vulnerability alerts cover this, with two gaps recorded in [ADR-0013](0013-container-images-and-supply-chain.md).

**Security gate in the parent pipeline.** GitLab SAST (Semgrep, C# and Python) and Secret Detection run in every pipeline. `ci/scripts/security_gate.py` reads both reports and fails the pipeline on **any** secret and on SAST findings at or above `High` (`SAST_FAIL_SEVERITY`). A missing or unreadable report also fails. The gate prints rule, file and line only, never matched values: the secret report may contain the secret itself.

**Reproducible tooling.** Python tools come from `uv.lock` (`uv sync --locked`); .NET tools from the tool manifest (`dotnet-tools.json`); packages from `Directory.Packages.props`. CI images pin the toolchain's minor version (uv 0.13, Python 3.13, .NET SDK 10.0). No interpreter or tool is downloaded at job time outside these pins. Semgrep metrics are switched off explicitly (`SAST_SEMGREP_METRICS: "false"`).

**Coverage measures our code only.** Code from source generators (`obj/**/*.g.cs`) is excluded by path. Attribute-based exclusion (`GeneratedCodeAttribute`) was tried and rejected: it made coverlet drop the whole `Gateway.Infrastructure` assembly and reported 96.6 % on a third of the code.

## Alternatives considered

- **Ultimate's dependency scanning and security policies** — not available on Free; the audit jobs and the gate cover the same ground for this project.
- **Leave scanner findings to manual review** — on Free there is no MR widget, so nobody would see them; a finding must fail the pipeline.
- **Coverage gate via a third-party service** (Codecov etc.) — another account and token holding repository data; the built-in report and a threshold check suffice.
- **Use the newest `JunitXml.TestLogger`** — `JunitXml.TestLogger` 7+ ships a Microsoft Testing Platform 2.x extension that conflicts with xunit.v3 3.0 (MTP 1.x). Held at 6.1.0 until the test stack moves to MTP 2.

## Consequences

- Positive: nothing reaches `main` without tests, coverage, dependency audits and security scans passing; results appear in the MR (tests, coverage, code quality).
- Positive: the same commands run locally and in CI; a CI failure can be reproduced in the dev container.
- Negative / accepted trade-offs:
  - Semgrep's C# parser does not support C# 12 primary constructors; 7 declarations are partly unanalysed (≈ 99.4 % of lines parsed). The .NET analyzers in the build cover C# with the real compiler.
  - Secret Detection scans the commits of each MR, not the full history. A full-history scan (`SECRET_DETECTION_HISTORIC_SCAN=true`) is required before the repository becomes public.
  - Image tags pin minor versions, not digests; a re-pushed tag would change the toolchain unnoticed. (Resolved in v0.6.0: images are pinned by digest and kept current by Renovate, [ADR-0013](0013-container-images-and-supply-chain.md).)
  - GitLab's coverage badge does not count coverage from child pipelines, so the project has no coverage badge. Coverage is enforced by the gates and shown in each merge request.
  - Coverage thresholds are fixed numbers and need raising by hand as coverage grows.
- Follow-ups:
  - v0.6.0: images pinned by digest with automated updates; container scanning, SBOM and signing for our own images; move the test stack to MTP 2 and lift the `TestLogger` pin (done, see the update below).
  - v1.0.0: full-history secret scan before making the project public.

## Update 2026-12-16: test stack on Microsoft.Testing.Platform 2

xunit.v3 4.x supports only Microsoft.Testing.Platform (MTP) 2, and MTP 2 no longer runs under the VSTest mode of `dotnet test` with the .NET 10 SDK. The gateway's tests therefore moved to the MTP mode (`"test": {"runner": "Microsoft.Testing.Platform"}` in `services/gateway/global.json`). The gates and thresholds are unchanged; how the results are produced changed:

| | Before (VSTest) | After (MTP 2) |
|---|---|---|
| JUnit report | `JunitXml.TestLogger` (`--logger junit`) | xunit's built-in report (`--report-xunit-junit`) |
| Coverage | `coverlet.collector` + `coverage.runsettings` | `coverlet.MTP` + `testconfig.json` (`--coverlet --config-file`) |
| Packages | `Microsoft.NET.Test.Sdk`, `xunit.runner.visualstudio`, `coverlet.collector`, `JunitXml.TestLogger` | `coverlet.MTP` (xunit.v3 brings the platform) |

First run (16 Dec 2026): 115 tests (67 unit, 48 API), coverage on the three application assemblies 96.9 % lines and 84.8 % branches (before: 96.2 % and 86.2 %). The branch value shifted with the coverlet version (6.0.4 to 10.1.1), not with the code; both stay well above the gates.

Decisions:

- **coverlet.MTP rather than Microsoft's code coverage extension.** xUnit's documentation suggests `Microsoft.Testing.Extensions.CodeCoverage`. coverlet.MTP is the same engine as before, so the measured values and the thresholds keep their meaning. Switching engines would change the numbers for reasons unrelated to the code.
- **Settings in a config file, not on the command line.** Without a config file, coverlet.MTP adds default attribute exclusions, among them `GeneratedCodeAttribute`, the exclusion this ADR rejected above. A config file is authoritative: coverlet then uses exactly its settings and no defaults. It therefore also states what the defaults used to do: only `Gateway.*` assemblies, no test assemblies, no assemblies without sources.
- **One `dotnet test` run per test project**, each with its own results directory. In one run over the solution, MTP writes all projects into one directory, where coverlet's report files differ only by a timestamp.
- **VSTest packages removed** (`Microsoft.NET.Test.Sdk`, `xunit.runner.visualstudio`). xUnit documents them as needed only by VSTest-based runners. If an editor's test explorer still needs VSTest, they can be added back without affecting the MTP runs.

The `JunitXml.TestLogger` pin and its entry under "Alternatives considered" are obsolete; the package is no longer used.

## Update 2026-12-18: IaC scanning

The security gate also evaluates GitLab's IaC scanning (KICS) for Terraform, Dockerfiles and `compose.yaml`: findings at or above `IAC_FAIL_SEVERITY` (default High) fail the pipeline, a missing report fails as well. The scanner's report is renamed to `gl-iac-report.json`, because it would otherwise share Semgrep's file name in the gate's working folder. Accepted findings are marked in the code with a reason (ADR-0014).
