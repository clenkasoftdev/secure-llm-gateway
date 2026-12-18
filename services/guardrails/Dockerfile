# syntax=docker/dockerfile:1@sha256:572cebbc2b15e6f84c077742952674889cb63cd5e9b80abdffcbe587b6f19183
#
# Guardrails image: install dependencies with uv, run on distroless Python.
#
# Distroless = Debian with Python and its libraries only: no shell, no package manager, no pip.
# The runtime stage receives nothing but the locked dependencies and our source code.
#
# Build context: services/guardrails (see .dockerignore: pyproject.toml, uv.lock, README.md, src/).
#   docker build -t secure-llm-gateway/guardrails services/guardrails

# Both stages use Python 3.13 on Debian 13 (trixie): the compiled wheels (pydantic-core) are built
# for the same Python minor and C library they run on. Renovate adds and updates the digests.

# ---------------------------------------------------------------------------------------------
# Build stage
# ---------------------------------------------------------------------------------------------
FROM ghcr.io/astral-sh/uv:0.13-python3.13-trixie-slim@sha256:ad12de099cb6fbf8dcc656b201ea7d6817989b6378142f525be2cbe60b630a33 AS build

ENV UV_PYTHON_DOWNLOADS=never \
    UV_NO_PROGRESS=1
WORKDIR /src

COPY pyproject.toml uv.lock ./

# Runtime dependencies only (no dev tools), exactly as locked, verified against the lock file's
# hashes. --target installs into a plain directory instead of a virtual environment: a venv
# links to the interpreter that created it, and that interpreter does not exist in the
# runtime image.
# Build stage only: the runtime image receives nothing but /deps, so no package cache reaches it.
# kics-scan ignore-line
RUN uv export --quiet --locked --no-dev --no-emit-project --format requirements-txt --output-file requirements.txt \
 && uv pip install --no-deps --require-hashes --requirement requirements.txt --target /deps

# The service itself is installed as a package, not copied as source: it reads its version from
# the package metadata (single source: pyproject.toml), which only an installed package has.
# README.md is needed because pyproject.toml declares it as the package's readme.
COPY README.md ./
COPY src/ src/
# Bytecode is compiled now: the runtime file system is read-only, so Python could not cache it there.
# Build stage only: the runtime image receives nothing but /deps, so no package cache reaches it.
# kics-scan ignore-line
RUN uv pip install --no-deps --target /deps . \
 && python -m compileall -q /deps

# ---------------------------------------------------------------------------------------------
# Runtime stage
# ---------------------------------------------------------------------------------------------
# :nonroot = runs as UID 65532 by default.
FROM gcr.io/distroless/python3-debian13:nonroot@sha256:ea9e345788506e3b546f48ac256f461ab4c98bd08360878ae27fb1ec500304f0 AS runtime

LABEL org.opencontainers.image.title="secure-llm-gateway-guardrails" \
      org.opencontainers.image.description="Internal inspection service of secure-llm-gateway: PII redaction, prompt-injection heuristics" \
      org.opencontainers.image.source="https://gitlab.com/clenkasoft/secure-llm-gateway" \
      org.opencontainers.image.licenses="MIT"

COPY --from=build /deps /deps

# Numeric on purpose: Kubernetes can only enforce runAsNonRoot with a numeric user.
USER 65532

# - PYTHONPATH: our package and its locked dependencies; nothing else is importable.
# - PYTHONDONTWRITEBYTECODE: never try to write .pyc files (read-only file system).
# - PYTHONUNBUFFERED: log lines reach the container log immediately, not when a buffer fills.
ENV PYTHONPATH=/deps \
    PYTHONDONTWRITEBYTECODE=1 \
    PYTHONUNBUFFERED=1

EXPOSE 8000

# Python is in the image, so the health check needs no shell or curl.
HEALTHCHECK --interval=10s --timeout=3s --start-period=10s --retries=3 \
  CMD ["python3", "-c", "import urllib.request; urllib.request.urlopen('http://127.0.0.1:8000/healthz', timeout=2)"]

# The distroless entrypoint is python3; these are its arguments.
# 0.0.0.0: reachable from other containers on its network. The service is internal: compose and
# the cloud deployment put it on a private network only (never a published port).
# --no-server-header: do not advertise the server software (the gateway does the same).
CMD ["-m", "uvicorn", "guardrails.api:app", "--host", "0.0.0.0", "--port", "8000", "--no-server-header"]
