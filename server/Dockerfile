FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

COPY MelodyFlow.sln ./
COPY src/MelodyFlow.Api/MelodyFlow.Api.csproj src/MelodyFlow.Api/
RUN dotnet restore src/MelodyFlow.Api/MelodyFlow.Api.csproj --runtime linux-x64

COPY src/MelodyFlow.Api/ src/MelodyFlow.Api/
RUN dotnet publish src/MelodyFlow.Api/MelodyFlow.Api.csproj \
    --configuration Release \
    --runtime linux-x64 \
    --self-contained false \
    --output /app/publish \
    --no-restore \
    /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app

RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /app/data /app/models /app/model \
    && chown -R app:app /app

COPY --from=build --chown=app:app /app/publish ./

ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_NOLOGO=1 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1

USER app
EXPOSE 8080

HEALTHCHECK --interval=30s --timeout=5s --start-period=15s --retries=3 \
    CMD curl --fail --silent http://127.0.0.1:8080/health || exit 1

ENTRYPOINT ["dotnet", "MelodyFlow.Api.dll"]
