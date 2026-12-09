import time

import pytest

from guardrails.detectors import EMAIL_DETECTOR


def found(text: str) -> list[str]:
    return [match.value for match in EMAIL_DETECTOR.find(text)]


@pytest.mark.parametrize(
    ("text", "expected"),
    [
        pytest.param("jane@example.com", ["jane@example.com"], id="plain"),
        pytest.param("Mail jane@example.com.", ["jane@example.com"], id="sentence end"),
        pytest.param("<jane@example.com>", ["jane@example.com"], id="angle brackets"),
        pytest.param("(jane@example.com)", ["jane@example.com"], id="parentheses"),
        pytest.param(
            "first.last+tag@mail.example.co.uk",
            ["first.last+tag@mail.example.co.uk"],
            id="dots plus and subdomains",
        ),
        pytest.param("JANE@EXAMPLE.COM", ["JANE@EXAMPLE.COM"], id="upper case"),
        pytest.param(
            "a@example.com, b@example.org", ["a@example.com", "b@example.org"], id="two addresses"
        ),
        pytest.param("o'brien@example.ie", ["o'brien@example.ie"], id="apostrophe in local part"),
        pytest.param("'jane@example.com'", ["jane@example.com"], id="single quotes around"),
    ],
)
def test_finds_email_addresses(text: str, expected: list[str]) -> None:
    assert found(text) == expected


@pytest.mark.parametrize(
    "text",
    [
        pytest.param("jane@localhost", id="no top-level domain"),
        pytest.param("npm install lodash@4.17.21", id="package version"),
        pytest.param("@example.com", id="no local part"),
        pytest.param("jane@", id="no domain"),
        pytest.param("a..b@example.com", id="double dot"),
        pytest.param("jane.@example.com", id="trailing dot in local part"),
        pytest.param("jane@-example.com", id="label starts with hyphen"),
        pytest.param("no address here", id="plain text"),
    ],
)
def test_ignores_non_addresses(text: str) -> None:
    assert found(text) == []


def test_rejects_overlong_addresses() -> None:
    domain = ".".join(["a" * 60] * 5) + ".com"  # 309 characters, over the 254 limit

    assert found(f"user@{domain}") == []


def test_runs_in_linear_time_on_adversarial_input() -> None:
    # Guards against catastrophic regex backtracking (ReDoS): inputs like these make
    # badly nested patterns take seconds or minutes.
    hostile = "a@" + "a." * 50_000 + "!"

    started = time.perf_counter()
    found(hostile)

    assert time.perf_counter() - started < 1.0
