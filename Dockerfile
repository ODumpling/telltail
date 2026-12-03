# syntax=docker/dockerfile:1

# Embedded mode: one process, all data under the /data volume.
#   docker build -t telltail .
#   docker run -p 5341:80 -v telltail:/data telltail

# 1. Web: build the SPA into the server's wwwroot.
FROM node:24-bookworm-slim AS web
WORKDIR /src/web
RUN corepack enable
COPY web/package.json web/pnpm-lock.yaml ./
RUN --mount=type=cache,id=pnpm,target=/root/.local/share/pnpm/store \
    pnpm install --frozen-lockfile
COPY web/ ./
RUN pnpm build

# 2. Server: publish, with the SPA from stage 1 (the csproj's own web build is skipped).
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS server
# Stamps the commit into /api/version; .git is not in the build context.
ARG SOURCE_COMMIT=
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY src/TellTail.Core/TellTail.Core.csproj src/TellTail.Core/
COPY src/TellTail.ServiceDefaults/TellTail.ServiceDefaults.csproj src/TellTail.ServiceDefaults/
COPY src/TellTail.Server/TellTail.Server.csproj src/TellTail.Server/
RUN --mount=type=cache,id=nuget,target=/root/.nuget/packages \
    dotnet restore src/TellTail.Server
COPY src/ src/
COPY --from=web /src/src/TellTail.Server/wwwroot src/TellTail.Server/wwwroot
RUN --mount=type=cache,id=nuget,target=/root/.nuget/packages \
    dotnet publish src/TellTail.Server -c Release --no-restore -o /app \
      -p:SkipWebBuild=true -p:SourceRevisionId=${SOURCE_COMMIT}

# 3. Runtime: glibc-based (not alpine) so native libs such as DuckDB load.
FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=server /app ./
# Created before VOLUME so a fresh named volume inherits the non-root owner.
RUN mkdir /data && chown $APP_UID:$APP_UID /data
VOLUME /data
ENV ASPNETCORE_HTTP_PORTS=80 \
    Storage__DataPath=/data
EXPOSE 80
# Non-root user shipped with the base image (uid 1654). Docker lets it bind port 80.
USER $APP_UID
ENTRYPOINT ["dotnet", "TellTail.Server.dll"]
