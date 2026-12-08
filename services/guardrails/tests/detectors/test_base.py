from guardrails.detectors import EMAIL_DETECTOR, IBAN_DETECTOR, Detector, Match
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
