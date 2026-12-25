# Hub and runner. Built from the repository root: docker build --target hub|runner .
FROM node:24-trixie-slim AS client
WORKDIR /src/client
COPY client/package.json client/package-lock.json ./
RUN npm ci --no-fund --no-audit
COPY client/ ./
# Vite writes to ../src/AgentHub.Web/wwwroot/app.
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props NuGet.config ./
COPY src/AgentHub.Core/AgentHub.Core.csproj src/AgentHub.Core/
COPY src/AgentHub.Web/AgentHub.Web.csproj src/AgentHub.Web/
COPY src/AgentHub.Runner/AgentHub.Runner.csproj src/AgentHub.Runner/
# Warnings are errors while developing. Here, a security notice or compiler warning that appears after a release must not
# stop an installation.
RUN for project in Web Runner; do dotnet restore src/AgentHub.$project -p:TreatWarningsAsErrors=false || exit 1; done
COPY src/ src/

FROM build AS build-hub
COPY --from=client /src/src/AgentHub.Web/wwwroot/app src/AgentHub.Web/wwwroot/app
# chmod: a clone made under a strict umask has files only root can read, and the hub does not run as root.
RUN dotnet publish src/AgentHub.Web -c Release --no-restore -p:TreatWarningsAsErrors=false -o /out && chmod -R a+rX /out

FROM build AS build-runner
RUN dotnet publish src/AgentHub.Runner -c Release --no-restore -p:TreatWarningsAsErrors=false -o /out && chmod -R a+rX /out

# This variant has tzdata and ICU, which the reports need for time zones and the Persian calendar. Alpine and chiseled do not.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble AS base
WORKDIR /app
# One small server: the workstation collector returns memory sooner than the server one.
ENV DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false DOTNET_gcServer=0 DOTNET_EnableDiagnostics=0
COPY --chmod=755 deploy/healthcheck.sh /usr/local/bin/healthcheck

FROM base AS runner
COPY --from=build-runner /out .
ENV ASPNETCORE_HTTP_PORTS=8090
EXPOSE 8090
HEALTHCHECK --interval=15s --timeout=5s --start-period=30s CMD ["bash", "/usr/local/bin/healthcheck", "8090", "/health", "200"]
# Root, to create homes owned by each workspace's uid. docker-compose.yml takes away what it does not need.
ENTRYPOINT ["dotnet", "AgentHub.Runner.dll"]

FROM base AS hub
COPY --from=build-hub /out .
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
HEALTHCHECK --interval=15s --timeout=5s --start-period=60s CMD ["bash", "/usr/local/bin/healthcheck", "8080", "/healthz", "200"]
USER $APP_UID
ENTRYPOINT ["dotnet", "AgentHub.Web.dll"]
