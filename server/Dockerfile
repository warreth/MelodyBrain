FROM mcr.microsoft.com/dotnet/sdk:8.0-bookworm-slim AS build
WORKDIR /src

COPY src/MelodyBrain.Api/MelodyBrain.Api.csproj src/MelodyBrain.Api/
RUN dotnet restore src/MelodyBrain.Api/MelodyBrain.Api.csproj --runtime linux-x64

COPY src/MelodyBrain.Api/ src/MelodyBrain.Api/
RUN dotnet publish src/MelodyBrain.Api/MelodyBrain.Api.csproj \
    --configuration Release \
    --runtime linux-x64 \
    --self-contained false \
    --output /app/publish \
    --no-restore \
    /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0-bookworm-slim AS runtime
WORKDIR /app

# libgomp1 is required by the native USearch library. The other packages
# cover .NET globalization, the curl health check and TLS model downloads.
RUN apt-get update \
    && apt-get install -y --no-install-recommends \
        ca-certificates \
        curl \
        gosu \
        libgomp1 \
        libicu72 \
        libstdc++6 \
        tzdata \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /app/data /app/models \
    && chown -R app:app /app

COPY --from=build --chown=app:app /app/publish ./
COPY --chown=root:root docker-entrypoint.sh /usr/local/bin/docker-entrypoint.sh
RUN chmod 0755 /usr/local/bin/docker-entrypoint.sh

ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_NOLOGO=1 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_EnableDiagnostics=0

EXPOSE 8080

HEALTHCHECK --interval=30s --timeout=5s --start-period=60s --retries=3 \
    CMD curl --fail --silent --show-error http://127.0.0.1:8080/health || exit 1

ENTRYPOINT ["/usr/local/bin/docker-entrypoint.sh"]
