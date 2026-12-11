# syntax=docker/dockerfile:1

# Embedded mode: one process, all data under the /data volume.
#   docker build --pull -t telltail .
#   docker run -p 5341:80 -p 4317:4317 -v telltail:/data telltail   (4317 = OTLP/gRPC)

# 1. Web: build the SPA into the server's wwwroot. Its output is the same for every architecture, so it builds on the
#    build machine's own (no emulation for another architecture's image).
FROM --platform=$BUILDPLATFORM node:24-bookworm-slim AS web
WORKDIR /src/web
RUN corepack enable
COPY web/package.json web/pnpm-lock.yaml ./
RUN pnpm install --frozen-lockfile
COPY web/ ./
RUN pnpm build

# 2. Server: publish, with the SPA from stage 1 (the csproj's own web build is skipped). For the image's architecture
#    only (still framework-dependent), so the native libraries (DuckDB, librdkafka) of other platforms aren't shipped.
#    The SDK runs on the build machine's architecture and publishes for the target's: framework-dependent IL needs no
#    target CPU (no ReadyToRun or AOT), and the RID picks the apphost and the native libraries from their packages.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS server
# Stamps the commit into /api/version; .git is not in the build context.
ARG SOURCE_COMMIT=
# The image's architecture, set by BuildKit: amd64 or arm64 (no other is supported; unset, as with the legacy builder, is amd64).
ARG TARGETARCH
WORKDIR /src
COPY global.json Directory.Build.props ./
# Whole src/ before restore so new projects never need listing here.
COPY src/ src/
RUN case "${TARGETARCH}" in \
      amd64|"") echo linux-x64 ;; \
      arm64) echo linux-arm64 ;; \
      *) echo "TARGETARCH '${TARGETARCH}' isn't supported: build for linux/amd64 or linux/arm64." >&2; exit 1 ;; \
    esac > /tmp/rid \
    && dotnet restore src/TellTail.Server -r "$(cat /tmp/rid)"
COPY --from=web /src/src/TellTail.Server/wwwroot src/TellTail.Server/wwwroot
RUN dotnet publish src/TellTail.Server -c Release --no-restore -r "$(cat /tmp/rid)" --self-contained false -o /app \
      -p:SkipWebBuild=true -p:SourceRevisionId=${SOURCE_COMMIT}

# 3. Runtime: glibc-based (not alpine) so native libs such as DuckDB load.
FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
# tini as PID 1: a process crash (runtime abort) cannot end PID 1 itself, so it would hang instead of exiting.
# libldap: OpenLDAP's client library, which LDAP sign-in (System.DirectoryServices.Protocols) loads; libldap2 on
# Ubuntu 24.04 and Debian 13, libldap-2.5-0 on Debian 12. libldap-common sets the system CAs for its TLS.
# libgssapi-krb5-2: the Kerberos library (GSSAPI) that Windows integrated sign-in (Negotiate) uses off Windows.
RUN apt-get update \
    && apt-get install -y --no-install-recommends tini libldap-common libgssapi-krb5-2 \
    && (apt-get install -y --no-install-recommends libldap2 || apt-get install -y --no-install-recommends libldap-2.5-0) \
    && rm -rf /var/lib/apt/lists/*
COPY --from=server /app ./
# Created before VOLUME so a fresh named volume inherits the non-root owner.
RUN mkdir /data && chown $APP_UID:$APP_UID /data
VOLUME /data
ENV ASPNETCORE_HTTP_PORTS=80 \
    Storage__DataPath=/data
EXPOSE 80 4317
# Non-root user shipped with the base image (uid 1654). Docker lets it bind port 80.
USER $APP_UID
ENTRYPOINT ["tini", "--", "dotnet", "TellTail.Server.dll"]
