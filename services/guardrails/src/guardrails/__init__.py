"""Guardrails service: inspects text for sensitive data and prompt-injection attempts.

Internal and stateless: the policy arrives with every request (see the OpenAPI contract
in contracts/guardrails.openapi.yaml). Responses and logs never contain detected values.
"""

from importlib.metadata import version

# The version is read from the installed package metadata,
# so pyproject.toml stays the only place where it's defined.
__version__ = version("guardrails")
