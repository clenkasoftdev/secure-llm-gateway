from guardrails.detectors import DEFAULT_DETECTORS, EMAIL_DETECTOR, IBAN_DETECTOR, Detector, Match
from guardrails.detectors.base import longest_valid_prefix
from guardrails.models import FindingType


def test_match_repr_never_contains_the_value() -> None:
    match = Match(FindingType.EMAIL, 0, 16, "jane@example.com")

    assert "jane@example.com" not in repr(match)


def test_detectors_satisfy_the_protocol() -> None:
    # Checked by mypy: assigning to the Protocol type fails type checking if a member is missing.
    detectors: list[Detector] = [EMAIL_DETECTOR, IBAN_DETECTOR]

    assert [d.finding_type for d in detectors] == [FindingType.EMAIL, FindingType.IBAN]


def test_match_positions_point_at_the_value() -> None:
    text = "Mail jane@example.com today"

    (match,) = EMAIL_DETECTOR.find(text)

    assert text[match.start : match.end] == match.value == "jane@example.com"


def test_longest_valid_prefix_cuts_only_at_separators() -> None:
    def is_valid(text: str) -> bool:
        return text == "AB CD"

    assert longest_valid_prefix("AB CD EF", is_valid, separators=" ") == "AB CD"
    assert longest_valid_prefix("ABCDEF", is_valid, separators=" ") is None


def test_default_detectors_run_checksum_validated_types_first() -> None:
    assert [d.finding_type for d in DEFAULT_DETECTORS] == [
        FindingType.IBAN,
        FindingType.CARD_NUMBER,
        FindingType.EMAIL,
        FindingType.PHONE,
    ]
