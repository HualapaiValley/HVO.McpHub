FROM mcr.microsoft.com/dotnet/sdk:10.0.402-noble AS build
WORKDIR /src

COPY global.json Directory.Build.props Directory.Build.targets Directory.Packages.props NuGet.config HVO.McpHub.sln ./
COPY src/HVO.McpHub.Abstractions/*.csproj src/HVO.McpHub.Abstractions/packages.lock.json src/HVO.McpHub.Abstractions/
COPY src/HVO.McpHub.Host/*.csproj src/HVO.McpHub.Host/packages.lock.json src/HVO.McpHub.Host/
COPY src/HVO.McpHub.Provider.Cameras/*.csproj src/HVO.McpHub.Provider.Cameras/packages.lock.json src/HVO.McpHub.Provider.Cameras/
COPY src/HVO.McpHub.Provider.Weather/*.csproj src/HVO.McpHub.Provider.Weather/packages.lock.json src/HVO.McpHub.Provider.Weather/
RUN dotnet restore src/HVO.McpHub.Host/HVO.McpHub.Host.csproj --locked-mode

COPY src/ src/
RUN dotnet publish src/HVO.McpHub.Host/HVO.McpHub.Host.csproj -c Release --no-restore -o /app/publish --no-self-contained

FROM mcr.microsoft.com/dotnet/aspnet:10.0.13-noble-chiseled AS runtime
ARG APP_VERSION=0.0.0-dev
ARG VCS_REF=unknown
LABEL org.opencontainers.image.source="https://github.com/HualapaiValley/HVO.McpHub" \
      org.opencontainers.image.title="HVO MCP Hub" \
      org.opencontainers.image.description="Model Context Protocol hub for the Hualapai Valley Observatory" \
      org.opencontainers.image.revision="$VCS_REF" \
      org.opencontainers.image.version="$APP_VERSION"

USER $APP_UID
WORKDIR /app
ENV DOTNET_EnableDiagnostics=0 ASPNETCORE_URLS="" ASPNETCORE_HTTP_PORTS="" ASPNETCORE_HTTPS_PORTS=""
EXPOSE 8080 8443
COPY --from=build /app/publish/ ./
HEALTHCHECK --interval=10s --timeout=5s --start-period=15s --retries=3 \
    CMD ["dotnet", "/app/HVO.McpHub.Host.dll", "--healthcheck"]
ENTRYPOINT ["dotnet", "/app/HVO.McpHub.Host.dll"]
