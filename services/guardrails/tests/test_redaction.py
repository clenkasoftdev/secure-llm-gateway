import time

import pytest

from guardrails.models import Finding, FindingType
from guardrails.redaction import redact

JANE = "jane@example.com"
BOB = "bob@example.org"
IBAN = "DE89370400440532013000"
CARD = "4111 1111 1111 1111"


def test_replaces_values_with_typed_placeholders() -> None:
    result = redact([f"Mail {JANE} about {IBAN}"])

    assert result.segments == ("Mail <EMAIL_1> about <IBAN_1>",)


def test_same_value_gets_the_same_placeholder_across_segments() -> None:
    result = redact([f"From {JANE}", f"Reply to {JANE}"])

    assert result.segments == ("From <EMAIL_1>", "Reply to <EMAIL_1>")


def test_different_values_get_different_numbers_in_order_of_appearance() -> None:
    result = redact([f"{BOB} and {JANE}", f"{JANE} again"])

    assert result.segments == ("<EMAIL_1> and <EMAIL_2>", "<EMAIL_2> again")


def test_numbering_is_independent_per_type() -> None:
    result = redact([f"{JANE} {IBAN} {BOB}"])

    assert result.segments == ("<EMAIL_1> <IBAN_1> <EMAIL_2>",)


@pytest.mark.parametrize(
    ("first", "second"),
    [
        pytest.param("DE89 3704 0044 0532 0130 00", IBAN, id="iban with and without spaces"),
        pytest.param("Jane@Example.COM", JANE, id="email in different case"),
        pytest.param("4111-1111-1111-1111", CARD, id="card with hyphens and spaces"),
        pytest.param("030 1234567", "030/1234567", id="phone with different separators"),
    ],
)
def test_different_spellings_of_one_value_share_a_placeholder(first: str, second: str) -> None:
    result = redact([first, second])

    assert result.segments[0] == result.segments[1]


def test_higher_priority_detector_wins_an_overlap() -> None:
    # The local part looks like a phone number; the e-mail detector runs first and claims it.
    result = redact(["Write to 0301234567@example.com"])

    assert result.segments == ("Write to <EMAIL_1>",)
    assert result.findings == (Finding(type=FindingType.EMAIL, count=1),)


def test_findings_count_every_occurrence_in_declaration_order() -> None:
    result = redact([f"{JANE} {CARD}", f"{JANE} {IBAN} 030 1234567"])

    assert result.findings == (
        Finding(type=FindingType.EMAIL, count=2),
        Finding(type=FindingType.IBAN, count=1),
        Finding(type=FindingType.CARD_NUMBER, count=1),
        Finding(type=FindingType.PHONE, count=1),
    )


def test_text_without_findings_is_unchanged() -> None:
    result = redact(["Hello", "", "Nothing sensitive here."])

    assert result.segments == ("Hello", "", "Nothing sensitive here.")
    assert result.findings == ()


def test_no_original_value_survives() -> None:
    values = [JANE, BOB, IBAN, CARD, "+49 30 1234567"]

    result = redact([" ".join(values), " | ".join(reversed(values))])

    for segment in result.segments:
        for value in values:
            assert value not in segment


def test_is_deterministic() -> None:
    segments = [f"{JANE} {IBAN}", f"{BOB} {JANE} {CARD}"]

    assert redact(segments) == redact(segments)


def test_scales_linearly_with_many_findings() -> None:
    # 20,000 addresses in one request: overlap resolution must not become quadratic.
    text = " ".join(f"user{i}@example.com" for i in range(20_000))

    started = time.perf_counter()
    result = redact([text])

    assert result.findings == (Finding(type=FindingType.EMAIL, count=20_000),)
    assert time.perf_counter() - started < 2.0
