# syntax=docker/dockerfile:1

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src

COPY .editorconfig Directory.Build.props Directory.Packages.props Parabellum.slnx ./
COPY src/Parabellum.Domain/Parabellum.Domain.csproj src/Parabellum.Domain/
COPY src/Parabellum.Application/Parabellum.Application.csproj src/Parabellum.Application/
COPY src/Parabellum.Infrastructure/Parabellum.Infrastructure.csproj src/Parabellum.Infrastructure/
COPY src/Parabellum.Host/Parabellum.Host.csproj src/Parabellum.Host/

RUN dotnet restore src/Parabellum.Host/Parabellum.Host.csproj -a "$TARGETARCH"

COPY src/ src/
RUN dotnet publish src/Parabellum.Host/Parabellum.Host.csproj \
    -c Release \
    -a "$TARGETARCH" \
    --no-restore \
    -o /app/publish \
    /p:UseAppHost=true

FROM mcr.microsoft.com/dotnet/runtime:11.0 AS runtime
WORKDIR /app

ENV TZ=America/Sao_Paulo \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false \
    DOTNET_EnableDiagnostics=0

RUN apt-get update && \
    apt-get install -y --no-install-recommends postgresql-client age && \
    rm -rf /var/lib/apt/lists/* && \
    mkdir -p /var/lib/parabellum /var/lib/parabellum/backups && \
    chown -R "$APP_UID:$APP_UID" /var/lib/parabellum /app
COPY --from=build --chown=$APP_UID:$APP_UID /app/publish ./

USER $APP_UID
VOLUME ["/var/lib/parabellum"]

ENTRYPOINT ["dotnet", "Parabellum.Host.dll"]
