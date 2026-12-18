# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:11.0-resolute AS restore
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props ./
COPY SqlBuildManager.Console/sbm.csproj SqlBuildManager.Console/packages.lock.json SqlBuildManager.Console/
COPY SqlBuildManager.Enterprise/SqlBuildManager.Enterprise.csproj SqlBuildManager.Enterprise/packages.lock.json SqlBuildManager.Enterprise/
COPY SqlBuildManager.Interfaces/SqlBuildManager.Interfaces.csproj SqlBuildManager.Interfaces/packages.lock.json SqlBuildManager.Interfaces/
COPY SqlBuildManager.Logging/SqlBuildManager.Logging.csproj SqlBuildManager.Logging/packages.lock.json SqlBuildManager.Logging/
COPY SqlBuildManager.ScriptHandling/SqlBuildManager.ScriptHandling.csproj SqlBuildManager.ScriptHandling/packages.lock.json SqlBuildManager.ScriptHandling/
COPY SqlBuildManager.Connection/SqlBuildManager.Connection.csproj SqlBuildManager.Connection/packages.lock.json SqlBuildManager.Connection/
COPY SqlBuildManager.Constants/SqlBuildManager.Constants.csproj SqlBuildManager.Constants/packages.lock.json SqlBuildManager.Constants/
COPY SqlBuildManager.DbInformation/SqlBuildManager.DbInformation.csproj SqlBuildManager.DbInformation/packages.lock.json SqlBuildManager.DbInformation/
COPY SqlBuildManager.ObjectScript/SqlBuildManager.ObjectScript.csproj SqlBuildManager.ObjectScript/packages.lock.json SqlBuildManager.ObjectScript/
COPY SqlBuildManager.SqlBuild/SqlBuildManager.SqlBuild.csproj SqlBuildManager.SqlBuild/packages.lock.json SqlBuildManager.SqlBuild/
ARG SBM_NUGET_SOURCE=""
RUN if [ -n "$SBM_NUGET_SOURCE" ]; then \
      mkdir -p /root/.nuget/NuGet && \
      printf '%s\n' '<?xml version="1.0" encoding="utf-8"?>' '<configuration><packageSources><clear /><add key="local-proxy" value="'$SBM_NUGET_SOURCE'" /></packageSources></configuration>' > /root/.nuget/NuGet/NuGet.Config; \
    fi
RUN dotnet restore SqlBuildManager.Console/sbm.csproj --locked-mode

FROM restore AS publish
COPY . .
RUN dotnet publish SqlBuildManager.Console/sbm.csproj \
    --configuration Release \
    --framework net11.0 \
    --no-restore \
    --output /app/publish

FROM mcr.microsoft.com/dotnet/runtime:11.0-resolute AS final
# Apply distro security fixes published since the runtime image was built.
# Remove the inherited Pebble supervisor; this image starts dotnet directly.
RUN apt-get update && \
    apt-get upgrade -y --no-install-recommends && \
    rm -f /usr/bin/pebble && \
    rm -rf /var/lib/apt/lists/*

ARG SBM_BUILD_REVISION=unknown
LABEL org.opencontainers.image.revision=$SBM_BUILD_REVISION
ENV SBM_BUILD_REVISION=$SBM_BUILD_REVISION
WORKDIR /app
COPY --from=publish /app/publish .
ENV DOTNET_ENVIRONMENT=Production
ENTRYPOINT ["dotnet", "/app/sbm.dll"]
