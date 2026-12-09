import time

import pytest

from guardrails.detectors import PHONE_DETECTOR


def found(text: str) -> list[str]:
    return [match.value for match in PHONE_DETECTOR.find(text)]


@pytest.mark.parametrize(
    ("text", "expected"),
    [
        pytest.param("+49 30 1234567", ["+49 30 1234567"], id="international"),
        pytest.param("+49 (0)30 1234567", ["+49 (0)30 1234567"], id="international with (0)"),
        pytest.param("+4915112345678", ["+4915112345678"], id="international compact"),
        pytest.param("+44 20 7946 0958", ["+44 20 7946 0958"], id="uk"),
        pytest.param("+1 (555) 123-4567", ["+1 (555) 123-4567"], id="us international"),
        pytest.param("Call 030 1234567.", ["030 1234567"], id="national with trunk zero"),
        pytest.param("0151 23456789", ["0151 23456789"], id="german mobile"),
        pytest.param("(030) 1234567", ["(030) 1234567"], id="area code in parentheses"),
        pytest.param("030/1234567", ["030/1234567"], id="slash separator"),
        pytest.param("555-123-4567", ["555-123-4567"], id="north american layout"),
        pytest.param(
            "Tel. 030 1234567, Fax 030 7654321",
            ["030 1234567", "030 7654321"],
            id="two numbers",
        ),
    ],
)
def test_finds_phone_numbers(text: str, expected: list[str]) -> None:
    assert found(text) == expected


@pytest.mark.parametrize(
    "text",
    [
        pytest.param("2026-12-08", id="iso date"),
        pytest.param("08.12.2026", id="german date"),
        pytest.param("Order 12345678", id="plain digit run"),
        pytest.param("Postcode 01234", id="too short"),
        pytest.param("+49 30", id="international too short"),
        pytest.param("+12345678901234567", id="more than 15 digits"),
        pytest.param("((030) 1234567", id="unbalanced parentheses"),
        pytest.param("030)123(4567", id="parentheses in wrong order"),
        pytest.param("030  1234567", id="double separator"),
        pytest.param("version 1.2.3", id="version number"),
        pytest.param("no number here", id="plain text"),
    ],
)
def test_ignores_non_phone_numbers(text: str) -> None:
    assert found(text) == []


def test_runs_in_linear_time_on_adversarial_input() -> None:
    hostile = "+" + "1 " * 50_000 + "x"

    started = time.perf_counter()
    found(hostile)

    assert time.perf_counter() - started < 1.0
