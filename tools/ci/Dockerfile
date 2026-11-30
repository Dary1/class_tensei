# class-tensei-ci — Forgejo Actions job image (REQ-0009, 60-pr-gates §1, DG-2).
# Small on purpose: no dotnet inside (the host's dotnet 8 SDK is mounted read-only at /opt/dotnet), no docker,
# no secrets. The runner binary runs jobs with the `host` executor *inside* this container, one container per job.
FROM debian:bookworm-slim
LABEL jp.class-tensei.role=ci

ARG RUNNER_VERSION=13.2.2
ARG RUNNER_SHA256=6b077ccadc22036ba049cea39b09cfbdc5e5ad6000a38f90c83a19e4fb815543

RUN apt-get update \
 && apt-get install -y --no-install-recommends ca-certificates curl git git-lfs jq bash python3 python3-yaml python3-pytest \
      libicu72 libssl3 zlib1g procps \
 && rm -rf /var/lib/apt/lists/* \
 && curl -fsSL -o /usr/local/bin/forgejo-runner \
      "https://code.forgejo.org/forgejo/runner/releases/download/v${RUNNER_VERSION}/forgejo-runner-${RUNNER_VERSION}-linux-amd64" \
 && echo "${RUNNER_SHA256}  /usr/local/bin/forgejo-runner" | sha256sum -c - \
 && chmod 755 /usr/local/bin/forgejo-runner \
 && useradd -u 1000 -m -s /bin/bash runner

ENV DOTNET_ROOT=/opt/dotnet \
    PATH=/opt/dotnet:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin \
    DOTNET_CLI_HOME=/home/runner \
    NUGET_PACKAGES=/cache/nuget \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 \
    MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 UseSharedCompilation=false \
    CLASS_TENSEI_CI=1

USER runner
WORKDIR /home/runner
