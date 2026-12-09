import time

import pytest

from guardrails.detectors import CARD_DETECTOR
from guardrails.detectors.card import is_valid_card_number

# Public test card numbers published by payment providers for integration testing.
# They pass Luhn but are not real accounts.
VALID_CARDS = [
    pytest.param("4111111111111111", id="visa"),
    pytest.param("4012888888881881", id="visa 2"),
    pytest.param("5555555555554444", id="mastercard"),
    pytest.param("2223003122003222", id="mastercard 2-series"),
    pytest.param("378282246310005", id="amex 15 digits"),
    pytest.param("6011111111111117", id="discover"),
    pytest.param("3530111333300000", id="jcb"),
]


def found(text: str) -> list[str]:
    return [match.value for match in CARD_DETECTOR.find(text)]


@pytest.mark.parametrize("number", VALID_CARDS)
def test_luhn_accepts_valid_card_numbers(number: str) -> None:
    assert is_valid_card_number(number)


@pytest.mark.parametrize(
    "number",
    [
        pytest.param("4111111111111112", id="luhn fails"),
        pytest.param("1234567812345670", id="passes luhn, no network prefix"),
        pytest.param("4444444444444444", id="single repeated digit"),
        pytest.param("411111111111", id="too short"),
        pytest.param("41111111111111111111", id="too long"),
    ],
)
def test_rejects_invalid_card_numbers(number: str) -> None:
    assert not is_valid_card_number(number)


@pytest.mark.parametrize(
    ("text", "expected"),
    [
        pytest.param("4111111111111111", ["4111111111111111"], id="compact"),
        pytest.param("Card 4111 1111 1111 1111", ["4111 1111 1111 1111"], id="spaces"),
        pytest.param("4111-1111-1111-1111", ["4111-1111-1111-1111"], id="hyphens"),
        pytest.param("Amex 3782 822463 10005", ["3782 822463 10005"], id="amex grouping"),
        pytest.param(
            "4111 1111 1111 1111 12/28",
            ["4111 1111 1111 1111"],
            id="expiry after the number is not swallowed",
        ),
    ],
)
def test_finds_card_numbers(text: str, expected: list[str]) -> None:
    assert found(text) == expected


@pytest.mark.parametrize(
    "text",
    [
        pytest.param("4111111111111112", id="luhn fails"),
        pytest.param("Order 1234567812345670", id="order number"),
        pytest.param("Call 0151 23456789", id="phone number"),
        pytest.param("Timestamp 1733670000000", id="unix milliseconds"),
        pytest.param("no number here", id="plain text"),
    ],
)
def test_ignores_non_card_numbers(text: str) -> None:
    assert found(text) == []


def test_runs_in_linear_time_on_adversarial_input() -> None:
    hostile = "4 " * 50_000 + "x"

    started = time.perf_counter()
    found(hostile)

    assert time.perf_counter() - started < 1.0
