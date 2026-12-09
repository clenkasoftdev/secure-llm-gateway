"""Behaviour the contract test cannot see: strictness and defaults at runtime."""

import pytest
from pydantic import ValidationError

from guardrails.models import Direction, InspectRequest, Policy


def test_policy_defaults_apply_when_omitted() -> None:
    request = InspectRequest.model_validate_json('{"direction": "input", "segments": ["hi"]}')

    assert request.policy == Policy(redact_pii=True, detect_injection=True, max_chars=16_000)
    assert request.direction is Direction.INPUT


@pytest.mark.parametrize(
    "payload",
    [
        pytest.param('{"direction": "input", "segments": []}', id="no segments"),
        pytest.param('{"direction": "sideways", "segments": ["a"]}', id="unknown direction"),
        pytest.param('{"direction": "input", "segments": ["a"], "extra": 1}', id="unknown field"),
        pytest.param('{"direction": "input", "segments": "a"}', id="segments not a list"),
        pytest.param(
            '{"direction": "input", "segments": ["a"], "policy": {"max_chars": "5"}}',
            id="string instead of int",
        ),
        pytest.param(
            '{"direction": "input", "segments": ["a"], "policy": {"redact_pii": "true"}}',
            id="string instead of bool",
        ),
        pytest.param(
            '{"direction": "input", "segments": ["a"], "policy": {"max_chars": 0}}',
            id="max_chars below range",
        ),
    ],
)
def test_invalid_requests_are_rejected(payload: str) -> None:
    with pytest.raises(ValidationError):
        InspectRequest.model_validate_json(payload)


def test_too_many_segments_are_rejected() -> None:
    payload = '{"direction": "input", "segments": [' + ",".join(['"a"'] * 101) + "]}"

    with pytest.raises(ValidationError):
        InspectRequest.model_validate_json(payload)
