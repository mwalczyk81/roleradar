# syntax=docker/dockerfile:1

# Stage 1: Build .NET applications
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0-noble@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e AS build
WORKDIR /src

# Copy project files and restore with locked dependencies
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/RoleRadar.Domain/RoleRadar.Domain.csproj src/RoleRadar.Domain/packages.lock.json src/RoleRadar.Domain/
COPY src/RoleRadar.Application/RoleRadar.Application.csproj src/RoleRadar.Application/packages.lock.json src/RoleRadar.Application/
COPY src/RoleRadar.Infrastructure/RoleRadar.Infrastructure.csproj src/RoleRadar.Infrastructure/packages.lock.json src/RoleRadar.Infrastructure/
COPY src/RoleRadar.Observability/RoleRadar.Observability.csproj src/RoleRadar.Observability/packages.lock.json src/RoleRadar.Observability/
COPY src/RoleRadar.Identity/RoleRadar.Identity.csproj src/RoleRadar.Identity/packages.lock.json src/RoleRadar.Identity/
COPY src/RoleRadar.Cli/RoleRadar.Cli.csproj src/RoleRadar.Cli/packages.lock.json src/RoleRadar.Cli/
COPY src/RoleRadar.Mcp.Stdio/RoleRadar.Mcp.Stdio.csproj src/RoleRadar.Mcp.Stdio/packages.lock.json src/RoleRadar.Mcp.Stdio/

RUN dotnet restore src/RoleRadar.Cli/RoleRadar.Cli.csproj --locked-mode && \
    dotnet restore src/RoleRadar.Mcp.Stdio/RoleRadar.Mcp.Stdio.csproj --locked-mode

# Copy source code and publish framework-dependent binaries.
# The CLI references RoleRadar.Identity, whose build copies the vendored kit CSS and fonts into wwwroot (ADR 0034),
# so the build stage needs web/app/ds even though the CLI and MCP images do not serve it.
COPY web/app/ds/ web/app/ds/
COPY src/ src/

RUN dotnet publish src/RoleRadar.Mcp.Stdio/RoleRadar.Mcp.Stdio.csproj -c Release --no-restore -o /app/mcp && \
    dotnet publish src/RoleRadar.Cli/RoleRadar.Cli.csproj -c Release --no-restore -o /app/cli

# Stage 2: Download MongoDB Database Tools 100.20.1 and extract Kerberos shared libraries
FROM ubuntu:26.04@sha256:a8417def3fc37c2d8cf513fe69ef871d415a45a27847779fae461c5047710edd AS tools-downloader
ARG TARGETARCH
# hadolint ignore=DL3008
RUN apt-get update && apt-get install -y --no-install-recommends ca-certificates curl libgssapi-krb5-2 && rm -rf /var/lib/apt/lists/*
WORKDIR /tools

SHELL ["/bin/bash", "-o", "pipefail", "-c"]
RUN set -eux; \
    if [ "$TARGETARCH" = "arm64" ]; then \
        TOOL_ARCH="arm64"; \
        TOOL_SHA256="7644e12e351bceea542921e60769e3ed658fc770dc09eed07bc5cc2a1ca2ca41"; \
        LIB_ARCH="aarch64-linux-gnu"; \
    else \
        TOOL_ARCH="x86_64"; \
        TOOL_SHA256="20f43dcaa37f5a4841ac5a91da685a488a5ebbd81113c018e25a6b544cc350ea"; \
        LIB_ARCH="x86_64-linux-gnu"; \
    fi; \
    curl -sSL "https://fastdl.mongodb.org/tools/db/mongodb-database-tools-ubuntu2404-${TOOL_ARCH}-100.20.1.tgz" -o tools.tgz; \
    echo "${TOOL_SHA256}  tools.tgz" | sha256sum -c -; \
    tar -xzf tools.tgz --strip-components=1; \
    mkdir -p /out/usr/local/bin /out/usr/lib /out/usr/lib/${LIB_ARCH} /out/var/lib/dpkg; \
    install -m 0755 bin/mongodump /out/usr/local/bin/; \
    install -m 0755 bin/mongorestore /out/usr/local/bin/; \
    cp -d /usr/lib/${LIB_ARCH}/libgssapi_krb5.so* /out/usr/lib/; \
    cp -d /usr/lib/${LIB_ARCH}/libgssapi_krb5.so* /out/usr/lib/${LIB_ARCH}/; \
    cp -d /usr/lib/${LIB_ARCH}/libkrb5.so* /out/usr/lib/; \
    cp -d /usr/lib/${LIB_ARCH}/libkrb5.so* /out/usr/lib/${LIB_ARCH}/; \
    cp -d /usr/lib/${LIB_ARCH}/libk5crypto.so* /out/usr/lib/; \
    cp -d /usr/lib/${LIB_ARCH}/libk5crypto.so* /out/usr/lib/${LIB_ARCH}/; \
    cp -d /usr/lib/${LIB_ARCH}/libcom_err.so* /out/usr/lib/; \
    cp -d /usr/lib/${LIB_ARCH}/libcom_err.so* /out/usr/lib/${LIB_ARCH}/; \
    cp -d /usr/lib/${LIB_ARCH}/libkrb5support.so* /out/usr/lib/; \
    cp -d /usr/lib/${LIB_ARCH}/libkrb5support.so* /out/usr/lib/${LIB_ARCH}/; \
    cp -d /usr/lib/${LIB_ARCH}/libkeyutils.so* /out/usr/lib/; \
    cp -d /usr/lib/${LIB_ARCH}/libkeyutils.so* /out/usr/lib/${LIB_ARCH}/; \
    dpkg-query -s libgssapi-krb5-2 libkrb5-3 libk5crypto3 libkrb5support0 libkeyutils1 libcom-err2 > /out/var/lib/dpkg/status

# Stage 3: MCP Runtime (roleradar-mcp)
FROM mcr.microsoft.com/dotnet/runtime:10.0-noble-chiseled@sha256:4b36d20ce5c8478d4510d9c122decdbc449b9265784cf0c5d2f7955aefead3d0 AS mcp
WORKDIR /app
COPY --from=build --chown=1654:1654 /app/mcp /app
USER 1654:1654
ENV DOTNET_EnableDiagnostics=0 \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 \
    DOTNET_gcServer=0 \
    ROLERADAR_LOG_FORMAT=json
ENTRYPOINT ["/app/RoleRadar.Mcp.Stdio"]

# Stage 4: CLI Runtime (roleradar-cli)
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled@sha256:b0d2fb5222beaf8dd6501192a8cafbef42a04fcfcc72602ecd4c4e756aacc2fb AS cli
COPY --from=tools-downloader /out/usr/ /usr/
COPY --from=tools-downloader /out/var/ /var/
WORKDIR /app
COPY --from=build --chown=1654:1654 /app/cli /app
USER 1654:1654
ENV DOTNET_EnableDiagnostics=0 \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 \
    DOTNET_gcServer=0 \
    ROLERADAR_LOG_FORMAT=json
ENTRYPOINT ["/app/RoleRadar.Cli"]
