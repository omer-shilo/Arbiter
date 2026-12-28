# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

COPY src/Arbiter/Arbiter.csproj src/Arbiter/
RUN dotnet restore src/Arbiter/Arbiter.csproj

COPY src/Arbiter/ src/Arbiter/
RUN dotnet publish src/Arbiter/Arbiter.csproj \
    --configuration Release \
    --output /app/publish \
    --no-restore \
    /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime

# curl is used by the compose healthcheck.
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /app

ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    gateway__database__path=/data/arbiter.db

RUN mkdir -p /data && chown "$APP_UID:$APP_UID" /data

COPY --from=build --chown=$APP_UID:$APP_UID /app/publish .

USER $APP_UID

EXPOSE 8080
VOLUME ["/data"]

ENTRYPOINT ["dotnet", "Arbiter.dll"]
