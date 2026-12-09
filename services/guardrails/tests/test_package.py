import guardrails


def test_package_exposes_installed_version() -> None:
    assert guardrails.__version__ == "0.1.0"
