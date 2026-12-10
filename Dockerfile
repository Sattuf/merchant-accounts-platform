# syntax=docker/dockerfile:1
# 1) SPA
FROM node:24-alpine AS web
WORKDIR /src/web
COPY web/package.json web/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY web/ ./
RUN npm run build   # writes ../src/Platform.Api/wwwroot

# 2) API
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS api
WORKDIR /src
COPY global.json Directory.Build.props Platform.slnx ./
COPY src/ src/
COPY db/ db/
RUN dotnet publish src/Platform.Api -c Release -o /app --nologo
COPY --from=web /src/src/Platform.Api/wwwroot /app/wwwroot

# 3) Runtime
FROM mcr.microsoft.com/dotnet/aspnet:10.0
RUN apt-get update && apt-get install -y --no-install-recommends tzdata curl && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=api /app ./
RUN mkdir -p /data/files && chown -R app:app /data
USER app
ENV ASPNETCORE_URLS=http://+:8080 \
    Store__Mode=Postgres \
    Storage__Root=/data/files \
    TZ=Asia/Damascus
EXPOSE 8080
VOLUME ["/data"]
HEALTHCHECK --interval=30s --timeout=5s --retries=3 CMD curl -fsS http://localhost:8080/health || exit 1
ENTRYPOINT ["dotnet", "Platform.Api.dll"]
