# syntax=docker/dockerfile:1
# ---- build stage ----
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# root Directory.Build.props carries the release version — it must be present so the
# in-container build stamps the assemblies (MSBuild walks up from the project dir to /src).
COPY Directory.Build.props .
# restore first (layer cache) — only the two csproj the gateway needs
COPY ["src/Qubic.Gateway.Core/Qubic.Gateway.Core.csproj", "src/Qubic.Gateway.Core/"]
COPY ["src/Qubic.Gateway/Qubic.Gateway.csproj", "src/Qubic.Gateway/"]
RUN dotnet restore "src/Qubic.Gateway/Qubic.Gateway.csproj"
COPY src/ src/
RUN dotnet publish "src/Qubic.Gateway/Qubic.Gateway.csproj" \
    -c Release -o /app --no-restore /p:UseAppHost=true
# empty dir to seed the /data volume with app-user ownership
RUN mkdir -p /data-empty

# ---- runtime stage ----
# chiseled: minimal footprint, NO shell/package manager, runs as non-root 'app'.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled AS runtime
ARG VERSION=0.0.1
LABEL org.opencontainers.image.title="Qubic.Gateway" \
      org.opencontainers.image.description="Programmatic deposits & withdrawals for Qubic — a self-hostable, multi-source-verified hot-wallet gateway. No on-chain code to write." \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.vendor="Qubic"
WORKDIR /app
COPY --from=build /app .
# /data owned by the non-root app user (UID 1654) — a fresh named volume mounted
# here inherits this ownership, so SQLite can write under a read-only rootfs.
COPY --from=build --chown=1654:1654 /data-empty /data

ENV ASPNETCORE_URLS=http://0.0.0.0:8080 \
    DOTNET_gcServer=1 \
    QG_STATE_FILE=/data/gateway.db
EXPOSE 8080
VOLUME ["/data"]

# Non-root (base image sets APP_UID=1654). State lives on the /data volume so the
# rest of the filesystem can be mounted read-only.
USER $APP_UID

# Self-probe health (no curl/shell needed in a chiseled image).
HEALTHCHECK --interval=20s --timeout=12s --start-period=25s --retries=3 \
    CMD ["/app/qubic-gateway", "--healthcheck"]

ENTRYPOINT ["/app/qubic-gateway"]
