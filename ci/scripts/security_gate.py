"""Fail the pipeline on security findings.

GitLab's SAST, IaC scanning, Secret Detection and Container Scanning jobs only *report*: they pass even when
they find something, and on the Free tier there is no merge request widget showing the results.
This gate reads their JSON reports and turns findings into a failed job, so a finding blocks
the merge.

Policy:
  - Secret Detection: every finding fails. A committed secret is compromised, whatever its severity.
  - SAST: findings at or above SAST_FAIL_SEVERITY (default: High) fail; lower ones are listed only.
  - IaC scanning (KICS: Terraform, Dockerfiles, compose): findings at or above IAC_FAIL_SEVERITY
    (default: High) fail. Accepted findings are marked in the code itself (kics-scan ignore
    comments with a reason) and so never reach the report.
  - Container Scanning: findings at or above CONTAINER_FAIL_SEVERITY (default: High) fail. The
    scanner runs with CS_IGNORE_UNFIXED, so the reports only contain vulnerabilities that have a
    fix: something we can act on by rebuilding or updating, never a permanent red pipeline.

A missing or unreadable SAST, IaC or secret report also fails: a scanner that silently produced
nothing must not look like a clean result. Container reports exist only when an image was built
in this pipeline (an MR that changes no service builds none); every report that exists is checked.

Output never includes code extracts or matched values, only rule, file and line. The secret
report may contain the secret itself; printing it would copy it into the job log.

Standard library only, so it runs in any image with Python 3.
"""

from __future__ import annotations

import json
import os
import sys
from pathlib import Path
from typing import Any

SEVERITY_ORDER = ["Info", "Unknown", "Low", "Medium", "High", "Critical"]


def load_findings(path: Path) -> list[dict[str, Any]]:
    """Return the report's findings; raise if the report is missing or not a GitLab report."""
    data = json.loads(path.read_text(encoding="utf-8"))
    findings = data.get("vulnerabilities")
    if not isinstance(findings, list):
        raise ValueError(f"{path}: no 'vulnerabilities' list; not a GitLab security report")
    return findings


def rank(severity: str | None) -> int:
    """Position in SEVERITY_ORDER; a missing or unexpected severity counts as "Unknown"."""
    if severity in SEVERITY_ORDER:
        return SEVERITY_ORDER.index(severity)
    return SEVERITY_ORDER.index("Unknown")


def describe(finding: dict[str, Any]) -> str:
    location = finding.get("location") or {}
    dependency = location.get("dependency") or {}
    if dependency:  # container report: package and version instead of file and line
        package = (dependency.get("package") or {}).get("name", "?")
        where = f"{package} {dependency.get('version', '?')}"
    else:
        where = f"{location.get('file', '?')}:{location.get('start_line', '?')}"
    severity = finding.get("severity", "Unknown")
    return f"[{severity}] {finding.get('name', 'unnamed rule')} at {where}"


def gate(report: Path, fail_from: str) -> bool:
    """Print the findings of one report; return True if it passes the gate."""
    findings = load_findings(report)
    blocking = [f for f in findings if rank(f.get("severity")) >= rank(fail_from)]
    print(f"{report.name}: {len(findings)} finding(s), {len(blocking)} at or above {fail_from}")
    for finding in sorted(findings, key=lambda f: -rank(f.get("severity"))):
        marker = "BLOCK" if finding in blocking else "info "
        print(f"  {marker} {describe(finding)}")
    return not blocking


def threshold(variable: str) -> str | None:
    value = os.environ.get(variable, "High")
    if value not in SEVERITY_ORDER:
        print(f"{variable} must be one of {SEVERITY_ORDER}, got {value!r}")
        return None
    return value


def main() -> int:
    sast_threshold = threshold("SAST_FAIL_SEVERITY")
    iac_threshold = threshold("IAC_FAIL_SEVERITY")
    container_threshold = threshold("CONTAINER_FAIL_SEVERITY")
    if sast_threshold is None or iac_threshold is None or container_threshold is None:
        return 2

    # (report file, lowest severity that fails). "Info" for secrets = every finding fails.
    checks = [
        (Path("gl-secret-detection-report.json"), "Info"),
        (Path("gl-sast-report.json"), sast_threshold),
        # KICS writes gl-sast-report.json as well; its job renames it (.gitlab-ci.yml), otherwise
        # one report would silently overwrite the other in this job's working directory.
        (Path("gl-iac-report.json"), iac_threshold),
    ]
    # One report per scanned image, renamed by its job (gl-container-scanning-<service>.json).
    container_reports = sorted(Path().glob("gl-container-scanning-*.json"))
    checks += [(report, container_threshold) for report in container_reports]
    if not container_reports:
        print("Container scanning: no image built in this pipeline, nothing to check")

    passed = True
    for report, fail_from in checks:
        try:
            passed &= gate(report, fail_from)
        except (OSError, ValueError) as error:  # json.JSONDecodeError is a ValueError
            print(f"{report.name}: cannot evaluate ({error})")
            passed = False

    print("Security gate:", "passed" if passed else "FAILED")
    return 0 if passed else 1


if __name__ == "__main__":
    sys.exit(main())
