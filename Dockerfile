# syntax=docker/dockerfile:1.7
FROM mcr.microsoft.com/dotnet/sdk:8.0-bookworm-slim AS publish

ARG TARGETARCH
WORKDIR /source
COPY . .
RUN case "${TARGETARCH}" in \
      amd64) rid=linux-x64 ;; \
      arm64) rid=linux-arm64 ;; \
      *) echo "Unsupported architecture: ${TARGETARCH}" >&2; exit 1 ;; \
    esac \
    && dotnet publish src/AstronomyCloud.Sync.Cli/AstronomyCloud.Sync.Cli.csproj \
      --configuration Release \
      --runtime "${rid}" \
      --self-contained true \
      --output /out \
      -p:PublishSingleFile=true \
      -p:PublishTrimmed=false \
      -p:DebugType=None \
      -p:DebugSymbols=false

FROM mcr.microsoft.com/dotnet/runtime-deps:8.0-bookworm-slim

ENV ASTRONOMY_CLOUD_SYNC_STATE_DIR=/state \
    ASTRONOMY_CLOUD_CREDENTIAL_FILE=/state/credentials.json \
    DOTNET_EnableDiagnostics=0
WORKDIR /app
RUN mkdir -p /state /captures \
    && chown -R 1654:1654 /state /captures
COPY --from=publish --chown=1654:1654 /out/ /app/
VOLUME ["/state", "/captures"]
USER 1654:1654
ENTRYPOINT ["/app/astronomy-cloud-sync"]
CMD ["run"]
