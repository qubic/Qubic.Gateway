# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# root Directory.Build.props carries the release version (see the gateway Dockerfile).
COPY Directory.Build.props .
COPY ["src/Qubic.Gateway.Core/Qubic.Gateway.Core.csproj", "src/Qubic.Gateway.Core/"]
COPY ["src/Qubic.Gateway.Signer/Qubic.Gateway.Signer.csproj", "src/Qubic.Gateway.Signer/"]
RUN dotnet restore "src/Qubic.Gateway.Signer/Qubic.Gateway.Signer.csproj"
COPY src/ src/
RUN dotnet publish "src/Qubic.Gateway.Signer/Qubic.Gateway.Signer.csproj" -c Release -o /app /p:UseAppHost=true

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled AS runtime
ARG VERSION=0.0.1
LABEL org.opencontainers.image.title="Qubic.Gateway Signer" \
      org.opencontainers.image.description="Isolated remote signer for seedless Qubic.Gateway — holds the hot seed and deposit master secret and only signs; never broadcasts." \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.vendor="Qubic"
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://0.0.0.0:8080 DOTNET_gcServer=1
EXPOSE 8080
USER $APP_UID
HEALTHCHECK --interval=20s --timeout=8s --start-period=15s --retries=3 \
    CMD ["/app/qubic-gateway-signer", "--healthcheck"]
ENTRYPOINT ["/app/qubic-gateway-signer"]
