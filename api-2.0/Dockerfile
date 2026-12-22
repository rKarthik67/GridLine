# PreconicAI with API 2.0 (controllers): one image serves the API, the live hub and the built web app.
# Same as the Dockerfile in the PreconicAI folder, but builds api-2.0 instead of api. Build from the PreconicAI folder:
#   docker build -f api-2.0/Dockerfile -t preconicai2 .
#   docker run -p 8080:8080 -e ConnectionStrings__PreconicAi="Host=db;Database=preconicai;Username=preconicai;Password=..." preconicai2
# With docker compose: in docker-compose.yml, under app: build:, set  context: .  and  dockerfile: api-2.0/Dockerfile
# The image applies db/migrations on start-up (Db__AutoMigrate=true) and keeps uploads in /data.

# ---- 1. web app -------------------------------------------------------------------------------
FROM node:22-alpine AS web
WORKDIR /src/web
COPY web/package.json web/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY web/ ./
RUN npm run build

# ---- 2. API 2.0 --------------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS api
WORKDIR /src/api-2.0
COPY api-2.0/global.json api-2.0/Preconic.Api2.slnx ./
COPY api-2.0/src/Preconic.Api2/Preconic.Api2.csproj src/Preconic.Api2/
RUN dotnet restore src/Preconic.Api2/Preconic.Api2.csproj
COPY api-2.0/src/ src/
# local settings files hold passwords: never put them in the image (the server uses environment variables)
RUN find src -name 'appsettings.*.private.json' -delete
RUN dotnet publish src/Preconic.Api2/Preconic.Api2.csproj -c Release -o /out --no-restore

# ---- 3. runtime --------------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:10.0
# QuestPDF (PDF exports) needs fontconfig and a sans-serif font on Linux
RUN apt-get update && apt-get install -y --no-install-recommends libfontconfig1 fonts-dejavu-core ca-certificates curl && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=api /out ./
COPY --from=web /src/web/dist ./web/dist
COPY db/migrations ./db/migrations
RUN mkdir -p /data && chown -R app:app /app /data
USER app
ENV ASPNETCORE_URLS=http://0.0.0.0:8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    Web__Dist=/app/web/dist \
    Db__MigrationsPath=/app/db/migrations \
    Db__AutoMigrate=true \
    Storage__Root=/data \
    DOTNET_gcServer=0
VOLUME ["/data"]
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=5s --start-period=40s --retries=3 CMD curl -fsS http://localhost:8080/api/health/live || exit 1
ENTRYPOINT ["dotnet", "Preconic.Api2.dll"]
