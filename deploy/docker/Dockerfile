# syntax=docker/dockerfile:1
# The server's OCI images (F-9.1): one file, three targets, built from the repository's root.
#
#   docker build -f deploy/docker/Dockerfile --target api     -t datasynx/api .
#   docker build -f deploy/docker/Dockerfile --target workers -t datasynx/workers .
#   docker build -f deploy/docker/Dockerfile --target web     -t datasynx/web .
#
# Built on the build machine's own architecture and published for the target's (--platform linux/amd64 or linux/arm64),
# framework-dependent on Microsoft's chiseled ASP.NET image: no shell, no package manager, running as a non-root user.
# The -extra variant carries ICU and time zone data. Settings come from the environment (docs/runbooks/deploy.md).

ARG DOTNET_VERSION=10.0
ARG NODE_VERSION=22.21.1

# --- The web pages (link viewer, admin console): deterministic, so the same commit gives the same asset hashes. -----
FROM --platform=$BUILDPLATFORM node:${NODE_VERSION}-bookworm-slim AS pages
WORKDIR /src/web
COPY web/package.json web/package-lock.json ./
RUN npm ci --no-audit --no-fund --loglevel=error
COPY web/ ./
COPY src/DataSynx.Web/ /src/src/DataSynx.Web/
RUN npm run typecheck && npm run build

# --- .NET: restore once (locked), then publish each host for the target architecture. ------------------------------
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION}-noble AS build
ARG TARGETARCH
ARG VERSION=0.0.0
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props DataSynx.slnx ./
COPY src/ src/
COPY --from=pages /src/src/DataSynx.Web/wwwroot/ src/DataSynx.Web/wwwroot/
RUN case "$TARGETARCH" in amd64) echo linux-x64 ;; arm64) echo linux-arm64 ;; *) echo "unsupported: $TARGETARCH" >&2; exit 1 ;; esac > /rid
RUN for p in Api Workers Web; do dotnet restore "src/DataSynx.$p/DataSynx.$p.csproj" --locked-mode -v q || exit 1; done # every RID in the lock file
RUN for p in Api Workers Web; do \
      dotnet publish "src/DataSynx.$p/DataSynx.$p.csproj" -c Release -r "$(cat /rid)" --self-contained false --no-restore \
        -p:Version="$VERSION" -p:DebugType=none -o "/out/$p" -nologo -v q || exit 1; \
    done

# --- The images. ----------------------------------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_VERSION}-noble-chiseled-extra AS runtime
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_ENVIRONMENT=Production
USER $APP_UID
WORKDIR /app

FROM runtime AS api
COPY --from=build /out/Api/ ./
# 8080: gRPC and everything else over cleartext HTTP/2, for the proxy or ingress in front (TLS ends there).
# 8081: HTTP/1.1, for health probes (and a proxy that can only speak HTTP/1.1 upstream, for browsers' gRPC-Web).
ENV Kestrel__Endpoints__H2__Url=http://+:8080 \
    Kestrel__Endpoints__H2__Protocols=Http2 \
    Kestrel__Endpoints__H1__Url=http://+:8081 \
    Kestrel__Endpoints__H1__Protocols=Http1
EXPOSE 8080 8081
ENTRYPOINT ["./DataSynx.Api"]

FROM runtime AS workers
COPY --from=build /out/Workers/ ./
# No port: it sends email and runs maintenance. Its commands (add-store, create-admin, …) run with `docker run … <command>`.
ENTRYPOINT ["./DataSynx.Workers"]

FROM runtime AS web
COPY --from=build /out/Web/ ./
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["./DataSynx.Web"]
