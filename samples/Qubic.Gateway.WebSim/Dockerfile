# syntax=docker/dockerfile:1
# ---- build stage ----
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# root Directory.Build.props carries the release version (see the gateway Dockerfile).
COPY Directory.Build.props .
COPY ["src/Qubic.Gateway.Core/Qubic.Gateway.Core.csproj", "src/Qubic.Gateway.Core/"]
COPY ["samples/Qubic.Gateway.WebSim/Qubic.Gateway.WebSim.csproj", "samples/Qubic.Gateway.WebSim/"]
RUN dotnet restore "samples/Qubic.Gateway.WebSim/Qubic.Gateway.WebSim.csproj"
COPY src/ src/
COPY samples/Qubic.Gateway.WebSim/ samples/Qubic.Gateway.WebSim/
# NOTE: no --no-restore here. For a Blazor app, publishing without a restore
# skips materializing the framework static web assets (_framework/blazor.web.js),
# which leaves the page non-interactive (updates only on manual refresh).
RUN dotnet publish "samples/Qubic.Gateway.WebSim/Qubic.Gateway.WebSim.csproj" \
    -c Release -o /app /p:UseAppHost=true

# ---- runtime stage (chiseled, non-root, shell-less) ----
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled AS runtime
ARG VERSION=0.0.1
LABEL org.opencontainers.image.title="Qubic.Gateway Web Simulator" \
      org.opencontainers.image.description="Blazor dashboard over the Qubic.Gateway engine — live multi-source consensus, deposits/withdrawals and fault injection. Demo UI." \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.vendor="Qubic"
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://0.0.0.0:8080 DOTNET_gcServer=1
EXPOSE 8080
USER $APP_UID
HEALTHCHECK --interval=20s --timeout=12s --start-period=25s --retries=3 \
    CMD ["/app/qubic-gateway-websim", "--healthcheck"]
ENTRYPOINT ["/app/qubic-gateway-websim"]
