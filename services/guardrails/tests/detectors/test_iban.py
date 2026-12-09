import time

import pytest

from guardrails.detectors import IBAN_DETECTOR
from guardrails.detectors.iban import is_valid_iban

# Published example IBANs (documentation examples, not real accounts), one per country.
VALID_IBANS = [
    "DE89370400440532013000",
    "GB82WEST12345698765432",
    "FR1420041010050500013M02606",
    "NL91ABNA0417164300",
    "CH9300762011623852957",
    "AT611904300234573201",
    "BE68539007547034",
]


def found(text: str) -> list[str]:
    return [match.value for match in IBAN_DETECTOR.find(text)]


@pytest.mark.parametrize("iban", VALID_IBANS)
def test_checksum_accepts_valid_ibans(iban: str) -> None:
    assert is_valid_iban(iban)


@pytest.mark.parametrize(
    "iban",
    [
        pytest.param("DE89370400440532013001", id="last digit changed"),
        pytest.param("DE98370400440532013000", id="check digits swapped"),
        pytest.param("DE8937040044", id="too short"),
        pytest.param("DE89" + "0" * 31, id="too long"),
        pytest.param("DE89-3704-0044-0532-0130-00", id="not alphanumeric"),
    ],
)
def test_checksum_rejects_invalid_ibans(iban: str) -> None:
    assert not is_valid_iban(iban)


@pytest.mark.parametrize(
    ("text", "expected"),
    [
        pytest.param("DE89370400440532013000", ["DE89370400440532013000"], id="compact"),
        pytest.param(
            "IBAN DE89 3704 0044 0532 0130 00", ["DE89 3704 0044 0532 0130 00"], id="printed format"
        ),
        pytest.param("de89370400440532013000", ["de89370400440532013000"], id="lower case"),
        pytest.param(
            "Pay to DE89 3704 0044 0532 0130 00 today.",
            ["DE89 3704 0044 0532 0130 00"],
            id="trailing word is not swallowed",
        ),
        pytest.param(
            "NL91ABNA0417164300 and GB82WEST12345698765432",
            ["NL91ABNA0417164300", "GB82WEST12345698765432"],
            id="two ibans",
        ),
    ],
)
def test_finds_ibans(text: str, expected: list[str]) -> None:
    assert found(text) == expected


@pytest.mark.parametrize(
    "text",
    [
        pytest.param("DE89370400440532013001", id="wrong checksum"),
        pytest.param("Order AB12 CDEF GHIJ KLMN", id="iban-shaped reference"),
        pytest.param("XDE89370400440532013000", id="inside a longer token"),
        pytest.param("no account here", id="plain text"),
    ],
)
def test_ignores_non_ibans(text: str) -> None:
    assert found(text) == []


def test_runs_in_linear_time_on_adversarial_input() -> None:
    hostile = "DE89 " + "AAAA " * 20_000

    started = time.perf_counter()
    found(hostile)

    assert time.perf_counter() - started < 1.0
