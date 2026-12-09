"""Contract test: the Pydantic models must match contracts/guardrails.openapi.yaml.

The YAML is the source of truth shared with the .NET gateway (ADR-0003). This test compares
property names, required fields, extra-field handling, enum values, constraints and defaults,
and validates the contract's own examples. Any drift fails the build on this side.
"""

import json
from enum import StrEnum
from pathlib import Path
from typing import Any

import pytest
import yaml
from pydantic import BaseModel

from guardrails.models import (
    BlockReason,
    Decision,
    Direction,
    Finding,
    FindingType,
    InspectRequest,
    InspectResponse,
    Policy,
)

# tests/ -> guardrails/ -> services/ -> repository root
CONTRACT_PATH = Path(__file__).resolve().parents[3] / "contracts" / "guardrails.openapi.yaml"

# JSON Schema keywords whose values must be identical on both sides.
CONSTRAINT_KEYWORDS = ("minimum", "maximum", "minItems", "maxItems", "maxLength", "default")


@pytest.fixture(scope="module")
def contract() -> dict[str, Any]:
    with CONTRACT_PATH.open(encoding="utf-8") as file:
        loaded: dict[str, Any] = yaml.safe_load(file)
    return loaded


def contract_schema(contract: dict[str, Any], name: str) -> dict[str, Any]:
    schema: dict[str, Any] = contract["components"]["schemas"][name]
    return schema


MODELS: list[tuple[str, type[BaseModel]]] = [
    ("InspectRequest", InspectRequest),
    ("Policy", Policy),
    ("Finding", Finding),
    ("InspectResponse", InspectResponse),
]

ENUMS: list[tuple[str, type[StrEnum]]] = [
    ("Direction", Direction),
    ("FindingType", FindingType),
    ("BlockReason", BlockReason),
]


@pytest.mark.parametrize(("name", "model"), MODELS)
def test_model_has_the_contract_properties(
    contract: dict[str, Any], name: str, model: type[BaseModel]
) -> None:
    expected = contract_schema(contract, name)

    assert set(model.model_fields) == set(expected["properties"])
    assert set(model.model_json_schema().get("required", [])) == set(expected.get("required", []))


@pytest.mark.parametrize(("name", "model"), MODELS)
def test_model_rejects_unknown_fields_like_the_contract(
    contract: dict[str, Any], name: str, model: type[BaseModel]
) -> None:
    assert contract_schema(contract, name)["additionalProperties"] is False
    assert model.model_config.get("extra") == "forbid"


@pytest.mark.parametrize(("name", "model"), MODELS)
def test_model_constraints_and_defaults_match_the_contract(
    contract: dict[str, Any], name: str, model: type[BaseModel]
) -> None:
    expected_properties = contract_schema(contract, name)["properties"]
    actual_properties = model.model_json_schema()["properties"]

    for field, expected in expected_properties.items():
        actual = actual_properties[field]
        for keyword in CONSTRAINT_KEYWORDS:
            assert actual.get(keyword) == expected.get(keyword), f"{name}.{field}: {keyword}"
        if "items" in expected and "$ref" not in expected["items"]:
            for keyword in CONSTRAINT_KEYWORDS:
                assert actual["items"].get(keyword) == expected["items"].get(keyword), (
                    f"{name}.{field}[]: {keyword}"
                )


@pytest.mark.parametrize(("name", "enum"), ENUMS)
def test_enum_values_match_the_contract(
    contract: dict[str, Any], name: str, enum: type[StrEnum]
) -> None:
    assert [member.value for member in enum] == contract_schema(contract, name)["enum"]


def test_decision_values_match_the_contract(contract: dict[str, Any]) -> None:
    decision = contract_schema(contract, "InspectResponse")["properties"]["decision"]

    assert [member.value for member in Decision] == decision["enum"]


def test_contract_examples_are_valid(contract: dict[str, Any]) -> None:
    operation = contract["paths"]["/v1/inspect"]["post"]
    request_example = operation["requestBody"]["content"]["application/json"]["example"]
    response_example = operation["responses"]["200"]["content"]["application/json"]["example"]

    request = InspectRequest.model_validate_json(_to_json(request_example))
    response = InspectResponse.model_validate_json(_to_json(response_example))

    assert request.direction is Direction.INPUT
    assert response.decision is Decision.ALLOW


def _to_json(value: Any) -> str:
    # Validate from JSON, as the service does at runtime: strict mode treats JSON and Python
    # input differently (e.g. enum values are accepted as strings only in JSON mode).
    return json.dumps(value)
