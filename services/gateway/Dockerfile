# syntax=docker/dockerfile:1@sha256:572cebbc2b15e6f84c077742952674889cb63cd5e9b80abdffcbe587b6f19183
#
# Gateway image: build with the full SDK, run on a chiseled runtime image.
#
# Chiseled = Ubuntu with only the files .NET needs at runtime: no shell, no package manager,
# no root user. An attacker who gets code execution in the process finds no tools to work with,
# and the scanner has far fewer packages to report on.
#
# Build context: services/gateway (see .dockerignore: only global.json, props and src/ are sent).
#   docker build -t secure-llm-gateway/gateway services/gateway

# Base images: tag for readability, digest for immutability. Renovate adds and updates the
# digests (renovate.json); the tags stay on .NET 10 and Ubuntu 24.04 (noble).

# ---------------------------------------------------------------------------------------------
# Build stage
# ---------------------------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:10.0-noble@sha256:8e275ae10c1e25bad09a33afd15ae38a96fb8c7b7183b3a158a35d58e4dd46da AS build
WORKDIR /src

# No background processes: by default the .NET CLI leaves MSBuild worker nodes and the build
# server running after restore/publish, to speed up the next build. In an image build there is
# no next build, and in rootless BuildKit (CI) a surviving process keeps the step's cgroup busy,
# which fails the step even though the command itself succeeded.
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    MSBUILDDISABLENODEREUSE=1 \
    DOTNET_CLI_USE_MSBUILD_SERVER=0

# Restore from project files only. This layer is reused until a dependency or a project
# reference changes, so code-only changes do not download packages again.
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/Gateway.Core/Gateway.Core.csproj src/Gateway.Core/
COPY src/Gateway.Infrastructure/Gateway.Infrastructure.csproj src/Gateway.Infrastructure/
COPY src/Gateway.Api/Gateway.Api.csproj src/Gateway.Api/
RUN dotnet restore src/Gateway.Api/Gateway.Api.csproj --disable-build-servers

COPY src/ src/

# ContinuousIntegrationBuild: deterministic paths in the binaries, independent of the build machine.
# UseAppHost=false: no native launcher; the runtime image starts the app with `dotnet`.
# Warnings are errors here too (Directory.Build.props), so the image never contains code CI would reject.
RUN dotnet publish src/Gateway.Api/Gateway.Api.csproj \
      --configuration Release \
      --no-restore \
      --disable-build-servers \
      --output /app \
      -p:UseAppHost=false \
      -p:ContinuousIntegrationBuild=true

# ---------------------------------------------------------------------------------------------
# Runtime stage
# ---------------------------------------------------------------------------------------------
# No HEALTHCHECK: there is no shell or HTTP client in the image to run one; the platform probes
# /healthz from outside (see below).
# kics-scan ignore-line
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled@sha256:b0d2fb5222beaf8dd6501192a8cafbef42a04fcfcc72602ecd4c4e756aacc2fb AS runtime

LABEL org.opencontainers.image.title="secure-llm-gateway-gateway" \
      org.opencontainers.image.description="Public API of secure-llm-gateway: auth, limits, budgets, guardrails, audit" \
      org.opencontainers.image.source="https://gitlab.com/clenkasoft/secure-llm-gateway" \
      org.opencontainers.image.licenses="MIT"

WORKDIR /app
COPY --from=build /app ./

# Chiseled images already default to the non-root user "app" (UID 1654). Stating it keeps the
# intent visible and survives a base image change. Numeric on purpose: Kubernetes can only
# enforce runAsNonRoot when the image's user is a number, not a name or a variable.
USER 1654

# - HTTP_PORTS: 8080, a non-privileged port; TLS ends at the ingress (Container Apps), not here.
# - EnableDiagnostics=0: no debugger/profiler IPC and no diagnostic files in /tmp. Removes an
#   attack surface and lets the container run with a read-only root file system.
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_EnableDiagnostics=0

EXPOSE 8080

# No HEALTHCHECK: there is no shell or curl in the image to run one. Liveness (/healthz) and
# readiness (/readyz) are probed by the orchestrator over HTTP instead.

ENTRYPOINT ["dotnet", "Gateway.Api.dll"]
